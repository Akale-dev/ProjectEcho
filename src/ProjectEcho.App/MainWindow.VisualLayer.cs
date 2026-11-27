using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using ProjectEcho.Capture.Windows;

namespace ProjectEcho.App;

// Glue for controls introduced by the M3 visual layer. It only filters lists, mirrors values into the
// fields the existing handlers already read, and navigates; it starts no capture, playback or export.
public partial class MainWindow
{
    // Version naming from M3.1 on: milestone.revision. The same text is the toolbar label and the log stamp.
    internal const string VersionLabel = "Ver. M3.1 Lite";

    // Export limits that keep any supported recording in one file (the exporter caps at 64 GiB / 24 h).
    private const string UnsplitBytes = "68719476736", UnsplitSeconds = "86400";

    // Theme and font choice live beside the language preference. Isolated test windows neither read nor write them.
    private string AppearancePath => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(PreferencesPath)!, "appearance.json");
    private bool restoringAppearance;

    private void RestoreAppearance()
    {
        try
        {
            string path = AppearancePath; RejectReparseAncestors(path);
            if (!System.IO.File.Exists(path) || new System.IO.FileInfo(path).Length > 4096) return;
            using var document = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(path));
            restoringAppearance = true;
            if (document.RootElement.TryGetProperty("theme", out var theme)) useDarkTheme = theme.GetString() == "dark";
            if (document.RootElement.TryGetProperty("font", out var font)) FontBox.SelectedIndex = font.GetString() == "system" ? 1 : 0;
            ApplyVisualTheme();
        }
        catch { /* A damaged preference must not prevent recording. */ }
        finally { restoringAppearance = false; }
    }

    private void SaveAppearance()
    {
        if (!initialized || isolatedTestWindow || restoringAppearance || FontBox is null) return;
        try
        {
            string path = AppearancePath; RejectReparseAncestors(path);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            System.IO.File.WriteAllText(pending, System.Text.Json.JsonSerializer.Serialize(new
            {
                schemaVersion = 1, theme = useDarkTheme ? "dark" : "light",
                font = FontBox.SelectedItem is ComboBoxItem { Tag: "system" } ? "system" : "auto"
            }));
            RejectReparseAncestors(path); System.IO.File.Move(pending, path, true);
        }
        catch { /* Appearance is a convenience; the current window already shows the choice. */ }
    }

    private void SourceSearch_Changed(object sender, TextChangedEventArgs e) => ApplySourceFilter();

    private void ApplySourceFilter()
    {
        if (SourceBox is null || SourceSearchBox is null) return;
        string query = SourceSearchBox.Text.Trim();
        SourceBox.Items.Filter = query.Length == 0 ? null : item => item is ProcessSource source &&
            (source.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             source.Root.ProcessId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal));
    }

    private void LibrarySearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (RecoveryBox is null || LibrarySearchBox is null) return;
        string query = LibrarySearchBox.Text.Trim();
        // Display filter only; the selected meeting and its work stay as they are.
        synchronizingMeetingSelection = true;
        try
        {
            RecoveryBox.Items.Filter = query.Length == 0 ? null : item => item is RecordingDirectory entry &&
                (entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || entry.Project.Contains(query, StringComparison.OrdinalIgnoreCase));
            if (selectedMeetingDirectory is { } selected)
                RecoveryBox.SelectedItem = RecoveryBox.Items.Cast<RecordingDirectory>()
                    .FirstOrDefault(entry => string.Equals(entry.Path, selected, StringComparison.OrdinalIgnoreCase));
        }
        finally { synchronizingMeetingSelection = false; }
    }

    // With no meeting selected the workspace has nothing to act on, so it is covered by a single next step.
    // The covered controls stay in the tree (their state and tests are unchanged) but leave the Tab order.
    private void UpdateMeetingEmptyState()
    {
        if (MeetingEmptyState is null || MeetingHeaderBar is null || MeetingBody is null || ReplayPlayerBar is null) return;
        bool empty = selectedMeetingDirectory is null;
        MeetingEmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        var tabbing = empty ? System.Windows.Input.KeyboardNavigationMode.None : System.Windows.Input.KeyboardNavigationMode.Continue;
        foreach (var covered in new DependencyObject[] { MeetingHeaderBar, MeetingBody, ReplayPlayerBar })
            System.Windows.Input.KeyboardNavigation.SetTabNavigation(covered, tabbing);
        if (!empty) return;
        bool none = libraryRead && !LibraryFilterActive && RecoveryBox.Items.Count == 0 && LibrarySearchBox.Text.Trim().Length == 0;
        MeetingEmptyTitle.Text = UiText.T(none ? "还没有会议" : "选择一场会议");
    }

    // A tooltip that repeats a text is only worth showing when that text is cut off on screen.
    private void FullTextTip_Opening(object sender, ToolTipEventArgs e)
    {
        if (sender is not TextBlock text || text.ActualWidth <= 0) return;
        bool wraps = text.TextWrapping != TextWrapping.NoWrap;
        var probe = new TextBlock
        {
            Text = text.Text, FontFamily = text.FontFamily, FontSize = text.FontSize, FontWeight = text.FontWeight,
            FontStyle = text.FontStyle, FontStretch = text.FontStretch, TextWrapping = text.TextWrapping,
            LineHeight = text.LineHeight, LineStackingStrategy = text.LineStackingStrategy
        };
        probe.Measure(new Size(wraps ? text.ActualWidth : double.PositiveInfinity, double.PositiveInfinity));
        bool cut = wraps ? probe.DesiredSize.Height > text.ActualHeight + 0.5 : probe.DesiredSize.Width > text.ActualWidth + 0.5;
        if (!cut) e.Handled = true;
    }

    private void OpenProcessedMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (recordingProcessingDirectory is not { } directory) return;
        MainTabs.SelectedIndex = 1;
        if (!libraryRead) RefreshRecovery_Click(this, e);
        UpdateNavigation();
        if (RecoveryBox.Items.Cast<RecordingDirectory>().FirstOrDefault(entry =>
                string.Equals(entry.Path, directory, StringComparison.OrdinalIgnoreCase)) is { } meeting)
            NavigateToMeeting(meeting, recognition: false);
    }

    // The exporter keeps reading MaxBytesBox / MaxSecondsBox / OverlapBox. Splitting is off by default,
    // so those hold single-file limits until the switch is turned on and the visible fields take over.
    private void SplitExport_Changed(object sender, RoutedEventArgs e)
    {
        if (SplitExportPanel is null || MaxBytesBox is null || MaxSecondsBox is null || OverlapBox is null ||
            SplitMegabytesBox is null || SplitMinutesBox is null || SplitOverlapBox is null || IncludeManifestBox is null) return;
        bool split = SplitExportBox.IsChecked == true;
        SplitExportPanel.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        if (!split)
        {
            MaxBytesBox.Text = UnsplitBytes; MaxSecondsBox.Text = UnsplitSeconds; OverlapBox.Text = "0";
            IncludeManifestBox.IsChecked = false;
            return;
        }
        // An unusable entry leaves the mirrored field empty so the existing number check reports it.
        MaxBytesBox.Text = decimal.TryParse(SplitMegabytesBox.Text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var megabytes) && megabytes > 0 && megabytes <= 65536
            ? decimal.Truncate(megabytes * 1_000_000m).ToString(CultureInfo.InvariantCulture) : "";
        MaxSecondsBox.Text = double.TryParse(SplitMinutesBox.Text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var minutes) && minutes > 0 && minutes <= 1440
            ? (minutes * 60).ToString("R", CultureInfo.InvariantCulture) : "";
        OverlapBox.Text = SplitOverlapBox.Text.Trim();
    }
}
