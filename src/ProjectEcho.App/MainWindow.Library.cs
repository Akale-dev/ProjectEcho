using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ProjectEcho.Core;
using ProjectEcho.Core.Library;
using ProjectEcho.Core.Transcription;

namespace ProjectEcho.App;

public partial class MainWindow
{
    private MeetingLibraryQuery libraryQuery = new();
    private bool deletingMeeting;
    private string? recognitionMeetingDirectory;
    private LocalTranscriptionProgress? toolbarRecognitionProgress;
    private readonly Dictionary<string, Filing> filingDrafts = new(StringComparer.OrdinalIgnoreCase);
    private Filing? selectedFilingBaseline;
    private Action<string> openDataDirectory = path => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    private Func<string, bool>? deletionConfirmationOverride;
    private bool LibraryFilterActive => libraryQuery != new MeetingLibraryQuery();
    private bool CanDeleteMeeting => SessionRules.CanStart(state) && !WindowCloseRequested && !recoveryBusy &&
        !exportBusy && !TextWorkActive && pendingMixes.Count == 0;
    // Browsing saved meetings is independent of the ordinary CaptureHost session.
    // A short M0 trial owns the single preview slot until its result has settled.
    private bool CanNavigateMeetings => !WindowCloseRequested && !deletingMeeting && !recoveryBusy &&
        (!isTrial || SessionRules.CanStart(state));

    // The recognition lifecycle passes its captured directory, never the currently selected row.
    private void SetRecognitionMeeting(string? directory)
    {
        recognitionMeetingDirectory = directory is null ? null : ValidateRecordingDirectory(directory);
        toolbarRecognitionProgress = null;
        RecognitionPill.ToolTip = directory is null ? null : MeetingDisplayName(directory);
        UpdateRecognitionPill();
        foreach (var entry in RecoveryBox.Items.Cast<RecordingDirectory>()) entry.IsRecognizing = IsRecognitionMeeting(entry.Path);
    }

    private void UpdateRecognitionPill()
    {
        RecognitionPill.Visibility = recognitionMeetingDirectory is null ? Visibility.Collapsed : Visibility.Visible;
        if (recognitionMeetingDirectory is null) return;
        RecognitionPill.IsEnabled = CanNavigateMeetings;
        RecognitionPill.Content = toolbarRecognitionProgress switch
        {
            { Stage: LocalTranscriptionStage.Recognizing, Percent: > 0 and <= 100 } value => UiText.F($"识别 {value.Percent}%"),
            { Stage: LocalTranscriptionStage.Saving } => UiText.T("正在保存文字…"),
            { Stage: LocalTranscriptionStage.LoadingModel } => UiText.T("加载识别模型…"),
            { Stage: LocalTranscriptionStage.Validating } => UiText.T("校验识别文件…"),
            _ => UiText.T("识别中…")
        };
    }

    private void RecognitionPill_Click(object sender, RoutedEventArgs e)
    {
        if (recognitionMeetingDirectory is not { } directory) return;
        // A filter can hide the active meeting. Navigation still targets the job's captured directory.
        var entry = RecoveryBox.Items.Cast<RecordingDirectory>().FirstOrDefault(item => IsRecognitionMeeting(item.Path))
            ?? new RecordingDirectory(directory, Path.GetFileName(directory));
        NavigateToMeeting(entry, recognition: true);
    }

    private bool IsRecognitionMeeting(string directory) => string.Equals(directory, recognitionMeetingDirectory, StringComparison.OrdinalIgnoreCase);

    private void RememberFilingDraft()
    {
        if (selectedMeetingDirectory is not { } directory || selectedFilingBaseline is null) return;
        var current = new Filing(FiledTitleBox.Text, FiledProjectBox.Text, FiledNotesBox.Text);
        if (current != selectedFilingBaseline) filingDrafts[directory] = current;
        else filingDrafts.Remove(directory);
    }

    private void NavigateToMeeting(RecordingDirectory entry, bool recognition)
    {
        if (!initialized || !CanNavigateMeetings) return;
        if (recognition && !IsRecognitionMeeting(entry.Path)) return;
        // Reselecting a highlighted meeting is navigation only: keep both editors and playback intact.
        if (!string.Equals(entry.Path, selectedMeetingDirectory, StringComparison.OrdinalIgnoreCase))
            SelectMeeting(entry.Path, loadSavedMix: SessionRules.CanPlayback(state));
        if (!string.Equals(entry.Path, selectedMeetingDirectory, StringComparison.OrdinalIgnoreCase)) return;
        if (recognition)
        {
            transcriptionView!.WorkspaceTabs.SelectedIndex = 0;
            NavigateTo(3);
        }
        else ShowMeetingWorkspace();
    }

