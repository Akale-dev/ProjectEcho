using System.Collections.Concurrent;
using System.Diagnostics;

namespace ProjectEcho.Core.Transcription;

/// <summary>
/// One writer at a time for a meeting's transcripts, across processes too: the single-instance rule holds per Windows
/// user and session, so another session can open the same data folder. Publishing, saving, deleting and rewriting the
/// search index hold it from the first read they depend on until the change is complete. Readers never take it; every
/// file they read is replaced in one rename. The lock is an exclusively opened file, transcripts/.write-lock, which
/// stays in place (an unlocked file means nothing) and which older readers never look at.
/// </summary>
internal static class MeetingWriteLock
{
    internal static TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    [ThreadStatic] private static HashSet<string>? held;

    internal static T Run<T>(string meeting, CancellationToken token, Func<T> action)
    {
        held ??= new(StringComparer.OrdinalIgnoreCase);
        if (held.Contains(meeting)) return action(); // already held further up this thread's call
        var gate = Gates.GetOrAdd(meeting, _ => new SemaphoreSlim(1, 1));
        var clock = Stopwatch.StartNew();
        // Waiting for another task of this process (a search, a recognition result being saved) can be cancelled and
        // counts against the same time limit as waiting for another process.
        if (!gate.Wait(Remaining(clock), token)) throw new InvalidDataException("这场会议的字幕还有一项操作在进行，请稍后再试。");
        try
        {
            using var file = Acquire(meeting, token, clock);
            held.Add(meeting);
            try { return action(); }
            finally { held.Remove(meeting); }
        }
        finally { gate.Release(); }
    }

    internal static void Run(string meeting, CancellationToken token, Action action) =>
        Run(meeting, token, () => { action(); return 0; });

    private static TimeSpan Remaining(Stopwatch clock) => clock.Elapsed < Timeout ? Timeout - clock.Elapsed : TimeSpan.Zero;

    private static FileStream Acquire(string meeting, CancellationToken token, Stopwatch clock)
    {
        Directory.CreateDirectory(TranscriptFiles.Inside(meeting, "transcripts"));
        string path = TranscriptFiles.Inside(meeting, "transcripts/.write-lock");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                TranscriptFiles.NoReparse(path);
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            // Only a file held by another process (sharing or lock violation) is waited for; any other failure, such as a
            // folder that cannot be written, is reported at once with its own reason.
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
            {
                if (clock.Elapsed >= Timeout)
                    throw new InvalidDataException("另一个窗口正在修改这场会议的字幕，请稍后再试。", ex);
                if (token.WaitHandle.WaitOne(50)) token.ThrowIfCancellationRequested();
            }
        }
    }
}
