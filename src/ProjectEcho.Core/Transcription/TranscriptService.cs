using System.Text.Json;

namespace ProjectEcho.Core.Transcription;

/// <summary>
/// Local transcript revisions. Imported sources are never rewritten; a revision changes only when the user saves into it
/// or deletes it. This service has no capture, playback or network dependencies.
/// </summary>
public static class TranscriptService
{
    public static TranscriptRevision Import(TranscriptImportRequest request, CancellationToken cancellationToken = default)
        => ImportCore(request, null, null, cancellationToken);

    internal static TranscriptRevision ImportWhisper(TranscriptImportRequest request, string tokenJsonPath,
        CancellationToken cancellationToken = default) => ImportCore(request, tokenJsonPath, null, cancellationToken);

    /// <summary>M3.3: a recognition run whose word times (DTW, audio onset) were built from the same token JSON.</summary>
    internal static TranscriptRevision ImportWhisperTimed(TranscriptImportRequest request, string tokenJsonPath,
        WhisperWordTimeline? timeline, CancellationToken cancellationToken = default) => ImportCore(request, tokenJsonPath, timeline, cancellationToken);

    private static TranscriptRevision ImportCore(TranscriptImportRequest request, string? whisperTokenJsonPath,
        WhisperWordTimeline? timeline, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request); cancellationToken.ThrowIfCancellationRequested();
        string meeting = TranscriptFiles.Meeting(request.MeetingDirectory);
        TranscriptFiles.ValidateIdentity(request.MeetingId, request.MeetingDurationMs);
        if (string.IsNullOrWhiteSpace(request.ProviderName) || request.ProviderName.Length > 200 || request.ModelName?.Length > 200)
            throw new InvalidDataException("来源名称必须为 1–200 字符，模型名称不超过 200 字符。");
        string extension = Path.GetExtension(request.InputPath).ToLowerInvariant();
        if (extension is not (".txt" or ".md" or ".srt" or ".vtt" or ".json")) throw new InvalidDataException("只接受 TXT、MD、SRT、VTT 或 ProjectEcho JSON。");
        byte[] original = TranscriptFiles.ReadBounded(request.InputPath, cancellationToken);
        var warnings = new List<string>();
        var segments = TranscriptParser.Parse(original, extension, request.MeetingId, warnings);
        if (whisperTokenJsonPath is not null)
        {
            // The adapter validates every field before processing; only its narrowly defined
            // per-cue zero-duration and overrun policies can preserve text with unsupported times.
            segments = WhisperSentenceSegmenter.Normalize(segments, whisperTokenJsonPath,
                request.MeetingDurationMs, warnings, cancellationToken, timeline);
            segments = WhisperTimestampBoundary.Normalize(segments, request.MeetingDurationMs, warnings);
        }
        // Local subtitle ranges are checked before and after applying a manifest. Untimed text stays untimed.
        TranscriptFiles.ValidateSegments(segments, TranscriptFiles.MaximumDurationMs);
        TranscriptMapping? mapping = null;
        if (request.ExportManifestPath is not null)
        {
            if (extension == ".json")
            {
                using var document = TranscriptFiles.ParseJson(original);
                if (document.RootElement.GetProperty("schemaVersion").GetInt32() == 2)
                    throw new InvalidDataException("v2 转写已是会话时间，不能再次套用分片映射。");
            }
            mapping = TranscriptMapping.Read(request, cancellationToken);
            segments = segments.Select(mapping.Apply).ToList();
            warnings.Add("已按当前完整混音哈希核对的分片清单映射；外部字幕时间仍为 approximate。不同分片同名 Speaker 不代表同一个人。");
        }
        else if (request.InputPartId is not null) throw new InvalidDataException("分片标识必须与导出映射清单一起提供。");
        TranscriptFiles.ValidateSegments(segments, request.MeetingDurationMs);
        if (segments.Any(s => s.StartMs is null)) warnings.Add("无时间文本标记 untimed；搜索可用，不能凭文本长度推测回放位置。");
        long lastEnd = -1;
        foreach (var segment in segments.Where(s => s.StartMs is not null).OrderBy(s => s.StartMs))
        {
            if (segment.StartMs < lastEnd) { warnings.Add("含有重叠字幕；所有原文均保留，不自动去重。"); break; }
            lastEnd = Math.Max(lastEnd, segment.EndMs!.Value);
        }
        string id = Guid.NewGuid().ToString("N"), relativeOriginal = $"transcripts/original/{id}/original{extension}";
        var revision = new TranscriptRevision(2, request.IsSynthetic, request.MeetingId, id, null,
            request.ProviderName.Trim(), request.ModelName, DateTimeOffset.UtcNow, request.MeetingDurationMs,
            mapping?.ExportId, mapping?.PartId, mapping?.MixHash, mapping?.SampleRate, mapping?.Spans ?? [],
            relativeOriginal, TranscriptFiles.Hash(original), null, segments, warnings.Distinct().ToArray());
        // A new import or recognition run takes the requested name, numbered when the meeting already has it.
        string requestedName = request.SubtitleName is { } chosen ? CleanName(chosen) : DerivedName(request.ModelName ?? request.ProviderName);
        return Save(meeting, "original", revision, original, extension, mapping?.OriginalManifest, (requestedName, false), cancellationToken);
    }

    public static TranscriptRevision CreateRevision(string meetingDirectory, string parentRevisionId,
        IReadOnlyList<TranscriptSegment> segments, string reviewNote = "", CancellationToken cancellationToken = default)
    {
        string meeting = TranscriptFiles.Meeting(meetingDirectory);
        // The parent is read under the meeting write lock, so a deletion cannot move its source in between.
        return MeetingWriteLock.Run(meeting, cancellationToken, () =>
        {
            var parent = Load(meeting, parentRevisionId, cancellationToken);
            if (reviewNote is null || reviewNote.Length > 10000) throw new InvalidDataException("修订备注超过一万字符。");
            TranscriptFiles.ValidateSegments(segments, parent.MeetingDurationMs);
            if (segments.Count != parent.Segments.Count || segments.Where((s, i) => s with { Text = parent.Segments[i].Text } != parent.Segments[i]).Any())
                throw new InvalidDataException("本版修订只修改文字，段标识、时间、来源与说话人保持原样。");
            var revision = parent with { RevisionId = Guid.NewGuid().ToString("N"), ParentRevisionId = parent.RevisionId,
                ImportedAt = DateTimeOffset.UtcNow, ReviewNote = reviewNote, Segments = segments.ToArray(), Name = null };
            return Save(meeting, "reviewed", revision, null, null, null, null, cancellationToken);
        });
    }

    /// <summary>
    /// Save one explicit batch of text/time corrections as a new revision ("save as"); the parent stays as it is.
    /// With <paramref name="name"/> the new revision takes exactly that name, which no other subtitle of the meeting may
    /// have, and an unchanged copy is allowed. <paramref name="expectedParent"/> is the version the edits started from.
    /// </summary>
    public static TranscriptRevision CreateEditedRevision(string meetingDirectory, string parentRevisionId,
        IReadOnlyList<TranscriptSegment> segments, string reviewNote = "", CancellationToken cancellationToken = default,
        string? name = null, TranscriptRevision? expectedParent = null)
    {
        string meeting = TranscriptFiles.Meeting(meetingDirectory);
        string? chosen = name is null ? null : CleanName(name);
        return MeetingWriteLock.Run(meeting, cancellationToken, () =>
        {
            var parent = Load(meeting, parentRevisionId, cancellationToken);
            if (expectedParent is not null && !SameContent(parent, expectedParent))
                throw new InvalidDataException("这份字幕已在别处更新，请刷新后重新修改。");
            if (reviewNote is null || reviewNote.Length > 10000) throw new InvalidDataException("修订备注超过一万字符。");
            ValidateEditedSegments(parent, segments);
            if (chosen is null && segments.SequenceEqual(parent.Segments)) throw new InvalidDataException("没有尚未保存的字幕修改。");
            var revision = parent with { RevisionId = Guid.NewGuid().ToString("N"), ParentRevisionId = parent.RevisionId,
                ImportedAt = DateTimeOffset.UtcNow, ReviewNote = reviewNote, Segments = segments.ToArray(), Name = null };
            return Save(meeting, "reviewed", revision, null, null, null, chosen is null ? null : (chosen, true), cancellationToken);
        });
    }

    /// <summary>
    /// Save corrections into the revision itself ("save"). Only text and times change, exactly as for a new revision;
    /// the revision keeps its identity, name, provenance and imported source. The write is refused when the revision on
    /// disk is no longer the version the edits started from.
    /// </summary>
    public static TranscriptRevision OverwriteRevision(string meetingDirectory, TranscriptRevision expected,
        IReadOnlyList<TranscriptSegment> segments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        string meeting = TranscriptFiles.Meeting(meetingDirectory);
        return MeetingWriteLock.Run(meeting, cancellationToken, () =>
        {
            var current = Load(meeting, expected.RevisionId, cancellationToken);
            if (!SameContent(current, expected)) throw new InvalidDataException("这份字幕已在别处更新，请刷新后重新修改。");
            ValidateEditedSegments(current, segments);
            if (segments.SequenceEqual(current.Segments)) throw new InvalidDataException("没有尚未保存的字幕修改。");
            var updated = current with { Segments = segments.ToArray() };
            cancellationToken.ThrowIfCancellationRequested();
            ReplaceFile(RevisionFile(meeting, updated.RevisionId), Serialize(updated), cancellationToken);
            return updated;
        });
    }

    /// <summary>
    /// Delete one subtitle revision for good. Revisions saved from an import keep reading its imported source: that
    /// file is first copied to a source folder no reader lists, and those revisions are pointed at the copy. One rename
    /// then takes the revision out of every listing; its files are deleted afterwards.
    /// </summary>
    public static TranscriptDeletion DeleteRevision(string meetingDirectory, string revisionId, CancellationToken cancellationToken = default)
    {
        string meeting = TranscriptFiles.Meeting(meetingDirectory);
        if (!Guid.TryParseExact(revisionId, "N", out _)) throw new InvalidDataException("转写版本标识无效。");
        return MeetingWriteLock.Run(meeting, cancellationToken, () =>
        {
            // Every revision is verified first: dependencies are only known from readable revisions.
            var revisions = ListRevisions(meeting, cancellationToken);
            var target = revisions.SingleOrDefault(revision => revision.RevisionId == revisionId)
                ?? throw new InvalidDataException("这份字幕已不存在，请刷新。");
            string folder = Path.GetDirectoryName(RevisionFile(meeting, revisionId))!;
            string ownPrefix = $"transcripts/original/{revisionId}/";
            var remaining = revisions.Where(revision => revision.RevisionId != revisionId).ToList();
            var dependents = remaining.Where(revision => revision.OriginalFile.StartsWith(ownPrefix, StringComparison.Ordinal)).ToArray();
            DeleteListedForTest?.Invoke(meeting);
            if (dependents.Length > 0)
            {
                string relativeSource = $"transcripts/original/{SourcePrefix}{revisionId}";
                string fileName = Path.GetFileName(target.OriginalFile);
                RetainSource(meeting, TranscriptFiles.Inside(meeting, target.OriginalFile), folder, relativeSource, fileName,
                    target.OriginalSha256, cancellationToken);
                foreach (var dependent in dependents)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var moved = dependent with { OriginalFile = relativeSource + "/" + fileName };
                    ReplaceFile(RevisionFile(meeting, dependent.RevisionId), Serialize(moved), cancellationToken);
                    remaining[remaining.IndexOf(dependent)] = moved;
                }
            }
            // Until this rename succeeds nothing is deleted (pointing other subtitles at the kept copy changes no text),
            // so it can still be cancelled; after it, the deletion stands and the cleanup below runs to the end.
            bool removed = Discard(meeting, folder, cancellationToken);
            // The subtitle is gone from every listing now. A retained source nobody reads any more goes too; if that
            // cleanup is blocked for a moment, the deletion still succeeded and the next one tries again.
            try
            {
                string originals = TranscriptFiles.Inside(meeting, "transcripts/original");
                if (Directory.Exists(originals))
                    foreach (string source in Directory.GetDirectories(originals, SourcePrefix + "*"))
                    {
                        string prefix = "transcripts/original/" + Path.GetFileName(source) + "/";
                        if (Guid.TryParseExact(Path.GetFileName(source)[SourcePrefix.Length..], "N", out _) &&
                            !remaining.Any(revision => revision.OriginalFile.StartsWith(prefix, StringComparison.Ordinal)))
                            removed &= Discard(meeting, source, CancellationToken.None);
                    }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { removed = false; }
            // The search index is a copy of every subtitle's text: drop it, so the deleted text does not stay on disk.
            // It is rebuilt by the next search; searches update it under this same lock, so none can write it back.
            removed &= PurgeSearchIndex(meeting);
            return new TranscriptDeletion(dependents.Length, removed);
        });
    }

    // Only the two-process regression test sets this: it runs inside the write lock, after the dependents are listed.
    internal static Action<string>? DeleteListedForTest;

    // Every copy goes: the index itself and each earlier index set aside when it had to be rebuilt, with their journal
    // files, recognised by the exact name SqliteDerivedCache gives them; other files beside them stay. Any copy left
    // reports false.
    private static bool PurgeSearchIndex(string meeting)
    {
        string database = TranscriptFiles.Inside(meeting, "transcripts/search.sqlite3");
        lock (Library.SqliteDerivedCache.Gate(database))
        {
            try
            {
                var files = Library.SqliteDerivedCache.FileSuffixes.Select(suffix => database + suffix)
                    .Concat(Library.SqliteDerivedCache.SetAsideFiles(database)).ToList();
                bool removed = true;
                foreach (string file in files)
                {
                    try
                    {
                        TranscriptFiles.NoReparse(file);
                        if (File.Exists(file)) Retry(() => File.Delete(file));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { removed = false; }
                }
                return removed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
        }
    }

    /// <summary>The subtitle name shown for a revision: its own name, or for an earlier revision one derived from its provenance.</summary>
    public static string DisplayName(TranscriptRevision revision, string revisionSuffix = "修订") => revision.Name ??
        DerivedName(revision.ModelName ?? revision.Provider) + (revision.ParentRevisionId is null ? "" : " · " + revisionSuffix);

    /// <summary>Names of the meeting's subtitles, read without verifying every transcript.</summary>
    public static IReadOnlyList<string> ListNames(string meetingDirectory, CancellationToken cancellationToken = default)
    {
        string meeting = TranscriptFiles.Meeting(meetingDirectory);
        var names = new List<string>();
        foreach (string kind in new[] { "original", "reviewed" })
        {
            string root = TranscriptFiles.Inside(meeting, "transcripts/" + kind);
            if (!Directory.Exists(root)) continue;
            foreach (string directory in Directory.EnumerateDirectories(root).Take(2001))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
                if (ReadName(directory) is { } name) { names.Add(name); continue; }
                try
                {
                    // Earlier revisions have no name file; their shown name comes from three provenance fields.
                    using var json = TranscriptFiles.ParseJson(TranscriptFiles.ReadBounded(TranscriptFiles.Inside(directory, "revision.json"),
                        cancellationToken, 32 * 1024 * 1024));
                    var node = json.RootElement;
                    string provider = node.TryGetProperty("provider", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
                    string? model = node.TryGetProperty("modelName", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    bool reviewed = node.TryGetProperty("parentRevisionId", out var parent) && parent.ValueKind == JsonValueKind.String;
                    names.Add(DerivedName(model ?? provider) + (reviewed ? " · 修订" : ""));
                }
                // An unreadable file, including undecodable text, only costs this name.
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or
                    ArgumentException or InvalidOperationException or FormatException) { }
            }
        }
        return names;
    }

    /// <summary>
    /// The requested name, or when the meeting has it already the next numbered one: 手动导入 → 手动导入02 → 手动导入03.
    /// A name that already ends in two digits counts on from them; a Latin name gets a space before the number.
    /// </summary>
    public static string UniqueName(string requested, IEnumerable<string> existing)
    {
        string name = CleanName(requested);
        var taken = new HashSet<string>(existing.Select(item => item.Trim()), StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(name)) return name;
        string stem = name, separator = EndsWithLatin(name) ? " " : "";
        int next = 2;
        var numbered = System.Text.RegularExpressions.Regex.Match(name, @"\A(?<stem>.*[^0-9 ])(?<space> ?)(?<n>[0-9]{2})\z");
        if (numbered.Success)
        {
            stem = numbered.Groups["stem"].Value; separator = numbered.Groups["space"].Value;
            next = int.Parse(numbered.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture) + 1;
        }
        for (int number = Math.Max(2, next); number < 100000; number++)
        {
            string suffix = number.ToString(number < 100 ? "00" : "0", System.Globalization.CultureInfo.InvariantCulture);
            int room = MaximumNameLength - separator.Length - suffix.Length;
            string candidate = (stem.Length > room ? stem[..room].TrimEnd() : stem) + separator + suffix;
            if (!taken.Contains(candidate)) return candidate;
        }
        throw new InvalidDataException("同名字幕过多，请换一个名称。");
    }

    /// <summary>A subtitle name as the user typed it, trimmed; 1–100 characters without control characters.</summary>
    public static string CleanName(string name)
    {
        string trimmed = (name ?? "").Trim();
        if (trimmed.Length is < 1 or > MaximumNameLength || trimmed.Any(char.IsControl))
            throw new InvalidDataException("字幕名称须为 1–100 字，且不能包含控制字符。");
        return trimmed;
    }

    public const int MaximumNameLength = 100;
    private const string NameFile = "name.json", SourcePrefix = "source-";

    private static string DerivedName(string? value)
    {
        string text = new((value ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        text = text.Trim();
        if (text.Length > MaximumNameLength) text = text[..MaximumNameLength].TrimEnd();
        return text.Length == 0 ? "字幕" : text;
    }

    // Any ASCII ending (a letter, a digit or a bracket) gets a space before the number; Chinese text does not.
    private static bool EndsWithLatin(string name) => name.Length > 0 && char.IsAscii(name[^1]) && !char.IsWhiteSpace(name[^1]);

    private static string? ReadName(string revisionDirectory)
    {
        try
        {
            string path = TranscriptFiles.Inside(revisionDirectory, NameFile);
            if (!File.Exists(path)) return null;
            using var json = TranscriptFiles.ParseJson(TranscriptFiles.ReadBounded(path, CancellationToken.None, 4096));
            var root = json.RootElement;
            if (!root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number || version.GetInt32() != 1 ||
                !root.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) return null;
            string text = name.GetString() ?? "";
            return text.Trim() == text && text.Length is >= 1 and <= MaximumNameLength && !text.Any(char.IsControl) ? text : null;
        }
        // A damaged name file costs only the name; the subtitle itself is verified separately.
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or FormatException or
            ArgumentException or InvalidOperationException) { return null; }
    }

    private static void ValidateEditedSegments(TranscriptRevision parent, IReadOnlyList<TranscriptSegment> segments)
    {
        TranscriptFiles.ValidateSegments(segments, parent.MeetingDurationMs);
        if (segments.Count != parent.Segments.Count) throw new InvalidDataException("修订不能增删字幕段。");
        for (int index = 0; index < segments.Count; index++)
        {
            var segment = segments[index]; var original = parent.Segments[index];
            if (segment with { Text = original.Text, StartMs = original.StartMs, EndMs = original.EndMs,
                    TimestampQuality = original.TimestampQuality } != original)
                throw new InvalidDataException("修订只修改文字和起止时间，段标识、来源与说话人保持原样。");
            string quality = segment.StartMs is null ? "untimed" :
                segment.StartMs == original.StartMs && segment.EndMs == original.EndMs ? original.TimestampQuality : "approximate";
            if (segment.TimestampQuality != quality) throw new InvalidDataException("人工修改时间仍需结合原录音核对，不能自动标记为已验证。");
        }
    }

    // The imported source may have moved to a retained copy since the edits started; that is not a content change.
    private static bool SameContent(TranscriptRevision onDisk, TranscriptRevision expected) =>
        onDisk.RevisionId == expected.RevisionId &&
        Serialize(onDisk with { OriginalFile = expected.OriginalFile }).AsSpan().SequenceEqual(Serialize(expected));

    private static byte[] Serialize(TranscriptRevision revision)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(revision, TranscriptFiles.Json);
        if (bytes.Length > 32 * 1024 * 1024) throw new InvalidDataException("规范化转写超过 32 MiB。");
        return bytes;
    }

    private static string RevisionFile(string meeting, string revisionId)
    {
        string[] paths = new[] { "original", "reviewed" }.Select(kind => TranscriptFiles.Inside(meeting, $"transcripts/{kind}/{revisionId}/revision.json"))
            .Where(File.Exists).ToArray();
        return paths.Length == 1 ? paths[0] : throw new InvalidDataException("转写版本未找到或冲突。");
    }

    // Write beside the target, then one same-volume rename replaces it: a reader sees the old or the new file, never part of one.
    // Cancelled before the rename succeeds, the target keeps its earlier content and the new file is removed.
    private static void ReplaceFile(string path, byte[] bytes, CancellationToken token)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        TranscriptFiles.WriteNew(temporary, bytes);
        try { Retry(() => { TranscriptFiles.NoReparse(path); File.Move(temporary, path, overwrite: true); }, token); }
        catch
        {
            try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void RetainSource(string meeting, string sourceFile, string revisionFolder, string relativeSource, string fileName,
        string sha256, CancellationToken token)
    {
        string source = TranscriptFiles.Inside(meeting, relativeSource);
        if (Directory.Exists(source))
        {
            // An interrupted earlier deletion already made the copy; reuse it only if it still matches.
            using var existing = TranscriptFiles.ReadLock(TranscriptFiles.Inside(source, fileName));
            if (TranscriptFiles.Hash(existing, token) != sha256) throw new InvalidDataException("字幕原稿副本校验失败，未删除任何文件。");
            return;
        }
        string staging = TranscriptFiles.Inside(meeting, "transcripts/original/.pending-" + SourcePrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        byte[] bytes = TranscriptFiles.ReadBounded(sourceFile, token);
        if (TranscriptFiles.Hash(bytes) != sha256) throw new InvalidDataException("原始转写 SHA-256 不一致；请保留现场检查损坏，不覆盖原稿。");
        TranscriptFiles.WriteNew(TranscriptFiles.Inside(staging, fileName), bytes);
        string manifest = TranscriptFiles.Inside(revisionFolder, "source-export-manifest.json");
        if (File.Exists(manifest)) TranscriptFiles.WriteNew(TranscriptFiles.Inside(staging, "source-export-manifest.json"),
            TranscriptFiles.ReadBounded(manifest, token));
        token.ThrowIfCancellationRequested();
        TranscriptFiles.NoReparse(source);
        // Retried like every other rename here: a file just written can be held open for a moment by another program.
        Retry(() => Directory.Move(staging, source), token);
    }

    // One rename into transcripts/.deleted removes the folder from every listing; deleting its files is best effort.
    // The token can stop only that rename, while it has not happened yet.
    private static bool Discard(string meeting, string folder, CancellationToken token)
    {
        string trash = TranscriptFiles.Inside(meeting, "transcripts/.deleted");
        Directory.CreateDirectory(trash);
        string hidden = TranscriptFiles.Inside(trash, Guid.NewGuid().ToString("N"));
        Retry(() => { TranscriptFiles.NoReparse(folder); Directory.Move(folder, hidden); }, token);
        bool removed = true;
        foreach (string leftover in Directory.GetDirectories(trash))
        {
            try
            {
                // Only plain files and folders are deleted; anything linking elsewhere stays here untouched.
                var files = new List<string>(); var pending = new Stack<string>(); pending.Push(leftover);
                while (pending.Count > 0)
                {
                    string current = pending.Pop(); TranscriptFiles.NoReparse(current);
                    foreach (string entry in Directory.EnumerateFileSystemEntries(current))
                    {
                        if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("转写目录含重解析点。");
                        if (Directory.Exists(entry)) pending.Push(entry); else files.Add(entry);
                    }
                }
                foreach (string file in files) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(leftover, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { if (leftover == hidden) removed = false; }
        }
        return removed;
    }

    // A reader holding the file for a moment (a background list or search) blocks the rename briefly. Each attempt and
    // each wait first checks the token: a rename that has not happened can still be cancelled, and nothing has changed
    // then. Once an attempt succeeds the change stands and is reported as done, whatever the token says afterwards.
    // Steps after a committed change pass no token.
    private static void Retry(Action action, CancellationToken token = default)
    {
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { action(); return; }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 6)
            {
                if (token.WaitHandle.WaitOne(80 * attempt)) token.ThrowIfCancellationRequested();
            }
        }
    }

    // Only the cancellation regression test sets this: it runs just before a new revision's staging folder is renamed
    // into place, with that folder.
    internal static Action<string>? BeforePublishRenameForTest;

    public static TranscriptRevision Load(string meetingDirectory, string revisionId, CancellationToken cancellationToken = default)
        => Load(meetingDirectory, revisionId, cancellationToken, forSearch: false);

    private static TranscriptRevision Load(string meetingDirectory, string revisionId, CancellationToken cancellationToken, bool forSearch)
    {
        string meeting = TranscriptFiles.Meeting(meetingDirectory);
        if (!Guid.TryParseExact(revisionId, "N", out _)) throw new InvalidDataException("转写版本标识无效。");
        string[] paths = new[] { "original", "reviewed" }.Select(kind => TranscriptFiles.Inside(meeting, $"transcripts/{kind}/{revisionId}/revision.json")).Where(File.Exists).ToArray();
        if (paths.Length != 1) throw new InvalidDataException("转写版本未找到或冲突。");
        cancellationToken.ThrowIfCancellationRequested();
        using var metadata = TranscriptFiles.ReadLock(paths[0]);
        var stamp = forSearch ? LocalFileStamp.Read(metadata) : null;
        if (forSearch && SearchRevisionCache.Find(meeting, paths[0], stamp) is { } cached) return cached;
        if (metadata.Length > 32L * 1024 * 1024) throw new InvalidDataException("规范化转写超过 32 MiB。");
        var bytes = new byte[checked((int)metadata.Length)]; metadata.ReadExactly(bytes);
        using var document = TranscriptFiles.ParseJson(bytes);
        var revision = JsonSerializer.Deserialize<TranscriptRevision>(document.RootElement.GetRawText(), TranscriptFiles.Json)
            ?? throw new InvalidDataException("转写版本为空。");
        if (revision.SchemaVersion != 2 || revision.RevisionId != revisionId || revision.OriginalFile is null ||
            !revision.OriginalFile.StartsWith("transcripts/original/", StringComparison.Ordinal) || !TranscriptFiles.IsHash(revision.OriginalSha256))
            throw new InvalidDataException("转写版本元数据无效。");
        TranscriptFiles.ValidateIdentity(revision.MeetingId, revision.MeetingDurationMs);
        TranscriptFiles.ValidateSegments(revision.Segments, revision.MeetingDurationMs);
        if (revision.ParentRevisionId is not null && (!Guid.TryParseExact(revision.ParentRevisionId, "N", out _) || revision.ParentRevisionId == revisionId))
            throw new InvalidDataException("修订父版本无效。");
        if (revision.SourceTimeMapping is null || revision.Warnings is null || revision.SourceTimeMapping.Count > 10000 || revision.Warnings.Count > 10000)
            throw new InvalidDataException("转写映射/提示元数据无效。");
        string original = TranscriptFiles.Inside(meeting, revision.OriginalFile);
        using var raw = TranscriptFiles.ReadLock(original);
        if (raw.Length > TranscriptFiles.MaximumFileBytes || TranscriptFiles.Hash(raw, cancellationToken) != revision.OriginalSha256)
            throw new InvalidDataException("原始转写 SHA-256 不一致；请保留现场检查损坏，不覆盖原稿。");
        // The name file is written once, before the revision folder is published, so the search cache stays valid.
        revision = revision with { Name = ReadName(Path.GetDirectoryName(paths[0])!) };
        if (forSearch)
        {
            revision = revision with { Segments = Array.AsReadOnly(revision.Segments.ToArray()),
                SourceTimeMapping = Array.AsReadOnly(revision.SourceTimeMapping.ToArray()),
                Warnings = Array.AsReadOnly(revision.Warnings.ToArray()) };
            SearchRevisionCache.Remember(paths[0], stamp, LocalFileStamp.Read(raw), revision);
        }
        return revision;
    }

    public static IReadOnlyList<TranscriptRevision> ListRevisions(string meetingDirectory, CancellationToken cancellationToken = default)
        => ListRevisions(meetingDirectory, cancellationToken, forSearch: false);

    private static IReadOnlyList<TranscriptRevision> ListRevisions(string meetingDirectory, CancellationToken cancellationToken, bool forSearch)
    {
        string meeting = TranscriptFiles.Meeting(meetingDirectory); var revisions = new List<TranscriptRevision>();
        foreach (string kind in new[] { "original", "reviewed" })
        {
            string root = TranscriptFiles.Inside(meeting, "transcripts/" + kind);
            if (!Directory.Exists(root)) continue;
            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                cancellationToken.ThrowIfCancellationRequested(); TranscriptFiles.NoReparse(directory);
                string id = Path.GetFileName(directory);
                if (!Guid.TryParseExact(id, "N", out _)) continue; // Incomplete .pending-* never masquerades as a saved revision.
                if (revisions.Count >= 2000) throw new InvalidDataException("会议转写超过 2000 个版本，请缩小检索范围。");
                revisions.Add(Load(meeting, id, cancellationToken, forSearch));
            }
        }
        return revisions.OrderByDescending(r => r.ImportedAt).ToArray();
    }

    internal static IReadOnlyList<TranscriptRevision> ListSearchRevisions(string meetingDirectory, CancellationToken token) =>
        ListRevisions(meetingDirectory, token, forSearch: true);

    public static IReadOnlyList<TranscriptSearchHit> Search(string meetingDirectory, string query,
        CancellationToken cancellationToken = default)
        => SearchSegments(meetingDirectory, query, cancellationToken).Select(hit => new TranscriptSearchHit(
            hit.Revision.RevisionId, hit.Segment.SegmentId, hit.Segment.StartMs, hit.Segment.EndMs,
            hit.Segment.Text, hit.Segment.SpeakerLabel, hit.Revision.ParentRevisionId is not null)).ToArray();

    public static IReadOnlyList<(TranscriptRevision Revision, TranscriptSegment Segment)> SearchSegments(
        string meetingDirectory, string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        if (query.Length > 1000) throw new ArgumentException("搜索词不能超过 1000 字符。", nameof(query));
        return Library.SqliteTranscriptSearch.Search(meetingDirectory, query, cancellationToken);
    }

    public static IReadOnlyList<TranscriptOverlapCandidate> FindOverlapCandidates(string meetingDirectory,
        CancellationToken cancellationToken = default)
    {
        var revisions = ListRevisions(meetingDirectory, cancellationToken).Where(r => r.ParentRevisionId is null &&
            r.InputExportId is not null && r.InputPartId is not null && r.SourceMixSha256 is not null).ToArray();
        var candidates = new List<TranscriptOverlapCandidate>();
        for (int a = 0; a < revisions.Length; a++) for (int b = a + 1; b < revisions.Length; b++)
        {
            var left = revisions[a]; var right = revisions[b]; cancellationToken.ThrowIfCancellationRequested();
            if (left.InputExportId != right.InputExportId || left.InputPartId == right.InputPartId || left.SourceMixSha256 != right.SourceMixSha256) continue;
            var leftSegments = left.Segments.Where(s => s.StartMs is not null).OrderBy(s => s.StartMs).ToArray();
            var rightSegments = right.Segments.Where(s => s.StartMs is not null).OrderBy(s => s.StartMs).ToArray();
            int first = 0;
            foreach (var l in leftSegments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (first < rightSegments.Length && rightSegments[first].EndMs <= l.StartMs) first++;
                for (int i = first; i < rightSegments.Length && rightSegments[i].StartMs < l.EndMs; i++)
                {
                    var r = rightSegments[i]; long start = Math.Max(l.StartMs!.Value, r.StartMs!.Value), end = Math.Min(l.EndMs!.Value, r.EndMs!.Value);
                    if (end <= start) continue;
                    candidates.Add(new(left.RevisionId, l.SegmentId, right.RevisionId, r.SegmentId, start, end, string.Equals(l.Text.Trim(), r.Text.Trim(), StringComparison.Ordinal)));
                    if (candidates.Count == 1000) return candidates;
                }
            }
        }
        return candidates;
    }

    /// <param name="name">Null publishes without a name file. Otherwise the requested name: exact (taken names are
    /// refused) or, when not exact, numbered past the names the meeting already has.</param>
    private static TranscriptRevision Save(string meeting, string kind, TranscriptRevision revision, byte[]? original,
        string? extension, byte[]? mapping, (string Name, bool Exact)? name, CancellationToken token)
    {
        return MeetingWriteLock.Run(meeting, token, () =>
        {
            token.ThrowIfCancellationRequested();
            var published = revision;
            if (name is { } requested)
            {
                // Checked under the meeting write lock, so two saves can never take the same name, even from two windows.
                var taken = ListNames(meeting, token);
                if (requested.Exact && taken.Any(item => string.Equals(item.Trim(), requested.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("已有同名字幕，请换一个名称。");
                published = revision with { Name = requested.Exact ? requested.Name : UniqueName(requested.Name, taken) };
            }
            PublishRevision(meeting, kind, published, original, extension, mapping, token);
            return published;
        });
    }

    private static void PublishRevision(string meeting, string kind, TranscriptRevision revision, byte[]? original,
        string? extension, byte[]? mapping, CancellationToken token)
    {
        string root = TranscriptFiles.Inside(meeting, "transcripts/" + kind); Directory.CreateDirectory(root);
        string pending = TranscriptFiles.Inside(root, ".pending-" + revision.RevisionId), final = TranscriptFiles.Inside(root, revision.RevisionId);
        Directory.CreateDirectory(pending);
        // A unique staging folder is retained on disk failure/cancellation; never overwrite/delete a previous version.
        if (original is not null) TranscriptFiles.WriteNew(TranscriptFiles.Inside(pending, "original" + extension), original);
        if (mapping is not null) TranscriptFiles.WriteNew(TranscriptFiles.Inside(pending, "source-export-manifest.json"), mapping);
        // The name sits beside revision.json, whose schema older readers check strictly; they ignore this file.
        if (revision.Name is { } subtitleName)
            TranscriptFiles.WriteJsonNew(TranscriptFiles.Inside(pending, NameFile), new { SchemaVersion = 1, Name = subtitleName });
        TranscriptFiles.WriteNew(TranscriptFiles.Inside(pending, "revision.json"), Serialize(revision));
        token.ThrowIfCancellationRequested(); TranscriptFiles.NoReparse(final);
        BeforePublishRenameForTest?.Invoke(pending);
        // A file just written can be held open for a moment by another program (measured on this machine's H: drive:
        // about 1 rename in 130 blocked for 16-28 ms), which makes renaming its folder fail; the rename is atomic, so retry
        // it. Cancelled before it succeeds, the subtitle is not published (the staging folder stays, as on any failure).
        Retry(() => Directory.Move(pending, final), token);
    }
}