    private void MeetingNavigation_Click(object sender, MouseButtonEventArgs e)
    {
        // Let the menu and recognition button handle their own navigation, even on an unselected row.
        for (DependencyObject? source = e.OriginalSource as DependencyObject; source is not null && source != sender;
             source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source))
            if (source is ButtonBase) return;
        if (sender is ListBoxItem { DataContext: RecordingDirectory entry }) NavigateToMeeting(entry, recognition: false);
    }

    private void MeetingNavigation_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space) || e.OriginalSource is ButtonBase) return;
        if (RecoveryBox.SelectedItem is RecordingDirectory entry)
        {
            NavigateToMeeting(entry, recognition: false);
            e.Handled = true;
        }
    }

    private void RecognitionMeeting_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { DataContext: RecordingDirectory entry }) NavigateToMeeting(entry, recognition: true);
    }

    private void OpenDataRoot_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            EnsureDataRootAvailable();
            string root = ValidateLocalDataRoot(dataRoot);
            Directory.CreateDirectory(root);
            RejectReparseAncestors(root);
            openDataDirectory(root);
        }
        catch (Exception ex) { SetStatus(UiText.T("未能打开数据目录：") + ex.Message); }
    }

    private bool loadingLibraryFilter;
    private async void LibraryFilter_Click(object sender, RoutedEventArgs e)
    {
        if (!SessionRules.CanStart(state) || recoveryBusy || WindowCloseRequested || loadingLibraryFilter) return;
        loadingLibraryFilter = true;
        try
        {
            EnsureDataRootAvailable();
            string directory = dataRoot;
            if (!libraryRead && startupLibraryWork.IsCompleted) startupLibraryWork = RefreshStartupLibraryAsync();
            await startupLibraryWork;
            var projects = await Task.Run(() => new MeetingLibraryIndex(directory).Projects());
            if (dataRoot != directory || !SessionRules.CanStart(state) || WindowCloseRequested) return;
            var dialog = new LibraryFilterWindow(libraryQuery, projects) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                libraryQuery = dialog.Query;
                startupLibraryWork = RefreshStartupLibraryAsync(rebuild: false);
                MainTabs.SelectedIndex = 1;
                UpdateNavigation();
            }
        }
        catch (Exception ex) { RecoveryStatus.Text = UiText.T("筛选未完成：") + ex.Message; }
        finally { loadingLibraryFilter = false; }
    }

    private void MeetingMenu_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: RecordingDirectory entry } button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom, HorizontalOffset = -110, VerticalOffset = 2 };
        var delete = new MenuItem { Header = UiText.T("删除会议…"), IsEnabled = CanDeleteMeeting };
        delete.Click += async (_, _) =>
        {
            if (!CanDeleteMeeting) return;
            // The existing sentence is "question\nconsequence"; the dialog shows them as statement and detail.
            string[] question = UiText.F($"删除会议“{entry.Name}”？\n会议、录音与转写将移到数据目录内的 DeletedMeetings，可从该目录恢复。").Split('\n', 2);
            RememberTranscriptDraft();
            int drafts = transcriptDrafts.Count(pair => pair.Value.HasChanges &&
                string.Equals(pair.Key.Directory, entry.Path, StringComparison.OrdinalIgnoreCase));
            string detail = question.Length > 1 ? question[1] : "";
            if (drafts > 0) detail += "\n" + UiText.F($"同时放弃本场会议的 {drafts} 份未保存字幕草稿。");
            bool confirmed = deletionConfirmationOverride?.Invoke(entry.Name) ?? AppDialog.Confirm(this, question[0],
                detail, UiText.T("删除"), UiText.T("取消"), destructive: true);
            if (!confirmed) return;
            recoveryWork = DeleteMeetingAsync(entry.Path);
            await recoveryWork;
        };
        menu.Items.Add(delete);
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    // The dialog is kept in the routed handler; this boundary is exercised by the WPF test interface.
    private async Task DeleteMeetingAsync(string directory)
    {
        if (!CanDeleteMeeting) return;
        string root = dataRoot;
        string outcome;
        deletingMeeting = true; recoveryBusy = true; UpdateControls();
        try
        {
            string source = ValidateRecordingDirectory(directory);
            savedMixCancellation?.Cancel();
            ResetTranscriptPlayback();
            ClearReplaySubtitles();
            await savedMixWork;
            await replayLoadWork;
            string deleted = await Task.Run(() => new MeetingLibraryIndex(root).MoveToTrash(source));
            renderedMeetings.Remove(source);
            meetingExportStatuses.Remove(source);
            savedMixStatuses.Remove(source);
            if (string.Equals(selectedMeetingDirectory, source, StringComparison.OrdinalIgnoreCase)) ClearMeetingForNewRecording();
            if (string.Equals(visibleSegment?.Directory, source, StringComparison.OrdinalIgnoreCase))
            { visibleSegment = null; visibleRevision = null; ClearTranscriptEditor(); }
            foreach (var key in transcriptDrafts.Keys.Where(key => string.Equals(key.Directory, source, StringComparison.OrdinalIgnoreCase)).ToArray())
                transcriptDrafts.Remove(key);
            filingDrafts.Remove(source);
            outcome = UiText.T("会议已移入可恢复删除目录：") + deleted;
        }
        catch (Exception ex) { outcome = UiText.T("删除未完成，原件保留：") + ex.Message; }
        finally { deletingMeeting = false; recoveryBusy = false; }
        RefreshRecovery_Click(this, new RoutedEventArgs());
        await startupLibraryWork;
        RecoveryStatus.Text = outcome;
        UpdateControls(); EnsureMeetingSubtitles(); EnsureTranscriptVersions();
    }
}

