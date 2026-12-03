using System.Text.Json.Serialization;

namespace ProjectEcho.Core.Transcription;

public sealed record TranscriptSegment(string SegmentId, long? StartMs, long? EndMs,
    string? SpeakerLabel, string SourceKind, string Text, string TimestampQuality);

public sealed record TranscriptTimeSpan(long FileStartFrame, long SourceStartFrame, long FrameCount);

public sealed record TranscriptRevision(int SchemaVersion, bool IsSynthetic, string MeetingId,
    string RevisionId, string? ParentRevisionId, string Provider, string? ModelName,
    DateTimeOffset ImportedAt, long MeetingDurationMs, string? InputExportId, string? InputPartId,
    string? SourceMixSha256, int? MappingSampleRate, IReadOnlyList<TranscriptTimeSpan> SourceTimeMapping,
    string OriginalFile, string OriginalSha256, string? ReviewNote,
    IReadOnlyList<TranscriptSegment> Segments, IReadOnlyList<string> Warnings)
{
    /// <summary>
    /// The subtitle name chosen when this revision was created (M3.2 on). It lives in name.json beside
    /// revision.json, so revision.json keeps the schema older readers accept. Null for earlier revisions;
    /// <see cref="TranscriptService.DisplayName"/> then derives one from the provenance.
    /// </summary>
    [JsonIgnore] public string? Name { get; init; }
}

public sealed record TranscriptImportRequest(string MeetingDirectory, string MeetingId,
    long MeetingDurationMs, string InputPath, string ProviderName = "手动导入", string? ModelName = null,
    string? ExportManifestPath = null, string? InputPartId = null, bool IsSynthetic = false,
    string? ExpectedMixSha256 = null, string? SubtitleName = null);

/// <summary>Outcome of deleting one subtitle revision.</summary>
/// <param name="MovedSourceFor">Other revisions that were derived from the deleted import and now read its retained source copy.</param>
/// <param name="FilesRemoved">False when the revision left every listing but some of its files could not be removed yet.</param>
public sealed record TranscriptDeletion(int MovedSourceFor, bool FilesRemoved);

public sealed record TranscriptSearchHit(string RevisionId, string SegmentId, long? StartMs,
    long? EndMs, string Text, string? SpeakerLabel, bool IsReviewed);

public sealed record TranscriptOverlapCandidate(string LeftRevisionId, string LeftSegmentId,
    string RightRevisionId, string RightSegmentId, long StartMs, long EndMs, bool SameText);

/// <summary>Explicit GPU modes require the selected CLI to report that actual backend; Auto may use CPU.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LocalTranscriptionHardware>))]
public enum LocalTranscriptionHardware { Cpu, Auto, Vulkan, Cuda }

/// <param name="WordTimestamps">
/// M3.3 "词级时间": ask whisper-cli for DTW token times (flash attention off) when the model is recognized. Settings files
/// written before M3.3 have no such field and read as on; older builds skip the field.
/// </param>
public sealed record WhisperConfiguration(string ExecutablePath, string ModelPath,
    string Language = "auto", int Threads = 2, string? ModelName = null,
    string? ExpectedModelSha256 = null, bool ModelLicenseAcknowledged = false,
    LocalTranscriptionHardware Hardware = LocalTranscriptionHardware.Cpu, int GpuDeviceIndex = 0,
    string? InitialPrompt = null, bool WordTimestamps = true);

public sealed record WhisperReadiness(bool Ready, string Message);

public sealed record WhisperRequest(string MeetingDirectory, string MeetingId, long MeetingDurationMs,
    string WavePath, string ExpectedWaveSha256, WhisperConfiguration Configuration, bool IsSynthetic = false);

public sealed record WhisperRunResult(string Status, string AttemptDirectory, long ElapsedMilliseconds,
    TranscriptRevision? Revision, string Message);
