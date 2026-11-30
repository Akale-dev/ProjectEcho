using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ProjectEcho.Core;

namespace ProjectEcho.App;

public partial class MainWindow
{
    private bool useDarkTheme;
    private bool synchronizingTheme;
    private bool synchronizingMeetingNav;
    private string recordingIndicatorState = "hidden";

    private void UpdateRecordingIndicator()
    {
        string next = state == SessionState.Paused ? "paused"
            : state == SessionState.Stopping || starting ? "pending"
            : state == SessionState.Recording ? "recording" : "hidden";
        string description = StateDescription();
        RecordingIndicator.ToolTip = PausedRecordingIndicator.ToolTip = description;
        System.Windows.Automation.AutomationProperties.SetHelpText(RecordNavigationButton, description);
        // The capsule is shown on every page whenever a session exists or has just ended.
        SessionStatePill.Visibility = reservation is null && next == "hidden" && state == SessionState.Idle ? Visibility.Collapsed : Visibility.Visible;
        if (recordingIndicatorState == next) return;
        recordingIndicatorState = next;
        Ui.SetState(SessionStatePill, next);
        RecordingLine.Visibility = next == "hidden" ? Visibility.Collapsed : Visibility.Visible;
        foreach (var dot in new[] { RecordingIndicator, SessionStateDot })
        {
            dot.BeginAnimation(OpacityProperty, null);
            dot.Opacity = 1;
            dot.Visibility = next is "recording" or "pending" ? Visibility.Visible : Visibility.Collapsed;
            if (next == "pending") dot.Fill = Brushes.Goldenrod;
            else dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentBrush");
            if (next == "recording") dot.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, 0.3, TimeSpan.FromSeconds(0.65)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        }
        PausedRecordingIndicator.Visibility = next == "paused" ? Visibility.Visible : Visibility.Collapsed;
    }

