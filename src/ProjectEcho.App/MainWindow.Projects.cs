using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using ProjectEcho.Core;

namespace ProjectEcho.App;

/// <summary>One entry of the meeting-information project pop-up.</summary>
internal sealed class ProjectChoice(string name, bool isCustom)
{
    public string Name { get; } = name;
    /// <summary>Added by the user; only these show a delete button.</summary>
    public bool IsCustom { get; } = isCustom;
    public override string ToString() => Name;
}

// The project of a meeting is chosen from a pop-up: preset finance meeting types, the user's own entries (kept beside
// the language preference) and, when a meeting was filed earlier under another name, that name for this meeting only.
// Project values are stored as written, in filing.json, exactly as before.
public partial class MainWindow
{
    internal static readonly string[] PresetProjects =
    [
        SessionDefaults.DefaultProject, "业绩会", "NDR", "IPO", "路演", "反向路演", "调研", "专家访谈",
        "策略会", "电话会", "投资者交流会", "股东大会", "尽职调查", "投决会", "晨会"
    ];
    private const int MaximumProjectLength = ProjectListStore.MaximumLength, MaximumCustomProjects = ProjectListStore.MaximumNames;
    private readonly List<string> customProjects = [];
    // Only the synthetic WPF harness supplies these; production asks with the app's own name sheet and saves beside the
    // language preference. The harness's list file is used even in an isolated test window.
    private Func<string?>? projectNamePromptForSmoke;
    private string? projectsPathForSmoke;
    private string ProjectsPath => Path.Combine(Path.GetDirectoryName(PreferencesPath)!, "projects.json");
    // The saved list, or none: an isolated test window keeps its list in memory.
    private string? ProjectListFile => projectsPathForSmoke ?? (isolatedTestWindow ? null : ProjectsPath);
    // Reading and saving the list happen in the background, one at a time; the WPF checks wait for the latest.
    private readonly SemaphoreSlim projectListGate = new(1, 1);
    private Task projectListWork = Task.CompletedTask;
    // Every add and removal still under way: closing the window lets them finish, so a change the user made is saved.
    private readonly List<Task> projectListChanges = [];
    // The removal under way for each project. Pressing its delete again joins it: one wait for the list, one notice.
    private readonly Dictionary<string, Task> projectRemovals = new(StringComparer.OrdinalIgnoreCase);
    // The meeting a confirmed new project is being saved for. Its information is not saved meanwhile: the project shown
    // there is about to change.
    private string? projectSavingFor;

    /// <summary>The project chosen for the shown meeting.</summary>
    private string FiledProject => (FiledProjectBox.SelectedItem as ProjectChoice)?.Name ?? SessionDefaults.DefaultProject;

