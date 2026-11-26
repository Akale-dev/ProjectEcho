using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ProjectEcho.Core;

namespace ProjectEcho.App;

public partial class MainWindow
{
    // Only actual WPF layout and no-capture controls. The size cases use logical
    // window units; they never change Windows display scaling or open a browser.
    internal async Task<object> M3jCompactLayoutSmokeAsync(string evidence, CancellationToken token)
    {
        Need(!levelPreviewNativeEnabled && host is null && !microphoneEnabled && !microphoneRequested &&
            SourceBox.SelectedIndex == -1 && state == SessionState.Idle,
            "Compact-layout smoke requires the no-capture constructor and unset consent.");
        dataRoot = Path.Combine(evidence, "synthetic-data");
        Directory.CreateDirectory(dataRoot);
        DataRootText.Text = dataRoot;
        var images = new List<string>();
        var measurements = new List<object>();
        string originalLanguage = UiText.Language;
        double originalWidth = Width, originalHeight = Height;
        try
        {
            foreach (string language in new[] { "zh-CN", "zh-Hant", "en" })
            foreach (var size in new[]
            {
                (Width: 1920d, Height: 1000d, Label: "1080-display-logical-100"),
                (Width: 1536d, Height: 820d, Label: "1080-display-logical-125"),
                (Width: 1280d, Height: 720d, Label: "default"),
                (Width: 960d, Height: 640d, Label: "minimum")
            })
            {
                Width = size.Width; Height = size.Height;
                ChangeLanguage(language, persist: false); NavigateTo(0); ModeBox.SelectedIndex = 0;
                UpdateControls(); RecordingScrollViewer.ScrollToTop(); await RenderAsync();
                Need(FindName("BrowserSetupExpander") is null &&
                    !M3dVisualChildren<Button>(this).Any(button => button.Content?.ToString() == UiText.T("打开 Chrome 专用实例与合成测试页")),
                    "The removed synthetic-browser entry remains in the recording UI.");
                // Scope is expressed by the visible source list and mode; the sentence itself is the status capsule's tooltip.
                Need(SourceBox.IsVisible && ModeBox.IsVisible && !string.IsNullOrWhiteSpace(ScopeText.Text) &&
                    MicOffMark.IsVisible && !MicIconBody.IsVisible && !OptionsForCurrentSelection().MicrophoneEnabled,
                    "The recording page hid the source choice or changed microphone consent.");
                Need(MicControlButton.ActualWidth == 36 && MicControlButton.ActualHeight == 22 &&
                    MicOffMark.ActualWidth == 36 && MicOffMark.ActualHeight == 22,
                    "The microphone switch changed size.");
                double sourceHeight = RecordingSourceCard.ActualHeight;
                double statusHeight = RecordingStateCard.ActualHeight;
                // Everything needed to start, and the receipt of the last recording, fits without scrolling at every size.
                foreach (FrameworkElement element in new FrameworkElement[]
                    { StartButton, SourceBox, MicControlButton, MicBox, AutoStopCheckBox, TitleBox, RecordingProcessingHeading, RecordingProcessingStatus })
                    Need(InViewport(element), $"{element.Name} is outside the initial recording viewport: {language}, {size.Label}, window {ActualWidth}x{ActualHeight}.");
                Need(RecordingScrollViewer.ScrollableHeight <= 0.5, $"The recording page needs vertical scrolling: {language}, {size.Label}.");
                Point receiptBottom = RecordingProcessingStatus.TranslatePoint(
                    new Point(0, RecordingProcessingStatus.ActualHeight), RecordingScrollViewer);
                SaveLayoutImage(evidence, $"m3j-compact-{language}-{size.Label}.png", 1, images);
                Need(Math.Abs(PageHeader.ActualHeight - 44) < 0.1, "The toolbar height changed on the recording page.");
                if (size.Label is "default" or "1080-display-logical-100")
                {
                    BeginRecordingProcessing(Path.Combine(dataRoot, "synthetic-no-audio-meeting"),
                        "Synthetic layout · 合成界面 · this is not a recorded meeting");
                    foreach (SessionState displayedState in new[] { SessionState.Recording, SessionState.Paused, SessionState.Stopping })
                    {
                        state = displayedState; UpdateControls(); await RenderAsync();
                        Need(SessionStatePill.IsVisible && StopButton.IsVisible && !StartButton.IsVisible && !ModeBox.IsEnabled &&
                            !PlaybackButton.IsEnabled && RecordingProcessingHeading.IsVisible && InViewport(StopButton),
                            "An active recording state lost its status capsule, stop control, locks or the processing strip.");
                    }
                    state = SessionState.Saved;
                    recordingProcessingState = string.Join('\n', Enumerable.Repeat(
                        "SYNTHETIC RESULT / 合成处理记录：完整 WAV 已校验；原轨保留；详细结果可滚动查看。", 12));
                    UpdateControls(); RecordingScrollViewer.ScrollToTop(); await RenderAsync();
                    Need(RecordingProcessingStatus.ActualHeight <= 100 && RecordingProcessingStatus.ExtentHeight >
                        RecordingProcessingStatus.ViewportHeight, "Long processing results no longer use their own bounded scroll area.");
                    Need(InViewport(RecordingProcessingHeading) && InViewport(StartButton),
                        "A long receipt pushed the processing strip or the start control out of view.");
                    SaveLayoutImage(evidence, $"m3j-compact-long-result-{language}-{size.Label}.png", 1, images);
                    state = SessionState.Idle; ClearRecordingProcessing(); UpdateControls(); await RenderAsync();
                }

                ModeBox.SelectedIndex = 1; UpdateControls(); await RenderAsync();
                Need(EndpointScopeNotice.IsVisible && !OptionsForCurrentSelection().EndpointScopeConfirmed &&
                    ModeBox.Items.Count == 2 && EndpointBox.IsEnabled && EndpointBox.IsVisible && !SourceBox.IsVisible,
                    "The all-applications mode lost its endpoint scope sentence or its device selector.");
                foreach (int page in new[] { 1, 2, 3, 5 })
                {
                    NavigateTo(page); await RenderAsync();
                    Need(Math.Abs(PageHeader.ActualHeight - 44) < 0.1 && RecoveryBox.IsVisible && MeetingNavBox.IsVisible,
                        "A meeting page changed the toolbar height or lost the meeting list or its navigation.");
                }
                if (size.Label == "default")
                    SaveLayoutImage(evidence, $"m3j-compact-library-{language}.png", 1, images);
                NavigateTo(4); await RenderAsync();
                Need(StatusBox.IsVisible && DataRootText.IsVisible, "The settings page lost the diagnostics text or the data directory.");
                measurements.Add(new
                {
                    Language = language, size.Label, RequestedWidth = size.Width, RequestedHeight = size.Height,
                    WindowWidth = ActualWidth, WindowHeight = ActualHeight, SourceCardHeight = sourceHeight,
                    RecorderCardHeight = statusHeight, ReceiptBottom = receiptBottom.Y,
                    RecordingViewportHeight = RecordingScrollViewer.ViewportHeight, ToolbarHeight = PageHeader.ActualHeight
                });
            }
            Need(host is null && !microphoneRequested && !microphoneEnabled && levelPreview is null &&
                player.Source is null && !transcriptBusy, "Layout verification started audio or inference.");
            var dpi = VisualTreeHelper.GetDpi(this);
            return new
            {
                Status = "PASS", Version = ApplicationVersionText.Text, ActualWpfLayout = true,
                BrowserSyntheticEntryRemoved = true, SourceChoiceAndEndpointConsentRetained = true,
                StartControlsAndReceiptVisibleWithoutScrolling = true, MicSwitchSizeRetained = true,
                Measurements = measurements, Images = images, ActualDpiX = dpi.PixelsPerInchX, ActualDpiY = dpi.PixelsPerInchY,
                WindowSizeCases = "WPF logical units only; physical 1080 display / Windows DPI switch NOT_RUN",
                CaptureStarted = false, MicrophoneCollected = false, PlaybackStarted = false, BrowserOpened = false
            };
        }
        finally
        {
            state = SessionState.Idle; ClearRecordingProcessing();
            Width = originalWidth; Height = originalHeight; ModeBox.SelectedIndex = 0;
            ChangeLanguage(originalLanguage, persist: false); NavigateTo(0); UpdateControls();
        }

        bool InViewport(FrameworkElement element)
        {
            if (!element.IsVisible || element.ActualHeight <= 0) return false;
            Point top = element.TranslatePoint(new Point(), RecordingScrollViewer);
            return top.Y >= -1 && top.Y + element.ActualHeight <= RecordingScrollViewer.ActualHeight + 1 &&
                top.X >= -1 && top.X + element.ActualWidth <= RecordingScrollViewer.ActualWidth + 1;
        }
        async Task RenderAsync()
        {
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render, token);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render, token);
        }
        static void Need(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
    }
}