internal sealed class LibraryFilterWindow : Window
{
    public MeetingLibraryQuery Query { get; private set; }
    internal readonly DatePicker From = new(), Through = new();
    internal readonly TextBox Minimum = new(), Maximum = new();
    internal readonly ComboBox Projects = new(), Sorting = new();
    internal readonly TextBlock Error = new() { TextWrapping = TextWrapping.Wrap };

    // A sheet in the app's own style: no system frame, the owner's theme, fields from the shared control styles.
    internal LibraryFilterWindow(MeetingLibraryQuery query, IReadOnlyList<string> projects)
    {
        Query = query; Title = UiText.T("筛选和排序会议");
        System.Windows.Automation.AutomationProperties.SetName(this, Title);
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; ResizeMode = ResizeMode.NoResize;
        Width = 472; SizeToContent = SizeToContent.Height; UseLayoutRounding = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        Ui.AdoptTheme(this, null);
        // The owner is assigned after construction; its brushes are taken when the window is created.
        SourceInitialized += (_, _) => { if (Owner is { } owner && !Resources.MergedDictionaries.Contains(owner.Resources)) Resources.MergedDictionaries.Add(owner.Resources); };
        SetResourceReference(ForegroundProperty, "TextBrush");

        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = Title, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        static TextBlock Label(string text)
        {
            var label = new TextBlock { Text = UiText.T(text), FontSize = 12, Margin = new Thickness(0, 12, 0, 5) };
            label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            return label;
        }
        static Grid Pair(FrameworkElement left, FrameworkElement right)
        {
            var pair = new Grid();
            pair.ColumnDefinitions.Add(new()); pair.ColumnDefinitions.Add(new() { Width = new GridLength(10) }); pair.ColumnDefinitions.Add(new());
            Grid.SetColumn(right, 2); pair.Children.Add(left); pair.Children.Add(right);
            return pair;
        }
        void Field(string label, UIElement control) { content.Children.Add(Label(label)); content.Children.Add(control); }

        From.SelectedDate = query.DateFrom?.LocalDateTime.Date;
        Through.SelectedDate = query.DateToExclusive?.LocalDateTime.AddDays(-1).Date;
        System.Windows.Automation.AutomationProperties.SetName(From, UiText.T("起始日期（含）"));
        System.Windows.Automation.AutomationProperties.SetName(Through, UiText.T("结束日期（含）"));
        var fromField = new StackPanel(); fromField.Children.Add(Label("起始日期（含）")); fromField.Children.Add(From);
        var throughField = new StackPanel(); throughField.Children.Add(Label("结束日期（含）")); throughField.Children.Add(Through);
        content.Children.Add(Pair(fromField, throughField));

        Projects.Items.Add(new ComboBoxItem { Content = UiText.T("所有项目"), Tag = null });
        foreach (string project in projects) Projects.Items.Add(new ComboBoxItem { Content = project, Tag = project });
        Projects.SelectedIndex = 0;
        for (int i = 1; i < Projects.Items.Count; i++)
            if (((ComboBoxItem)Projects.Items[i]).Tag as string == query.Project) Projects.SelectedIndex = i;
        Field("项目", Projects);

        Minimum.Text = query.MinDurationMs is { } min ? (min / 60000d).ToString(CultureInfo.CurrentCulture) : "";
        Maximum.Text = query.MaxDurationMs is { } max ? (max / 60000d).ToString(CultureInfo.CurrentCulture) : "";
        Minimum.ToolTip = UiText.T("最短分钟数，留空不限"); Maximum.ToolTip = UiText.T("最长分钟数，留空不限");
        System.Windows.Automation.AutomationProperties.SetName(Minimum, UiText.T("最短分钟数，留空不限"));
        System.Windows.Automation.AutomationProperties.SetName(Maximum, UiText.T("最长分钟数，留空不限"));
        // One field height for the whole sheet.
        foreach (Control field in new Control[] { From, Through, Projects, Sorting, Minimum, Maximum }) field.Height = 32;
        Minimum.Padding = Maximum.Padding = new Thickness(8, 4, 8, 0);
        Field("长度（分钟）：最短 / 最长", Pair(Minimum, Maximum));

        string[] names = [UiText.T("日期：最新优先"), UiText.T("日期：最早优先"), UiText.T("长度：最长优先"), UiText.T("长度：最短优先"), UiText.T("标题：升序"), UiText.T("项目：升序")];
        foreach (string name in names) Sorting.Items.Add(UiText.T(name));
        Sorting.SelectedIndex = (int)query.Sort; Field("排序", Sorting);

        Error.Margin = new Thickness(0, 10, 0, 0); Error.FontSize = 12; Error.Visibility = Visibility.Collapsed;
        Error.SetResourceReference(ForegroundProperty, "DangerTextBrush"); content.Children.Add(Error);

        var reset = new Button { Content = UiText.T("重置"), MinWidth = 76, MinHeight = 30, Margin = new Thickness(0) };
        reset.Click += (_, _) => { Query = new(); DialogResult = true; };
        var cancel = new Button { Content = UiText.T("取消"), IsCancel = true, MinWidth = 76, MinHeight = 30, Margin = new Thickness(0, 0, 10, 0) };
        var apply = new Button { Content = UiText.T("应用"), IsDefault = true, MinWidth = 76, MinHeight = 30, Margin = new Thickness(0), BorderThickness = new Thickness(0), FontWeight = FontWeights.SemiBold };
        apply.SetResourceReference(BackgroundProperty, "AccentBrush"); apply.SetResourceReference(ForegroundProperty, "AccentTextBrush");
        apply.Click += (_, _) => { try { Query = ReadQuery(); DialogResult = true; } catch (Exception ex) { Error.Text = ex.Message; Error.Visibility = Visibility.Visible; } };
        var actions = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 18, 0, 0) };
        DockPanel.SetDock(reset, Dock.Left); DockPanel.SetDock(apply, Dock.Right); DockPanel.SetDock(cancel, Dock.Right);
        actions.Children.Add(reset); actions.Children.Add(apply); actions.Children.Add(cancel);
        content.Children.Add(actions);

        var card = new Border
        {
            Child = content, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(24, 22, 24, 20),
            Margin = new Thickness(26, 18, 26, 34), SnapsToDevicePixels = true,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 30, ShadowDepth = 8, Direction = 270, Opacity = 0.26, Color = Colors.Black }
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "ControlBorderBrush");
        card.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        var root = new Grid(); root.Children.Add(card);
        Content = root;
    }

    internal MeetingLibraryQuery ReadQuery()
    {
        static long? Minutes(TextBox input)
        {
            if (string.IsNullOrWhiteSpace(input.Text)) return null;
            if (!double.TryParse(input.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double minutes) ||
                !double.IsFinite(minutes) || minutes < 0 || minutes > 5256000)
                throw new InvalidDataException(UiText.T("长度必须是非负分钟数；留空表示不限。"));
            return checked((long)Math.Round(minutes * 60000));
        }
        DateTimeOffset? from = From.SelectedDate is { } start ? new DateTimeOffset(start.Date) : null;
        DateTimeOffset? to = Through.SelectedDate is { } end ? new DateTimeOffset(end.Date.AddDays(1)) : null;
        long? min = Minutes(Minimum), max = Minutes(Maximum);
        if (from >= to || min > max) throw new InvalidDataException(UiText.T("起始值不能大于结束值。"));
        return new(from, to, (Projects.SelectedItem as ComboBoxItem)?.Tag as string, min, max,
            (MeetingLibrarySort)Math.Clamp(Sorting.SelectedIndex, 0, 5));
    }
}
