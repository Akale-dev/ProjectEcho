using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ProjectEcho.Capture.Windows;
using ProjectEcho.Core;

namespace ProjectEcho.App;

/// <summary>
/// Second line of a source row: PID and output device, or, for an application that has no audio session yet,
/// PID and window title. Titles are shown on screen only; they are never logged, stored or put in a manifest.
/// </summary>
public sealed class SourceDetailConverter : System.Windows.Data.IValueConverter
{
    internal static readonly Dictionary<int, string> WindowTitles = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not ProcessSource source) return "";
        string pid = "PID " + source.Root.ProcessId.ToString(CultureInfo.InvariantCulture);
        if (source.EndpointName.Length != 0) return pid + " · " + source.EndpointName;
        return WindowTitles.TryGetValue(source.Root.ProcessId, out string? title) && title.Length != 0 ? pid + " · " + title : pid;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

// What can be picked as a process-tree source. The list holds, in this order: applications that have an
// audio session (unchanged), running browsers and meeting clients that do not have one yet, and
// applications the user picked from the search drop-down. Listing and picking never open audio; the
// chosen tree is validated again when recording starts.
public partial class MainWindow
{
    private readonly List<ProcessSource> pinnedSources = new();
    private IReadOnlyList<ApplicationCandidate> runningApplications = Array.Empty<ApplicationCandidate>();
    private bool mergingSources, readingApplications, refreshingSourcesQuietly;
    private long applicationsReadAt = long.MinValue / 2, sourceAppsClosedAt = long.MinValue / 2, sourcesRefreshedAt = long.MinValue / 2;
    // Isolated test windows never look at the machine; the test harness supplies both of these.
    private Func<IReadOnlyList<ApplicationCandidate>> enumerateApplications = ApplicationDiscovery.Enumerate;
    private Func<ProcessIdentity, bool> sourceIsRunning = SourceDiscovery.IdentityMatches;

    private IReadOnlyList<ApplicationCandidate> ReadApplications()
    {
        try { return enumerateApplications(); }
        catch { return Array.Empty<ApplicationCandidate>(); } // The session list still works without it.
    }

    private IReadOnlyList<ProcessSource> MergeSources(IReadOnlyList<ProcessSource> sessions, IReadOnlyList<ApplicationCandidate> applications)
    {
        var merged = new List<ProcessSource>(sessions);
        var roots = new HashSet<int>(sessions.Select(source => source.Root.ProcessId));
        SourceDetailConverter.WindowTitles.Clear();
        foreach (var application in applications) SourceDetailConverter.WindowTitles[application.Root.ProcessId] = application.WindowTitle;
        pinnedSources.RemoveAll(source => !sourceIsRunning(source.Root));
        foreach (var source in applications.Where(application => application.Known).Select(ApplicationDiscovery.ToSource).Concat(pinnedSources))
            if (roots.Add(source.Root.ProcessId)) merged.Add(source);
        return merged;
    }

    private void ShowSources(IReadOnlyList<ProcessSource> sources, bool keepSelection)
    {
        var selected = keepSelection ? SourceBox.SelectedItem as ProcessSource : null;
        mergingSources = true;
        try
        {
            SourceBox.ItemsSource = sources;
            SourceBox.DisplayMemberPath = "DisplayName";
            ApplySourceFilter();
            // The same tree may now be listed through its audio session instead of as a silent application.
            SourceBox.SelectedItem = selected is null ? null
                : sources.FirstOrDefault(source => source == selected)
                ?? sources.FirstOrDefault(source => source.Root == selected.Root && source.AudioProcess == selected.AudioProcess && source.EndpointId == selected.EndpointId)
                ?? sources.FirstOrDefault(source => source.Root == selected.Root);
        }
        finally { mergingSources = false; }
    }

    // Coming back to the window after opening a meeting client: pick up new applications without touching
    // the microphone, the output device or a selection that is still running.
    private async void RefreshSourcesQuietly(object? sender, EventArgs e)
    {
        long now = Environment.TickCount64;
        if (!initialized || isolatedTestWindow || snapshot is null || refreshing || refreshingSourcesQuietly || preflighting ||
            preparingCapturePreviewStop || WindowCloseRequested || !SessionRules.CanStart(state) || MainTabs.SelectedIndex != 0 ||
            ModeBox.SelectedIndex != 0 || SourceAppsPopup.IsOpen || now - sourcesRefreshedAt < 2000) return;
        refreshingSourcesQuietly = true;
        try
        {
            var (sessions, applications) = await Task.Run(() => (SourceDiscovery.Enumerate().ProcessSources, ReadApplications()));
            if (refreshing || preflighting || preparingCapturePreviewStop || WindowCloseRequested || !SessionRules.CanStart(state)) return;
            runningApplications = applications; applicationsReadAt = Environment.TickCount64;
            var merged = MergeSources(sessions, applications);
            if (SourceBox.ItemsSource is IEnumerable<ProcessSource> current && current.SequenceEqual(merged)) return;
            ShowSources(merged, keepSelection: true);
            UpdateControls();
        }
        catch { /* The list on screen stays; the refresh button reports enumeration errors. */ }
        finally { refreshingSourcesQuietly = false; sourcesRefreshedAt = Environment.TickCount64; }
    }

