using System.Windows.Threading;
using System.Diagnostics;
using ProjectEcho.App;
using ProjectEcho.Capture.Windows;
using ProjectEcho.CaptureHost;
using System.Security.Cryptography;
using System.Text.Json;
using ProjectEcho.Export;
using NAudio.Wave;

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
        Test(2, "checkpoint-only recovery copy can mix and leaves the source byte-identical", () => RecoverAndMix(output));
        Test(3, "read full legacy and delta checkpoints, including unchanged and omitted watermarks", () => CheckpointVersions(output));
        Test(3, "published v1 writer dual-track pause, empty segment and crash recovery mix", () => OriginalV1Writer(output));
        Test(11, "failed import removes only this operation's staging folder", () =>
        {
            string library = Path.Combine(output, "import-library");
            string other = Path.Combine(library, ".pending-import-other");
            Directory.CreateDirectory(other);
            var original = Path.Combine(output, "invalid.wav");
            using (var wave = new NAudio.Wave.WaveFileWriter(original, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 1)))
                wave.WriteSample(float.NaN); // Valid header, invalid decoded sample after staging and copying.
            var originalBytes = File.ReadAllBytes(original);
            try { AudioImportService.Import(original, library); throw new InvalidOperationException("Malformed WAV published."); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or FormatException) { }
            if (!Directory.GetDirectories(library).SequenceEqual([other]) || !File.ReadAllBytes(original).SequenceEqual(originalBytes))
                throw new InvalidDataException("Failed import retained temporary files or changed a neighbouring folder.");
        });
        Test(9, "writer stall retains both synthetic streams within the byte budget", () => M1RecordingTests.WriterStall(Path.Combine(output, "writer-stall")));
        Test(9, "a filled 32 MiB writer budget still acknowledges microphone stop", () => M1RecordingTests.FullWriterQueue(Path.Combine(output, "writer-full")));
        Test(10, "failed Stop retains the actual later boundary in an incomplete manifest", () => M1RecordingTests.LateStopFailure(Path.Combine(output, "late-stop")));
        Test(13, "invalid API clock discards only ambiguous PCM and resumes on the original source", () => M1RecordingTests.TimestampGap(output));
        Test(13, "persistent invalid timestamps stop only the affected source", () => M1RecordingTests.PersistentInvalidClock(Path.Combine(output, "clock-fault")));
        Test(13, "ambiguous late microphone and stop-tail packets preserve the pause clock", () => M1RecordingTests.ClockGapAfterResume(Path.Combine(output, "clock-boundary")));
        Test(16, "cancelling the final mix hash removes the unpublished mix only", () => M3iMixProgressTests.CancelFinalHash(output));
        Test(17, "slow disk does not expire the process identity deadline", () => M1ValidationIsolationTests.DiskDelay(Path.Combine(output, "separate-deadlines")));
        Test(17, "delayed Host exit remains observable after the initial deadline", DelayedHostExit);
        Test(18, "confirmed device invalidation releases only the failed track", () => M1RecordingTests.InvalidatedDevice(output));
        Test(14, "unity gain reuses verified PCM and source locks survive manifest validation", () => M3iMixProgressTests.SinglePass(output));
        Test(21, "WebVTT cue text escapes markup and round trips exactly once", () => M3SubtitleExportTests.EscapedCue(output));
        Test(24, "the synthetic ASR child exits when its owner dies", () => M3WhisperTests.OwnerExit(output));
        Test(24, "ASR pipes reach EOF while another local worker is still alive", M3WhisperTests.ConcurrentProcessStart);
        Test(24, "model hash reuse detects same-size rewrites with restored write time", () => M3WhisperTests.ModelHashReuse(output));
        Test(28, "unchanged search revisions are reused and backdated source changes are detected", () => SearchReuse(output));
        Test(30, "a slow MicOn disk probe cannot stall the already active remote track", () => M1RecordingTests.MicDiskThread(Path.Combine(output, "mic-disk-thread")));
        Test(31, "aborted instance connections return to idle and accept a subsequent activation", AbortedActivations);
        if (only == "3-large") run("M3.1 review 3 valid legacy journal beyond 2 GiB", () => CheckpointVersions(output, large: true));
    }

    private static void RecoverAndMix(string output)
    {
        const ulong epoch = 100000000;
        var source = Path.Combine(output, "crashed");
        var target = Path.Combine(output, "recovered");
        using (var store = new M1Storage(source, epoch, DateTimeOffset.UtcNow, "synthetic", true))
        {
            store.AddSegment("remote-1", "remote", new WaveFormat(48000, 16, 1));
            var pcm = new byte[96000]; Array.Fill(pcm, (byte)8);
            store.WritePacket("remote-1", pcm, new(0, 48000, 48000, 0, epoch, 0, true));
            store.SetObservedSessionUs(1000000);
            store.Checkpoint();
            store.WritePacket("remote-1", new byte[960], new(48000, 480, 480, 48000, epoch + 10000000, 0, true));
        }
        File.WriteAllText(Path.Combine(source, "selection.json"), """{"initialMicrophoneEnabled":false,"reusableSelection":false}""");
        string[] Hashes() => Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Order()
            .Select(path => Path.GetRelativePath(source, path) + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
        var before = Hashes();
        M1Recovery.RecoverTo(source, target);
        var mix = M2ExportService.RenderMeeting(target, encoder: null);
        var verified = M1Recovery.Read(target);
        if (mix.SourceStorageComplete || mix.DurationUs != 1000000 || verified.Issues.Count != 0 || verified.IsCleanEnd ||
            !File.ReadAllBytes(Path.Combine(target, "selection.json")).SequenceEqual(File.ReadAllBytes(Path.Combine(source, "selection.json"))) ||
            !before.SequenceEqual(Hashes()) || !File.Exists(mix.WavePath))
            throw new InvalidDataException("Recovery changed consent, originals, or checkpoint duration/completeness.");
        using var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(target, "recovery-result.json")));
        if (record.RootElement.TryGetProperty("result", out var result) && result.TryGetProperty("Tracks", out _))
            throw new InvalidDataException("Recovery receipt duplicated packet metadata.");
    }

    private static void DelayedHostExit()
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(M31ReviewTests).Assembly.Location);
        start.ArgumentList.Add("--m3m-lifetime-child");
        using var child = Process.Start(start)!;
        var client = new CaptureHostClient();
        typeof(CaptureHostClient).GetField("process", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(client, child);
        var finish = Task.Run(async () => { await Task.Delay(16000); child.StandardInput.Close(); });
        try { client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25)).GetAwaiter().GetResult(); }
        finally { finish.GetAwaiter().GetResult(); client.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private static void SearchReuse(string output)
    {
        string meeting = M3TranscriptTests.Meeting(output, "search-reuse");
        string srt = M3TranscriptTests.Input(output, "literal.srt", "1\n00:00:00,100 --> 00:00:00,300\nalpha beta");
        var inserted = ProjectEcho.Core.Transcription.TranscriptService.Import(new(meeting, "search-reuse", 1000, srt, IsSynthetic: true));
        var first = ProjectEcho.Core.Transcription.TranscriptService.ListSearchRevisions(meeting, default).Single();
        var next = ProjectEcho.Core.Transcription.TranscriptService.ListSearchRevisions(meeting, default).Single();
        if (!ReferenceEquals(first, next)) throw new InvalidDataException("Repeated search reloaded unchanged revisions.");
        if (ProjectEcho.Core.Transcription.TranscriptService.Search(meeting, "alpha").Count != 1) throw new InvalidDataException("Missing hit.");
        string original = Path.Combine(meeting, inserted.OriginalFile);
        var modified = File.GetLastWriteTimeUtc(original);
        string before = File.ReadAllText(original); File.WriteAllText(original, before.Replace("alpha", "omega")); File.SetLastWriteTimeUtc(original, modified);
        try { ProjectEcho.Core.Transcription.TranscriptService.Search(meeting, "alpha"); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("Search trusted an edited original.");
    }

    private static void AbortedActivations()
    {
        string scope = Guid.NewGuid().ToString("N");
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        string Digest(string s) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..24];
        using var process = Process.GetCurrentProcess();
        string name = $"ProjectEcho.Activate.v1.{Digest(identity.User!.Value)}.{process.SessionId}.Probe.{Digest(scope)}";
        int activated = 0;
        using var primary = SingleInstanceCoordinator.AcquireOrActivateAsync(() => Interlocked.Increment(ref activated), scope).GetAwaiter().GetResult();
        if (primary is null) throw new InvalidDataException("Isolated primary not acquired.");
        System.IO.Pipes.NamedPipeClientStream Connect()
        {
            var stream = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut,
                System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
            try { stream.Connect(2000); return stream; }
            catch { stream.Dispose(); throw; }
        }
        using (Connect()) { }
        var cpu = process.TotalProcessorTime; Thread.Sleep(600);
        double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        if (cpuMs > 350) throw new InvalidDataException($"Activation listener consumed {cpuMs:F0} ms CPU in 600 ms after disconnect.");
        for (int i = 1; i < 24; i++)
        {
            try { using (Connect()) { } }
            catch (TimeoutException ex) { throw new IOException($"Activation listener failed to reconnect after {i} immediate disconnects; CPU {cpuMs:F0} ms / 600 ms.", ex); }
            Thread.Sleep(3);
        }
        using var connection = Connect();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var reader = new StreamReader(connection, leaveOpen: true);
        using var writer = new StreamWriter(connection, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        if (reader.ReadLineAsync(deadline.Token).AsTask().GetAwaiter().GetResult() != Environment.ProcessId.ToString())
            throw new InvalidDataException("Missing activation greeting after disconnect.");
        writer.WriteLine("activate");
        if (reader.ReadLineAsync(deadline.Token).AsTask().GetAwaiter().GetResult() != "accepted" || activated != 1)
            throw new InvalidDataException("Listener did not accept the next valid activation.");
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