    private void InitializeProjectChoices()
    {
        if (!isolatedTestWindow) customProjects.AddRange(ReadCustomProjects());
        FiledProjectBox.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(async (_, e) =>
        {
            if (e.OriginalSource is not Button { Tag: Ui.DeleteItemTag, DataContext: ProjectChoice { IsCustom: true } choice }) return;
            e.Handled = true;
            if (!FiledProjectBox.IsEnabled) return; // closing: no new change
            if (projectRemovals.TryGetValue(choice.Name, out var pending) && !pending.IsCompleted) return;
            await (projectRemovals[choice.Name] = TrackProjectChange(RemoveCustomProjectAsync(choice.Name)));
        }));
        Ui.DeleteRowsWithKeyboard(FiledProjectBox);
        FiledProjectBox.PreviewKeyDown += ProjectMenuKeys;
        SetFiledProject(SessionDefaults.DefaultProject);
    }

    // Keyboard reach for the add action under the list: Down from the last entry, Up back; Enter or Space activates it.
    private void ProjectMenuKeys(object sender, KeyEventArgs e)
    {
        if (!FiledProjectBox.IsDropDownOpen) return;
        int last = FiledProjectBox.Items.Count - 1;
        if (e.Key == Key.Down && e.OriginalSource is ComboBoxItem row && FiledProjectBox.ItemContainerGenerator.IndexFromContainer(row) == last)
        { AddProjectButton.Focus(); e.Handled = true; }
        else if (e.Key == Key.Up && ReferenceEquals(e.OriginalSource, AddProjectButton))
        { (FiledProjectBox.ItemContainerGenerator.ContainerFromIndex(last) as ComboBoxItem)?.Focus(); e.Handled = true; }
    }

    /// <summary>Shows <paramref name="project"/> as the meeting's project, listing it for this meeting if it is neither preset nor custom.</summary>
    private void SetFiledProject(string? project)
    {
        // Kept exactly as filed, so an unchanged meeting never looks edited.
        string value = string.IsNullOrWhiteSpace(project) ? SessionDefaults.DefaultProject : project;
        var choices = PresetProjects.Select(name => new ProjectChoice(name, false))
            .Concat(customProjects.Select(name => new ProjectChoice(name, true))).ToList();
        if (!choices.Any(choice => string.Equals(choice.Name, value, StringComparison.Ordinal)))
            choices.Add(new ProjectChoice(value, false));
        FiledProjectBox.ItemsSource = choices;
        FiledProjectBox.SelectedItem = choices.First(choice => string.Equals(choice.Name, value, StringComparison.Ordinal));
    }

    // Only the synthetic WPF harness reads this: the notice shown instead of adding a project.
    private Action<string>? projectNoticeForSmoke;

    private async void AddProject_Click(object sender, RoutedEventArgs e)
    {
        FiledProjectBox.IsDropDownOpen = false;
        if (!FiledProjectBox.IsEnabled || !AddProjectButton.IsEnabled) return;
        await TrackProjectChange(AddProjectAsync());
    }

    private Task TrackProjectChange(Task work)
    {
        projectListChanges.RemoveAll(task => task.IsCompleted);
        projectListChanges.Add(work);
        return projectListWork = work;
    }

    /// <summary>Waits for every add and removal under way. A failure was already reported by the click that started it.</summary>
    private async Task ProjectChangesSavedAsync()
    {
        foreach (var work in projectListChanges.ToArray())
            try { await work; } catch { }
    }

    // The list is read and saved in the background (another window can hold it for a moment), so this window stays usable
    // meanwhile. A project that could not be added is not chosen, and the notice says why.
    private async Task AddProjectAsync()
    {
        // The add belongs to the meeting and project shown at the click; reading the list first can wait behind another change.
        string? meeting = selectedMeetingDirectory;
        string chosen = FiledProject;
        bool StillShown() => string.Equals(selectedMeetingDirectory, meeting, StringComparison.OrdinalIgnoreCase) && FiledProject == chosen;
        AddProjectButton.IsEnabled = false;
        try
        {
            // Room and duplicates are judged on the list as saved now: another window may have added or removed projects.
            await ReloadCustomProjectsAsync();
            // Closing, or the user moved to another meeting or project before the name sheet could open: nothing has been
            // typed yet, so the add is dropped rather than asked over another meeting.
            if (!FiledProjectBox.IsEnabled || !StillShown()) return;
            if (customProjects.Count >= MaximumCustomProjects) { ShowProjectListFull(); return; }
            var names = PresetProjects.Concat(customProjects).ToArray();
            string? name = projectNamePromptForSmoke is { } smoke ? smoke()
                : AppDialog.Prompt(this, UiText.T("添加自定义项目"), UiText.T("项目名称"), "", UiText.T("添加"), UiText.T("取消"),
                    text => ProjectNameProblem(text, names));
            if (name is null) return;
            name = name.Trim();
            if (name.Length is < 1 or > MaximumProjectLength || name.Any(char.IsControl)) return;
            // An existing entry that differs only in case is chosen as listed.
            string? listed = names.FirstOrDefault(item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
            if (listed is null)
            {
                // Saved now, the meeting's information would keep the project this one is about to replace.
                projectSavingFor = meeting; UpdateExportControls();
                if (!await ChangeCustomProjectsAsync(add: name)) return;
                listed = PresetProjects.Concat(customProjects).FirstOrDefault(item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase)) ?? name;
            }
            // Chosen for the meeting it was added for, unless the user has moved to another meeting or chosen another
            // project meanwhile; the meeting shown then keeps its choice and is offered the longer list.
            SetFiledProject(StillShown() ? listed : FiledProject);
        }
        finally
        {
            AddProjectButton.IsEnabled = true;
            if (projectSavingFor is not null) { projectSavingFor = null; UpdateExportControls(); }
        }
    }

    // Never drop an earlier project to make room: the user decides which one goes.
    private void ShowProjectListFull() =>
        ShowProjectNotice(UiText.T("添加自定义项目"), UiText.F($"自定义项目已达 {MaximumCustomProjects} 个，请先删除不用的项目再添加。"));

    // The project list belongs to no meeting and the information page has no status line: say it in a notice.
    private void ShowProjectNotice(string heading, string message)
    {
        if (projectNoticeForSmoke is { } notice) notice(message);
        else if (!isolatedTestWindow) AppDialog.Inform(this, heading, message);
    }

    private static string? ProjectNameProblem(string text, IEnumerable<string> names) =>
        text.Length == 0 ? UiText.T("请输入项目名称。")
        : text.Length > MaximumProjectLength || text.Any(char.IsControl) ? UiText.T("项目名称最多 100 字，且不能包含换行等控制字符。")
        : names.Any(item => string.Equals(item, text, StringComparison.OrdinalIgnoreCase)) ? UiText.T("列表里已有这个项目。")
        : null;

    private async Task RemoveCustomProjectAsync(string name)
    {
        if (!customProjects.Any(item => string.Equals(item, name, StringComparison.Ordinal)) || !await ChangeCustomProjectsAsync(remove: name)) return;
        // The meeting shown keeps its choice; it is only no longer offered to other meetings. A pop-up still open stays open.
        bool open = FiledProjectBox.IsDropDownOpen;
        SetFiledProject(FiledProject);
        FiledProjectBox.IsDropDownOpen = open;
    }

    private IEnumerable<string> ReadCustomProjects()
    {
        try
        {
            string path = ProjectsPath; RejectReparseAncestors(path);
            return ProjectListStore.Read(path) ?? [];
        }
        catch { return []; /* A damaged list must not prevent recording; the presets remain. */ }
    }

    // Shows the list as saved now. A list that cannot be read now leaves the one shown as it is.
    private async Task ReloadCustomProjectsAsync()
    {
        if (ProjectListFile is not { } path) return;
        await projectListGate.WaitAsync();
        try
        {
            IReadOnlyList<string>? saved;
            try { saved = await Task.Run(() => { RejectReparseAncestors(path); return ProjectListStore.Read(path); }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return; }
            if (saved is null || saved.SequenceEqual(customProjects, StringComparer.Ordinal)) return;
            customProjects.Clear(); customProjects.AddRange(saved);
            SetFiledProject(FiledProject);
        }
        finally { projectListGate.Release(); }
    }

    /// <summary>
    /// Adds or removes one project in the list as saved now, so two windows sharing it (two Windows sessions using one
    /// data folder) keep each other's changes; the list shown becomes the saved one. Waiting for another window and
    /// writing happen in the background. False when the list is full or could not be saved; a notice says which.
    /// </summary>
    private async Task<bool> ChangeCustomProjectsAsync(string? add = null, string? remove = null)
    {
        await projectListGate.WaitAsync();
        try
        {
            IReadOnlyList<string>? names;
            if (ProjectListFile is not { } path) names = ProjectListStore.Apply(customProjects, add, remove);
            else
            {
                var shown = customProjects.ToArray();
                try { names = await Task.Run(() => { RejectReparseAncestors(path); return ProjectListStore.Change(path, shown, add, remove); }); }
                catch (Exception ex) { ShowProjectNotice(UiText.T("项目列表未能保存"), ex.Message); return false; }
            }
            if (names is null) { ShowProjectListFull(); return false; }
            customProjects.Clear(); customProjects.AddRange(names);
            return true;
        }
        finally { projectListGate.Release(); }
    }
}

