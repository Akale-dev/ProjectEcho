using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ProjectEcho.Core.Transcription;

/// <summary>
/// Where an exported word list came from: its time source, whether starts were moved to the audio onset, its size, and
/// how many of its segments have no checked word times.
/// </summary>
public sealed record WhisperWordExport(string Path, string TimeSource, bool SpeechOnsetFromAudio, int Words, bool Rebuilt,
    int Segments = 0, int SegmentsWithoutWords = 0);

/// <summary>
/// A word list checked and ready to be written (<see cref="WhisperWordExporter.Prepare"/>): the meeting and subtitle it
/// was prepared for, what it holds, and its bytes.
/// </summary>
public sealed class WhisperWordExportSource
{
    internal WhisperWordExportSource(string meetingDirectory, string revisionId, byte[] bytes, string timeSource, bool speechOnsetFromAudio,
        int words, int segments, int segmentsWithoutWords, bool rebuilt)
    {
        MeetingDirectory = meetingDirectory; RevisionId = revisionId; Bytes = bytes; TimeSource = timeSource;
        SpeechOnsetFromAudio = speechOnsetFromAudio; Words = words; Segments = segments; SegmentsWithoutWords = segmentsWithoutWords; Rebuilt = rebuilt;
    }

    public string MeetingDirectory { get; }
    public string RevisionId { get; }
    public string TimeSource { get; }
    public bool SpeechOnsetFromAudio { get; }
    public int Words { get; }
    public int Segments { get; }
    public int SegmentsWithoutWords { get; }
    public bool Rebuilt { get; }
    internal byte[] Bytes { get; }
}

/// <summary>
/// Exports the word-level JSON of the local recognition run a subtitle comes from (M3.3). The content is always that
/// run's original recognition, whatever was edited since: every subtitle saved from a recognition keeps the run's SRT
/// as its imported source (transcripts/original/&lt;id&gt;/original.srt, or source-&lt;id&gt; once that subtitle was
/// deleted), and the run's attempt.json names the same revision with an identical SRT. Runs from M3.3 on kept the word
/// list built with the audio (words.json, its SHA-256 in attempt.json); it is used only when it still has that hash and
/// matches the SRT segment for segment. Otherwise the list is rebuilt from the run's token JSON, checked against the same
/// SRT, with the time source the run chose (DTW only if it applied DTW), without the audio onset, and says so. A run
/// with no checked word time at all (runs before M3B kept no tokens) is refused with the reason instead of exporting an
/// empty list.
/// </summary>
public static class WhisperWordExporter
{
    public const string WordsFileName = "words.json";
    private const string NoTokenOutput = "找不到这次识别的 token 输出（whisper-output.json），没有词级时间。";
    private const string UnreadableTokens = "这次识别的 token 输出无法读取，没有词级时间。";
    private const string EarlyRecognition = "这份字幕来自早期版本的识别，只保存了分段时间，没有词级时间；重新识别后才能导出。";
    private const string NoCheckedWords = "这次识别没有可核对的词级时间（token 与文字对不上或时间无效）。";
    private static readonly Regex RecognitionSource = new(@"\Atranscripts/original/(?:source-)?(?<id>[0-9a-f]{32})/original\.srt\z",
        RegexOptions.CultureInvariant);

    private sealed record Source(string Attempt, string MeetingId, string RevisionId, string? Model, string? Language, string? Preset, bool? DtwApplied,
        long DurationMs, byte[] Srt, string? WordsSha256);

    /// <summary>Throws <see cref="InvalidDataException"/> with the reason when this subtitle has no word-level times.</summary>
    public static void EnsureAvailable(string meetingDirectory, string revisionId, CancellationToken cancellationToken = default) =>
        Prepare(meetingDirectory, revisionId, cancellationToken);

    public static WhisperWordExport Export(string meetingDirectory, string revisionId, string destinationPath,
        CancellationToken cancellationToken = default, bool overwrite = false)
    {
        Destination(destinationPath);
        return Write(Prepare(meetingDirectory, revisionId, cancellationToken), destinationPath, cancellationToken, overwrite);
    }

