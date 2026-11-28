using System.IO;
using System.Windows;
using System.Windows.Threading;
using ProjectEcho.Capture.Windows;
using ProjectEcho.Core;
using ProjectEcho.Core.Transcription;
using ProjectEcho.Export;

namespace ProjectEcho.App;

public partial class MainWindow
{
    internal async Task<object> M3fRecordingValidationSmokeAsync(string evidence, CancellationToken token)
    {
        dataRoot = Path.Combine(evidence, "data"); Directory.CreateDirectory(dataRoot);
        void Stage(string value) => File.AppendAllText(Path.Combine(evidence, "stages.txt"), DateTimeOffset.UtcNow.ToString("O") + " " + value + "\n");
        Stage("start; nativePreview=" + levelPreviewNativeEnabled);
        Stage("runtime=" + Environment.Version + "; core=" + typeof(object).Assembly.Location + "; cwd=" + Directory.GetCurrentDirectory());
        foreach (string name in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_MODIFIABLE_ASSEMBLIES", "DOTNET_STARTUP_HOOKS", "DOTNET_LAUNCH_PROFILE" })
            Stage(name + "=" + Environment.GetEnvironmentVariable(name));
        var originalRenderOperation = renderOperation;
        renderOperation = (directory, cancellation) =>
        {
            Stage("render-enter");
            var result = originalRenderOperation(directory, cancellation);
            Stage("render-return");
            return result;
        };
        string first = Path.Combine(RecordingsRoot, "meeting-a"), second = Path.Combine(RecordingsRoot, "meeting-b");
        foreach (string directory in new[] { first, second })
        {
            WriteCloseFixture(directory);
            Stage("fixture-written");
            QueueMix(directory); await backgroundWork.WaitAsync(token);
            Stage("mix-complete");
            Need(renderedMeetings.TryGetValue(directory, out var savedMix) && savedMix.CompressedPath is null &&
                !Directory.EnumerateFiles(directory, "*.m4a", SearchOption.AllDirectories).Any(), "Automatic mix still created an unrequested M4A.");
            string srt = Path.Combine(evidence, Path.GetFileName(directory) + ".srt");
            File.WriteAllText(srt, "1\n00:00:00,000 --> 00:00:01,000\nSynthetic transcript only.\n");
            TranscriptService.Import(new(directory, Path.GetFileName(directory), 2000, srt, "Synthetic", IsSynthetic: true));
            Stage("transcript-imported");
        }
        int calls = 0;
        recordingPreflight = _ => { calls++; throw new InvalidOperationException("Local missing fields must prevent API preflight."); };
        SelectMeeting(first, loadSavedMix: false); NavigateTo(0);
        string draft = "M3F retain invalid-start draft"; TitleBox.Text = draft;
        var initialMix = currentMix;
        await StartCaptureAsync(trial: false);
        Need(calls == 0 && host is null && state == SessionState.Idle && selectedMeetingDirectory == first &&
            currentMix == initialMix && TitleBox.Text == draft && HasValidationIssue(SourceBox), "Missing source changed capture ownership or existing meeting.");
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render, token);
        Need(RecordingValidationText.IsVisible, "Missing source has no visible inline explanation.");
        ModeBox.SelectedIndex = 1;
        await StartCaptureAsync(trial: false);
        Need(HasValidationIssue(EndpointBox) && !HasValidationIssue(SourceBox), "Endpoint validation highlighted the wrong field.");
        EndpointBox.ItemsSource = new[] { new AudioDevice("synthetic-endpoint", "Synthetic endpoint") };
        EndpointBox.SelectedIndex = 0;
        Need(!HasValidationIssue(EndpointBox), "Correcting endpoint did not clear red field.");
        SetMicrophoneRequested(true);
        await StartCaptureAsync(trial: false);
        Need(HasValidationIssue(MicBox) && calls == 0 && host is null, "Missing mic did not block before API/capture.");
        SetMicrophoneRequested(false);
        Need(!HasValidationIssue(MicBox), "MicOff did not clear the missing mic field.");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recordingPreflight = _ =>
        {
            calls++; entered.SetResult(); release.Task.Wait(token);
            return new(false, ["所选输出端点不可用：synthetic device removed"], [], 96000, 1_000_000_000, "synthetic");
        };
        var pending = StartCaptureAsync(trial: false);
        await entered.Task.WaitAsync(token);
        await StartCaptureAsync(trial: false);
        Need(preflighting && state == SessionState.Idle && !StartButton.IsEnabled && calls == 1, "Repeated start entered capture while preflight was pending.");
        release.SetResult(); await pending.WaitAsync(token);
        Need(!preflighting && state == SessionState.Idle && HasValidationIssue(EndpointBox) && host is null && TitleBox.Text == draft,
            "Static preflight failure did not restore UI or preserve draft.");
        var images = new List<string>();
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render, token);
        SaveLayoutImage(evidence, "recording-invalid-endpoint.png", 1, images);
        int played = 0;
        foreach (string directory in new[] { first, second })
        {
            SelectMeeting(directory, loadSavedMix: false); NavigateTo(5);
            await replayLoadWork.WaitAsync(token); UpdateControls();
            Need(PlaybackButton.IsEnabled && ReplaySegmentsBox.IsEnabled && ReplaySegmentsBox.Items.Count == 1,
                "A previously transcribed meeting remained grey after rejected recording.");
            player.Volume = 0; player.IsMuted = true;
            Playback_Click(this, new RoutedEventArgs());
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.MediaOpened += (_, _) => opened.TrySetResult();
            player.MediaFailed += (_, args) => opened.TrySetException(args.ErrorException);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(8), token);
            Need(playbackOpened && player.IsMuted && player.Volume == 0, "Historical replay failed to open safely.");
            played++; ResetTranscriptPlayback();
        }
        state = SessionState.StoppedWithError; SelectMeeting(first, loadSavedMix: false); UpdateControls();
        Need(PlaybackButton.IsEnabled && ReplaySegmentsBox.IsEnabled, "Confirmed stopped error still blocks history.");
        foreach (var unsafeState in new[] { SessionState.Recording, SessionState.Paused, SessionState.Stopping, SessionState.Faulted })
        {
            state = unsafeState; UpdateControls();
            Need(!PlaybackButton.IsEnabled && !ReplaySegmentsBox.IsEnabled, "Unsafe capture state allowed historical replay.");
        }
        state = SessionState.Idle; UpdateControls();
        Need(Directory.GetDirectories(RecordingsRoot).Length == 2 && host is null && !microphoneEnabled, "Invalid-start tests created a recording or enabled collection.");
        ModeBox.SelectedIndex = 1; EndpointBox.SelectedIndex = 0; TitleBox.Text = draft;
        var endpointBefore = EndpointBox.SelectedItem;
        state = SessionState.Recording; starting = true; host = new CaptureHostClient();
        microphoneEnabled = true;
        SetMicrophoneRequested(true); // Synthetic UI state; the isolated window has no device preview.
        bool noticeShown = false;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            var dialog = Application.Current.Windows.OfType<AppDialog>().SingleOrDefault();
            if (dialog is not null) { noticeShown = true; dialog.Close(); }
        }));
        HandleHostEvent(new(1, "", "", "error", "所选输出设备不可用。"));
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
        Need(noticeShown && TitleBox.Text == draft && Equals(EndpointBox.SelectedItem, endpointBefore) && endpointBefore is not null &&
            RecordingValidationText.IsVisible && HasValidationIssue(EndpointBox) && !microphoneEnabled && !microphoneRequested && host is null,
            "An asynchronous Host start failure erased the manual selection or hid the reason.");
        var manualStart = new DateTimeOffset(2026, 11, 27, 14, 23, 45, TimeSpan.FromHours(8));
        scheduleNow = () => manualStart;
        string? titleAtRequest = null;
        recordingPreflight = selection => { titleAtRequest = selection.Title; return new(false, ["synthetic preflight stop"], [], 0, 0, "synthetic"); };
        TitleBox.Text = autoTitle = SessionDefaults.Title(manualStart.AddHours(-2));
        await StartCaptureAsync(false);
        Need(titleAtRequest == SessionDefaults.Title(manualStart), "Manual start retained the window's earlier default title.");
        recordingPreflight = _ => new(true, [], [], 96000, 1_000_000_000, "synthetic");
        createCaptureHost = () =>
        {
            _ = Dispatcher.BeginInvoke(new Action(() => Application.Current.Windows.OfType<AppDialog>().Single().Close()));
            throw new IOException("Synthetic start failure before creating a process.");
        };
        await StartCaptureAsync(false);
        Need(TitleBox.Text == autoTitle && TitleBox.Text == SessionDefaults.Title(manualStart) && host is null,
            "Synchronous start failure turned a default title into a user title.");
        manualStart = manualStart.AddHours(1);
        recordingPreflight = selection => { titleAtRequest = selection.Title; return new(false, ["synthetic preflight stop"], [], 0, 0, "synthetic"); };
        await StartCaptureAsync(false);
        Need(titleAtRequest == SessionDefaults.Title(manualStart), "Retry reused the failed start's time.");
        TitleBox.Text = "用户指定标题"; await StartCaptureAsync(false);
        Need(titleAtRequest == "用户指定标题", "Manual start replaced an edited title.");
        await startupLibraryWork;
        string crashed = Path.Combine(RecordingsRoot, "20261127-123456-synthetic");
        using (var storage = new M1Storage(crashed, 1000000, DateTimeOffset.UtcNow, "synthetic", true))
        {
            storage.AddSegment("remote-1", "remote", new NAudio.Wave.WaveFormat(8000, 16, 1));
            storage.WritePacket("remote-1", new byte[160], new(0, 80, 80, 0, 1000000, 0, true)); storage.Checkpoint();
        }
        state = SessionState.Recording; host = new CaptureHostClient();
        HandleHostEvent(new(1, "", "", "recording_incomplete"));
        await startupLibraryWork;
        Need(RecoveryBox.Items.Cast<RecordingDirectory>().Any(item => item.Path == crashed),
            "A terminal Host event with no durable result left the library stale.");
        SelectMeeting(crashed, loadSavedMix: false);
        await InspectOrRecoverAsync(createCopy: true);
        Need(RecoveryBox.Items.Cast<RecordingDirectory>().Any(item => Path.GetFileName(item.Path).StartsWith("recovered-")),
            "The recovery copy was missing from the same open library.");
        await host.DisposeAsync(); host = null;
        return new { Status = "PASS", SourceMode = "SYNTHETIC FILES / INJECTED PREFLIGHT", MissingFieldsStopBeforePreflight = true,
            AutomaticMixIsWaveOnly = true,
            FailedPreflightKeepsHistoryAndDraft = true, DuplicateStartBlocked = true, ExistingMeetingsReplayedMuted = played,
            UnsafeCaptureStillLocksPlayback = true, CaptureStarted = false, MicrophoneCollected = false, Images = images };
        static void Need(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
    }
}
