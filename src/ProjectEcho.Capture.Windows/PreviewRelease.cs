namespace ProjectEcho.Capture.Windows;

// Native objects stay on their original MTA until every release step succeeds.
// Concurrent callers observe the same attempt. Only a later request starts a retry.
internal sealed class PreviewRelease
{
    private readonly object gate = new();
    private TaskCompletionSource attempt = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Request()
    {
        lock (gate)
        {
            if (attempt.Task.IsFaulted)
            {
                attempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Monitor.PulseAll(gate);
            }
            return attempt.Task;
        }
    }

    internal void FinishOnOwner(Action release, Action<Exception> reportFailure)
    {
        while (true)
        {
            try { release(); }
            catch (Exception ex)
            {
                lock (gate) attempt.TrySetException(ex);
                reportFailure(ex);
                lock (gate)
                {
                    while (attempt.Task.IsFaulted) Monitor.Wait(gate);
                }
                continue;
            }
            lock (gate) attempt.TrySetResult();
            return;
        }
    }
}
