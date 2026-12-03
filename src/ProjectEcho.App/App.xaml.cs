using System.Windows;
using System.IO;
using System.Text.Json;

namespace ProjectEcho.App;

public partial class App : Application
{
    private SingleInstanceCoordinator? singleInstance;
    private bool activationPending;
    private bool isolatedSmokeSession;
    private bool reportingDispatcherFailure;
    internal Exception? ExpectedSmokeDispatcherError { get; set; }
    private bool smokeDispatcherFailed;

    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            if (isolatedSmokeSession && !ReferenceEquals(e.Exception, ExpectedSmokeDispatcherError))
            {
                smokeDispatcherFailed = true;
                e.Handled = true;
                System.Diagnostics.Trace.TraceError("Smoke dispatcher failure: {0}", e.Exception.GetType().Name);
                if (MainWindow is ProjectEcho.App.MainWindow smokeWindow) smokeWindow.ReportDispatcherFailure(e.Exception);
                ShutdownForStartup(1);
                return;
            }
            if (reportingDispatcherFailure || e.Exception is OutOfMemoryException or AccessViolationException or StackOverflowException ||
                Dispatcher.HasShutdownStarted || MainWindow is not ProjectEcho.App.MainWindow window) return;
            reportingDispatcherFailure = true;
            try { window.ReportDispatcherFailure(e.Exception); e.Handled = true; }
            finally { reportingDispatcherFailure = false; }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            System.Diagnostics.Trace.TraceError("ProjectEcho terminating exception: {0}", e.ExceptionObject.GetType().Name);
    }

    private void ActivateExistingWindow()
    {
        if (singleInstance is null || Dispatcher.HasShutdownStarted) return;
        if (MainWindow is null) { activationPending = true; return; }
        activationPending = false;
        WindowActivation.Restore(MainWindow);
    }

    private void ShutdownForStartup(int exitCode)
    {
        if (isolatedSmokeSession && MainWindow is ProjectEcho.App.MainWindow testWindow)
            testWindow.PrepareTranscriptDraftSmokeShutdown();
        Shutdown(smokeDispatcherFailed ? 1 : exitCode);
    }
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel && MainWindow is ProjectEcho.App.MainWindow window && !window.SaveForSessionEnding()) e.Cancel = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        singleInstance?.Dispose();
        singleInstance = null;
        base.OnExit(e);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // On this Windows host the default WPF drawing path repeatedly crashed
        // during the mix/UI regression; identical SoftwareOnly runs passed.
        // This affects this UI process only, never the external Whisper GPU backend.
        // Keep an explicit isolated diagnostic path for reproducing the old failure.
        System.Windows.Media.RenderOptions.ProcessRenderMode =
            e.Args.Contains("--hardware-render-smoke") && e.Args.Contains("--m3f-recording-validation-smoke")
                ? System.Windows.Interop.RenderMode.Default : System.Windows.Interop.RenderMode.SoftwareOnly;
        bool exportCloseSmoke = e.Args.Contains("--export-close-smoke");
        bool exportHistorySmoke = e.Args.Contains("--export-history-smoke");
        bool playbackSmoke = e.Args.Contains("--playback-smoke");
        bool layoutSmoke = e.Args.Contains("--ui-layout-smoke");
        bool transcriptionSmoke = e.Args.Contains("--transcription-smoke");
        bool m3ReplaySmoke = e.Args.Contains("--m3-replay-smoke");
        bool realWhisperSmoke = e.Args.Contains("--m3-whisper-smoke");
        bool whisperProgressSmoke = e.Args.Contains("--m3-whisper-progress-smoke");
        bool m3cTranscriptSmoke = e.Args.Contains("--m3c-transcript-smoke");
        bool m3cLibrarySmoke = e.Args.Contains("--m3c-library-smoke");
        bool m3dVersionSmoke = e.Args.Contains("--m3d-transcript-version-smoke");
        bool m3dNavigationSmoke = e.Args.Contains("--m3d-navigation-smoke");
        bool m3dSettingsSmoke = e.Args.Contains("--m3d-settings-smoke");
        bool m3fUiSmoke = e.Args.Contains("--m3f-ui-smoke");
        bool m3fRecordingSmoke = e.Args.Contains("--m3f-recording-validation-smoke");
        bool m3fReplaySmoke = e.Args.Contains("--m3f-replay-readiness-smoke");
        bool m3gUiSmoke = e.Args.Contains("--m3g-ui-smoke");
        bool m3gTimeSmoke = e.Args.Contains("--m3g-time-smoke");
        bool m3hUiSmoke = e.Args.Contains("--m3h-ui-smoke");
        bool m3hAsrSmoke = e.Args.Contains("--m3h-meeting-asr-smoke");
        bool m3hPreviewSmoke = e.Args.Contains("--m3h-preview-smoke");
        bool m3hFixPauseSmoke = e.Args.Contains("--m3h-fix-pause-smoke");
        bool m3jUiSmoke = e.Args.Contains("--m3j-ui-smoke");
        bool m3jCompactSmoke = e.Args.Contains("--m3j-compact-layout-smoke");
        bool m3jEditingSmoke = e.Args.Contains("--m3j-transcript-editing-smoke");
        bool m3kTimeSmoke = e.Args.Contains("--m3k-timestamp-input-smoke");
        bool m3kDataSmoke = e.Args.Contains("--m3k-data-root-smoke");
        bool m3lUiSmoke = e.Args.Contains("--m3l-ui-smoke");
        bool m3mUiSmoke = e.Args.Contains("--m3m-auto-stop-smoke");
        bool m3nUiSmoke = e.Args.Contains("--m3n-playback-smoke");
        bool m3pUiSmoke = e.Args.Contains("--m3p-timing-smoke");
        bool m3qVisualShots = e.Args.Contains("--m3q-visual-shots");
        bool m32SubtitleSmoke = e.Args.Contains("--m32-subtitle-smoke");
        bool m33WordTimeSmoke = e.Args.Contains("--m33-word-time-smoke");
        bool m3lStartupProbe = e.Args.Length >= 2 && e.Args[0] == "--m3l-startup-library-probe";
        bool m3kDataProbe = e.Args.Length >= 2 && (e.Args[0] == "--m3k-data-root-probe" || m3lStartupProbe);
        try
        {
            if (e.Args.Contains("--single-instance-probe"))
            {
                await SingleInstanceProbe.RunAsync(this, e.Args);
                return;
            }
            // Existing explicit smoke tests are independent processes and must not
            // activate or manipulate a user's already-open recording window.
            bool isolatedSmoke = exportCloseSmoke || exportHistorySmoke || playbackSmoke || layoutSmoke
                || transcriptionSmoke || m3ReplaySmoke || realWhisperSmoke || whisperProgressSmoke
                || m3cTranscriptSmoke || m3cLibrarySmoke || m3dVersionSmoke || m3dNavigationSmoke || m3dSettingsSmoke
                || m3fUiSmoke || m3fRecordingSmoke || m3fReplaySmoke || m3gUiSmoke || m3gTimeSmoke || m3hUiSmoke || m3hAsrSmoke || m3hPreviewSmoke || m3hFixPauseSmoke || m3jUiSmoke || e.Args.Contains("--smoke-test")
                || e.Args.Contains("--m3e-ui-smoke") || e.Args.Contains("--m3e-log-smoke") || m3jCompactSmoke || m3jEditingSmoke || m3kTimeSmoke || m3kDataSmoke || m3kDataProbe || m3lUiSmoke || m3mUiSmoke || m3nUiSmoke || m3pUiSmoke || m3qVisualShots
                || m32SubtitleSmoke || m33WordTimeSmoke;
            isolatedSmokeSession = isolatedSmoke;
            if (!isolatedSmoke)
            {
                singleInstance = await SingleInstanceCoordinator.AcquireOrActivateAsync(
                    () => Dispatcher.BeginInvoke(new Action(ActivateExistingWindow)));
                if (singleInstance is null) { ShutdownForStartup(0); return; }
            }
            if (m3kDataProbe)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3K-TimeFix");
                Directory.CreateDirectory(folder);
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false, dataRootPreferencePathOverride: Path.GetFullPath(e.Args[1]), refreshLibraryOnLoad: m3lStartupProbe);
                MainWindow = testWindow;
                _ = testWindow.M3kDataRootProcessProbe(e.Args.Length > 2 ? Path.GetFullPath(e.Args[2]) : null);
                if (m3lStartupProbe)
                {
                    testWindow.Show();
                    await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    await testWindow.WaitForStartupLibraryAsync();
                }
                var result = testWindow.M3kDataRootProcessProbe(null);
                File.WriteAllText(Path.Combine(folder, "data-root-process.json"), JsonSerializer.Serialize(result,
                    new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (m32SubtitleSmoke)
            {
                // M3.2: project pop-up, subtitle names, save / save as / delete, the pressed-row click and the setup guide.
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3.2", "subtitle-" + DateTime.UtcNow.ToString("HHmmssfff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                object result; int code = 0;
                try { result = await testWindow.M32SubtitleSmokeAsync(folder, deadline.Token); }
                catch (Exception ex)
                {
                    result = new { Status = "FAIL", Error = ex.ToString() }; code = 1;
                    File.WriteAllText(Path.Combine(folder, "failure.txt"), ex.ToString());
                }
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Result = result }, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(code); return;
            }
            if (m33WordTimeSmoke)
            {
                // M3.3: the word-time switch, the word-level export button (recognition, edited and imported subtitles) and its layout.
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3.3", "word-times-" + DateTime.UtcNow.ToString("HHmmssfff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                object result; int code = 0;
                try { result = await testWindow.M33WordTimeSmokeAsync(folder, deadline.Token); }
                catch (Exception ex)
                {
                    result = new { Status = "FAIL", Error = ex.ToString() }; code = 1;
                    File.WriteAllText(Path.Combine(folder, "failure.txt"), ex.ToString());
                }
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Result = result }, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(code); return;
            }
            if (m3qVisualShots)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3Q", "shots-" + DateTime.UtcNow.ToString("HHmmssfff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                object result;
                try { result = await testWindow.M3qVisualShotsAsync(folder, deadline.Token); }
                catch (Exception ex) { result = new { Status = "FAIL", Error = ex.ToString() }; }
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Result = result }, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (m3kTimeSmoke || m3kDataSmoke || m3lUiSmoke || m3mUiSmoke || m3nUiSmoke || m3pUiSmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", m3pUiSmoke ? "M3P" : m3nUiSmoke ? "M3O" : m3mUiSmoke ? "M3M" : m3lUiSmoke ? "M3L" : "M3K-TimeFix", "ui-" + DateTime.UtcNow.ToString("HHmmssfff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                var result = m3pUiSmoke ? await testWindow.M3pTimingSmokeAsync(folder, deadline.Token)
                    : m3nUiSmoke ? await testWindow.M3nPlaybackSmokeAsync(folder, deadline.Token)
                    : m3mUiSmoke ? await testWindow.M3mAutoStopSmokeAsync(folder, deadline.Token)
                    : m3lUiSmoke ? await testWindow.M3lUiSmokeAsync(folder, deadline.Token)
                    : m3kDataSmoke ? await testWindow.M3kDataRootSmokeAsync(folder, deadline.Token)
                    : await testWindow.M3kTimestampInputSmokeAsync(folder, deadline.Token);
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Result = result }, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (m3jCompactSmoke || m3jEditingSmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3J-20261006",
                    (m3jCompactSmoke ? "compact-" : "editing-") + DateTime.UtcNow.ToString("HHmmssfff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                var result = m3jCompactSmoke
                    ? await testWindow.M3jCompactLayoutSmokeAsync(folder, deadline.Token)
                    : await testWindow.M3jTranscriptEditingSmokeAsync(folder, deadline.Token);
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Result = result }, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (m3jUiSmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3J", "ui-" + DateTime.UtcNow.ToString("HHmmssfff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                var result = await testWindow.M3jUiSmokeAsync(folder, deadline.Token);
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Result = result }, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (m3hUiSmoke || m3hAsrSmoke || m3hPreviewSmoke || m3hFixPauseSmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", m3hFixPauseSmoke ? "M3Hfix" : "M3H",
                    (m3hUiSmoke ? "ui-" : m3hAsrSmoke ? "asr-" : "preview-") + DateTime.UtcNow.ToString("HHmmssfff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                var result = m3hFixPauseSmoke ? await testWindow.M3hFixPauseSmokeAsync(folder, deadline.Token)
                    : m3hUiSmoke ? await testWindow.M3hUiSmokeAsync(folder, deadline.Token)
                    : m3hAsrSmoke ? await testWindow.M3hMeetingAsrSmokeAsync(folder, deadline.Token)
                    : await testWindow.M3hPreviewSmokeAsync(folder, deadline.Token);
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Result = result }, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (m3gUiSmoke || m3gTimeSmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3G",
                    (m3gUiSmoke ? "ui-" : "time-") + DateTime.UtcNow.ToString("HHmmssfff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                var result = m3gUiSmoke ? await testWindow.M3gUiSmokeAsync(folder, deadline.Token)
                    : await testWindow.M3gTimeSmokeAsync(folder, deadline.Token);
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Result = result }, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (m3fUiSmoke || m3fRecordingSmoke || m3fReplaySmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3F",
                    (m3fUiSmoke ? "ui-" : m3fRecordingSmoke ? "recording-" : "replay-") + DateTime.UtcNow.ToString("HHmmssfff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                var result = m3fUiSmoke ? await testWindow.M3fUiSmokeAsync(folder, deadline.Token)
                    : m3fRecordingSmoke ? await testWindow.M3fRecordingValidationSmokeAsync(folder, deadline.Token)
                    : await testWindow.M3fReplayReadinessSmokeAsync(folder, deadline.Token);
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Result = result }, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (e.Args.Contains("--m3e-ui-smoke") || e.Args.Contains("--m3e-log-smoke"))
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3E",
                    (e.Args.Contains("--m3e-log-smoke") ? "log-" : "ui-") + DateTime.UtcNow.ToString("HHmmssfff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                var result = e.Args.Contains("--m3e-log-smoke") ? await testWindow.M3eLogSmokeAsync(folder, deadline.Token)
                    : await testWindow.M3eUiSmokeAsync(folder, deadline.Token);
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Result = result }, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (exportHistorySmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3D-EndpointFollowup",
                    "ui-" + DateTime.UtcNow.ToString("HHmmssfff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                var result = await testWindow.ExportHistorySmokeAsync(folder, deadline.Token);
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Result = result }, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (m3dVersionSmoke || m3dNavigationSmoke || m3dSettingsSmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3D",
                    (m3dVersionSmoke ? "v-" : m3dSettingsSmoke ? "s-" : "n-") + DateTime.UtcNow.ToString("HHmmssfff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                var result = m3dVersionSmoke ? await testWindow.M3dTranscriptVersionSmokeAsync(folder, deadline.Token)
                    : m3dSettingsSmoke ? await testWindow.M3dSettingsSmokeAsync(folder, deadline.Token)
                    : await testWindow.M3dNavigationSmokeAsync(folder, deadline.Token);
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(), Result = result },
                    new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (m3cTranscriptSmoke || m3cLibrarySmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "diagnostics",
                    (m3cTranscriptSmoke ? "m3c-transcript-" : "m3c-library-") + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                var result = m3cTranscriptSmoke
                    ? await testWindow.M3cTranscriptSmokeAsync(folder, deadline.Token)
                    : await testWindow.M3cLibrarySmokeAsync(folder, deadline.Token);
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(), Result = result },
                    new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (m3ReplaySmoke || realWhisperSmoke || whisperProgressSmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string Option(string name)
                {
                    int index = Array.IndexOf(e.Args, name);
                    return index >= 0 && index + 1 < e.Args.Length ? Path.GetFullPath(e.Args[index + 1])
                        : throw new ArgumentException("Missing replay test option: " + name);
                }
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "diagnostics",
                    (whisperProgressSmoke ? "whisper-progress-" : realWhisperSmoke ? "m3-whisper-ui-" : "m3-replay-") + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
                Directory.CreateDirectory(folder);
                using var deadline = new CancellationTokenSource(whisperProgressSmoke ? TimeSpan.FromMinutes(20) : TimeSpan.FromSeconds(90));
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                object result;
                if (whisperProgressSmoke)
                    result = e.Args.Contains("--audio")
                        ? await testWindow.RealWhisperProgressSmokeAsync(Option("--audio"), folder, deadline.Token)
                        : await testWindow.SyntheticWhisperProgressSmokeAsync(folder, deadline.Token);
                else if (realWhisperSmoke)
                    result = await testWindow.RealWhisperSmokeAsync(Option("--audio"), folder, deadline.Token);
                else if (e.Args.Contains("--audio") || e.Args.Contains("--subtitles"))
                    result = await testWindow.M3ReplaySmokeAsync(Option("--audio"), Option("--subtitles"), folder, deadline.Token);
                else result = await testWindow.SyntheticReplaySmokeAsync(folder, deadline.Token);
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(), Result = result },
                    new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (layoutSmoke || transcriptionSmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "diagnostics",
                    (layoutSmoke ? "m3-layout-" : "m3-transcription-") + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
                Directory.CreateDirectory(folder);
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                MainWindow = testWindow; testWindow.Show();
                var result = layoutSmoke ? await testWindow.UiLayoutSmokeAsync(folder) : await testWindow.TranscriptionSmokeAsync(folder);
                File.WriteAllText(Path.Combine(folder, "report.json"), JsonSerializer.Serialize(new
                { Os = Environment.OSVersion.Version.ToString(), Architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(), Result = result },
                    new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0); return;
            }
            if (playbackSmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
                string folder = Path.Combine(Directory.GetCurrentDirectory(), ".local", "diagnostics");
                Directory.CreateDirectory(folder);
                string progress = Path.Combine(folder, "m2-wpf-playback-stage-" + stamp + ".jsonl");
                ProjectEcho.App.MainWindow.AppendPlaybackSmokeStage(progress, "app_playback_smoke_started");
                using var hardDeadline = new Timer(_ =>
                {
                    try { File.WriteAllText(Path.Combine(folder, "m2-wpf-playback-timeout-" + stamp + ".json"),
                        JsonSerializer.Serialize(new { Status = "TIMEOUT", LimitSeconds = 90, MicrophoneCollected = false, PlayerVolume = 0 })); }
                    finally { Environment.Exit(124); }
                }, null, TimeSpan.FromSeconds(90), Timeout.InfiniteTimeSpan);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                ProjectEcho.App.MainWindow.AppendPlaybackSmokeStage(progress, "before_window_construction");
                var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                ProjectEcho.App.MainWindow.AppendPlaybackSmokeStage(progress, "window_constructed_before_show");
                MainWindow = testWindow; testWindow.Show();
                ProjectEcho.App.MainWindow.AppendPlaybackSmokeStage(progress, "window_shown_before_test");
                var result = await testWindow.PlaybackSmokeAsync(deadline.Token, progress);
                ProjectEcho.App.MainWindow.AppendPlaybackSmokeStage(progress, "before_final_report", new { result.Passed });
                File.WriteAllText(Path.Combine(folder, "m2-wpf-playback-" + stamp + ".json"), JsonSerializer.Serialize(result.Report, new JsonSerializerOptions { WriteIndented = true }));
                ProjectEcho.App.MainWindow.AppendPlaybackSmokeStage(progress, "report_saved_before_shutdown", new { result.Passed });
                ShutdownForStartup(result.Passed ? 0 : 1);
                return;
            }
            if (exportCloseSmoke)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var results = new List<object>();
                foreach (bool duringMix in new[] { false, true })
                {
                    var testWindow = new MainWindow(enumerateSourcesOnLoad: false);
                    MainWindow = testWindow;
                    testWindow.Show();
                    results.Add(await testWindow.ExportCloseSmokeAsync(duringMix));
                }
                var evidence = Path.Combine(Directory.GetCurrentDirectory(), ".local", "diagnostics", "m2-wpf-export-close-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".json");
                Directory.CreateDirectory(Path.GetDirectoryName(evidence)!);
                File.WriteAllText(evidence, JsonSerializer.Serialize(new { Status = "PASS", Os = Environment.OSVersion.Version.ToString(), Results = results }, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0);
                return;
            }
            var window = new MainWindow(enumerateSourcesOnLoad: !isolatedSmoke);
            MainWindow = window;
            window.Closed += (_, _) => { singleInstance?.Dispose(); singleInstance = null; };
            window.Show();
            if (activationPending) ActivateExistingWindow();
            if (e.Args.Contains("--smoke-test"))
            {
                var report = await window.NonCaptureSmokeAsync(e.Args.Contains("--synthetic"));
                var output = Path.Combine(Directory.GetCurrentDirectory(), ".local", "diagnostics", "m0-wpf-smoke.json");
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
                ShutdownForStartup(0);
            }
        }
        catch (Exception ex)
        {
            if (m3jUiSmoke || m3jCompactSmoke || m3jEditingSmoke || m3kTimeSmoke || m3kDataSmoke || m3kDataProbe || m3lUiSmoke || m3mUiSmoke || m3nUiSmoke || m3pUiSmoke)
            {
                string failure = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3J", "failure-" + DateTime.UtcNow.ToString("HHmmssfff") + ".txt");
                Directory.CreateDirectory(Path.GetDirectoryName(failure)!); File.WriteAllText(failure, ex.ToString());
                ShutdownForStartup(1); return;
            }
            if (e.Args.Any(argument => argument.StartsWith("--m3h-", StringComparison.Ordinal)))
            {
                string failure = Path.Combine(Directory.GetCurrentDirectory(), ".local", m3hFixPauseSmoke ? "M3Hfix" : "M3H", "failure-" + DateTime.UtcNow.ToString("HHmmssfff") + ".txt");
                Directory.CreateDirectory(Path.GetDirectoryName(failure)!); File.WriteAllText(failure, ex.ToString());
                ShutdownForStartup(1); return;
            }
            if (e.Args.Any(argument => argument.StartsWith("--m3g-", StringComparison.Ordinal)))
            {
                string failure = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3G", "failure-" + DateTime.UtcNow.ToString("HHmmssfff") + ".txt");
                Directory.CreateDirectory(Path.GetDirectoryName(failure)!); File.WriteAllText(failure, ex.ToString());
                ShutdownForStartup(1); return;
            }
            if (e.Args.Any(argument => argument.StartsWith("--m3f-", StringComparison.Ordinal)))
            {
                string failure = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3F", "failure-" + DateTime.UtcNow.ToString("HHmmssfff") + ".txt");
                Directory.CreateDirectory(Path.GetDirectoryName(failure)!); File.WriteAllText(failure, ex.ToString());
                ShutdownForStartup(1); return;
            }
            if (e.Args.Contains("--single-instance-probe")) { ShutdownForStartup(1); return; }
            if (e.Args.Any(argument => argument.StartsWith("--m3e-", StringComparison.Ordinal)))
            {
                string failure = Path.Combine(Directory.GetCurrentDirectory(), ".local", "M3E", "failure-" + DateTime.UtcNow.ToString("HHmmssfff") + ".txt");
                Directory.CreateDirectory(Path.GetDirectoryName(failure)!); File.WriteAllText(failure, ex.ToString());
                ShutdownForStartup(1); return;
            }
            if (exportHistorySmoke || exportCloseSmoke || playbackSmoke || layoutSmoke || transcriptionSmoke || m3ReplaySmoke || realWhisperSmoke || whisperProgressSmoke || m3cTranscriptSmoke || m3cLibrarySmoke || m3dVersionSmoke || m3dNavigationSmoke || m3dSettingsSmoke)
            {
                var evidence = Path.Combine(Directory.GetCurrentDirectory(), ".local", "diagnostics", (whisperProgressSmoke ? "whisper-progress-failure-" : m3cTranscriptSmoke || m3cLibrarySmoke ? "m3c-ui-failure-" : realWhisperSmoke ? "m3-whisper-ui-failure-" : m3ReplaySmoke ? "m3-replay-failure-" : layoutSmoke || transcriptionSmoke ? "m3-ui-failure-" : playbackSmoke ? "m2-wpf-playback-failure-" : "m2-wpf-export-close-failure-") + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".txt");
                Directory.CreateDirectory(Path.GetDirectoryName(evidence)!);
                File.WriteAllText(evidence, ex.ToString());
            }
            else if (!e.Args.Contains("--smoke-test")) MessageBox.Show(ex.Message, UiText.T("ProjectEcho 启动失败"));
            ShutdownForStartup(1);
        }
    }
}