    // Presentation of the recorder panel: big timer, state line and which action row is shown.
    private void UpdateRecorderPanel()
    {
        bool live = starting || state is SessionState.Recording or SessionState.Paused or SessionState.Stopping;
        StartButton.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        LiveControlsPanel.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        DiscardRecordingButton.Visibility = live && !isTrial ? Visibility.Visible : Visibility.Collapsed;
        RecorderStateText.Text = scheduledRemoteOnly && live && !microphoneEnabled
            ? StateDescription() + " · " + UiText.T("预约麦克风未连接，仅录远端。") : StateDescription();
        FollowRenderedFrames(interpolateRecordingClock && state == SessionState.Recording && !starting && pausedRecordingElapsedUs is null);
        RefreshRecordingClock();
        RecordingTimerText.SetResourceReference(TextBlock.ForegroundProperty, live || elapsedUs > 0 ? "TextBrush" : "ControlBorderBrush");
        if (live || elapsedUs > 0) RecordingTimerFraction.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "FaintBrush");
        else RecordingTimerFraction.ClearValue(System.Windows.Documents.TextElement.ForegroundProperty);
        RecorderStateText.SetResourceReference(TextBlock.ForegroundProperty, state == SessionState.Recording && !starting ? "AccentInkBrush" : "MutedBrush");
        RecorderStateDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            state == SessionState.Recording && !starting ? "AccentBrush" : live ? "WarnBrush" : "FaintBrush");
    }

    // Display clock. The capture host reports the recording time about five times a second. While the
    // recording runs, the display follows a local clock that is redrawn on every rendered frame and is
    // steered towards each report: a small difference is absorbed gradually so the digits never stall or
    // jump, a large one (resume, a stalled host) is taken as is. The display never runs more than 400 ms
    // past the last report and never backwards while running. While starting, paused, stopping or saved
    // the host's value is shown unchanged. Stored durations and timestamps always come from the host.
    private bool interpolateRecordingClock, clockFollowsFrames, clockRunning;
    private long clockReportedUs = -1, clockShownUs, clockLocalUs, clockLocalAt;

    private void FollowRenderedFrames(bool follow)
    {
        if (follow == clockFollowsFrames) return;
        clockFollowsFrames = follow;
        if (follow) CompositionTarget.Rendering += RecordingClock_Frame;
        else CompositionTarget.Rendering -= RecordingClock_Frame;
    }

    private void RecordingClock_Frame(object? sender, EventArgs e) => RefreshRecordingClock();

    private long DisplayedElapsedUs()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        bool reported = elapsedUs != clockReportedUs;
        clockReportedUs = elapsedUs;
        bool running = interpolateRecordingClock && state == SessionState.Recording && !starting && pausedRecordingElapsedUs is null && elapsedUs > 0;
        if (!running) { clockRunning = false; return clockShownUs = elapsedUs; }
        long local = clockLocalUs + (long)System.Diagnostics.Stopwatch.GetElapsedTime(clockLocalAt, now).TotalMicroseconds;
        if (!clockRunning) { clockRunning = true; local = elapsedUs; clockLocalUs = local; clockLocalAt = now; }
        else if (reported)
        {
            long difference = elapsedUs - local;
            local = Math.Abs(difference) > 250_000 ? elapsedUs : local + difference / 5;
            clockLocalUs = local; clockLocalAt = now;
        }
        long limit = elapsedUs + 400_000, target = Math.Min(local, limit);
        return clockShownUs = clockShownUs > limit ? target : Math.Max(clockShownUs, target);
    }

    private string RecordingTimerDisplay => RecordingTimerMain.Text + RecordingTimerFraction.Text;

    private void RefreshRecordingClock()
    {
        long shown = DisplayedElapsedUs();
        string text = TimelineTimestamp.FromMicroseconds(shown); // hh:mm:ss.ff
        string main = text[..^3], fraction = text[^3..];
        if (RecordingTimerMain.Text != main) RecordingTimerMain.Text = main;
        if (RecordingTimerFraction.Text != fraction) RecordingTimerFraction.Text = fraction;
        // The toolbar capsule is read at a glance from any page: whole seconds, changing with the clock.
        string capsule = reservation is { } saved ? UiText.F($"预约 {saved.Due.ToLocalTime():HH:mm}") : StateDescription() + (shown > 0 ? " · " + main : "");
        if (SessionStateText.Text != capsule) SessionStateText.Text = capsule;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // WorkArea is in WPF device-independent units, including system scaling.
        // Constrain only the initial size; moving to another monitor remains free.
        var workArea = SystemParameters.WorkArea;
        var availableWidth = Math.Max(1, workArea.Width - 24);
        var availableHeight = Math.Max(1, workArea.Height - 24);
        MinWidth = Math.Min(MinWidth, availableWidth);
        MinHeight = Math.Min(MinHeight, availableHeight);
        Width = Math.Min(Width, availableWidth);
        Height = Math.Min(Height, availableHeight);
    }

    private bool libraryRead;

    // Semantic destinations also keep deep links from export/transcription stable.
    private void NavigateTo(int page)
    {
        MainTabs.SelectedIndex = page == 0 ? 0 : page == 4 ? 2 : 1;
        if (page is 1 or 2 or 3 or 5)
        {
            MeetingTabs.SelectedIndex = page switch { 2 => 1, 3 => 3, 5 => 2, _ => 0 };
        }
        UpdateNavigation();
        EnsureTranscriptVersions();
    }

    // Opens the library on whichever meeting page is already showing; the first visit lands on listen and review.
    private void ShowMeetingWorkspace()
    {
        MainTabs.SelectedIndex = 1;
        UpdateNavigation();
        EnsureMeetingSubtitles();
        EnsureTranscriptVersions();
    }

    private void UpdateNavigation()
    {
        RecordingBar.Visibility = MainTabs.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageContextText.Text = MainTabs.SelectedIndex switch { 0 => UiText.T("新会议录音"), 2 => UiText.T("诊断与设置"), _ => UiText.T("会议库") };
        Ui.SetState(RecordNavigationButton, MainTabs.SelectedIndex == 0 ? "selected" : "");
        Ui.SetState(LibraryNavigationButton, MainTabs.SelectedIndex == 1 ? "selected" : "");
        if (MainTabs.SelectedIndex == 2) SettingsNavigationButton.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        else SettingsNavigationButton.ClearValue(BackgroundProperty);
        UpdateMeetingChrome();
        if (initialized) UpdateLevelPreview();
    }

    private void LibraryNavigation_Click(object sender, RoutedEventArgs e)
    {
        MainTabs.SelectedIndex = 1;
        if (!libraryRead) RefreshRecovery_Click(this, e);
        RestoreMeetingAfterRecordingVisit();
        UpdateNavigation();
    }

    // The meeting that was open when the user went to the recording page. Visiting that page still
    // closes it (playback stops, the recording draft is clean); coming back without having recorded reopens it.
    private string? returnMeetingDirectory;

    private void RestoreMeetingAfterRecordingVisit()
    {
        if (returnMeetingDirectory is not { } directory) return;
        returnMeetingDirectory = null;
        if (selectedMeetingDirectory is not null || !CanNavigateMeetings || RecoveryBox.ItemsSource is not IEnumerable<RecordingDirectory> meetings ||
            !meetings.Any(entry => string.Equals(entry.Path, directory, StringComparison.OrdinalIgnoreCase))) return;
        SelectMeeting(directory, loadSavedMix: SessionRules.CanPlayback(state));
    }

    private void MeetingTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initialized && ReferenceEquals(e.Source, MeetingTabs) && MeetingTabs.SelectedIndex is 0 or 4) RefreshMeetingLog();
        if (initialized && ReferenceEquals(e.Source, MeetingTabs) && MeetingTabs.SelectedIndex is 2 or 3)
        {
            EnsureMeetingSubtitles();
            EnsureTranscriptVersions();
        }
        if (ReferenceEquals(e.Source, MeetingTabs)) UpdateMeetingChrome();
    }

    // The four visible destinations map onto the existing meeting and transcription tab indexes.
    private void MeetingNav_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || synchronizingMeetingNav || !ReferenceEquals(e.Source, MeetingNavBox) || MeetingNavBox.SelectedIndex < 0) return;
        switch (MeetingNavBox.SelectedIndex)
        {
            case 0:
                if (transcriptionView is { } review) review.WorkspaceTabs.SelectedIndex = 1;
                MeetingTabs.SelectedIndex = 3; break;
            case 1:
                if (transcriptionView is { } recognition && recognition.WorkspaceTabs.SelectedIndex == 1) recognition.WorkspaceTabs.SelectedIndex = 0;
                MeetingTabs.SelectedIndex = 3; break;
            case 2: MeetingTabs.SelectedIndex = 1; break;
            default: MeetingTabs.SelectedIndex = 0; break;
        }
        UpdateMeetingChrome();
        EnsureTranscriptVersions();
    }

    private void UpdateMeetingChrome()
    {
        if (MeetingNavBox is null || MeetingLogPanel is null || ReplayPlayerBar is null) return;
        int workspace = transcriptionView?.WorkspaceTabs.SelectedIndex ?? 1;
        int destination = MeetingTabs.SelectedIndex switch { 0 or 4 => 3, 1 => 2, 2 => 0, _ => workspace == 1 ? 0 : 1 };
        synchronizingMeetingNav = true;
        try { MeetingNavBox.SelectedIndex = destination; }
        finally { synchronizingMeetingNav = false; }
        MeetingLogPanel.Visibility = MeetingTabs.SelectedIndex is 0 or 4 ? Visibility.Visible : Visibility.Collapsed;
        ReplayPlayerBar.Visibility = MeetingTabs.SelectedIndex == 2 || (MeetingTabs.SelectedIndex == 3 && workspace == 1)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Navigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string index } && int.TryParse(index, out var page))
        {
            if (page == 0 && ReferenceEquals(sender, RecordNavigationButton))
            {
                string? open = selectedMeetingDirectory;
                ClearMeetingForNewRecording();
                if (open is not null && selectedMeetingDirectory is null) returnMeetingDirectory = open;
            }
            NavigateTo(page);
        }
    }

    private void ClearMeetingForNewRecording()
    {
        if (!ProjectEcho.Core.SessionRules.CanStart(state) || WindowCloseRequested) return;
        FlushMeetingWhisperPrompt();
        ResetRecordingLevelCounters();
        elapsedUs = 0;
        RememberFilingDraft();
        savedMixCancellation?.Cancel();
        ResetTranscriptPlayback();
        ClearReplaySubtitles();
        synchronizingMeetingSelection = true;
        try { RecoveryBox.SelectedIndex = -1; }
        finally { synchronizingMeetingSelection = false; }
        selectedMeetingDirectory = null;
        selectedMeetingImported = false;
        currentMix = null; mixedPath = null; lastExportDirectory = null;
        SelectedMeetingText.Text = UiText.T("选择一场会议");
        MeetingMetadataText.Text = UiText.T("点击左侧会议选择历史记录。");
        FiledTitleBox.Clear(); SetFiledProject(SessionDefaults.DefaultProject); FiledNotesBox.Clear();
        selectedFilingBaseline = null;
        // This is navigation back to the recording draft. Only completing a session
        // resets its title; changing pages or browsing an older meeting does not.
        RefreshSelectedExportStatus();
        RefreshMeetingLog();
        UpdateControls();
    }

    private void ToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        useDarkTheme = !useDarkTheme;
        ApplyVisualTheme();
        UpdateNavigation();
    }

    private void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || synchronizingTheme || ThemeBox.SelectedIndex < 0 || useDarkTheme == (ThemeBox.SelectedIndex == 1)) return;
        useDarkTheme = ThemeBox.SelectedIndex == 1;
        ApplyVisualTheme();
        UpdateNavigation();
        SaveAppearance();
    }

    private void Font_Changed(object sender, SelectionChangedEventArgs e)
    {
        // Nothing is bundled. "Automatic" merely prefers fonts the user has installed on this computer.
        bool system = FontBox?.SelectedItem is ComboBoxItem { Tag: "system" };
        Resources["AppFontFamily"] = new FontFamily(system ? "Segoe UI, Microsoft YaHei UI" : "SF Pro, PingFang SC, Segoe UI, Microsoft YaHei UI");
        Resources["NumberFontFamily"] = new FontFamily(system ? "Segoe UI, Microsoft YaHei UI" : "SF Pro, Segoe UI, Microsoft YaHei UI");
        SaveAppearance();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        // A maximized custom-chrome window extends past the work area by its resize frame.
        RootGrid.Margin = maximized ? new Thickness(7) : new Thickness(0);
        MaximizeIcon.Data = (Geometry)FindResource(maximized ? "IconRestore" : "IconMaximize");
    }

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        ApplyVisualTheme();
        SystemParameters.StaticPropertyChanged += OnSystemVisualSettingsChanged;
        Closed += (_, _) => SystemParameters.StaticPropertyChanged -= OnSystemVisualSettingsChanged;
        Closed += (_, _) => FollowRenderedFrames(false);
    }

    private void OnSystemVisualSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            Dispatcher.Invoke(ApplyVisualTheme);
    }

    private static readonly string[] ThemeKeys =
    {
        "CanvasBrush", "ToolbarBrush", "ToolbarLineBrush", "SidebarBrush", "SidebarTextBrush", "SidebarSelectedBrush",
        "SurfaceBrush", "TextBrush", "MutedBrush", "FaintBrush", "LineBrush", "StrokeBrush", "ControlBorderBrush",
        "FillBrush", "SoftFillBrush", "WellBrush", "HoverBrush", "AccentBrush", "AccentSoftBrush", "AccentInkBrush",
        "AccentTintBrush", "PrimaryBrush", "PrimaryTextBrush", "DangerBrush", "DangerTextBrush", "DangerSoftBrush",
        "OkBrush", "OkTextBrush", "OkSoftBrush", "WarnBrush"
    };
    private static readonly string[] LightTheme =
    {
        "#FAF9F5", "#F0EEE6", "#DEDCD1", "#F5F4ED", "#141413", "#E3E1D7",
        "#FFFFFF", "#141413", "#5E5D59", "#87867F", "#E8E6DC", "#E8E6DC", "#D1CFC5",
        "#E8E6DC", "#F0EEE6", "#F5F4ED", "#12141413", "#D97757", "#F0EEE6", "#9F4324",
        "#FBEFE9", "#141413", "#FAF9F5", "#C8463B", "#9B2C24", "#F7E4E1",
        "#788C5D", "#3D5427", "#E3EBD8", "#C9A82D"
    };
    private static readonly string[] DarkTheme =
    {
        "#1F1E1D", "#262624", "#3D3D3A", "#232321", "#FAF9F5", "#3D3D3A",
        "#2B2A28", "#FAF9F5", "#B0AEA5", "#87867F", "#3D3D3A", "#3D3D3A", "#5E5D59",
        "#3D3D3A", "#353432", "#262624", "#1FFFFFFF", "#D97757", "#353432", "#F0A98F",
        "#4A2E24", "#FAF9F5", "#141413", "#E0685C", "#F2A7A0", "#4A2623",
        "#9DB37E", "#C4D7A9", "#33402A", "#D9BC4A"
    };

    private void ApplyVisualTheme()
    {
        if (ThemeBox is not null && ThemeBox.SelectedIndex != (useDarkTheme ? 1 : 0))
        {
            synchronizingTheme = true;
            try { ThemeBox.SelectedIndex = useDarkTheme ? 1 : 0; }
            finally { synchronizingTheme = false; }
        }
        if (SystemParameters.HighContrast)
        {
            foreach (var key in new[] { "CanvasBrush", "ToolbarBrush", "SidebarBrush", "SurfaceBrush", "FillBrush", "SoftFillBrush", "WellBrush", "AccentSoftBrush", "AccentTintBrush", "DangerSoftBrush", "OkSoftBrush", "HoverBrush" })
                Resources[key] = SystemColors.WindowBrush;
            foreach (var key in new[] { "TextBrush", "MutedBrush", "FaintBrush", "SidebarTextBrush", "LineBrush", "StrokeBrush", "ToolbarLineBrush", "ControlBorderBrush", "AccentInkBrush", "DangerTextBrush", "OkTextBrush", "OkBrush", "WarnBrush" })
                Resources[key] = SystemColors.WindowTextBrush;
            foreach (var key in new[] { "AccentBrush", "DangerBrush", "SidebarSelectedBrush", "PrimaryBrush" })
                Resources[key] = SystemColors.HighlightBrush;
            Resources["AccentTextBrush"] = Resources["PrimaryTextBrush"] = SystemColors.HighlightTextBrush;
            return;
        }

        var colors = useDarkTheme ? DarkTheme : LightTheme;
        for (var index = 0; index < ThemeKeys.Length; index++)
            Resources[ThemeKeys[index]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[index]));
        Resources["AccentTextBrush"] = Brushes.White;
    }
}
