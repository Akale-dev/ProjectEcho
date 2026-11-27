using System.Windows.Threading;
using ProjectEcho.App;
using ProjectEcho.Capture.Windows;
using ProjectEcho.CaptureHost;

internal static partial class M31ReviewTests
{
    public static void Register(Action<string, Action> run, string output, string? only)
    {
        void Test(int item, string name, Action action)
        {
            if (only is null || only == item.ToString())
                run($"M3.1 review {item} {name}", action);
        }

        Test(1, "idle Host receives heartbeats and dispatches events while UI is stalled", () => StalledDispatcher(output));
    }

    private static void StalledDispatcher(string output)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await using var client = new CaptureHostClient();
                    int uiThread = Environment.CurrentManagedThreadId;
                    int readerThread = 0;
                    client.EventReceived += e =>
                    {
                        if (e.Kind == "ready") Volatile.Write(ref readerThread, Environment.CurrentManagedThreadId);
                    };
                    try
                    {
                        // Connect to the real watchdog, but cancel before any capture command is sent.
                        await client.StartAsync(new(SourceMode.ProcessTree, null, null, false, false, null, output, "synthetic"),
                            output, () => true);
                        throw new InvalidOperationException("The cancelled start sent a capture command.");
                    }
                    catch (OperationCanceledException) { }
                    Thread.Sleep(HostTransportSafety.ParentTimeout + TimeSpan.FromSeconds(1));
                    if (Volatile.Read(ref readerThread) is 0 || readerThread == uiThread)
                        throw new InvalidOperationException("The event reader depended on the stalled dispatcher.");
                    await client.StopAsync(); // A watchdog timeout would have closed the pipe.
                }
                catch (Exception ex) { finished.TrySetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal); }
            });
            Dispatcher.Run();
            finished.TrySetResult();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        finished.Task.WaitAsync(TimeSpan.FromSeconds(35)).GetAwaiter().GetResult();
    }
}
