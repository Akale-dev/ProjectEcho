using System.IO;
using System.Windows;
using Microsoft.Win32;
using ProjectEcho.Core;
using ProjectEcho.Export;

namespace ProjectEcho.App;

public partial class MainWindow
{
    private bool selectedMeetingImported;
    private CancellationTokenSource? batchImportCancellation;
    private Action<string>? importNoticeOverride;

    private bool ShowLibraryDrop(IDataObject data, DragDropEffects allowed)
    {
        bool canCopy = data.GetDataPresent(DataFormats.FileDrop, autoConvert: false) &&
            allowed.HasFlag(DragDropEffects.Copy) && ImportAudioButton.IsEnabled;
        LibraryDropOutline.Visibility = canCopy ? Visibility.Visible : Visibility.Collapsed;
        return canCopy;
    }

    private void Library_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)) return;
        e.Effects = ShowLibraryDrop(e.Data, e.AllowedEffects) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Library_DragLeave(object sender, DragEventArgs e) => LibraryDropOutline.Visibility = Visibility.Collapsed;

    private void Library_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)) return;
        bool accepted = ShowLibraryDrop(e.Data, e.AllowedEffects);
        LibraryDropOutline.Visibility = Visibility.Collapsed;
        e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (accepted) ImportDroppedAudio(e.Data);
    }

    private void ImportDroppedAudio(IDataObject data)
    {
        if (ImportAudioButton.IsEnabled && data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] { Length: > 0 } files)
            backgroundWork = ImportAudioFromPickerAsync(files);
    }


    private void ImportAudio_Click(object sender, RoutedEventArgs e)
    {
        if (!ImportAudioButton.IsEnabled) return;
        NavigateTo(1);
        var picker = new OpenFileDialog
        {
            Title = UiText.T("导入本地录音（复制原件，不修改源文件）"),
            Filter = UiText.T("音频录音|*.wav;*.mp3;*.m4a"), CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return;
        backgroundWork = ImportAudioFromPickerAsync([picker.FileName]);
    }

    private async Task ImportAudioFromPickerAsync(IReadOnlyList<string> files)
    {
        if (!ImportAudioButton.IsEnabled || batchImportCancellation is not null) return;
        using var cancellation = new CancellationTokenSource();
        batchImportCancellation = cancellation;
        var failures = new List<string>();
        UpdateControls();
        try
        {
            foreach (string file in files)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (WindowCloseRequested) break;
                if (!SessionRules.CanStart(state))
                {
                    failures.Add(UiText.T("录音已开始，余下文件尚未导入。"));
                    break;
                }
                try
                {
                    if (!AudioImportService.SupportsExtension(file))
                        throw new InvalidDataException(UiText.T("请选择 WAV、MP3 或 M4A 文件。"));
                    await ImportAudioFileAsync(file, cancellation.Token);
                    // Selecting the published meeting may start its automatic subtitle load.
                    await transcriptWork.WaitAsync(cancellation.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { failures.Add(Path.GetFileName(file) + " · " + ex.Message); }
            }
        }
        catch (OperationCanceledException)
        { RecoveryStatus.Text = UiText.T("已取消余下文件的导入。"); }
        finally { batchImportCancellation = null; UpdateControls(); }
        if (failures.Count > 0 && !WindowCloseRequested)
        {
            RecoveryStatus.Text = string.Join(Environment.NewLine, failures);
            if (importNoticeOverride is not null) importNoticeOverride(RecoveryStatus.Text);
            else AppDialog.Inform(this, UiText.T("部分录音未能导入"), RecoveryStatus.Text);
        }
    }

    // The file name is all that is known about an outside recording, so it names the meeting (same limits as a filed title).
    private static string? ImportTitle(string path)
    {
        string name = new string(Path.GetFileNameWithoutExtension(path).Where(character => !char.IsControl(character)).ToArray()).Trim();
        return name.Length == 0 ? null : name.Length > 200 ? name[..200] : name;
    }

    // Shared by the user action and the real WPF integration test; no synthetic meeting metadata.
    private async Task<ImportedAudioMeeting> ImportAudioFileAsync(string sourcePath, CancellationToken token = default)
    {
        EnsureDataRootAvailable();
        if (!SessionRules.CanStart(state) || WindowCloseRequested || exportBusy || TextWorkActive || recoveryBusy)
            throw new InvalidOperationException(UiText.T("请等待当前录音保存或文件任务结束后再导入。"));
        exportBusy = true;
        activeProcessingLogCategory = "import";
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        exportCancellation = cancellation;
        string targetRoot = RecordingsRoot;
        var snapshotWhisperDefaults = PrepareNewMeetingWhisperDefaults();
        RecoveryStatus.Text = UiText.T("正在复制原件、读取至音频末尾并生成完整回放文件…可取消。");
        UpdateControls();
        try
        {
            string? title = ImportTitle(sourcePath);
            var result = await Task.Run(() => AudioImportService.Import(sourcePath, targetRoot, cancellation.Token, title), cancellation.Token);
            snapshotWhisperDefaults(result.MeetingDirectory);
            renderedMeetings[result.MeetingDirectory] = result.Mix;
            SetMeetingExportStatus(result.MeetingDirectory,
                UiText.T("外部录音已导入；回放时间从文件 0 秒开始。\n") + string.Join(Environment.NewLine, result.Mix.Warnings), persist: true);
            if (!WindowCloseRequested && SessionRules.CanStart(state))
            {
                RefreshRecovery_Click(this, new RoutedEventArgs());
                await startupLibraryWork;
                if (WindowCloseRequested || !SessionRules.CanStart(state)) return result;
                SelectMeeting(result.MeetingDirectory);
                if (RecoveryBox.ItemsSource is IEnumerable<RecordingDirectory> entries)
                    RecoveryBox.SelectedItem = entries.FirstOrDefault(x => x.Path == result.MeetingDirectory);
            }
            RecoveryStatus.Text = UiText.F($"录音导入完成：{result.Mix.DurationUs / 1_000_000d:F3} 秒。原件副本和完整回放已校验。\n可前往“转写与字幕”导入字幕或运行本地识别。");
            return result;
        }
        finally
        {
            exportCancellation = null; exportBusy = false; UpdateControls();
            if (!WindowCloseRequested) await DrainMixQueueAsync();
        }
    }
}