    private async void SourceSearch_Changed(object sender, TextChangedEventArgs e)
    {
        ApplySourceFilter();
        if (!initialized || SourceAppsPopup is null) return;
        if (SourceSearchBox.Text.Trim().Length == 0) SourceAppsPopup.IsOpen = false;
        else await ShowSourceApplicationsAsync(evenWhenEmpty: false);
    }

    private async void SourceApps_Click(object sender, RoutedEventArgs e)
    {
        // The click that just closed the list is not a request to open it again.
        if (Environment.TickCount64 - sourceAppsClosedAt < 250) return;
        SourceSearchBox.Focus();
        await ShowSourceApplicationsAsync(evenWhenEmpty: true);
    }

    private void SourceAppsPopup_Closed(object? sender, EventArgs e) => sourceAppsClosedAt = Environment.TickCount64;

    private async Task ShowSourceApplicationsAsync(bool evenWhenEmpty)
    {
        if (!SourceBox.IsEnabled) return;
        if (!readingApplications && Environment.TickCount64 - applicationsReadAt > 1500)
        {
            readingApplications = true;
            try { runningApplications = await Task.Run(ReadApplications); applicationsReadAt = Environment.TickCount64; }
            finally { readingApplications = false; }
        }
        if (!SourceBox.IsEnabled) return;
        string query = SourceSearchBox.Text.Trim();
        if (!evenWhenEmpty && query.Length == 0) return;
        var listed = new HashSet<int>((SourceBox.ItemsSource as IEnumerable<ProcessSource> ?? []).Select(source => source.Root.ProcessId));
        var matches = runningApplications.Where(application => !listed.Contains(application.Root.ProcessId) && (query.Length == 0 ||
            application.Root.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            application.WindowTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            application.Root.ProcessId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal))).ToArray();
        SourceAppsBox.ItemsSource = matches;
        SourceAppsEmptyText.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SourceAppsPopup.IsOpen = evenWhenEmpty || matches.Length > 0;
    }

    private void PickSourceApplication(ApplicationCandidate application)
    {
        SourceAppsPopup.IsOpen = false;
        if (!SourceBox.IsEnabled) return;
        var sources = (SourceBox.ItemsSource as IEnumerable<ProcessSource> ?? []).ToList();
        var source = sources.FirstOrDefault(listed => listed.Root == application.Root);
        if (source is null)
        {
            source = ApplicationDiscovery.ToSource(application);
            SourceDetailConverter.WindowTitles[application.Root.ProcessId] = application.WindowTitle;
            pinnedSources.RemoveAll(pinned => pinned.Root.ProcessId == application.Root.ProcessId);
            pinnedSources.Add(source);
            sources.Add(source);
        }
        SourceSearchBox.Clear();
        ShowSources(sources, keepSelection: false);
        SourceBox.SelectedItem = source;
        SourceBox.ScrollIntoView(source);
        UpdateControls();
    }

    private void SourceApp_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: ApplicationCandidate application }) { e.Handled = true; PickSourceApplication(application); }
    }

    private void SourceSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (!SourceAppsPopup.IsOpen) return;
        if (e.Key == Key.Escape) { SourceAppsPopup.IsOpen = false; e.Handled = true; }
        else if (e.Key == Key.Down && SourceAppsBox.Items.Count > 0)
        {
            SourceAppsBox.SelectedIndex = Math.Max(0, SourceAppsBox.SelectedIndex);
            (SourceAppsBox.ItemContainerGenerator.ContainerFromIndex(SourceAppsBox.SelectedIndex) as ListBoxItem)?.Focus();
            e.Handled = true;
        }
        // Enter takes the only suggestion; with several, the user chooses one.
        else if (e.Key == Key.Enter && SourceAppsBox.Items.Count == 1 && SourceAppsBox.Items[0] is ApplicationCandidate only)
        { PickSourceApplication(only); e.Handled = true; }
    }

    private void SourceApps_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SourceAppsBox.SelectedItem is ApplicationCandidate application) { PickSourceApplication(application); e.Handled = true; }
        else if (e.Key == Key.Escape) { SourceAppsPopup.IsOpen = false; SourceSearchBox.Focus(); e.Handled = true; }
    }
}
