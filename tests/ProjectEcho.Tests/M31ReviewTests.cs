using System.Windows.Threading;
using System.Diagnostics;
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
        Test(4, "active process tree survives a vanished audio child and rejects a changed root", ActiveTree);
    }

    private static void ActiveTree()
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(M31ReviewTests).Assembly.Location);
        start.ArgumentList.Add("--m3m-lifetime-child");
        using var process = Process.Start(start)!;
        try
        {
            var root = SourceDiscovery.TryIdentity(process.Id)!;
            var gone = root with { ProcessId = int.MaxValue };
            var source = new ProcessSource(root, gone, "", "", "", "");
            var options = new CaptureOptions(SourceMode.ProcessTree, source, null, false, false, null, "", "");
            var factory = new RecordingSourceFactory();
            factory.ValidateRemote(options);
            foreach (var wrong in new[] { gone, root with { StartTimeUtcTicks = root.StartTimeUtcTicks + 1 },
                         root with { ExecutablePath = root.ExecutablePath + ".different" }, root with { Name = "explorer" } })
            {
                try { factory.ValidateRemote(options with { ProcessSource = source with { Root = wrong } }); }
                catch (InvalidOperationException) { continue; }
                throw new InvalidDataException("An unverified or broad root was accepted.");
            }
            try { SourceDiscovery.ValidateSource(source); }
            catch (InvalidOperationException) { return; }
            throw new InvalidDataException("Initial selection accepted an unverified audio child.");
        }
        finally { process.StandardInput.Close(); process.WaitForExit(5000); }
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
