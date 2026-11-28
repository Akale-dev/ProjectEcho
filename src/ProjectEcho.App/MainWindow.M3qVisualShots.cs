using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using ProjectEcho.Capture.Windows;
using ProjectEcho.Core;
using ProjectEcho.Core.Transcription;
using ProjectEcho.Export;

namespace ProjectEcho.App;

public partial class MainWindow
{
    // Renders every page of the M3 visual layer to PNG for design comparison. Synthetic identities, a
    // synthetic two-second meeting and display-only states; no Host, capture, microphone, playback or ASR.
    internal async Task<object> M3qVisualShotsAsync(string evidence, CancellationToken token)
    {
        static void Need(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
        Need(host is null && !microphoneEnabled && !microphoneRequested && !levelPreviewNativeEnabled && state == SessionState.Idle,
            "Visual shots require the no-capture constructor.");
        dataRoot = Path.Combine(evidence, "synthetic-data"); Directory.CreateDirectory(dataRoot); DataRootText.Text = dataRoot;
        var images = new List<string>();
        bool checkBoxHadKeyboardFocus = false;
        object? clockCadence = null;
        var view = transcriptionView!;
        static ProcessIdentity Identity(int pid, string name) => new(pid, 1, @"C:\Synthetic\" + name + ".exe", name);
        var sources = new[]
        {
            new ProcessSource(Identity(18244, "Zoom"), Identity(18260, "Zoom"), "synthetic-endpoint", "耳机 (Synthetic Link)", "AudioSessionStateActive", "Zoom · PID 18244 进程树 ← 音频 PID 18260"),
            new ProcessSource(Identity(9312, "CiscoCollabHost"), Identity(9312, "CiscoCollabHost"), "synthetic-endpoint", "耳机 (Synthetic Link)", "AudioSessionStateInactive", "CiscoCollabHost · PID 9312"),
            new ProcessSource(Identity(6120, "chrome"), Identity(7712, "chrome"), "synthetic-endpoint", "耳机 (Synthetic Link)", "AudioSessionStateInactive", "chrome · PID 6120 进程树 ← 音频 PID 7712"),
            new ProcessSource(Identity(23108, "vlc"), Identity(23108, "vlc"), "synthetic-speaker", "扬声器 (Synthetic Audio)", "AudioSessionStateInactive", "vlc · PID 23108")
        };
        var devices = new[] { new AudioDevice("synthetic-speaker", "扬声器 (Synthetic Audio)"), new AudioDevice("synthetic-endpoint", "耳机 (Synthetic Link)") };
        var microphone = new AudioDevice("synthetic-microphone-never-opened", "耳机麦克风 (Synthetic Link)");
        try
        {
            // First start with nothing using audio: the list and the microphone picker show their placeholders.
            Width = 1280; Height = 720; NavigateTo(0); UpdateControls(); await RenderAsync(); Save("00-record-no-sources-light.png");
            // Running applications as the machine would report them: Teams is a known meeting client without sound yet,
            // Chrome is already listed through its audio session, the rest are ordinary windows offered only in the search drop-down.
            var applications = new[]
            {
                new ApplicationCandidate(Identity(30112, "ms-teams"), "Microsoft Teams", true),
                new ApplicationCandidate(Identity(6120, "chrome"), "周会议程 - Google Chrome", true),
                new ApplicationCandidate(Identity(41020, "notepad"), "会议纪要.txt - 记事本", false),
                new ApplicationCandidate(Identity(41544, "obs64"), "OBS Studio", false),
                new ApplicationCandidate(Identity(42010, "PotPlayerMini64"), "培训录像.mp4 - PotPlayer", false)
            };
            enumerateApplications = () => applications; sourceIsRunning = _ => true;
            ShowSources(MergeSources(sources, applications), keepSelection: false); EndpointBox.ItemsSource = devices;
            Need(SourceBox.Items.Count == 5 && SourceBox.Items.Cast<ProcessSource>().Count(source => source.Root.ProcessId == 6120) == 1 &&
                SourceBox.Items[4] is ProcessSource { Root.Name: "ms-teams", EndpointName: "", SessionState: "" } silentTeams && silentTeams.AudioProcess == silentTeams.Root,
                "A running meeting client without sound is not listed once, or an ordinary window was listed without being picked.");
            MicBox.DisplayMemberPath = "Name"; MicBox.ItemsSource = new[] { microphone };
            foreach (bool dark in new[] { false, true })
            {
                string theme = dark ? "dark" : "light";
                useDarkTheme = dark; ApplyVisualTheme();
                Width = 1280; Height = 720; NavigateTo(0); ModeBox.SelectedIndex = 0; SourceBox.SelectedIndex = 0; MicBox.SelectedIndex = 0;
                UpdateControls(); await RenderAsync(); Save($"01-record-idle-{theme}.png");
                if (dark) continue;
                ModeBox.SelectedIndex = 1; EndpointBox.SelectedIndex = 1; UpdateControls(); await RenderAsync(); Save("02-record-device-light.png");
                ModeBox.SelectedIndex = 0; AutoStopCheckBox.IsChecked = true; UpdateControls();
                Width = MinWidth; Height = MinHeight; await RenderAsync(); Save("03-record-idle-minimum.png");
                Width = 1280; Height = 720;

                // Drive the real scheduling controls. Only the clock, device inventory and failed preflight are synthetic.
                DateTimeOffset clock = new DateTimeOffset(2035, 1, 20, 9, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2035, 1, 20)));
                scheduleNow = () => clock;
                scheduleInventoryOverride = _ => new([sources[0].Root], devices, [microphone]);
                var notices = new List<string>();
                scheduleNoticeOverride = notices.Add;
                var sleepCalls = new List<uint>();
                scheduleSleep = new ReservationSleepRequest(flags => { sleepCalls.Add(flags); return 1; });
                Need(ScheduleKeepAwakeBox.IsChecked == true && ScheduleKeepAwakeBox.IsEnabled, "Keep-awake default.");
                var click = new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent);
                // Scheduling switches auto-end on at five minutes and leaving it brings the immediate setting back;
                // an auto-end the user had already switched on keeps its time.
                SetAutoStopSelection(new(false, 10)); StartModeBox.SelectedIndex = 1;
                Need(AutoStopForCurrentSelection() == new RecordingAutoStopOptions(true, 5), "Scheduling did not switch auto-end on at five minutes.");
                StartModeBox.SelectedIndex = 0;
                Need(AutoStopForCurrentSelection() == new RecordingAutoStopOptions(false, 10), "Leaving scheduling did not bring the immediate auto-end back.");
                SetAutoStopSelection(new(true, 10)); StartModeBox.SelectedIndex = 1;
                Need(AutoStopForCurrentSelection() == new RecordingAutoStopOptions(true, 10), "Scheduling replaced an auto-end time the user had chosen.");
                StartModeBox.SelectedIndex = 0; SetAutoStopSelection(new(false, 5));
                // Only today and tomorrow; a later day kept by an older version is shown as tomorrow when edited.
                StartModeBox.SelectedIndex = 1;
                Need(ScheduleDateBox.Items.Count == 2, "The date choice offers more than today and tomorrow.");
                SetScheduleTime(clock.AddDays(3));
                Need(ScheduleDateBox.SelectedIndex == 1 && ReadScheduleTime()?.LocalDateTime.Date == clock.LocalDateTime.Date.AddDays(1),
                    "A later day was not shown as tomorrow.");
                StartModeBox.SelectedIndex = 0;
                // A microphone that was already on comes back when scheduling is left; one switched on while scheduling does not.
                SetMicrophoneRequested(true); StartModeBox.SelectedIndex = 1; StartModeBox.SelectedIndex = 0;
                Need(microphoneRequested, "Opening and leaving scheduling switched off a microphone that was already on.");
                SetMicrophoneRequested(false); StartModeBox.SelectedIndex = 1; SetMicrophoneRequested(true); StartModeBox.SelectedIndex = 0;
                Need(!microphoneRequested, "Consent given for a scheduled start became an immediate one.");
                StartModeBox.SelectedIndex = 1;
                SetScheduleTime(clock.AddMinutes(95));
                Need(ScheduleRelativeText.Text == "1 小时 35 分钟后", "Hours and minutes until the start: " + ScheduleRelativeText.Text);
                SetScheduleTime(clock.AddHours(26));
                Need(ScheduleRelativeText.Text == "1 天 2 小时后", "Days and hours until the start: " + ScheduleRelativeText.Text);
                ScheduleIn15Button.RaiseEvent(click);
                Need(SchedulePanel.IsVisible && ScheduleConfirmButton.IsVisible && !StartButton.IsVisible, "Schedule setup controls.");
                Need(ScheduleRelativeText.Text == "15 分钟后" && ScheduleSummaryText.Text.StartsWith("1月20日 ", StringComparison.Ordinal) &&
                    ScheduleSummaryText.Text.EndsWith(" 09:15 开始", StringComparison.Ordinal), "Start time wording: " + ScheduleSummaryText.Text);
                await RenderAsync(); Save("17-schedule-setup-light.png");
                // The choices start right under the mode switch; the summary sits just above the button it confirms.
                double Top(FrameworkElement element) => element.TranslatePoint(new Point(), RecordingStateCard).Y;
                double Bottom(FrameworkElement element) => element.TranslatePoint(new Point(0, element.ActualHeight), RecordingStateCard).Y;
                bool ScheduleLayoutFits() => RecordingScrollViewer.ScrollableHeight < 1 && Bottom(ScheduleChoicesPanel) <= Top(ScheduleSummaryPanel) &&
                    Bottom(ScheduleSummaryPanel) <= Top(ScheduleConfirmButton) && Top(ScheduleConfirmButton) - Bottom(ScheduleSummaryPanel) <= 20 &&
                    ScheduleNextHalfButton.TranslatePoint(new Point(ScheduleNextHalfButton.ActualWidth, 0), SchedulePanel).X <= SchedulePanel.ActualWidth + 1;
                Need(Top(ScheduleChoicesPanel) - Bottom(StartModeBox) <= 20 && ScheduleLayoutFits(),
                    $"Scheduled start layout: gap under the mode switch {Top(ScheduleChoicesPanel) - Bottom(StartModeBox):0}.");
                SetMicrophoneRequested(true);
                Need(TitleBox.Text == autoTitle, "The harness expects the untouched default title here.");
                await ArmScheduleAsync();
                Need(reservation?.Title == SessionDefaults.Title(reservation!.Due) && TitleBox.Text == reservation.Title,
                    "An untouched default title did not take the appointed time: " + reservation.Title);
                await CheckScheduleAsync();
                Need(reservation?.Root == sources[0].Root && reservation.MicrophoneEnabled && reservation.AutoStop.Enabled &&
                    reservation.Project == SessionDefaults.DefaultProject && ScheduleArmedActions.IsVisible && !SourceBox.IsEnabled &&
                    !MicBox.IsEnabled && !TitleBox.IsEnabled && !DataRootButton.IsEnabled && !AutoStopCheckBox.IsEnabled &&
                    !MicControlButton.IsEnabled && host is null && levelPreview is null && !microphoneEnabled &&
                    DesiredLevelPreview() is null && SchedulePath is null, "Reserved inputs, lock or privacy boundary.");
                NavigateTo(4); Need(SessionStatePill.IsVisible && SessionStateText.Text.Contains("09:15"), "Missing toolbar time.");
                SessionStatePill.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Need(MainTabs.SelectedIndex == 0, "Scheduled recording deep link.");
                await RenderAsync(); Save("18-schedule-armed-light.png");
                // The waiting panel at the smallest window, in Chinese and in English: no button text is cut or wrapped.
                bool ArmedButtonsFit() => new[] { ScheduleStartNowButton, ScheduleEditButton, ScheduleCancelButton }.All(button =>
                    M3dVisualChildren<System.Windows.Controls.TextBlock>(button).All(text => text.ActualHeight < 30 &&
                        text.TranslatePoint(new Point(text.ActualWidth, 0), button).X <= button.ActualWidth - 4));
                Width = MinWidth; Height = MinHeight; await RenderAsync(); Save("42-schedule-armed-minimum.png");
                Need(RecordingScrollViewer.ScrollableHeight < 1 && ArmedButtonsFit(), "The waiting panel does not fit the minimum size.");
                ChangeLanguage("en", persist: false); await RenderAsync(); Save("43-schedule-armed-minimum-en.png");
                Need(RecordingScrollViewer.ScrollableHeight < 1 && ArmedButtonsFit(), "The waiting panel does not fit the minimum size in English.");
                ChangeLanguage("zh-CN", persist: false); Width = 1280; Height = 720; await RenderAsync();
                ScheduleEditButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Need(sleepCalls.SequenceEqual(new uint[] { 0x80000001, 0x80000000 }), "Sleep request did not end on edit.");
                Need(reservation is null && SchedulePanel.IsVisible && SourceBox.IsEnabled && microphoneRequested, "Edit lost selection.");
                ScheduleKeepAwakeBox.IsChecked = false;
                Width = MinWidth; Height = MinHeight; await RenderAsync(); Save("36-schedule-sleep-allowed.png");
                double restartChoiceHeight = ScheduleRestartBox.ActualHeight;
                Need(ScheduleKeepAwakeBox.IsVisible && ScheduleLayoutFits(), "Scheduled settings do not fit minimum size.");
                ChangeLanguage("en", persist: false); await RenderAsync(); Save("40-schedule-minimum-en.png");
                Need(ScheduleRestartBox.ActualHeight <= restartChoiceHeight + 1 && ScheduleLayoutFits(),
                    "The restart choice wraps, or the scheduled settings do not fit, in English at the minimum size.");
                ChangeLanguage("zh-CN", persist: false); Width = 1280; Height = 720;
                ScheduleIn30Button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                // The time was changed after an edit: a default title follows the new time, a typed one is kept.
                await ArmScheduleAsync();
                Need(reservation?.Title == SessionDefaults.Title(clock.AddMinutes(30)), "A default title kept the time of the edited reservation.");
                ScheduleEditButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                TitleBox.Text = "周会（手动标题）"; await ArmScheduleAsync();
                Need(reservation?.Title == "周会（手动标题）", "A typed title was replaced.");
                ScheduleEditButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                TitleBox.Text = autoTitle; await ArmScheduleAsync();
                // Cancelling by hand keeps the chosen source and only switches the microphone off.
                ScheduleCancelButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Need(reservation is null && StartButton.IsVisible && !microphoneRequested && !ScheduleArmedPanel.IsVisible, "Cancel retained consent.");
                Need(SourceBox.SelectedItem is ProcessSource { Root.ProcessId: 18244 } && MicBox.SelectedItem is AudioDevice &&
                    TitleBox.Text == autoTitle && TitleBox.Text != SessionDefaults.Title(clock.AddMinutes(30)),
                    "Cancelling cleared the chosen source or left the reservation's title behind.");
                Need(sleepCalls.Count == 2, "Disabled preference made a sleep request.");
                var closingWindow = new MainWindow(enumerateSourcesOnLoad: false);
                var exitFlags = new List<uint>();
                closingWindow.scheduleSleep = new ReservationSleepRequest(flags => { exitFlags.Add(flags); return 1; });
                closingWindow.Show();
                closingWindow.ShowArmedReservation(new(1, clock.AddHours(1), sources[0].Root, null, null, false, true, true,
                    new(), "Synthetic", SessionDefaults.DefaultProject));
                // Closing while a reservation waits asks first; declining leaves the window and the reservation as they were.
                int closePrompts = 0;
                closingWindow.confirmCloseWithReservationForSmoke = () => { closePrompts++; return false; };
                closingWindow.Close();
                Need(closePrompts == 1 && closingWindow.IsVisible && closingWindow.reservation is not null && exitFlags.Count == 1,
                    "Closing with a waiting reservation did not ask first, or a declined close ended the wait.");
                closingWindow.closeApproved = true; closingWindow.Close();
                Need(exitFlags.SequenceEqual(new uint[] { 0x80000001, 0x80000000 }), "Closing an armed window leaked the sleep request.");
                ScheduleKeepAwakeBox.IsChecked = true;
                SourceBox.SelectedIndex = 0; MicBox.SelectedIndex = 0; SetMicrophoneRequested(true);
                StartModeBox.SelectedIndex = 1; await ArmScheduleAsync();
                var preflight = recordingPreflight;
                CaptureOptions? checkedOptions = null;
                recordingPreflight = options => { checkedOptions = options; return new(false, ["Synthetic preflight stop"], [], 0, 0, ""); };
                try
                {
                    scheduleInventoryOverride = _ => new([], devices, []);
                    clock = reservation!.Due.AddMinutes(9);
                    await CheckScheduleAsync();
                    Need(reservation is not null && checkedOptions is null && host is null, "Absent target did not wait.");
                    Need(ScheduleCountdownLabel.Text == "还可等待" && ScheduleCountdownText.Text == "00:01:00",
                        "While the application is awaited the clock does not show the time that is left: " + ScheduleCountdownText.Text);
                    await RenderAsync(); Save("35-schedule-wait-for-app.png");
                    clock = clock.AddMinutes(1);
                    await CheckScheduleAsync();
                    Need(reservation is null && notices.Count == 1 && !microphoneRequested, "Ten-minute timeout or notice count.");
                    SourceBox.SelectedIndex = 0; MicBox.SelectedIndex = 0; SetMicrophoneRequested(true);
                    StartModeBox.SelectedIndex = 1; ScheduleIn15Button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    await ArmScheduleAsync();
                    scheduleInventoryOverride = _ => new([sources[0].Root], devices, []);
                    await CheckScheduleAsync(startNow: true);
                    Need(sleepCalls.SequenceEqual(new uint[] { 0x80000001, 0x80000000, 0x80000001, 0x80000000, 0x80000001, 0x80000000 }), "Sleep request survived expiry or start.");
                    Need(checkedOptions is { Mode: SourceMode.ProcessTree, MicrophoneEnabled: false, MicrophoneDeviceId: null } &&
                        checkedOptions.ProcessSource?.Root == sources[0].Root && scheduledRemoteOnly && host is null &&
                        !microphoneEnabled && reservation is null && StartButton.IsVisible, "Start now bypassed ordinary preflight or replaced mic.");
                    Need(checkedOptions?.Title == SessionDefaults.Title(clock), "A default title did not take the actual start time: " + checkedOptions?.Title);
                    Need(confirmedAutoStop == new RecordingAutoStopOptions(true, 5) && AutoStopForCurrentSelection() == new RecordingAutoStopOptions(false, 5),
                        "The scheduled start did not use the five-minute auto-end, or the immediate setting did not come back after it.");

                    SourceBox.SelectedItem = SourceBox.Items.Cast<ProcessSource>().Single(item => item.Root == sources[0].Root);
                    StartModeBox.SelectedIndex = 1;
                    ScheduleIn15Button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    await ArmScheduleAsync();
                    scheduleInventoryOverride = _ => throw new IOException("synthetic temporarily unavailable device service");
                    await CheckScheduleAsync();
                    Need(reservation is not null && !ScheduleSourceCheck.IsVisible, "An inventory outage silently consumed the reservation.");
                    clock = reservation!.Due;
                    checkedOptions = null; scheduleInventoryOverride = _ => new([sources[0].Root], devices, [], StorageReady: false);
                    await CheckScheduleAsync();
                    Need(reservation is null && checkedOptions is null && notices.Last().Contains("保存位置不可用"),
                        "Unavailable storage allowed a scheduled start or silently changed the save location.");
                }
                finally
                {
                    recordingPreflight = preflight; scheduleNow = () => DateTimeOffset.Now;
                    scheduleSleep = null; scheduleNoticeOverride = null; scheduleInventoryOverride = null; scheduledRemoteOnly = false;
                    DismissRecordingHints(null);
                }
                ShowSources(MergeSources(sources, applications), keepSelection: false);
                UpdateControls();
            }
            useDarkTheme = false; ApplyVisualTheme();

            // Red hints: they float over the list without moving anything, stay on a click in empty space or on the flagged
            // field, and leave when another control is used. The same rule holds for the microphone and the source.
            void Press(UIElement target) => target.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left) { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseDownEvent });
            Point Place(FrameworkElement element) => element.TranslatePoint(new Point(), RootGrid);
            SourceBox.SelectedIndex = 0; await RenderAsync();
            var before = new FrameworkElement[] { ModeBox, SourceSearchBox, SourceBox, MicBox, AutoStopCheckBox, TitleBox }.Select(Place).ToArray();
            MicBox.SelectedIndex = -1; SetMicrophoneRequested(false); ShowMissingMicrophone(); await RenderAsync();
            Need(HasValidationIssue(MicBox) && RecordingValidationText.IsVisible && RecordingValidationPanel.IsVisible, "The missing-microphone hint was not shown.");
            Need(new FrameworkElement[] { ModeBox, SourceSearchBox, SourceBox, MicBox, AutoStopCheckBox, TitleBox }.Select(Place).SequenceEqual(before), "Showing a hint moved the controls of the card.");
            Rect hintBox = RecordingValidationPanel.TransformToAncestor(RootGrid).TransformBounds(new Rect(RecordingValidationPanel.RenderSize));
            Rect listBox = SourceBox.TransformToAncestor(RootGrid).TransformBounds(new Rect(SourceBox.RenderSize));
            Need(hintBox.Height > 20 && hintBox.Top >= listBox.Top && hintBox.Bottom <= listBox.Bottom + 1 && !RecordingValidationPanel.IsHitTestVisible,
                "The hint is not a click-through overlay inside the source list area.");
            Save("32-record-hint-light.png");
            Press(RecordingStateCard); Press(SelectionPanel); Press(MicBox);
            Need(HasValidationIssue(MicBox) && RecordingValidationText.IsVisible, "A click in empty space, or on the flagged field itself, removed the hint.");
            Press(TitleBox);
            Need(!HasValidationIssue(MicBox) && !RecordingValidationText.IsVisible && !microphoneRequested && MicBox.SelectedIndex == -1,
                "Using another control left the missing-microphone hint on screen, or changed the microphone.");
            SourceBox.SelectedIndex = -1; string missingSource = UiText.T("请选择本次录音的进程声音来源。");
            SetValidationIssue(SourceBox, missingSource); ShowRecordingValidation(missingSource); await RenderAsync();
            Press(RecordingStateCard); Press((UIElement)SourceBox.ItemContainerGenerator.ContainerFromIndex(1));
            Need(HasValidationIssue(SourceBox) && RecordingValidationText.IsVisible, "A click in empty space, or inside the flagged source list, removed the source hint.");
            Press(SettingsNavigationButton);
            Need(!HasValidationIssue(SourceBox) && !RecordingValidationText.IsVisible && SourceBox.SelectedIndex == -1, "Going to another page left the source hint on screen.");
            SetValidationIssue(SourceBox, missingSource); ShowRecordingValidation(missingSource);
            MicBox.SelectedIndex = 0;
            Need(!HasValidationIssue(SourceBox) && !RecordingValidationText.IsVisible, "Choosing in another field by keyboard left the source hint on screen.");

            // Search drop-down: every running application, including the ones already listed; picking one selects it, adding it when needed.
            SourceBox.SelectedIndex = -1; await ShowSourceApplicationsAsync(evenWhenEmpty: true); await RenderAsync();
            Need(SourceAppsPopup.IsOpen && SourceAppsBox.Items.Cast<ApplicationCandidate>().Select(item => item.Root.Name).SequenceEqual(["ms-teams", "chrome", "notepad", "obs64", "PotPlayerMini64"]),
                "The drop-down does not offer every running application, browsers and meeting clients included.");
            await SaveElementAsync("27-source-apps-dropdown-light.png", (FrameworkElement)SourceAppsPopup.Child);
            PickSourceApplication(applications[1]); await RenderAsync();
            Need(SourceBox.Items.Count == 5 && pinnedSources.Count == 0 && SourceBox.SelectedItem is ProcessSource { EndpointName: "耳机 (Synthetic Link)" } listedChrome && listedChrome.Root.ProcessId == 6120,
                "Picking an application that is already listed did not simply select its row.");
            SourceBox.SelectedIndex = -1;
            SourceAppsPopup.IsOpen = false;
            SourceSearchBox.Text = "obs"; await Task.Delay(60, token); await RenderAsync();
            Need(SourceAppsPopup.IsOpen && SourceAppsBox.Items.Count == 1 && SourceBox.Items.Count == 0 && !SourceEmptyText.IsVisible,
                "Searching did not offer the matching running application, or the list claimed there was no match while offering one.");
            var obs = (ApplicationCandidate)SourceAppsBox.Items[0];
            PickSourceApplication(obs); await RenderAsync();
            Need(!SourceAppsPopup.IsOpen && SourceSearchBox.Text.Length == 0 && SourceBox.Items.Count == 6 && pinnedSources.Count == 1 &&
                SourceBox.SelectedItem is ProcessSource { EndpointName: "" } picked && picked.Root == obs.Root && picked.AudioProcess == obs.Root,
                "Picking an application from the drop-down did not add and select its process tree.");
            Save("28-record-picked-app-light.png");
            // A later refresh keeps the pick; once the application has an audio session, the same tree is listed through it, once.
            ShowSources(MergeSources(sources, applications), keepSelection: true);
            Need(SourceBox.SelectedItem is ProcessSource kept && kept.Root == obs.Root && SourceBox.Items.Count == 6, "Refreshing the list dropped the picked application.");
            var sounding = sources.Append(new ProcessSource(obs.Root, obs.Root, "synthetic-speaker", "扬声器 (Synthetic Audio)", "AudioSessionStateActive", "obs64 · PID 41544")).ToArray();
            ShowSources(MergeSources(sounding, applications), keepSelection: true);
            Need(SourceBox.SelectedItem is ProcessSource { EndpointName: "扬声器 (Synthetic Audio)" } heard && heard.Root == obs.Root &&
                SourceBox.Items.Cast<ProcessSource>().Count(source => source.Root == obs.Root) == 1,
                "The picked application was listed twice, or lost its selection, once it had an audio session.");
            pinnedSources.Clear(); ShowSources(MergeSources(sources, applications), keepSelection: false); SourceBox.SelectedIndex = 0; UpdateControls();

            // Digits are tabular: the clock and the toolbar capsule keep their width whatever the time is.
            double ClockWidth(string digits)
            { RecordingTimerMain.Text = digits; RecordingTimerFraction.Text = "." + digits[..2]; RecordingTimerText.UpdateLayout(); return RecordingTimerText.ActualWidth; }
            double CapsuleWidth(string digits) { SessionStateText.Text = "正在录音 · " + digits; SessionStateText.UpdateLayout(); return SessionStateText.ActualWidth; }
            Need(Math.Abs(ClockWidth("11:11:11") - ClockWidth("00:00:00")) < 0.01 && Math.Abs(ClockWidth("47:47:47") - ClockWidth("88:88:88")) < 0.01 &&
                Math.Abs(CapsuleWidth("11:11:11") - CapsuleWidth("00:00:00")) < 0.01, "Changing digits change the width of the clock or the toolbar capsule.");
            UpdateControls();

            // Display clock between two host reports: it advances, at most 400 ms, never backwards, and shows the host's value when paused.
            interpolateRecordingClock = true; state = SessionState.Recording; elapsedUs = 5_000_000; UpdateControls();
            await Task.Delay(150, token); RefreshRecordingClock();
            long advanced = clockShownUs;
            Need(clockFollowsFrames && advanced is > 5_000_000 and <= 5_400_000 && RecordingTimerDisplay.StartsWith("00:00:05.", StringComparison.Ordinal) &&
                RecordingTimerDisplay != "00:00:05.00", "The clock did not advance between two host reports.");
            await Task.Delay(600, token); RefreshRecordingClock();
            Need(clockShownUs == 5_400_000 && RecordingTimerDisplay == "00:00:05.40", "The clock ran more than 400 ms past the last host report.");
            elapsedUs = 5_200_000; RefreshRecordingClock();
            Need(clockShownUs is >= 5_400_000 and <= 5_600_000, "A host report older than the display moved the running clock backwards.");
            state = SessionState.Paused; pausedRecordingElapsedUs = elapsedUs = 5_210_000; UpdateControls();
            Need(!clockFollowsFrames && RecordingTimerDisplay == "00:00:05.21" && SessionStateText.Text.EndsWith("00:00:05", StringComparison.Ordinal),
                "A paused clock does not show the host's boundary, or the toolbar capsule does not show whole seconds.");
            // Cadence of the running clock under health reports five times a second, as the host sends them.
            pausedRecordingElapsedUs = null; state = SessionState.Recording; elapsedUs = 0; UpdateControls();
            var cadenceClock = System.Diagnostics.Stopwatch.StartNew();
            var frames = new List<(double At, long Shown)>();
            EventHandler onFrame = (_, _) => frames.Add((cadenceClock.Elapsed.TotalMilliseconds, clockShownUs));
            var reports = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(200) };
            double reportCost = 0; int reportCount = 0;
            reports.Tick += (_, _) =>
            {
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                HandleHostEvent(new(1, "synthetic-clock", "health", "health", Health: new(
                    60_000_000 + (long)cadenceClock.Elapsed.TotalMicroseconds, false, false, 0.3f, 0, 1_000, 0, "已观察到声音", "关闭 · 不采集", 0, 1_000_000_000)));
                reportCost += System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds; reportCount++;
            };
            System.Windows.Media.CompositionTarget.Rendering += onFrame; reports.Start();
            await Task.Delay(3200, token);
            reports.Stop(); System.Windows.Media.CompositionTarget.Rendering -= onFrame;
            var moving = frames.Where(frame => frame.Shown > 60_000_000).ToArray();
            var gaps = moving.Zip(moving.Skip(1), (a, b) => b.At - a.At).ToArray();
            var steps = moving.Zip(moving.Skip(1), (a, b) => (b.Shown - a.Shown) / 1000d).ToArray();
            clockCadence = new
            {
                Frames = moving.Length, AverageFrameMs = Math.Round(gaps.DefaultIfEmpty().Average(), 1), LongestFrameMs = Math.Round(gaps.DefaultIfEmpty().Max(), 1),
                FramesOver50Ms = gaps.Count(gap => gap > 50), FramesWithoutAdvance = steps.Count(step => step <= 0),
                LargestStepMs = Math.Round(steps.DefaultIfEmpty().Max(), 1), AverageReportHandlingMs = Math.Round(reportCost / Math.Max(1, reportCount), 2), Reports = reportCount
            };
            // Smooth means: the shown time moves on nearly every frame, in steps of about one frame.
            Need(moving.Length > 60 && steps.Count(step => step <= 0) <= moving.Length / 5 && steps.DefaultIfEmpty().Max() <= 90,
                $"The running clock does not advance frame by frame: {moving.Length} frames, {steps.Count(step => step <= 0)} without advance, largest step {steps.DefaultIfEmpty().Max():F1} ms.");
            interpolateRecordingClock = false; pausedRecordingElapsedUs = null; state = SessionState.Idle; elapsedUs = 0; UpdateControls();

            // Meter lines say what the state is; attention-worthy notes stay, the rest is left to warnings and the log.
            Need(MeterStatus("超过2秒无音频包 · 不等于静音") == "超过 2 秒没有收到音频" && MeterStatus("已观察到声音 · 设备位置异常，完整性降级") == "有声音 · 设备时钟异常" &&
                MeterStatus("已观察到声音 · API QPC计时，设备计数不可用") == "有声音" && MeterStatus("收到有效包 · 尚未观察到声音") == "暂无声音" &&
                MeterStatus("合成的采集故障") == "合成的采集故障", "Host states are not shown in plain words, or a fault text was altered.");

            // Display-only recording states: the fields are set directly and no session exists.
            BeginRecordingProcessing(Path.Combine(dataRoot, "synthetic-not-recorded"), "项目周会");
            state = SessionState.Recording; microphoneEnabled = true; fixedMicrophoneName = microphone.Name; elapsedUs = 1_457_000_000;
            RemoteHealth.Text = UiText.F($"{MeterStatus("已观察到声音")} · {69_936_000:N0} 帧"); MicHealth.Text = UiText.F($"{MeterStatus("收到有效包 · 尚未观察到声音")} · {69_936_000:N0} 帧");
            UpdateControls(); SetLevelMeterTargets(.55, .12);
            for (int frame = 0; frame < 24; frame++) await RenderAsync();
            SetLevelMeterTargets(.08, .03);
            for (int frame = 0; frame < 6; frame++) await RenderAsync();
            Save("04-record-live-light.png");
            var liveHealth = new RecordingHealth(elapsedUs, false, true, 0, .1f, 100, 100,
                "收到有效包 · 尚未观察到声音", "已观察到声音", 0, 1000000);
            view.MeetingText.Text = "untouched by meter update";
            HandleHostEvent(new(1, "", "", "health", Health: liveHealth));
            Need(view.MeetingText.Text == "untouched by meter update" && RemoteHealth.Text.Contains("100"),
                "A meter report refreshed the unrelated transcription workspace.");
            HandleHostEvent(new(1, "", "", "health", Health: liveHealth with { RemoteFaulted = true }));
            Need(RecorderStateText.Text == "录音中 · 来源故障" && RemoteHealth.Text == "远端来源故障", "A remote fault was hidden.");
            await RenderAsync(); Save("44-remote-source-fault.png");
            HandleHostEvent(new(1, "", "", "health", Health: liveHealth with { MicrophoneFaulted = true }));
            Need(MicHealth.Text == "麦克风来源故障" && SessionStateText.Text.Contains("来源故障"), "A microphone fault was hidden.");
            await RenderAsync(); Save("45-microphone-source-fault.png");
            HandleHostEvent(new(1, "", "", "health", Health: liveHealth));
            bool Defensive() => M3dVisualChildren<System.Windows.Controls.TextBlock>(RecordingStateCard).Concat(M3dVisualChildren<System.Windows.Controls.TextBlock>(RecordingSourceCard))
                .Where(text => text.IsVisible).Any(text => text.Text.Contains("不采集") || text.Text.Contains("不等于") || text.Text.Contains("不代表") || text.Text.Contains("不保存"));
            Need(RecordingTimerDisplay == "00:24:17.00" && !Defensive(), "The live recording page still shows wording about what a state does not do.");
            // Pause/resume and bookmark have one width; discard is offered apart from them and does nothing without confirmation.
            foreach (var (width, height) in new[] { (1280d, 720d), (MinWidth, MinHeight) })
            {
                Width = width; Height = height; await RenderAsync();
                Need(Math.Abs(PauseButton.ActualWidth - BookmarkButton.ActualWidth) < 0.6 && StopButton.ActualWidth > PauseButton.ActualWidth &&
                    DiscardRecordingButton.IsVisible && DiscardRecordingButton.IsEnabled, $"Live controls are uneven or discard is missing at {width}x{height}: pause {PauseButton.ActualWidth:F1}, bookmark {BookmarkButton.ActualWidth:F1}, stop {StopButton.ActualWidth:F1}, discard visible {DiscardRecordingButton.IsVisible} enabled {DiscardRecordingButton.IsEnabled}.");
            }
            Width = 1280; Height = 720; await RenderAsync();
            discardConfirmationOverride = () => false; DiscardRecording_Click(DiscardRecordingButton, new RoutedEventArgs());
            Need(state == SessionState.Recording && !discardRecordingRequested, "Declining the discard question still stopped or flagged the recording.");
            discardConfirmationOverride = null;
            state = SessionState.Paused; UpdateControls(); ShowPausedCaptureHealth(); await RenderAsync(); Save("05-record-paused-light.png");
            Need(RecorderStateText.Text == "已暂停" && RemoteHealth.Text == "已暂停" && MicStateText.Text == "已暂停" && !Defensive(),
                "The paused recording page still shows wording about what a state does not do.");
            state = SessionState.Recording; UpdateControls();

            // Library pages on a synthetic meeting while the display-only recording state is still shown.
            string directory = Path.Combine(RecordingsRoot, "synthetic-visual-meeting");
            WriteCloseFixture(directory);
            // A title longer than the list and the header can show, plus notes, exercise wrapping, trimming and the notes field.
            const string longTitle = "2026 年第四季度华东区重点客户需求梳理与交付排期联合评审会（含供应链专题与验收安排）";
            const string notes = "参会：产品、研发、测试、财务。\n结论：验收窗口定在周三到周五；报表导出格式待财务确认。";
            File.WriteAllText(Path.Combine(directory, "filing.json"), JsonSerializer.Serialize(new { title = longTitle, project = "项目 A", notes }));
            await Task.Run(() => M2ExportService.RenderMeeting(directory, encoder: null), token);
            var cues = new[]
            {
                new TranscriptSegment("c1", 120, 400, null, "unknown", "我们先过一下上周的行动项，再看这周的排期。", "approximate"),
                new TranscriptSegment("c2", 420, 700, null, "unknown", "数据接口上周五已经联调完成，目前没有遗留问题。", "approximate"),
                new TranscriptSegment("c3", 720, 980, null, "unknown", "测试环境什么时候可以给到业务方验收？", "approximate"),
                new TranscriptSegment("c4", null, null, null, "unknown", "预计周三上午，前提是今晚的回归测试全部通过。", "untimed"),
                new TranscriptSegment("c5", 1200, 1400, null, "unknown", "好的，那验收窗口先定在周三到周五。", "approximate"),
                new TranscriptSegment("c6", 1420, 1600, null, "unknown", "另外，报表导出的格式需要和财务再确认一次。", "approximate"),
                new TranscriptSegment("c7", 1620, 1800, null, "unknown", "这个我来跟进，明天中午前给大家同步结论。", "approximate"),
                new TranscriptSegment("c8", null, null, null, "unknown", "下次例会时间不变，还是周四上午九点半。", "untimed"),
                new TranscriptSegment("c9", 1820, 1990, null, "unknown", "如果验收中发现问题，请直接在群里提出来。", "approximate")
            };
            string file = Path.Combine(evidence, "synthetic-cues.json");
            File.WriteAllText(file, JsonSerializer.Serialize(new { schemaVersion = 1, isSynthetic = true,
                meetingId = Path.GetFileName(directory), revisionId = "fixture", parentRevisionId = (string?)null,
                provider = "Synthetic", inputExportId = (string?)null, segments = cues },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            var revision = TranscriptService.Import(new(directory, Path.GetFileName(directory), 2000, file, "Synthetic", IsSynthetic: true), token);
            state = SessionState.Idle; microphoneEnabled = false; fixedMicrophoneName = null; elapsedUs = 0; UpdateControls();
            var rows = new[]
            {
                new RecordingDirectory(directory, longTitle, DateTimeOffset.Now.AddHours(-3), false, "项目 A", 4_360_000),
                new RecordingDirectory(Path.Combine(RecordingsRoot, "synthetic-row-2"), "客户访谈：需求梳理", DateTimeOffset.Now.AddHours(-5), false, "客户", 3_738_000),
                new RecordingDirectory(Path.Combine(RecordingsRoot, "synthetic-row-3"), "季度复盘会", DateTimeOffset.Now.AddDays(-1), false, "管理", 3_483_000),
                new RecordingDirectory(Path.Combine(RecordingsRoot, "synthetic-row-4"), "2026-11-23 14-00-05", DateTimeOffset.Now.AddDays(-2), false, "未分类", 1_907_000),
                new RecordingDirectory(Path.Combine(RecordingsRoot, "synthetic-row-5"), "外部访谈录音", DateTimeOffset.Now.AddDays(-6), true, "客户", 5_710_000),
                new RecordingDirectory(Path.Combine(RecordingsRoot, "synthetic-row-6"), "需求评审", DateTimeOffset.Now.AddDays(-7), false, "项目 B", 3_156_000, "incomplete")
            };
            rows[1].IsRecognizing = true;
            RecoveryBox.ItemsSource = rows; libraryRead = true; MeetingCountText.Text = UiText.F($"{rows.Length} 场会议");
            NavigateTo(1); UpdateControls(); await RenderAsync(); Save("19-library-no-selection-light.png");
            synchronizingMeetingSelection = true;
            try { RecoveryBox.SelectedIndex = 0; } finally { synchronizingMeetingSelection = false; }
            SelectMeeting(directory); await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
            NavigateTo(3); view.WorkspaceTabs.SelectedIndex = 1; await transcriptWork.WaitAsync(token);
            await LoadTranscriptVersionsAsync(revision.RevisionId);
            view.SegmentsBox.SelectedIndex = 3; await RenderAsync(); Save("06-review-light.png");
            Need(SelectedMeetingText.Text.StartsWith(longTitle, StringComparison.Ordinal) && SelectedMeetingText.ActualWidth > 0 &&
                SelectedMeetingText.TranslatePoint(new Point(SelectedMeetingText.ActualWidth, 0), MeetingHeaderBar).X <= MeetingNavBox.TranslatePoint(new Point(), MeetingHeaderBar).X,
                "A long meeting title is missing from the header or runs under the page switch.");

            // Undo for the selected subtitle: an unsaved edit enables it, using it restores the saved text and times.
            string savedText = view.EditBox.Text, savedStart = view.StartTimestampBox.Text;
            Need(!view.RevertSegmentButton.IsEnabled, "Undo is enabled although the selected subtitle has no unsaved edit.");
            view.EditBox.Text = savedText + "（临时修改）"; await RenderAsync();
            Need(view.RevertSegmentButton.IsEnabled && CurrentTranscriptDraft?.ChangedSegmentCount == 1, "An unsaved subtitle edit did not enable undo.");
            Save("20-review-edited-light.png");
            RevertSelectedTranscriptSegment(); await RenderAsync();
            Need(view.EditBox.Text == savedText && view.StartTimestampBox.Text == savedStart && !view.RevertSegmentButton.IsEnabled &&
                CurrentTranscriptDraft?.HasChanges == false, "Undo did not restore the saved subtitle or left a draft behind.");
            Width = MinWidth; Height = MinHeight; await RenderAsync(); Save("07-review-minimum.png");
            Width = 1280; Height = 720;
            useDarkTheme = true; ApplyVisualTheme(); await RenderAsync(); Save("08-review-dark.png");
            useDarkTheme = false; ApplyVisualTheme();
            view.WorkspaceTabs.SelectedIndex = 0; await RenderAsync(); Save("09-recognize-import-light.png");
            NavigateTo(2); await RenderAsync(); Save("10-export-light.png");
            SplitExportBox.IsChecked = true; await RenderAsync(); Save("11-export-split-light.png");
            SplitExportBox.IsChecked = false;
            NavigateTo(1); await RenderAsync(); Save("12-info-log-light.png");
            Need(FiledTitleBox.Text == longTitle && FiledNotesBox.Text == notes && FiledNotesBox.IsVisible &&
                FiledTitleBox.ActualWidth > FiledProjectBox.ActualWidth * 1.5, "The title does not own a full row, or the saved notes were not shown.");
            NavigateTo(5); await RenderAsync(); Save("13-replay-list-light.png");
            // The play mark's centre of mass sits on the centre of its round button.
            var playMark = (System.Windows.Shapes.Path)PlaybackButton.Content;
            Rect markBox = playMark.TransformToAncestor(PlaybackButton).TransformBounds(new Rect(playMark.RenderSize));
            Rect drawn = playMark.RenderedGeometry.Bounds;
            double massCentre = markBox.Left + drawn.Left + drawn.Width / 3;
            Need(Math.Abs(massCentre - PlaybackButton.ActualWidth / 2) <= 0.8, $"The play triangle is off centre: {massCentre:F2} in a {PlaybackButton.ActualWidth:F0} wide button.");
            NavigateTo(4); await RenderAsync(); Save("14-settings-light.png");
            useDarkTheme = true; ApplyVisualTheme(); await RenderAsync(); Save("15-settings-dark.png");

            // The recording capsule must stay visible on the library while a session is shown as live.
            useDarkTheme = false; ApplyVisualTheme();
            state = SessionState.Recording; elapsedUs = 1_457_000_000; view.WorkspaceTabs.SelectedIndex = 1; NavigateTo(3);
            UpdateControls(); await RenderAsync(); Save("16-library-while-recording-light.png");
            Need(SessionStatePill.IsVisible && RecordingLine.IsVisible && !PlaybackButton.IsEnabled,
                "The recording capsule is missing on the library page, or playback is enabled while recording.");
            Need(host is null && player.Source is null && !transcriptBusy, "Visual shots started capture, playback or inference.");

            // Going to the recording page closes the open meeting; coming back without recording reopens it on the same page.
            state = SessionState.Idle; elapsedUs = 0; UpdateControls();
            NavigateTo(2); int pageBefore = MeetingTabs.SelectedIndex;
            Navigate_Click(RecordNavigationButton, new RoutedEventArgs());
            Need(selectedMeetingDirectory is null && MainTabs.SelectedIndex == 0, "The recording page kept a saved meeting open.");
            LibraryNavigation_Click(LibraryNavigationButton, new RoutedEventArgs());
            await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token); await RenderAsync();
            Need(string.Equals(selectedMeetingDirectory, directory, StringComparison.OrdinalIgnoreCase) && MainTabs.SelectedIndex == 1 &&
                MeetingTabs.SelectedIndex == pageBefore && !MeetingEmptyState.IsVisible && ReferenceEquals((RecoveryBox.SelectedItem as RecordingDirectory)?.Path, rows[0].Path),
                "Returning to the library did not reopen the meeting that was open before the recording page.");

            // Notes are saved with the title into filing.json and read back; title and project are unchanged.
            NavigateTo(1); FiledNotesBox.Text = notes + "\n补充：周四复核。  ";
            Need(FileMeetingButton.IsEnabled, "Meeting information cannot be saved for the selected idle meeting.");
            FileMeeting_Click(FileMeetingButton, new RoutedEventArgs()); await startupLibraryWork;
            var filed = ReadFiling(directory);
            Need(filed.Title == longTitle && filed.Project == "项目 A" && filed.Notes == notes + "\n补充：周四复核。" && FiledNotesBox.Text == filed.Notes,
                "Saving meeting information lost the notes or changed the title: " + RecoveryStatus.Text);

            // Check box: clicking it must not leave a focus look behind; only keyboard navigation shows the ring.
            NavigateTo(0); AutoStopCheckBox.IsChecked = true; Ui.SetKeyboardMode(this, false); await RenderAsync();
            var mark = (FrameworkElement)AutoStopCheckBox.Template.FindName("Mark", AutoStopCheckBox);
            var ring = (FrameworkElement)AutoStopCheckBox.Template.FindName("FocusRing", AutoStopCheckBox);
            Rect MarkBounds() => mark.TransformToAncestor(AutoStopCheckBox).TransformBounds(new Rect(mark.RenderSize));
            Rect markBefore = MarkBounds();
            Activate(); AutoStopCheckBox.Focus(); System.Windows.Input.Keyboard.Focus(AutoStopCheckBox);
            await RenderAsync(); Save("21-record-checkbox-after-click-light.png");
            checkBoxHadKeyboardFocus = AutoStopCheckBox.IsKeyboardFocused;
            Need(mark.IsVisible && MarkBounds() == markBefore && !ring.IsVisible, "Focusing the check box by mouse moved its mark or drew a focus ring.");
            Ui.SetKeyboardMode(this, true); await RenderAsync(); Save("22-record-checkbox-keyboard-focus-light.png");
            Need(MarkBounds() == markBefore && ring.IsVisible == AutoStopCheckBox.IsKeyboardFocused, "Keyboard focus moved the check mark or its ring does not follow keyboard focus.");
            Ui.SetKeyboardMode(this, false); AutoStopCheckBox.IsChecked = false;

            // Alerts in the app's own style; previews only, nothing is deleted or closed.
            await SaveDialogAsync("23-dialog-delete-light.png", AppDialog.Preview(this, UiText.F($"删除会议“{"项目周会"}”？\n").TrimEnd('\n').Split('\n')[0],
                "会议、录音与转写将移到数据目录内的 DeletedMeetings，可从该目录恢复。", UiText.T("删除"), UiText.T("取消"), destructive: true));
            await SaveDialogAsync("24-dialog-notice-light.png", AppDialog.Preview(this, UiText.T("当前字幕版本没有发现时间戳错误。"), null, UiText.T("好"), null, destructive: false));
            await SaveDialogAsync("46-recovery-before-mix.png", AppDialog.Preview(this, UiText.T("录音尚未完成保存"),
                UiText.T(RecoveryMixNotice), UiText.T("创建恢复副本"), UiText.T("返回"), false));
            await SaveDialogAsync("49-start-failure.png", AppDialog.Preview(this, UiText.T("请检查来源、设备和保存位置后重试。"),
                null, UiText.T("好"), null, false));
            await SaveDialogAsync("48-close-background-jobs.png", AppDialog.Preview(this, UiText.T("后台任务仍在运行"),
                UiText.T("关闭窗口会取消以下任务。") + "\n" + UiText.T("本地识别") + "\n" + UiText.T("混音"),
                UiText.T("取消任务并关闭"), UiText.T("返回"), false, confirmIsDefault: false));
            useDarkTheme = true; ApplyVisualTheme();
            await SaveDialogAsync("25-dialog-unsaved-dark.png", AppDialog.Preview(this, UiText.F($"还有 {2} 个字幕版本的修改未保存"), UiText.T("关闭后这些修改会丢失。"),
                UiText.T("放弃并关闭"), UiText.T("返回"), destructive: true));
            useDarkTheme = false; ApplyVisualTheme();
            // Filter sheet and meeting menu in the app's own style; previews only.
            await SaveDialogAsync("29-library-filter-light.png", new LibraryFilterWindow(new(), ["项目 A", "客户"]) { Owner = this });
            useDarkTheme = true; ApplyVisualTheme();
            await SaveDialogAsync("30-library-filter-dark.png", new LibraryFilterWindow(new(Project: "客户", MinDurationMs: 1_800_000, MaxDurationMs: 5_400_000), ["项目 A", "客户"]) { Owner = this });
            useDarkTheme = false; ApplyVisualTheme();
            NavigateTo(1); await RenderAsync();
            var menuRow = (System.Windows.Controls.ListBoxItem)RecoveryBox.ItemContainerGenerator.ContainerFromItem(RecoveryBox.Items.Cast<RecordingDirectory>().First());
            var menuAnchor = M3dVisualChildren<System.Windows.Controls.Button>(menuRow).Last();
            MeetingMenu_Click(menuAnchor, new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); await RenderAsync(); await Task.Delay(120, token); await RenderAsync();
            await SaveElementAsync("31-meeting-menu-light.png", menuAnchor.ContextMenu);
            menuAnchor.ContextMenu.IsOpen = false;

            // Discarding a saved recording deletes it for good, leaves the other meetings alone and returns to the idle state.
            string discardedMeeting = Path.Combine(RecordingsRoot, "synthetic-discarded-meeting");
            WriteCloseFixture(discardedMeeting);
            string keptFile = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).First(); long keptLength = new FileInfo(keptFile).Length;
            state = SessionState.Saved; elapsedUs = 2_000_000;
            Need(await DiscardSavedRecordingAsync(discardedMeeting) && !Directory.Exists(discardedMeeting) && state == SessionState.Idle && elapsedUs == 0 &&
                !Directory.EnumerateFileSystemEntries(dataRoot, "synthetic-discarded-meeting", SearchOption.AllDirectories).Any() &&
                Directory.Exists(directory) && new FileInfo(keptFile).Length == keptLength,
                "A discarded recording was not deleted completely, another meeting was touched, or a saved state was left behind: " + StatusBox.Text);
            UpdateControls();

            // Importing in the library must leave an armed recorder silent. Begin with an explicitly
            // enabled fake microphone preview and hold its release acknowledgement across the arm click.
            ClearMeetingForNewRecording(); NavigateTo(0);
            var fakePreviews = new List<M3hFakeLevelPreview>();
            levelPreviewFactory = (selection, changed) =>
            {
                var owner = new M3hFakeLevelPreview(selection, changed, () => { });
                fakePreviews.Add(owner); return owner;
            };
            ModeBox.SelectedIndex = 1; EndpointBox.SelectedItem = devices[0];
            MicBox.SelectedItem = microphone; SetMicrophoneRequested(true);
            levelPreviewNativeEnabled = true; UpdateControls(); await levelPreviewTransition.WaitAsync(token);
            var fakePreview = fakePreviews.Single();
            Need(fakePreview.Selection.MicrophoneDeviceId == microphone.Id, "Missing synthetic preview positive control.");
            fakePreview.BlockRelease(); StartModeBox.SelectedIndex = 1;
            ScheduleIn15Button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var arming = ArmScheduleAsync();
            await fakePreview.ReleaseEntered.Task.WaitAsync(token);
            Need(!arming.IsCompleted && reservation is null && host is null, "Published reservation before preview release.");
            fakePreview.AllowRelease(); await arming.WaitAsync(token);
            Need(fakePreview.Released && levelPreview is null && reservation is not null && DesiredLevelPreview() is null,
                "Waiting reservation retained an audio owner.");
            NavigateTo(1); await transcriptWork.WaitAsync(token);
            string dropFolder = Path.Combine(evidence, "drop-inputs"); Directory.CreateDirectory(dropFolder);
            string wave = Path.Combine(dropFolder, "one.WAV"), mp3 = Path.Combine(dropFolder, "two.mp3"), m4a = Path.Combine(dropFolder, "three.m4a");
            string rejected = Path.Combine(dropFolder, "notes.txt");
            await Task.Run(() =>
            {
                WritePlaybackFixture(wave, 96000, rf64: false);
                new MediaFoundationMp3Encoder().Encode(wave, mp3, token);
                new MediaFoundationM4aEncoder().Encode(wave, m4a, token);
            }, token);
            File.WriteAllText(rejected, "synthetic unsupported input");
            var dropFiles = new[] { wave, rejected, mp3, m4a };
            var dropHashes = dropFiles.Select(CloseFixtureHash).ToArray();
            var fileDrop = new DataObject(DataFormats.FileDrop, dropFiles);
            Need(MeetingEmptyState.IsVisible && MeetingEmptyState.AllowDrop && LibraryDropArea.AllowDrop &&
                ShowLibraryDrop(fileDrop, DragDropEffects.Copy) && LibraryDropOutline.IsVisible, "Empty library is not a file drop target.");
            await RenderAsync(); Save("37-library-drop-empty.png");
            LibraryDropOutline.Visibility = Visibility.Collapsed;
            string? rejectedMessage = null;
            importNoticeOverride = message => rejectedMessage = message;
            try
            {
                ImportDroppedAudio(fileDrop);
                Need(!ImportAudioButton.IsEnabled && !DataRootButton.IsEnabled, "Concurrent import or root change during a batch.");
                await backgroundWork.WaitAsync(token);
                var imported = Directory.GetDirectories(RecordingsRoot, "import-*").Select(path => AudioImportService.Load(path, token)).ToArray();
                Need(imported.Length == 3 && imported.Select(item => item.OriginalSha256).ToHashSet().SetEquals(new[] { dropHashes[0], dropHashes[2], dropHashes[3] }) &&
                    dropFiles.Select(CloseFixtureHash).SequenceEqual(dropHashes) && rejectedMessage?.Contains("notes.txt") == true &&
                    imported.Single(item => item.MeetingDirectory == selectedMeetingDirectory).OriginalSha256 == dropHashes[3],
                    "Dropped files were skipped, reordered, changed, or an unsupported input was accepted.");
                Need(imported.Select(item => ReadFiling(item.MeetingDirectory).Title).ToHashSet().SetEquals(new[] { "one", "two", "three" }),
                    "Imported meetings are not named after their files.");
                Need(!ShowLibraryDrop(new DataObject(DataFormats.Text, "text"), DragDropEffects.Copy), "Text treated as a file.");
                Need(reservation is not null && fakePreviews.Count == 1 && levelPreview is null && !microphoneEnabled && host is null,
                    "Importing into an armed library started audio or consumed the reservation.");
                levelPreviewNativeEnabled = false; EndSchedule(edit: false);
                state = SessionState.Recording; UpdateControls();
                Need(!ShowLibraryDrop(fileDrop, DragDropEffects.Copy), "Recording accepted another import.");
                state = SessionState.Idle; UpdateControls();
                await RenderAsync(); Save("38-library-drop-imported.png");
            }
            finally { levelPreviewNativeEnabled = false; importNoticeOverride = null; }
            await transcriptWork.WaitAsync(token);
            var previousFilter = RecoveryBox.Items.Filter;
            using (var attempt = new CancellationTokenSource())
            {
                recognitionCancellation = attempt;
                try
                {
                    SetRecognitionMeeting(directory); NavigateTo(4);
                    RecoveryBox.Items.Filter = item => ((RecordingDirectory)item).Path != directory;
                    using var progress = CreateRecognitionDisplay(directory, attempt.Token);
                    progress.Report(new(LocalTranscriptionStage.LoadingModel));
                    Need(RecognitionPill.IsVisible && !RecognitionPill.Content.ToString()!.Contains('%'), "Unreported percentage in toolbar.");
                    progress.Report(new(LocalTranscriptionStage.Recognizing, 64));
                    Need(RecognitionPill.Content.ToString() == "识别 64%" && selectedMeetingDirectory != directory,
                        "Background meeting progress followed the selected row.");
                    await RenderAsync(); Save("39-recognition-toolbar.png");
                    Width = MinWidth; Height = MinHeight; state = SessionState.Recording; ChangeLanguage("en", persist: false);
                    await RenderAsync(); Save("41-toolbar-minimum-en.png");
                    Need(RecognitionPill.IsVisible && SessionStatePill.IsVisible && RecognitionPill.Content.ToString()!.Contains("64%") &&
                        RecognitionPill.TranslatePoint(new Point(RecognitionPill.ActualWidth, 0), PageHeader).X <=
                            RecordNavigationButton.TranslatePoint(new Point(), PageHeader).X &&
                        LibraryNavigationButton.TranslatePoint(new Point(LibraryNavigationButton.ActualWidth, 0), PageHeader).X <=
                            SessionStatePill.TranslatePoint(new Point(), PageHeader).X, "Status capsules cover navigation at minimum width.");
                    state = SessionState.Idle; Width = 1280; Height = 720; ChangeLanguage("zh-CN", persist: false);
                    RecognitionPill.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    Need(selectedMeetingDirectory == directory && MainTabs.SelectedIndex == 1 && MeetingTabs.SelectedIndex == 3 &&
                        view.WorkspaceTabs.SelectedIndex == 0, "Toolbar did not open the filtered-out recognition meeting.");
                    progress.Report(new(LocalTranscriptionStage.Saving));
                    Need(RecognitionPill.Content.ToString() == "正在保存文字…" && view.RecognitionProgressBar.IsIndeterminate,
                        "Finalization was reported as measured recognition progress.");
                    attempt.Cancel(); progress.Report(new(LocalTranscriptionStage.Recognizing, 99));
                    Need(RecognitionPill.Content.ToString() == "正在保存文字…", "Cancelled attempt overwrote toolbar status.");
                }
                finally
                {
                    SetRecognitionMeeting(null); recognitionCancellation = null;
                    RecoveryBox.Items.Filter = previousFilter; view.ProgressPanel.Visibility = Visibility.Collapsed; UpdateControls();
                }
                Need(!RecognitionPill.IsVisible, "Finished attempt left a toolbar capsule.");
                // A segmented control keeps one segment chosen. Ctrl+click on the chosen segment clears a plain list's
                // selection, and code that read the choice afterwards used to throw with nothing to catch it.
                foreach (var segmented in new System.Windows.Controls.ListBox[] { ModeBox, AutoStopMinutesBox, StartModeBox, ScheduleDateBox, ExportFormatBox, MeetingNavBox, ThemeBox })
                {
                    int chosen = segmented.SelectedIndex; segmented.UnselectAll();
                    Need(chosen >= 0 && segmented.SelectedIndex == chosen, "A segmented control lost its selection: " + segmented.Name);
                }
                Need(AutoStopForCurrentSelection().SilenceMinutes is 1 or 5 or 10, "The auto-end interval cannot be read.");
            }
            ChangeLanguage("en", persist: false); NavigateTo(4); await RenderAsync(); Save("26-settings-english-light.png");
            Need(InterfaceLanguageBox.SelectedItem is System.Windows.Controls.ComboBoxItem { Tag: "en" }, "The language pop-up does not follow the active language.");
            ChangeLanguage("zh-CN", persist: false);
            return new { Status = "PASS", Images = images, CaptureStarted = false, MicrophoneCollected = false, PlaybackStarted = false,
                ScheduledRecordingLockedAndNoCapture = true, ReservationStartUsesPreflight = true,
                CheckBoxHadKeyboardFocus = checkBoxHadKeyboardFocus, SubtitleUndoRestoresSavedCue = true, ReturnsToMeetingAfterRecordingPage = true, NotesSavedInFiling = true,
                SilentMeetingClientListed = true, RunningApplicationPickedFromSearch = true, HintsStayOnEmptyClickAndLeaveOnOtherControl = true, HintDoesNotMoveLayout = true, DiscardDeletesRecording = true, TabularDigits = true, ClockInterpolatesAtMost400Ms = true, PlainMeterWording = true, ClockCadence = clockCadence,
                Source = "SYNTHETIC SOURCES / SYNTHETIC TWO-SECOND MEETING / DISPLAY-ONLY RECORDING STATE" };
        }
        finally
        {
            state = SessionState.Idle; microphoneEnabled = false; fixedMicrophoneName = null; elapsedUs = 0;
            ClearRecordingProcessing(); useDarkTheme = false; ApplyVisualTheme(); UpdateControls();
        }

        void Save(string name) => SaveLayoutImage(evidence, name, 1, images);
        async Task SaveElementAsync(string name, FrameworkElement element)
        {
            element.UpdateLayout(); await RenderAsync();
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight),
                96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(element);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            string path = Path.Combine(evidence, name);
            using (var output = File.Create(path)) encoder.Save(output);
            images.Add(path);
        }
        async Task SaveDialogAsync(string name, Window dialog)
        {
            try
            {
                dialog.Show(); await RenderAsync();
                var surface = (System.Windows.Controls.Grid)dialog.Content;
                surface.SetResourceReference(System.Windows.Controls.Panel.BackgroundProperty, "ToolbarLineBrush"); // stands in for the window behind
                surface.UpdateLayout(); await RenderAsync();
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(surface.ActualWidth), (int)Math.Ceiling(surface.ActualHeight),
                    96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(surface);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                string path = Path.Combine(evidence, name);
                using (var output = File.Create(path)) encoder.Save(output);
                images.Add(path);
            }
            finally { dialog.Close(); }
        }
        async Task RenderAsync()
        {
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render, token);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render, token);
        }
    }
}
