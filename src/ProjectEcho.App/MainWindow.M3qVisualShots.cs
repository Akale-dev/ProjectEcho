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
            SourceBox.ItemsSource = sources; EndpointBox.ItemsSource = devices;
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

                // Scheduled-recording scaffold, made visible for design review only; nothing is scheduled.
                StartModeBox.Visibility = Visibility.Visible; StartModeBox.SelectedIndex = 1;
                RecorderStatePanel.Visibility = RecorderLivePanel.Visibility = StartButton.Visibility = Visibility.Collapsed;
                SchedulePanel.Visibility = ScheduleConfirmButton.Visibility = Visibility.Visible;
                ScheduleSummaryText.Text = "11月27日 周五 09:30 开始"; ScheduleRelativeText.Text = "15 小时 42 分钟后";
                await RenderAsync(); Save("17-schedule-setup-light.png");
                StartModeBox.Visibility = SchedulePanel.Visibility = ScheduleConfirmButton.Visibility = Visibility.Collapsed;
                ScheduleArmedPanel.Visibility = ScheduleArmedActions.Visibility = Visibility.Visible;
                ScheduleCountdownText.Text = "15:41:07"; ScheduleArmedTimeText.Text = "11月27日 周五 09:30 开始";
                ScheduleCheckSourceText.Text = "Zoom 正在运行 · PID 18244"; ScheduleCheckMicrophoneText.Text = "麦克风已连接 · 耳机麦克风 (Synthetic Link)";
                ScheduleCheckStorageText.Text = "保存位置可写";
                await RenderAsync(); Save("18-schedule-armed-light.png");
                ScheduleArmedPanel.Visibility = ScheduleArmedActions.Visibility = Visibility.Collapsed;
                RecorderStatePanel.Visibility = RecorderLivePanel.Visibility = Visibility.Visible; StartModeBox.SelectedIndex = 0;
                UpdateControls();
            }
            useDarkTheme = false; ApplyVisualTheme();

            // Display-only recording states: the fields are set directly and no session exists.
            BeginRecordingProcessing(Path.Combine(dataRoot, "synthetic-not-recorded"), "项目周会");
            state = SessionState.Recording; microphoneEnabled = true; fixedMicrophoneName = microphone.Name; elapsedUs = 1_457_000_000;
            RemoteHealth.Text = "正常 · 69,936,000 帧"; MicHealth.Text = "正常 · 69,936,000 帧";
            UpdateControls(); SetLevelMeterTargets(.55, .12);
            for (int frame = 0; frame < 24; frame++) await RenderAsync();
            SetLevelMeterTargets(.08, .03);
            for (int frame = 0; frame < 6; frame++) await RenderAsync();
            Save("04-record-live-light.png");
            state = SessionState.Paused; UpdateControls(); await RenderAsync(); Save("05-record-paused-light.png");
            state = SessionState.Recording; UpdateControls();

            // Library pages on a synthetic meeting while the display-only recording state is still shown.
            string directory = Path.Combine(RecordingsRoot, "synthetic-visual-meeting");
            WriteCloseFixture(directory);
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
                new RecordingDirectory(directory, "项目周会", DateTimeOffset.Now.AddHours(-3), false, "项目 A", 4_360_000),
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
            Width = MinWidth; Height = MinHeight; await RenderAsync(); Save("07-review-minimum.png");
            Width = 1280; Height = 720;
            useDarkTheme = true; ApplyVisualTheme(); await RenderAsync(); Save("08-review-dark.png");
            useDarkTheme = false; ApplyVisualTheme();
            view.WorkspaceTabs.SelectedIndex = 0; await RenderAsync(); Save("09-recognize-import-light.png");
            NavigateTo(2); await RenderAsync(); Save("10-export-light.png");
            SplitExportBox.IsChecked = true; await RenderAsync(); Save("11-export-split-light.png");
            SplitExportBox.IsChecked = false;
            NavigateTo(1); await RenderAsync(); Save("12-info-log-light.png");
            NavigateTo(5); await RenderAsync(); Save("13-replay-list-light.png");
            NavigateTo(4); await RenderAsync(); Save("14-settings-light.png");
            useDarkTheme = true; ApplyVisualTheme(); await RenderAsync(); Save("15-settings-dark.png");

            // The recording capsule must stay visible on the library while a session is shown as live.
            useDarkTheme = false; ApplyVisualTheme();
            state = SessionState.Recording; elapsedUs = 1_457_000_000; view.WorkspaceTabs.SelectedIndex = 1; NavigateTo(3);
            UpdateControls(); await RenderAsync(); Save("16-library-while-recording-light.png");
            Need(SessionStatePill.IsVisible && RecordingLine.IsVisible && !PlaybackButton.IsEnabled,
                "The recording capsule is missing on the library page, or playback is enabled while recording.");
            Need(host is null && player.Source is null && !transcriptBusy, "Visual shots started capture, playback or inference.");
            return new { Status = "PASS", Images = images, CaptureStarted = false, MicrophoneCollected = false, PlaybackStarted = false,
                Source = "SYNTHETIC SOURCES / SYNTHETIC TWO-SECOND MEETING / DISPLAY-ONLY RECORDING STATE" };
        }
        finally
        {
            state = SessionState.Idle; microphoneEnabled = false; fixedMicrophoneName = null; elapsedUs = 0;
            ClearRecordingProcessing(); useDarkTheme = false; ApplyVisualTheme(); UpdateControls();
        }

        void Save(string name) => SaveLayoutImage(evidence, name, 1, images);
        async Task RenderAsync()
        {
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render, token);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render, token);
        }
    }
}
