using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace ProjectEcho.App;

public partial class MainWindow
{
    private string PreferencesPath => Path.Combine(projectRoot,
        File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.json")) ? "Data" : ".local", "settings", "interface.json");

    private string ReadInterfaceLanguage()
    {
        try
        {
            string path = PreferencesPath; RejectReparseAncestors(path);
            if (File.Exists(path) && new FileInfo(path).Length <= 4096)
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.TryGetProperty("language", out var language)) return language.GetString() ?? "zh-CN";
            }
        }
        catch { /* A damaged preference must not prevent recording. */ }
        return "zh-CN";
    }

    private bool synchronizingLanguage;

    private void InterfaceLanguage_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || synchronizingLanguage || InterfaceLanguageBox.SelectedItem is not ComboBoxItem { Tag: string code } ||
            code == UiText.Language) return;
        ChangeLanguage(code, persist: true);
    }

    internal void ChangeLanguage(string code, bool persist)
    {
        UiText.SetLanguage(code);
        UpdateLanguageLabel();
        UpdateNavigation(); UpdateControls();
        MeetingCountText.Text = libraryRead ? UiText.F($"{RecoveryBox.Items.Count} 场会议") + (LibraryFilterActive ? UiText.T(" · 已筛选") : "")
            : UiText.T("点击会议库读取历史");
        LibraryFilterButton.ToolTip = UiText.T(LibraryFilterActive ? "筛选和排序会议（已筛选）" : "筛选和排序会议");
        EnvironmentText.Text = UiText.F($"Windows build {Environment.OSVersion.Version.Build} · {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture} · NAudio 3.1.0 · 不采集的预检");
        // Reevaluate display-only row labels. User-authored titles/text are never converted. The subtitle lists are
        // rebuilt, not just redrawn: translated names can make two subtitles read the same.
        RecoveryBox.Items.Refresh(); RelabelRevisionLists();
        if (!persist) return;
        try
        {
            string path = PreferencesPath; RejectReparseAncestors(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new { schemaVersion = 1, language = UiText.Language });
                stream.Flush(true);
            }
            RejectReparseAncestors(path); File.Move(pending, path, true);
        }
        catch (Exception ex) { SetStatus(UiText.T("语言已切换，但偏好未能保存：") + ex.Message); }
    }

    // Language names are shown in their own language; the pop-up follows whatever language is active.
    private void UpdateLanguageLabel()
    {
        if (InterfaceLanguageBox is null) return;
        synchronizingLanguage = true;
        try
        {
            InterfaceLanguageBox.SelectedItem = InterfaceLanguageBox.Items.Cast<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag as string == UiText.Language);
        }
        finally { synchronizingLanguage = false; }
    }
}