/// <summary>
/// The user's own project names, kept beside the language preference. Writing and reading share one capacity:
/// anything the app can save it can read back (200 names of up to 100 characters).
/// </summary>
internal static class ProjectListStore
{
    internal const int MaximumNames = 200, MaximumLength = 100, MaximumFileBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        // Chinese names stay readable in the file; characters unsafe in HTML are still escaped.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
    };

    /// <summary>
    /// The saved names, an empty list when there is no file, or null when the file's content cannot be used. A file that
    /// cannot be opened at the moment throws: it may be fine, so it is never set aside for that.
    /// </summary>
    internal static IReadOnlyList<string>? Read(string path)
    {
        if (!File.Exists(path)) return [];
        if (new FileInfo(path).Length > MaximumFileBytes) return null;
        // Bytes that are not text in UTF-8 (or UTF-16 with its mark) make the content unusable: read with replacement
        // characters instead, the names would be saved back garbled by the next change, without the original set aside.
        if (Decode(File.ReadAllBytes(path)) is not { } text) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            if (!document.RootElement.TryGetProperty("custom", out var custom) || custom.ValueKind != JsonValueKind.Array) return null;
            return custom.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!.Trim())
                .Where(item => item.Length is >= 1 and <= MaximumLength && !item.Any(char.IsControl) &&
                    !MainWindow.PresetProjects.Contains(item, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaximumNames).ToArray();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    // Strict, with no guessing of older encodings: UTF-8 with or without its mark, or UTF-16 with its mark.
    private static string? Decode(byte[] bytes)
    {
        ReadOnlySpan<byte> data = bytes;
        try
        {
            if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) return new System.Text.UTF8Encoding(false, true).GetString(data[3..]);
            if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return new System.Text.UnicodeEncoding(false, false, true).GetString(data[2..]);
            if (data.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return new System.Text.UnicodeEncoding(true, false, true).GetString(data[2..]);
            return new System.Text.UTF8Encoding(false, true).GetString(data);
        }
        catch (System.Text.DecoderFallbackException) { return null; }
    }

    /// <summary>The names with one added (unless listed already, in any case, or preset) and one removed; null when adding would pass the limit.</summary>
    internal static IReadOnlyList<string>? Apply(IReadOnlyList<string> names, string? add, string? remove)
    {
        var result = names.Where(item => remove is null || !string.Equals(item, remove, StringComparison.OrdinalIgnoreCase)).ToList();
        if (add is null || result.Contains(add, StringComparer.OrdinalIgnoreCase) || MainWindow.PresetProjects.Contains(add, StringComparer.OrdinalIgnoreCase))
            return result;
        if (result.Count >= MaximumNames) return null;
        result.Add(add);
        return result;
    }

    /// <summary>
    /// Applies one change to the list as saved now and saves the result, under a lock file, so windows sharing the list
    /// never save over each other's changes. A saved list whose content cannot be used is renamed aside, never
    /// overwritten, and the names the window shows stand in for it. Returns the saved names, or null (nothing written)
    /// when adding would pass the limit.
    /// </summary>
    internal static IReadOnlyList<string>? Change(string path, IReadOnlyList<string> shown, string? add, string? remove)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var held = Lock(path);
        var saved = Read(path);
        var names = Apply(saved ?? shown, add, remove);
        if (names is null) return null;
        Write(path, names, keepExisting: saved is null);
        return names;
    }

    internal static TimeSpan LockTimeout = TimeSpan.FromSeconds(5);

    // An exclusively opened projects.json.lock beside the list; it stays in place, and only a held one means anything.
    private static FileStream Lock(string path)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
            {
                if (clock.Elapsed >= LockTimeout) throw new IOException(UiText.T("另一个窗口正在修改项目列表，请稍后再试。"), ex);
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// Replaces the list in one rename. With <paramref name="keepExisting"/> (the file there could not be read), that
    /// file is first renamed aside, so the user's earlier list is never overwritten.
    /// </summary>
    internal static void Write(string path, IReadOnlyList<string> names, bool keepExisting = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (keepExisting && File.Exists(path))
            File.Move(path, path + ".unreadable-" + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture));
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, new { schemaVersion = 1, custom = names }, Options);
            stream.Flush(true);
        }
        // A file just written can be held open for a moment by another program, which blocks the rename: retry it.
        for (int attempt = 1; ; attempt++)
        {
            try { File.Move(pending, path, true); return; }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 5) { Thread.Sleep(50 * attempt); }
            catch
            {
                try { File.Delete(pending); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }
    }
}