    /// <summary>
    /// Finds and checks the word list of the recognition a subtitle comes from. Throws <see cref="InvalidDataException"/>
    /// with the reason when it has no word-level times.
    /// </summary>
    public static WhisperWordExportSource Prepare(string meetingDirectory, string revisionId, CancellationToken cancellationToken = default)
    {
        string meeting = TranscriptFiles.Meeting(meetingDirectory);
        var source = Locate(meeting, revisionId, cancellationToken);
        var cues = TranscriptParser.Parse(source.Srt, ".srt", source.MeetingId, []);
        string saved = TranscriptFiles.Inside(source.Attempt, WordsFileName);
        if (source.WordsSha256 is { } expected && File.Exists(saved) &&
            ReadSaved(saved, expected, source.RevisionId, cues, cancellationToken) is { } kept)
            return new(meeting, revisionId, kept.Bytes, kept.TimeSource, kept.SpeechOnsetFromAudio, kept.Words, cues.Count, kept.SegmentsWithoutWords, false);
        string tokens = TranscriptFiles.Inside(source.Attempt, "whisper-output.json");
        if (!File.Exists(tokens)) throw new InvalidDataException(NoTokenOutput);
        WhisperJsonResult json;
        try { json = WhisperTokenJson.Parse(TranscriptFiles.ReadBounded(tokens, cancellationToken, WhisperTokenJson.MaximumBytes), cancellationToken); }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or
            FormatException or DecoderFallbackException) { throw new InvalidDataException(UnreadableTokens, ex); }
        if (!json.HasTokens) throw new InvalidDataException(EarlyRecognition);
        // The time source the run chose, as its record says: DTW only when that run asked whisper-cli for it (a CLI may
        // return DTW times it was not asked for). Runs before M3.3 have no such record; their JSON decides.
        bool useDtw = (source.DtwApplied ?? true) && json.HasDtw;
        var timeline = WhisperWordTimeline.Build(json, cues, useDtw, null, source.DurationMs, cancellationToken);
        if (timeline.WordCount == 0) throw new InvalidDataException(NoCheckedWords);
        byte[] bytes = WhisperWordDocument.Write(timeline, new(source.MeetingId, source.RevisionId, Path.GetFileName(source.Attempt), source.Model,
            source.Language, timeline.TimeSource == "token-offsets" ? null : source.Preset, RebuiltLater: true));
        return new(meeting, revisionId, bytes, timeline.TimeSource, false, timeline.WordCount, cues.Count, timeline.SegmentsWithoutWords, true);
    }

    /// <summary>Writes a prepared word list to a JSON file outside the meeting folders.</summary>
    public static WhisperWordExport Write(WhisperWordExportSource source, string destinationPath, CancellationToken cancellationToken = default,
        bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        string path = TranscriptSubtitleExporter.WriteBytes(Destination(destinationPath), source.Bytes, cancellationToken, overwrite);
        return new(path, source.TimeSource, source.SpeechOnsetFromAudio, source.Words, source.Rebuilt, source.Segments, source.SegmentsWithoutWords);
    }

    private static string Destination(string destinationPath)
    {
        string destination = TranscriptSubtitleExporter.ValidateDestination(destinationPath);
        if (!string.Equals(Path.GetExtension(destination), ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 JSON 文件。");
        return destination;
    }

    private sealed record Kept(byte[] Bytes, string TimeSource, bool SpeechOnsetFromAudio, int Words, int SegmentsWithoutWords);

    // The saved list is used only when it is the file the recognition wrote (same SHA-256 as its record) and still
    // describes this run: its revision, one segment per SRT cue with that cue's text, and the word count it states.
    private static Kept? ReadSaved(string path, string expectedSha256, string revisionId, IReadOnlyList<TranscriptSegment> cues, CancellationToken token)
    {
        try
        {
            byte[] bytes = TranscriptFiles.ReadBounded(path, token, WhisperWordDocument.MaximumBytes);
            if (!string.Equals(TranscriptFiles.Hash(bytes), expectedSha256, StringComparison.OrdinalIgnoreCase)) return null;
            using var json = TranscriptFiles.ParseJson(bytes);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array ||
                segments.GetArrayLength() != cues.Count || !root.TryGetProperty("projectecho", out var block) || block.ValueKind != JsonValueKind.Object ||
                Text(block, "format") != WhisperWordDocument.Format || Text(block, "revisionId") != revisionId) return null;
            int index = 0, words = 0, withoutWords = 0;
            foreach (var segment in segments.EnumerateArray())
            {
                if (segment.ValueKind != JsonValueKind.Object || Text(segment, "text")?.Trim() != cues[index++].Text ||
                    !segment.TryGetProperty("words", out var list) || list.ValueKind != JsonValueKind.Array) return null;
                words += list.GetArrayLength();
                if (list.GetArrayLength() == 0) withoutWords++;
            }
            if (words == 0 || !block.TryGetProperty("words", out var count) || !count.TryGetInt32(out int stated) || stated != words) return null;
            return new(bytes, Text(block, "timeSource") ?? "token-offsets",
                block.TryGetProperty("speechOnsetFromAudio", out var onset) && onset.ValueKind == JsonValueKind.True, words, withoutWords);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or
            InvalidOperationException or FormatException) { return null; }
    }

    private static Source Locate(string meeting, string revisionId, CancellationToken token)
    {
        var revision = TranscriptService.Load(meeting, revisionId, token);
        var match = RecognitionSource.Match(revision.OriginalFile);
        string root = match.Groups["id"].Value;
        string attempts = TranscriptFiles.Inside(meeting, "transcripts/asr");
        // A recognition run is found only by its record; an imported SRT has the same file layout but no record names it.
        if (match.Success && Directory.Exists(attempts))
            foreach (string directory in Directory.EnumerateDirectories(attempts).Take(2001))
            {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
                try
                {
                    string record = TranscriptFiles.Inside(directory, "attempt.json");
                    if (!File.Exists(record)) continue;
                    using var json = TranscriptFiles.ParseJson(TranscriptFiles.ReadBounded(record, token, 1024 * 1024));
                    var node = json.RootElement;
                    if (node.ValueKind != JsonValueKind.Object || Text(node, "revisionId") != root) continue;
                    // The subtitle's imported source is exactly this run's SRT output; the same bytes are read for the check.
                    byte[] srt = TranscriptFiles.ReadBounded(TranscriptFiles.Inside(directory, "whisper-output.srt"), token);
                    if (TranscriptFiles.Hash(srt) != revision.OriginalSha256) continue;
                    var words = node.TryGetProperty("wordTimestamps", out var block) && block.ValueKind == JsonValueKind.Object ? block : (JsonElement?)null;
                    string? wordsSha256 = words is { } found && Text(found, "wordsSha256") is { } hash && TranscriptFiles.IsHash(hash) ? hash : null;
                    bool? dtwApplied = words is { } decided && decided.TryGetProperty("dtwApplied", out var applied) &&
                        applied.ValueKind is JsonValueKind.True or JsonValueKind.False ? applied.GetBoolean() : null;
                    return new(directory, revision.MeetingId, root, Text(node, "modelName"), Text(node, "language"),
                        words is { } preset ? Text(preset, "modelPreset") : null, dtwApplied, revision.MeetingDurationMs, srt, wordsSha256);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or
                    InvalidOperationException or FormatException) { }
            }
        throw new InvalidDataException(revision.Provider.StartsWith("whisper.cpp", StringComparison.Ordinal)
            ? "找不到这份字幕对应的识别记录（transcripts/asr），无法导出词级时间。"
            : "这份字幕不是本机识别生成的（例如手动导入），没有词级时间。");
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
