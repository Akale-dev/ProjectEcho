using System.Text.Json;
using System.Text.RegularExpressions;

namespace ProjectEcho.Core.Transcription;

/// <summary>Where an exported word list came from: its time source, whether starts were moved to the audio onset, and its size.</summary>
public sealed record WhisperWordExport(string Path, string TimeSource, bool SpeechOnsetFromAudio, int Words, bool Rebuilt);

/// <summary>
/// Exports the word-level JSON of the local recognition run a subtitle comes from (M3.3). The content is always that
/// run's original recognition, whatever was edited since: every subtitle saved from a recognition keeps the run's SRT
/// as its imported source (transcripts/original/&lt;id&gt;/original.srt, or source-&lt;id&gt; once that subtitle was
/// deleted), and the run's attempt.json names the same revision with an identical SRT. Runs from M3.3 on kept the word
/// list built with the audio (words.json); for earlier runs, or when that file is missing, the list is rebuilt from
/// the run's token JSON without the audio onset and says so.
/// </summary>
public static class WhisperWordExporter
{
    public const string WordsFileName = "words.json";
    private static readonly Regex RecognitionSource = new(@"\Atranscripts/original/(?:source-)?(?<id>[0-9a-f]{32})/original\.srt\z",
        RegexOptions.CultureInvariant);

    private sealed record Source(string Attempt, string MeetingId, string RevisionId, string? Model, string? Language, string? Preset, long DurationMs);

    /// <summary>Throws <see cref="InvalidDataException"/> with the reason when this subtitle has no word-level times.</summary>
    public static void EnsureAvailable(string meetingDirectory, string revisionId, CancellationToken cancellationToken = default) =>
        Locate(TranscriptFiles.Meeting(meetingDirectory), revisionId, cancellationToken);

    public static WhisperWordExport Export(string meetingDirectory, string revisionId, string destinationPath,
        CancellationToken cancellationToken = default, bool overwrite = false)
    {
        string meeting = TranscriptFiles.Meeting(meetingDirectory);
        string destination = TranscriptSubtitleExporter.ValidateDestination(destinationPath);
        if (!string.Equals(Path.GetExtension(destination), ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 JSON 文件。");
        var source = Locate(meeting, revisionId, cancellationToken);
        string saved = TranscriptFiles.Inside(source.Attempt, WordsFileName);
        if (File.Exists(saved) && ReadSaved(saved, source.RevisionId, cancellationToken) is { } kept)
            return new(TranscriptSubtitleExporter.WriteBytes(destination, kept.Bytes, cancellationToken, overwrite),
                kept.TimeSource, kept.SpeechOnsetFromAudio, kept.Words, false);
        var json = WhisperTokenJson.Parse(TranscriptFiles.ReadBounded(TranscriptFiles.Inside(source.Attempt, "whisper-output.json"),
            cancellationToken, WhisperTokenJson.MaximumBytes), cancellationToken);
        var timeline = WhisperWordTimeline.Build(json, json.HasDtw, null, source.DurationMs, cancellationToken);
        byte[] bytes = WhisperWordDocument.Write(timeline, new(source.MeetingId, source.RevisionId, Path.GetFileName(source.Attempt), source.Model,
            source.Language, json.HasDtw ? source.Preset : null, RebuiltLater: true));
        string path = TranscriptSubtitleExporter.WriteBytes(destination, bytes, cancellationToken, overwrite);
        return new(path, timeline.TimeSource, false, timeline.WordCount, true);
    }

    private sealed record Kept(byte[] Bytes, string TimeSource, bool SpeechOnsetFromAudio, int Words);

    // The saved list is used only when it is complete and belongs to this recognition result.
    private static Kept? ReadSaved(string path, string revisionId, CancellationToken token)
    {
        try
        {
            byte[] bytes = TranscriptFiles.ReadBounded(path, token, WhisperWordDocument.MaximumBytes);
            using var json = TranscriptFiles.ParseJson(bytes);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array ||
                !root.TryGetProperty("projectecho", out var block) || block.ValueKind != JsonValueKind.Object ||
                Text(block, "format") != WhisperWordDocument.Format || Text(block, "revisionId") != revisionId) return null;
            return new(bytes, Text(block, "timeSource") ?? "token-offsets",
                block.TryGetProperty("speechOnsetFromAudio", out var onset) && onset.ValueKind == JsonValueKind.True,
                block.TryGetProperty("words", out var count) && count.TryGetInt32(out int words) ? words : 0);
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
                    // The subtitle's imported source is exactly this run's SRT output.
                    using (var srt = TranscriptFiles.ReadLock(TranscriptFiles.Inside(directory, "whisper-output.srt")))
                        if (TranscriptFiles.Hash(srt, token) != revision.OriginalSha256) continue;
                    string? preset = node.TryGetProperty("wordTimestamps", out var words) && words.ValueKind == JsonValueKind.Object
                        ? Text(words, "modelPreset") : null;
                    return new(directory, revision.MeetingId, root, Text(node, "modelName"), Text(node, "language"), preset, revision.MeetingDurationMs);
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
