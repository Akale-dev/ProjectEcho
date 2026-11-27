using ProjectEcho.Core;

namespace ProjectEcho.Capture.Windows;

public sealed record RecordingOptions(CaptureOptions Selection, int MaximumSeconds = 28800, int ExpectedMinutes = 120,
    bool EnableMultimediaScheduling = true, RecordingAutoStopOptions? AutoStop = null);
public sealed record RecordingAck(string RequestId, string Operation, bool Paused, bool MicrophoneEnabled,
    long EffectiveSessionUs, string? Message = null, RecordingAutoStopOptions? AutoStopSettings = null);
public sealed record RecordingHealth(long ElapsedUs, bool Paused, bool MicrophoneEnabled,
    float RemotePeak, float MicPeak, long RemoteFrames, long MicFrames, string RemoteStatus, string MicStatus,
    long LastCheckpointUs, long AvailableBytes, bool RemoteFaulted = false, bool MicrophoneFaulted = false, long JournalBytes = 0);
public sealed record RecordingResult(string SessionDirectory, string ManifestPath, bool StorageComplete,
    long DurationUs, IReadOnlyList<string> Warnings, RecordingDiagnostics? Diagnostics = null,
    RecordingAutoStopInfo? AutoStop = null);

/// <summary>Service timings are diagnostics only, never substitutes for packet QPC/frame counts.</summary>
public sealed record RecordingSourceDiagnostics(int? BufferFrames, long? StreamLatency100ns, int ScratchCapacityBytes,
    long PollCount, long PacketCount, long MaximumPollInterval100ns, long MaximumBufferHold100ns,
    long PollIntervalsOver20Ms, long BufferHoldsOver2Ms);
public sealed record RecordedSourceDiagnostics(string SegmentId, string SourceId, string? ProcessingMode, RecordingSourceDiagnostics Timing);
public sealed record RecordingDiagnostics(CaptureSchedulingDiagnostic? Scheduling, long MaximumLoopInterval100ns,
    long CaptureThreadAllocatedBytes, int Gen0Collections, int Gen1Collections, int Gen2Collections,
    double ProcessGcPauseMilliseconds, IReadOnlyList<RecordedSourceDiagnostics> Sources);

/// <summary>One actual WASAPI packet, with only authorized whole frames copied into PCM.</summary>
internal sealed record RecordingBlock(byte[] Pcm, int RawFrameCount, int FrameCount, ulong DevicePosition,
    ulong QpcPosition100ns, int Flags, bool TimestampValid, bool DevicePositionValid, int DiscardedFrames,
    int RetainedFrameOffset = 0, long AmbiguousFramesBefore = 0);

internal interface IRecordingAudioSource : IDisposable
{
    string Id { get; }
    NAudio.Wave.WaveFormat WaveFormat { get; }
    PcmFormat Format { get; }
    string? ProcessingMode => null;
    RecordingSourceDiagnostics? Diagnostics => null;
    WaitHandle? PacketReady => null;
    void Start();
    void Stop();
    RecordingBlock? Read(ulong epochQpc100ns, ulong? cutoffQpc100ns);
}

internal interface IRecordingSourceFactory
{
    IRecordingProcessLifetime? WatchProcess(CaptureOptions options) => null;
    void Preflight(RecordingOptions options);
    IRecordingAudioSource OpenRemote(CaptureOptions options);
    IRecordingAudioSource OpenMicrophone(string deviceId);
    // Preparation must not obtain IAudioCaptureClient, Start or read PCM. The
    // returned handle transfers an initialized client to the capture MTA; service
    // acquisition, buffer access and service release remain on that one thread.
    IPreparedRecordingSource PrepareMicrophone(string deviceId) => new DeferredRecordingSource(() => OpenMicrophone(deviceId));
    void ValidateRemote(CaptureOptions options);
    bool OriginalAudioChildGone(CaptureOptions options) => false;
}

internal interface IPreparedRecordingSource : IDisposable
{
    IRecordingAudioSource CompleteOnCaptureThread();
}

// Existing synthetic factories can defer their source creation. The actual
// Windows factory overrides PrepareMicrophone to move native negotiation out
// of the packet servicing loop without transferring a capture service.
internal sealed class DeferredRecordingSource(Func<IRecordingAudioSource> complete) : IPreparedRecordingSource
{
    private Func<IRecordingAudioSource>? pending = complete;
    public IRecordingAudioSource CompleteOnCaptureThread() =>
        (Interlocked.Exchange(ref pending, null) ?? throw new ObjectDisposedException(nameof(DeferredRecordingSource)))();
    public void Dispose() => Interlocked.Exchange(ref pending, null);
}
