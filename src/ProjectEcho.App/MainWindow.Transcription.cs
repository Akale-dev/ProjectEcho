using System.Globalization;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ProjectEcho.Core;
using ProjectEcho.Core.Transcription;
using ProjectEcho.Export;

namespace ProjectEcho.App;

public partial class MainWindow
{
    private TranscriptionView? transcriptionView;
    private AsrSetupHelpWindow? asrSetupHelp;
    private string? transcriptMeeting, importFile, mappingFile, whisperExecutable, whisperModel;
    private bool transcriptBusy, updatingRevisions, loadingWhisperConfiguration;
    private string? transcriptAutoLoadMeeting;
    private Task transcriptWork = Task.CompletedTask;
    private CancellationTokenSource? transcriptCancellation;
    private CancellationTokenSource? recognitionCancellation;
    private string? shortOperationMeeting;
    private (string Directory, string RevisionId)? pendingRecognitionRevision;
    private Task recognitionWork = Task.CompletedTask;
    private bool TextWorkActive => transcriptBusy || recognitionCancellation is not null;
    private TranscriptRevision? visibleRevision;
    private TranscriptRow? visibleSegment;
    private readonly Dictionary<(string Directory, string Revision), TranscriptRevisionDraft> transcriptDrafts = new();
    private readonly Dictionary<string, string> reviewSelections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Directory, string Revision), string> segmentSelections = new();
    private (string Path, long Milliseconds)? pendingTranscriptSeek;
    private bool playbackOpened, transcriptOwnsPlayer;
    private sealed record RevisionRow(TranscriptRevision Revision)
    {
        // The subtitle's own name (M3.2 on); earlier versions show a name derived from their provenance.
        public string Name => TranscriptService.DisplayName(Revision, UiText.T("修订"));
        /// <summary>Another listed subtitle has the same name (earlier versions can): the time then shows seconds and the version ID.</summary>
        public bool Ambiguous { get; init; }
        public string TimeLabel => Revision.ImportedAt.ToLocalTime().ToString(Ambiguous ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) +
            (Ambiguous ? " · " + Revision.RevisionId[..Math.Min(8, Revision.RevisionId.Length)] : "");
        public string Label => $"{Name} · {TimeLabel}";
        // Screen readers and automation read an item through ToString.
        public override string ToString() => Label;
    }

    // Newest first, with same-named subtitles told apart.
    private static RevisionRow[] RevisionRows(IEnumerable<TranscriptRevision> revisions)
    {
        var ordered = revisions.OrderByDescending(revision => revision.ImportedAt).ToArray();
        var repeated = ordered.GroupBy(revision => TranscriptService.DisplayName(revision, UiText.T("修订")).Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).SelectMany(group => group).Select(revision => revision.RevisionId).ToHashSet(StringComparer.Ordinal);
        return ordered.Select(revision => new RevisionRow(revision) { Ambiguous = repeated.Contains(revision.RevisionId) }).ToArray();
    }
    // WPF's selector indexes rows by hash. Mutable PropertyChanged subscriptions
    // must not change equality/hash as record-generated event-field equality would.
    private sealed class TranscriptRow(string directory, TranscriptRevision revision, TranscriptSegment segment, string title,
        TranscriptRevisionDraft? draft = null, Func<long?>? audioDuration = null) : INotifyPropertyChanged
    {
        public string Directory { get; } = directory;
        public TranscriptRevision Revision { get; } = revision;
        public TranscriptSegment Segment { get; } = segment;
        public string Title { get; } = title;
        public TranscriptRevisionDraft? Draft { get; } = draft;
        private TranscriptSegment DisplaySegment => Draft?.TryGetSegment(Segment, out var updated, out _) == true ? updated : Segment;
        public string TimeLabel => DisplaySegment.StartMs is { } ms ? TimelineTimestamp.FromMilliseconds(ms) : UiText.T("无时间");
        public string Label => $"{Title} · {TimeLabel} · {Draft?.InputFor(Segment).Text ?? Segment.Text}";
        public string Text => Draft?.InputFor(Segment).Text ?? Segment.Text;
        private bool isPlaying;
        // Display only: marks the cue under the playback position on the review page.
        public bool IsPlaying
        {
            get => isPlaying;
            set { if (isPlaying == value) return; isPlaying = value; PropertyChanged?.Invoke(this, new(nameof(IsPlaying))); }
        }
        public string? TimingIssue => (Draft ?? new(Revision)).TimingErrorFor(Segment, audioDuration?.Invoke()) is { } issue ? UiText.T(issue) : null;
        public bool HasTimingIssue => TimingIssue is not null;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void RefreshDraftLabel()
        {
            PropertyChanged?.Invoke(this, new(nameof(Label)));
            PropertyChanged?.Invoke(this, new(nameof(Text)));
            PropertyChanged?.Invoke(this, new(nameof(TimeLabel)));
            PropertyChanged?.Invoke(this, new(nameof(TimingIssue)));
            PropertyChanged?.Invoke(this, new(nameof(HasTimingIssue)));
        }
    }

    private void InitializeTranscription()
    {
        var view = transcriptionView = new TranscriptionView();
        TranscriptionContent.Content = view;
        view.ImportFileButton.Click += (_, _) => PickTranscriptFile();
        view.MappingFileButton.Click += (_, _) => PickMappingFile();
        view.ClearMappingButton.Click += (_, _) => { mappingFile = null; view.PartBox.Clear(); view.MappingFileText.Text = UiText.T("未使用分片映射：字幕按完整会议时间导入。"); };
        view.ImportButton.Click += (_, _) => StartTranscriptWork(ImportTranscriptAsync, "edit");
        view.RefreshButton.Click += (_, _) => StartTranscriptWork(() => LoadTranscriptVersionsAsync(), reportReviewErrors: true);
        view.WorkspaceTabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.Source, view.WorkspaceTabs)) { EnsureTranscriptVersions(); UpdateMeetingChrome(); }
        };
        view.RevisionBox.SelectionChanged += (_, _) =>
        {
            if (!updatingRevisions && view.RevisionBox.SelectedItem is RevisionRow row && transcriptMeeting is { } directory)
                DisplayRevision(directory, row.Revision);
        };
        view.SegmentsBox.SelectionChanged += (_, _) => SelectTranscriptSegment();
        view.SegmentInvoked += (_, _) => SeekTranscript();
        view.CopySegmentRequested += (_, _) => CopyTranscriptSegment();
        view.CopySegmentButton.Click += (_, _) => CopyTranscriptSegment();
        view.SearchButton.Click += (_, _) => StartTranscriptWork(SearchTranscriptsAsync, reportReviewErrors: true);
        view.SaveSubtitleButton.Click += (_, _) => StartTranscriptWork(OverwriteTranscriptRevisionAsync, "edit", visibleSegment?.Directory);
        view.SaveRevisionButton.Click += (_, _) => SaveTranscriptRevisionAs();
        view.RevisionDeleteRequested += (_, item) => { if (item is RevisionRow row) DeleteTranscriptRevision(row); };
        SuggestImportName([]);
        view.ProviderBox.TextChanged += (_, _) => { if (!suggestingImportName) { importNameEdited = true; importNameEdits++; } };
        view.RevertSegmentButton.Click += (_, _) => RevertSelectedTranscriptSegment();
        view.EditBox.TextChanged += (_, _) => TranscriptDraftInputChanged();
        view.StartTimestampBox.TextChanged += (_, _) => TranscriptDraftInputChanged();
        view.EndTimestampBox.TextChanged += (_, _) => TranscriptDraftInputChanged();
        view.ExportSubtitlesButton.Click += (_, _) => PickTranscriptExport();
        view.ExportWordTimesButton.Click += (_, _) => PickWordTimesExport();
        view.FindTimingErrorButton.Click += (_, _) => StartTranscriptWork(FindNextTranscriptTimingErrorAsync, reportReviewErrors: true);
        view.ExportTextButton.Click += (_, _) => PickTranscriptTextExport();
        view.SeekButton.Click += (_, _) => SeekTranscript();
        view.PlayListeningButton.Click += Playback_Click;
        view.PauseListeningButton.Click += PausePlayback_Click;
        view.PlaybackPositionSlider.ValueChanged += ReplayPosition_Changed;
        view.PlaybackSpeedBox.SelectionChanged += PlaybackSpeed_Changed;
        view.StopListeningButton.Click += (_, _) => { pendingTranscriptSeek = null; StopPlayback_Click(this, new RoutedEventArgs()); };
        view.WhisperExeButton.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Title = UiText.T("选择可信的本地 whisper.cpp CLI"), Filter = UiText.T("Windows 程序|*.exe"), CheckFileExists = true };
            if (picker.ShowDialog(this) == true) { whisperExecutable = picker.FileName; view.WhisperExeText.Text = whisperExecutable; if (WhisperFileIssue(whisperExecutable, true) is null) ClearValidationIssue(view.WhisperExeButton); SelectBundledWhisperForHardware(); }
        };
        view.WhisperModelButton.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Title = UiText.T("选择已下载并核对许可的 whisper.cpp 模型"), Filter = UiText.T("模型文件|*.bin|所有文件|*.*"), CheckFileExists = true };
            if (picker.ShowDialog(this) == true) { whisperModel = picker.FileName; view.WhisperModelText.Text = whisperModel; if (WhisperFileIssue(whisperModel, false) is null) ClearValidationIssue(view.WhisperModelButton); }
        };
        view.SaveConfigurationButton.Click += (_, _) => SaveWhisperConfiguration();
        view.WhisperExeHelpButton.Click += (_, _) => ShowAsrSetupHelp(0);
        view.WhisperModelHelpButton.Click += (_, _) => ShowAsrSetupHelp(1);
        view.RunWhisperButton.Click += (_, _) =>
        {
            if (TryValidateWhisperConfiguration(requireAudio: true, out _)) StartTranscriptWork(RunWhisperAsync, "asr");
        };
        view.CancelButton.Click += (_, _) =>
        {
            CurrentTextCancellation()?.Cancel();
            view.StatusText.Text = UiText.T("正在取消并等待文字任务收尾…");
        };
        AttachPlaybackPlayer(player);
        TrackValidationCorrection(view.ThreadsBox, () => ValidNumber(view.ThreadsBox.Text, 1, 64));
        TrackValidationCorrection(view.GpuDeviceBox, () => ValidNumber(view.GpuDeviceBox.Text, 0, 63));
        TrackValidationCorrection(view.HardwareBox, () => Enum.TryParse<LocalTranscriptionHardware>((view.HardwareBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var hardware) && Enum.IsDefined(hardware));
        view.HardwareBox.SelectionChanged += (_, _) => SelectBundledWhisperForHardware();
        TrackValidationCorrection(view.LanguageBox, () => view.LanguageBox.SelectedItem is ComboBoxItem);
        TrackValidationCorrection(view.ModelLicenseBox, () => view.ModelLicenseBox.IsChecked == true);
        TrackValidationCorrection(view.InitialPromptBox, () => view.InitialPromptBox.Text.Length <= 4000 && !view.InitialPromptBox.Text.Contains('\0'));
        LoadWhisperConfiguration();
        InitializeMeetingWhisperPromptPersistence();
    }

    private void ShowAsrSetupHelp(int topic)
    {
        if (asrSetupHelp is null)
        {
            var window = new AsrSetupHelpWindow(topic) { Owner = this };
            foreach (object key in Resources.Keys) window.Resources[key] = Resources[key];
            asrSetupHelp = window;
            window.Closed += (_, _) => { if (ReferenceEquals(asrSetupHelp, window)) asrSetupHelp = null; };
            window.Show();
        }
        else { asrSetupHelp.TopicTabs.SelectedIndex = topic; asrSetupHelp.Activate(); }
    }

    private void AttachPlaybackPlayer(MediaPlayer ownedPlayer, string? meetingDirectory = null)
    {
        ownedPlayer.MediaOpened += (_, _) =>
        {
            // MediaOpened is asynchronous. A closed/replaced player's late event
            // must never consume a newer request, including one for the same URI.
            if (!ReferenceEquals(ownedPlayer, player) || !transcriptOwnsPlayer || player.Source is null) return;
            playbackOpened = true;
            ResetDisplayPlaybackClock();
            playbackDurationMs ??= player.NaturalDuration.HasTimeSpan ? (long)player.NaturalDuration.TimeSpan.TotalMilliseconds : null;
            UpdateReplayControls();
            var pending = pendingTranscriptSeek;
            if (pending is null) return;
            pendingTranscriptSeek = null;
            if (WindowCloseRequested || deletingMeeting || !SessionRules.CanPlayback(state)) { ResetTranscriptPlayback(); return; }
            if (!string.Equals(player.Source?.LocalPath, pending.Value.Path, StringComparison.OrdinalIgnoreCase)) return;
            try { PlayTranscriptPosition(pending.Value.Milliseconds); }
            catch (Exception ex)
            {
                ResetTranscriptPlayback();
                transcriptionView!.StatusText.Text = UiText.T("回听未启动：") + ex.Message;
                LogMeeting(meetingDirectory, "diagnostic", transcriptionView.StatusText.Text, "error");
                ReportReviewError(transcriptionView.StatusText.Text);
            }
        };
        ownedPlayer.MediaFailed += (_, e) =>
        {
            HandlePlaybackFailure(ownedPlayer, meetingDirectory, e.ErrorException);
        };
        ownedPlayer.MediaEnded += (_, _) =>
        {
            if (ReferenceEquals(ownedPlayer, player) && transcriptOwnsPlayer)
            {
                playbackPaused = true; UpdatePlaybackTransport();
                ResetDisplayPlaybackClock(); UpdatePlaybackPosition();
                transcriptionView!.StatusText.Text = UiText.T("本场录音已播放到结尾；可单击任意带时间的字幕重新回听。");
            }
        };
    }

    private void ResetTranscriptPlayback()
    {
        ClearSavedMixPlaybackRequest();
        double volume = player.Volume; bool muted = player.IsMuted;
        pendingTranscriptSeek = null; playbackOpened = false; transcriptOwnsPlayer = false;
        player.Stop(); player.Close();
        player.Volume = volume; player.IsMuted = muted;
        playbackPaused = false; playbackDurationMs = null;
        ResetDisplayPlaybackClock();
        UpdatePlaybackTransport();
        UpdatePlaybackPosition();
        UpdateReplayControls();
    }

    private void HandlePlaybackFailure(MediaPlayer ownedPlayer, string? meetingDirectory, Exception error)
    {
        // The source meeting is captured with this player. A late event from an
        // old/closed player must not be assigned to the currently selected meeting.
        if (!ReferenceEquals(ownedPlayer, player) || !transcriptOwnsPlayer || WindowCloseRequested) return;
        ResetTranscriptPlayback();
        string message = UiText.T("回放失败：") + error.Message;
        StatusBox.Text = message;
        LogMeeting(meetingDirectory, "diagnostic", message, "error");
        transcriptionView!.StatusText.Text = UiText.T("回听失败，可重新单击字幕重试：") + error.Message;
        ReportReviewError(transcriptionView.StatusText.Text);
    }

    private void ReplaceTranscriptPlayer(string? meetingDirectory = null)
    {
        // Preserve the user's volume/mute settings across a new media session.
        double volume = player.Volume; bool muted = player.IsMuted;
        ResetTranscriptPlayback();
        player = new MediaPlayer { Volume = volume, IsMuted = muted };
        AttachPlaybackPlayer(player, meetingDirectory);
        transcriptOwnsPlayer = true;
    }

    private void PlayTranscriptPosition(long milliseconds)
    {
        // The decoded mix timeline is the authority (validated by SeekTranscript).
        // WPF/Windows can round M4A NaturalDuration down to a whole second, so it
        // must not reject a valid subtitle near the end of that listening copy.
        if (!player.HasAudio) throw new InvalidDataException(UiText.T("回听文件未包含可播放音频。"));
        SeekPlaybackMilliseconds(milliseconds);
        player.Play();
        playbackPaused = false; UpdatePlaybackTransport();
        ResetDisplayPlaybackClock();
        transcriptionView!.StatusText.Text = UiText.F($"正在从 {TimelineTimestamp.FromMilliseconds(milliseconds)} 回听；字幕时间为近似值，请结合声音核对。");
    }

    private void UpdateTranscriptionControls()
    {
        if (transcriptionView is not { } view) return;
        SwitchMeetingWhisperConfiguration(selectedMeetingDirectory);
        if (string.IsNullOrEmpty(whisperExecutable)) view.WhisperExeText.Text = UiText.T("未配置程序");
        if (string.IsNullOrEmpty(whisperModel)) view.WhisperModelText.Text = UiText.T("未配置模型");
        bool open = !WindowCloseRequested && !deletingMeeting && DataRootAvailable, selected = selectedMeetingDirectory is not null;
        if ((!open || !SessionRules.CanPlayback(state)) && (pendingTranscriptSeek is not null || transcriptOwnsPlayer))
            ResetTranscriptPlayback();
        if (!string.Equals(transcriptMeeting, selectedMeetingDirectory, StringComparison.OrdinalIgnoreCase))
        {
            RememberTranscriptDraft();
            transcriptMeeting = selectedMeetingDirectory;
            transcriptAutoLoadMeeting = null;
            visibleRevision = null; visibleSegment = null;
            view.RevisionBox.ItemsSource = null; view.SegmentsBox.ItemsSource = null; ClearTranscriptEditor();
            PruneCleanTranscriptDrafts();
            mappingFile = null; view.PartBox.Clear();
            view.MappingFileText.Text = UiText.T("未使用分片映射：字幕按完整会议时间导入。");
            // The name field belongs to the meeting shown: reset it at once, then number it once its names are read.
            importNameEdited = false; SuggestImportName([]); RefreshImportNameSuggestion();
        }
        view.MeetingText.Text = selected ? UiText.T("当前会议：") + SelectedMeetingText.Text : UiText.T("先在会议库选择一场已保存录音；可随后导入或识别。");
        if (recognitionMeetingDirectory is { } runningDirectory)
        {
            view.MeetingText.Text += " · " + UiText.T("识别中…") + " " + MeetingDisplayName(runningDirectory);
            view.ProgressPanel.Visibility = string.Equals(selectedMeetingDirectory, runningDirectory, StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        view.ImportButton.IsEnabled = open && !transcriptBusy && selected && importFile is not null;
        view.RefreshButton.IsEnabled = open && !transcriptBusy && selected;
        view.SearchButton.IsEnabled = open && !transcriptBusy;
        view.RevisionBox.IsEnabled = open && !transcriptBusy;
        var exportRevision = visibleSegment?.Revision ?? visibleRevision;
        bool dirty = CurrentTranscriptDraft?.HasChanges == true;
        view.SaveRevisionButton.IsEnabled = open && !transcriptBusy && (visibleSegment is not null || visibleRevision is not null);
        view.SaveSubtitleButton.IsEnabled = view.SaveRevisionButton.IsEnabled && dirty;
        view.ExportSubtitlesButton.IsEnabled = open && !transcriptBusy && exportRevision is { Segments.Count: > 0 };
        view.FindTimingErrorButton.IsEnabled = view.ExportSubtitlesButton.IsEnabled;
        // The word-level export is the recognition's original output: unsaved edits do not matter to it.
        view.ExportWordTimesButton.IsEnabled = view.ExportSubtitlesButton.IsEnabled;
        view.ExportTextButton.IsEnabled = open && !transcriptBusy && !dirty && exportRevision is { Segments.Count: > 0 };
        view.CopySegmentButton.IsEnabled = open && visibleSegment is not null;
        view.SeekButton.IsEnabled = open && !transcriptBusy && SessionRules.CanPlayback(state) && TryGetSelectedDraftSegment(out var selectedSegment, out _) && selectedSegment.StartMs is not null;
        view.StopListeningButton.IsEnabled = open && SessionRules.CanPlayback(state);
        view.EditBox.IsEnabled = open && !transcriptBusy && visibleSegment is not null;
        view.StartTimestampBox.IsEnabled = view.EndTimestampBox.IsEnabled = view.EditBox.IsEnabled;
        view.RevertSegmentButton.IsEnabled = view.EditBox.IsEnabled && visibleSegment is { } editing &&
            DraftFor(editing.Directory, editing.Revision).IsEdited(editing.Segment);
        UpdateTranscriptDraftStatus();
        RefreshTranscriptTimingBounds();
        // Leave validation reachable: a missing meeting/mix gets an actionable field outline.
        view.RunWhisperButton.IsEnabled = open && recognitionCancellation is null;
        view.AudioReadinessText.Visibility = currentMix is null ? Visibility.Visible : Visibility.Collapsed;
        view.AudioReadinessText.Text = UiText.T(selectedMeetingDirectory is { } loadingDirectory && IsLoadingSavedMix(loadingDirectory)
            ? "正在校验已有回放文件；不会重新生成混音。" : "请先生成完整混音。");
        if (selected) ClearValidationIssue(view.MeetingText);
        view.MeetingText.Visibility = !selected && HasValidationIssue(view.MeetingText) ? Visibility.Visible : Visibility.Collapsed;
        if (currentMix is not null) ClearValidationIssue(view.AudioReadinessText);
        var cancellable = CurrentTextCancellation();
        view.CancelButton.IsEnabled = open && cancellable is not null;
        view.CancelButton.Content = UiText.T(cancellable is not null && cancellable == recognitionCancellation ? "取消识别" : "取消字幕操作");
        view.ImportFileButton.IsEnabled = view.MappingFileButton.IsEnabled = view.ClearMappingButton.IsEnabled = open && !transcriptBusy;
        view.SaveConfigurationButton.IsEnabled = view.WhisperExeButton.IsEnabled = view.WhisperModelButton.IsEnabled = open && !TextWorkActive;
        view.HardwareBox.IsEnabled = view.ThreadsBox.IsEnabled = view.GpuDeviceBox.IsEnabled =
            view.LanguageBox.IsEnabled = view.ModelLicenseBox.IsEnabled = view.WordTimestampsBox.IsEnabled = open && !TextWorkActive;
        view.InitialPromptBox.IsEnabled = open && !TextWorkActive && selected && meetingWhisperSettingsReady;
    }

    private void PickTranscriptFile()
    {
        var picker = new OpenFileDialog { Title = UiText.T("选择本地转写结果"), Filter = UiText.T("转写文字|*.txt;*.md;*.srt;*.vtt;*.json"), CheckFileExists = true };
        if (picker.ShowDialog(this) != true) return;
        importFile = picker.FileName; transcriptionView!.ImportFileText.Text = importFile; UpdateControls();
    }

    private void PickMappingFile()
    {
        var picker = new OpenFileDialog { Title = UiText.T("选择这场混音的导出映射清单"), Filter = UiText.T("映射清单|*.json"), CheckFileExists = true };
        if (picker.ShowDialog(this) != true) return;
        mappingFile = picker.FileName; transcriptionView!.MappingFileText.Text = mappingFile;
    }

    private void StartTranscriptWork(Func<Task> operation, string? logCategory = null, string? logDirectory = null, bool reportReviewErrors = false)
    {
        bool recognition = logCategory == "asr";
        if (WindowCloseRequested || deletingMeeting || !DataRootAvailable || (recognition ? recognitionCancellation is not null : transcriptBusy)) return;
        var work = RunTranscriptWorkAsync(operation, logCategory, logDirectory ?? selectedMeetingDirectory, reportReviewErrors);
        if (recognition) recognitionWork = work;
        else transcriptWork = work;
    }

    private CancellationTokenSource? CurrentTextCancellation()
    {
        if (transcriptCancellation is not null && string.Equals(shortOperationMeeting, selectedMeetingDirectory, StringComparison.OrdinalIgnoreCase))
            return transcriptCancellation;
        return selectedMeetingDirectory is not null && IsRecognitionMeeting(selectedMeetingDirectory) ? recognitionCancellation : null;
    }

    private void EnsureTranscriptVersions()
    {
        if (!initialized || WindowCloseRequested || deletingMeeting || transcriptBusy || transcriptionView is not { } view ||
            MainTabs.SelectedIndex != 1 || MeetingTabs.SelectedIndex != 3 || view.WorkspaceTabs.SelectedIndex != 1 ||
            selectedMeetingDirectory is not { } directory || transcriptAutoLoadMeeting == directory) return;
        // One automatic attempt per meeting selection. A failed read remains visible and
        // can be retried explicitly; returning to the tab preserves unsaved edits.
        transcriptAutoLoadMeeting = directory;
        StartTranscriptWork(() => LoadTranscriptVersionsAsync());
    }

    private async Task RunTranscriptWorkAsync(Func<Task> operation, string? logCategory = null, string? logDirectory = null, bool reportReviewErrors = false)
    {
        bool recognition = logCategory == "asr";
        using var cancellation = new CancellationTokenSource();
        if (recognition) recognitionCancellation = cancellation;
        else { transcriptBusy = true; transcriptCancellation = cancellation; shortOperationMeeting = logDirectory; }
        UpdateControls();
        if (logCategory is not null) LogMeeting(logDirectory, logCategory, "文字任务已开始。" + VersionLabel);
        try { await operation(); }
        catch (OperationCanceledException)
        {
            if (string.Equals(selectedMeetingDirectory, logDirectory, StringComparison.OrdinalIgnoreCase))
                transcriptionView!.StatusText.Text = UiText.T("文字任务已取消；原始音频和已有修订保留。");
            if (logCategory is not null) LogMeeting(logDirectory, logCategory, "文字任务已取消；原件保留。", "warning");
        }
        catch (Exception ex)
        {
            if (string.Equals(selectedMeetingDirectory, logDirectory, StringComparison.OrdinalIgnoreCase))
                transcriptionView!.StatusText.Text = UiText.T("文字任务未完成，可修正后重试：") + ex.Message;
            LogMeeting(logDirectory, logCategory ?? "diagnostic", "文字任务失败：" + ex.Message, "error", exportSummary: ShareableError(ex));
            if (reportReviewErrors || logCategory is "edit" or "export") ReportReviewError(ex.Message);
        }
        finally
        {
            if (recognition) { recognitionCancellation = null; transcriptionView!.ProgressPanel.Visibility = Visibility.Collapsed; }
            else { transcriptCancellation = null; transcriptBusy = false; shortOperationMeeting = null; }
            UpdateControls();
            if (!transcriptBusy && pendingRecognitionRevision is { } pending)
            {
                pendingRecognitionRevision = null;
                if (selectedMeetingDirectory == pending.Directory && !WindowCloseRequested)
                    StartTranscriptWork(async () =>
                    {
                        await LoadTranscriptVersionsAsync(pending.RevisionId);
                        if (selectedMeetingDirectory == pending.Directory && !WindowCloseRequested)
                            transcriptionView!.WorkspaceTabs.SelectedIndex = 1;
                    });
            }
            EnsureTranscriptVersions();
        }
    }

    private (string Directory, string Id, long DurationMs, bool Synthetic) SelectedTranscriptMeeting()
    {
        string directory = ValidateRecordingDirectory(selectedMeetingDirectory ?? throw new InvalidOperationException(UiText.T("先选择一场已保存录音。")));
        string path = Path.Combine(directory, "meeting.json"); RejectReparseAncestors(path);
        if (new FileInfo(path).Length > 16_000_000) throw new InvalidDataException(UiText.T("会议信息超过读取上限。"));
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var root = json.RootElement;
        if (root.GetProperty("schemaVersion").GetString() is not ("m1-recording-1" or "m3-audio-import-1")) throw new InvalidDataException(UiText.T("这场录音的格式尚不支持文字归档。"));
        long duration = root.GetProperty("duration100ns").GetInt64();
        if (duration <= 0 || duration > 86400L * 10_000_000) throw new InvalidDataException(UiText.T("会议时长无效。"));
        return (directory, Path.GetFileName(directory), (duration + 9999) / 10000,
            root.TryGetProperty("isSynthetic", out var synthetic) && synthetic.GetBoolean());
    }

    private async Task ImportTranscriptAsync()
    {
        var view = transcriptionView!; var meeting = SelectedTranscriptMeeting();
        if (mappingFile is not null && currentMix is null) throw new InvalidOperationException(UiText.T("导入分片前请先为这场录音生成完整混音，以核对映射所属会议。"));
        // The name field is the new subtitle's name; a name the meeting already has is numbered (手动导入02).
        string typed = view.ProviderBox.Text.Trim();
        string name = TranscriptService.CleanName(typed.Length == 0 ? UiText.T("手动导入") : typed);
        var request = new TranscriptImportRequest(meeting.Directory, meeting.Id, meeting.DurationMs,
            importFile ?? throw new InvalidOperationException(UiText.T("先选择文字文件。")), name,
            ExportManifestPath: mappingFile, InputPartId: mappingFile is null ? null : view.PartBox.Text.Trim(),
            IsSynthetic: meeting.Synthetic, ExpectedMixSha256: currentMix?.WaveSha256, SubtitleName: name);
        view.StatusText.Text = UiText.T("正在解析、检查时间并保留原稿…");
        int editsAtStart = importNameEdits;
        var revision = await Task.Run(() => TranscriptService.Import(request, transcriptCancellation!.Token));
        LogMeeting(meeting.Directory, "edit", $"已导入 {revision.Segments.Count} 段转写；原稿已保留。\n" + string.Join("\n", revision.Warnings), eventId: "legacy-original-" + revision.RevisionId, timestamp: revision.ImportedAt);
        bool sameMeeting = string.Equals(selectedMeetingDirectory, meeting.Directory, StringComparison.OrdinalIgnoreCase);
        // The name field offers the next name again only if it is still this meeting's form, untouched since the import
        // began: a name typed meanwhile, here or for another meeting, stays.
        bool untouched = sameMeeting && importNameEdits == editsAtStart;
        if (untouched) importNameEdited = false;
        // The import is saved: from here on nothing may suggest importing again, even if the lists cannot be read
        // (the review page, shown first, then says so and offers its refresh button).
        if (sameMeeting && !WindowCloseRequested) view.WorkspaceTabs.SelectedIndex = 1;
        bool listed = await RefreshAfterChangeAsync(meeting.Directory,
            UiText.F($"已导入“{revision.Name}”，共 {revision.Segments.Count} 段；原稿已保留。\n") + string.Join("\n", revision.Warnings),
            revision.RevisionId, replayFollows: true);
        if (!listed && untouched) RefreshImportNameSuggestion();
    }

    // The import name field shows the name the next import would get: 手动导入, or 手动导入02 once that is taken.
    // Whatever the user types stays; the numbering is applied again when the import is saved.
    private bool importNameEdited, suggestingImportName;
    private int importNameGeneration, importNameEdits;

    private void SuggestImportName(IEnumerable<string> names)
    {
        if (importNameEdited || transcriptionView is not { } view) return;
        string suggestion;
        try { suggestion = TranscriptService.UniqueName(UiText.T("手动导入"), names); }
        catch (InvalidDataException) { return; }
        suggestingImportName = true;
        try { if (view.ProviderBox.Text != suggestion) view.ProviderBox.Text = suggestion; }
        finally { suggestingImportName = false; }
    }

    private async void RefreshImportNameSuggestion()
    {
        if (transcriptionView is null || importNameEdited) return;
        int generation = ++importNameGeneration;
        string? directory = selectedMeetingDirectory;
        IReadOnlyList<string> names = [];
        if (directory is not null)
            try { names = await Task.Run(() => TranscriptService.ListNames(directory)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { }
        if (generation == importNameGeneration && string.Equals(directory, selectedMeetingDirectory, StringComparison.OrdinalIgnoreCase))
            SuggestImportName(names);
    }

    /// <param name="replayFollows">False keeps the version chosen for listening on the export page (saving in place, deleting).</param>
    /// <param name="cancellable">False once a change is already written: "cancel" can no longer undo it, so the
    /// refresh that shows it must not stop half way (or report the change as cancelled).</param>
    private async Task LoadTranscriptVersionsAsync(string? preferredRevision = null, bool replayFollows = true, bool cancellable = true)
    {
        if (deletingMeeting) return;
        string directory = ValidateRecordingDirectory(selectedMeetingDirectory ?? throw new InvalidOperationException(UiText.T("先选择会议。")));
        var token = cancellable ? transcriptCancellation?.Token ?? CancellationToken.None : CancellationToken.None;
        var revisions = await Task.Run(() => TranscriptService.ListRevisions(directory, token));
        if (selectedMeetingDirectory != directory || WindowCloseRequested || deletingMeeting) return;
        transcriptAutoLoadMeeting = directory;
        ShowTranscriptVersions(directory, revisions, preferredRevision, replayFollows);
    }

    private void ShowTranscriptVersions(string directory, IReadOnlyList<TranscriptRevision> revisions, string? preferredRevision, bool replayFollows)
    {
        var view = transcriptionView!;
        updatingRevisions = true;
        try
        {
            var rows = RevisionRows(revisions);
            string? replayPreference = (replayFollows ? preferredRevision : null) ?? (replayMeetingDirectory == directory && ReplayRevisionBox.SelectedItem is RevisionRow replayRow
                ? replayRow.Revision.RevisionId : null);
            SetReplayRevisions(directory, revisions, replayPreference);
            string? reviewPreference = preferredRevision ?? (view.RevisionBox.SelectedItem as RevisionRow)?.Revision.RevisionId
                ?? reviewSelections.GetValueOrDefault(directory);
            view.RevisionBox.ItemsSource = rows;
            view.RevisionBox.SelectedItem = rows.FirstOrDefault(r => r.Revision.RevisionId == reviewPreference) ?? rows.FirstOrDefault();
            if (view.RevisionBox.SelectedItem is RevisionRow row) DisplayRevision(directory, row.Revision);
            else { RememberTranscriptDraft(); visibleRevision = null; visibleSegment = null; view.SegmentsBox.ItemsSource = null; ClearTranscriptEditor(); }
            view.StatusText.Text = UiText.F($"已读取 {rows.Length} 份字幕；选择一条文字进行校订。");
            ++importNameGeneration; SuggestImportName(revisions.Select(revision => TranscriptService.DisplayName(revision)));
        }
        finally { updatingRevisions = false; }
    }

    private void DisplayRevision(string directory, TranscriptRevision revision)
    {
        RememberTranscriptDraft();
        visibleRevision = revision; visibleSegment = null;
        reviewSelections[directory] = revision.RevisionId;
        var view = transcriptionView!;
        PruneCleanTranscriptDrafts();
        var draft = DraftFor(directory, revision);
        view.SegmentsBox.ItemsSource = revision.Segments.Select(s => new TranscriptRow(directory, revision, s, UiText.T("本场"), draft,
            () => VerifiedTranscriptDurationMs(directory))).ToArray();
        ClearTranscriptEditor();
        if (segmentSelections.TryGetValue((directory, revision.RevisionId), out string? segmentId))
            view.SegmentsBox.SelectedItem = view.SegmentsBox.Items.Cast<TranscriptRow>().FirstOrDefault(row => row.Segment.SegmentId == segmentId);
        view.StatusText.Text = UiText.F($"{TranscriptService.DisplayName(revision, UiText.T("修订"))} · {revision.Segments.Count} 段 · {revision.ImportedAt.ToLocalTime():g}\n") + string.Join("\n", revision.Warnings);
        UpdateTranscriptionControls();
    }

    private void SelectTranscriptSegment()
    {
        RememberTranscriptDraft();
        var view = transcriptionView!;
        visibleSegment = view.SegmentsBox.SelectedItem as TranscriptRow;
        if (visibleSegment is { } row)
        {
            segmentSelections[(row.Directory, row.Revision.RevisionId)] = row.Segment.SegmentId;
            var input = DraftFor(row.Directory, row.Revision).InputFor(row.Segment);
            loadingTranscriptEditor = true;
            try { view.EditBox.Text = input.Text; view.StartTimestampBox.Text = input.Start; view.EndTimestampBox.Text = input.End; }
            finally { loadingTranscriptEditor = false; }
        }
        else ClearTranscriptEditor();
        UpdateTranscriptionControls();
    }

    private void RememberTranscriptDraft()
    {
        if (loadingTranscriptEditor || visibleSegment is not { } row || transcriptionView is not { } view) return;
        DraftFor(row.Directory, row.Revision).Set(row.Segment, view.EditBox.Text, view.StartTimestampBox.Text, view.EndTimestampBox.Text);
    }

    // Only the synthetic WPF harness supplies these; production asks with the app's own dialogs.
    private Func<IReadOnlyList<string>, string?>? subtitleNamePromptForSmoke;
    private Func<string, bool>? subtitleDeletionConfirmationForSmoke;

    // "Save": the edits go into the selected subtitle itself. Nothing is asked; the button is enabled only with edits.
    private async Task OverwriteTranscriptRevisionAsync()
    {
        RememberTranscriptDraft();
        var draft = CurrentTranscriptDraft ?? throw new InvalidOperationException(UiText.T("先选择文字段落。"));
        var view = transcriptionView!;
        string directory = ValidateRecordingDirectory(visibleSegment?.Directory ?? transcriptMeeting!);
        string? meetingAtSave = selectedMeetingDirectory;
        if (!draft.HasChanges) { view.StatusText.Text = UiText.T("没有尚未保存的字幕修改。"); return; }
        var segments = draft.BuildSegments();
        ValidateDraftAudioRange(directory, segments);
        var saved = await Task.Run(() => TranscriptService.OverwriteRevision(directory, draft.Parent, segments,
            transcriptCancellation?.Token ?? CancellationToken.None));
        LogMeeting(directory, "edit", $"字幕修改已保存到当前字幕（版本 {saved.RevisionId[..8]}）；导入原稿和原始音频保留。");
        transcriptDrafts.Remove((directory, draft.Parent.RevisionId));
        FollowSavedTranscript(directory, draft.Parent.RevisionId, saved.RevisionId, meetingAtSave);
        // Show the saved text at once: the list must never keep the earlier text, even if re-reading is cancelled.
        if (selectedMeetingDirectory == directory && visibleRevision?.RevisionId == saved.RevisionId && visibleSegment is null)
            DisplayRevision(directory, saved);
        await RefreshAfterChangeAsync(directory, UiText.T("字幕已保存。"), saved.RevisionId, replayFollows: false);
    }

    /// <summary>
    /// After a subtitle change is written: "cancel" can no longer undo it, so the lists are read again without it. Any
    /// failure of that read leaves the change reported as done, never as a task to repeat: the reason the list could not
    /// be read is shown with the refresh button as the one thing to do. All of this shows only while the meeting changed
    /// is the one shown: the user may move to another meeting while the change is written or read again, and that
    /// meeting's status line and notices are its own (the meeting log keeps both outcomes). False only when the list of
    /// the meeting still shown could not be read.
    /// </summary>
    private async Task<bool> RefreshAfterChangeAsync(string directory, string done, string? preferredRevision, bool replayFollows)
    {
        bool Shown() => string.Equals(selectedMeetingDirectory, directory, StringComparison.OrdinalIgnoreCase);
        if (!Shown()) return true;
        var view = transcriptionView!;
        view.StatusText.Text = done;
        try { await LoadTranscriptVersionsAsync(preferredRevision, replayFollows, cancellable: false); }
        catch (Exception ex)
        {
            LogMeeting(directory, "edit", "修改已完成，但字幕列表未能重新读取：" + ex.Message, "warning");
            if (!Shown()) return true;
            string stale = UiText.T("字幕列表未能重新读取：") + ex.Message + "\n" + UiText.T("可点字幕列表左边的刷新按钮再读一次。");
            view.StatusText.Text = done.TrimEnd() + "\n" + stale;
            // The review page has no status line: there the same words come as a notice.
            ReportReviewError(done.TrimEnd() + "\n" + stale, UiText.T("字幕列表未能刷新"));
            return false;
        }
        if (Shown()) view.StatusText.Text = done;
        return true;
    }

    // After a language change: earlier versions' names are translated, so two subtitles can now read the same (or no
    // longer do). Both version lists mark them again and keep the version chosen in each; nothing is read or redisplayed.
    private void RelabelRevisionLists()
    {
        if (transcriptionView?.RevisionBox is { ItemsSource: IEnumerable<RevisionRow> review } reviewBox)
        {
            updatingRevisions = true;
            try { Relabel(reviewBox, review); }
            finally { updatingRevisions = false; }
        }
        if (ReplayRevisionBox.ItemsSource is IEnumerable<RevisionRow> replay)
        {
            updatingReplay = true;
            try { Relabel(ReplayRevisionBox, replay); }
            finally { updatingReplay = false; }
        }

        static void Relabel(ComboBox box, IEnumerable<RevisionRow> shown)
        {
            string? chosen = (box.SelectedItem as RevisionRow)?.Revision.RevisionId;
            var rows = RevisionRows(shown.Select(row => row.Revision).ToArray());
            box.ItemsSource = rows;
            box.SelectedItem = rows.FirstOrDefault(row => row.Revision.RevisionId == chosen);
        }
    }

    // "Save as": ask for the new subtitle's name first; the selected subtitle keeps its saved text and times.
    private void SaveTranscriptRevisionAs()
    {
        if (WindowCloseRequested || deletingMeeting || transcriptBusy || transcriptionView is not { } view || !view.SaveRevisionButton.IsEnabled) return;
        RememberTranscriptDraft();
        // The edits and their subtitle are taken now: what the sheet saves cannot change while it is open.
        if (CurrentTranscriptDraft is not { } draft) return;
        string directory = visibleSegment?.Directory ?? transcriptMeeting!;
        // Names listed for this meeting are checked in the sheet; another meeting's are checked again when saving.
        IReadOnlyList<string> names = string.Equals(directory, transcriptMeeting, StringComparison.OrdinalIgnoreCase)
            ? view.RevisionBox.Items.OfType<RevisionRow>().Select(row => row.Name).ToArray() : [];
        string? name = subtitleNamePromptForSmoke is { } smoke ? smoke(names)
            : isolatedTestWindow ? TranscriptService.UniqueName(UiText.T("另存为"), names)
            : AppDialog.Prompt(this, UiText.T("另存为新字幕"), UiText.T("字幕名称"), "", UiText.T("保存"), UiText.T("取消"),
                text => SubtitleNameProblem(text, names));
        if (name is null || !TextWorkCanStartAfterDialog()) return;
        StartTranscriptWork(() => SaveTranscriptRevisionAsAsync(name, directory, draft), "edit", directory);
    }

    // A dialog can stay open while another subtitle task starts; say so instead of dropping the request silently.
    private bool TextWorkCanStartAfterDialog()
    {
        if (WindowCloseRequested || deletingMeeting || !DataRootAvailable) return false;
        if (!transcriptBusy) return true;
        string message = UiText.T("另一项字幕操作正在进行，请稍后再试。");
        if (transcriptionView is { } view) view.StatusText.Text = message;
        ReportReviewError(message);
        return false;
    }

    private static string? SubtitleNameProblem(string text, IEnumerable<string> names)
    {
        if (text.Length == 0) return UiText.T("请输入字幕名称。");
        try { TranscriptService.CleanName(text); }
        catch (InvalidDataException) { return UiText.T("字幕名称最多 100 字，且不能包含换行等控制字符。"); }
        return names.Any(name => string.Equals(name.Trim(), text, StringComparison.OrdinalIgnoreCase))
            ? UiText.T("已有同名字幕，请换一个名称。") : null;
    }

    // Without a captured draft (the WPF checks) the shown subtitle's draft is saved.
    private async Task SaveTranscriptRevisionAsAsync(string name, string? capturedDirectory = null, TranscriptRevisionDraft? capturedDraft = null)
    {
        RememberTranscriptDraft();
        var draft = capturedDraft ?? CurrentTranscriptDraft ?? throw new InvalidOperationException(UiText.T("先选择文字段落。"));
        var view = transcriptionView!;
        string directory = ValidateRecordingDirectory(capturedDirectory ?? visibleSegment?.Directory ?? transcriptMeeting!);
        string? meetingAtSave = selectedMeetingDirectory;
        var segments = draft.BuildSegments();
        ValidateDraftAudioRange(directory, segments);
        var revision = await Task.Run(() => TranscriptService.CreateEditedRevision(directory, draft.Parent.RevisionId, segments,
            UiText.T("用户批量校订文字和时间"), transcriptCancellation?.Token ?? CancellationToken.None, name, draft.Parent));
        LogMeeting(directory, "edit", "字幕已另存为一份新字幕；原字幕、导入原稿和原始音频保留。", eventId: "legacy-reviewed-" + revision.RevisionId, timestamp: revision.ImportedAt);
        // The edits now belong to the new subtitle; the one they came from keeps its saved content.
        transcriptDrafts.Remove((directory, draft.Parent.RevisionId));
        FollowSavedTranscript(directory, draft.Parent.RevisionId, revision.RevisionId, meetingAtSave);
        await RefreshAfterChangeAsync(directory, UiText.F($"已另存为“{revision.Name}”；原字幕保持不变。"), revision.RevisionId, replayFollows: true);
    }

    // Keep the selected cue in the saved subtitle and follow it to its meeting.
    private void FollowSavedTranscript(string directory, string parentRevisionId, string savedRevisionId, string? meetingAtSave)
    {
        if (visibleSegment is not { } selected || selected.Directory != directory || selected.Revision.RevisionId != parentRevisionId) return;
        segmentSelections[(directory, savedRevisionId)] = selected.Segment.SegmentId;
        visibleSegment = null; ClearTranscriptEditor();
        // Global search may be editing a different meeting. Follow the saved revision
        // so its old search rows cannot retain a detached draft while editing the parent.
        // Preserve navigation made by the user while the write was in progress.
        if (!WindowCloseRequested && string.Equals(selectedMeetingDirectory, meetingAtSave, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(selectedMeetingDirectory, directory, StringComparison.OrdinalIgnoreCase))
            SelectMeeting(directory);
    }

    // Delete from the version pop-up: always confirmed, never undone.
    private void DeleteTranscriptRevision(RevisionRow row)
    {
        if (WindowCloseRequested || deletingMeeting || transcriptBusy || transcriptMeeting is not { } directory || transcriptionView is null) return;
        RememberTranscriptDraft();
        bool edited = transcriptDrafts.TryGetValue((directory, row.Revision.RevisionId), out var draft) && draft.HasChanges;
        string detail = UiText.T("删除后无法恢复。") + (edited ? "\n" + UiText.T("这份字幕未保存的修改也会一并放弃。") : "");
        // Same-named subtitles (possible for earlier versions) are told apart by time and version ID, here as in the list.
        string heading = row.Ambiguous ? UiText.F($"删除字幕“{row.Name}”（{row.TimeLabel}）？") : UiText.F($"删除字幕“{row.Name}”？");
        bool confirmed = subtitleDeletionConfirmationForSmoke?.Invoke(heading) ?? AppDialog.Confirm(this,
            heading, detail, UiText.T("删除"), UiText.T("取消"), destructive: true);
        if (confirmed && TextWorkCanStartAfterDialog())
            StartTranscriptWork(() => DeleteTranscriptRevisionAsync(directory, row.Revision), "edit", directory);
    }

    // Only the synthetic WPF harness supplies this: it runs right after the deletion is written.
    private Action? subtitleDeletedForSmoke;

    private async Task DeleteTranscriptRevisionAsync(string directory, TranscriptRevision revision)
    {
        directory = ValidateRecordingDirectory(directory);
        var view = transcriptionView!;
        var result = await Task.Run(() => TranscriptService.DeleteRevision(directory, revision.RevisionId,
            transcriptCancellation?.Token ?? CancellationToken.None));
        // From here the deletion is done: "cancel" cannot bring the subtitle back, so nothing below is cancellable.
        subtitleDeletedForSmoke?.Invoke();
        LogMeeting(directory, "edit", $"已删除一份字幕（版本 {revision.RevisionId[..8]}）；原始音频和其他字幕保留。" +
            (result.MovedSourceFor > 0 ? $"\n它的导入原稿仍被 {result.MovedSourceFor} 份字幕使用，已另存一份。" : ""));
        var key = (directory, revision.RevisionId);
        transcriptDrafts.Remove(key); segmentSelections.Remove(key);
        if (reviewSelections.TryGetValue(directory, out string? chosen) && chosen == revision.RevisionId) reviewSelections.Remove(directory);
        if (visibleSegment?.Revision.RevisionId == revision.RevisionId || visibleRevision?.RevisionId == revision.RevisionId)
        { visibleSegment = null; visibleRevision = null; ClearTranscriptEditor(); }
        // Both version boxes lose the subtitle at once and keep their own choice; one that pointed at it falls back.
        if (selectedMeetingDirectory == directory && view.RevisionBox.ItemsSource is IEnumerable<RevisionRow> shown)
            ShowTranscriptVersions(directory, shown.Select(row => row.Revision).Where(item => item.RevisionId != revision.RevisionId).ToArray(), null, false);
        await RefreshAfterChangeAsync(directory,
            UiText.T(result.FilesRemoved ? "字幕已删除。" : "字幕已删除；有文件暂时无法清理，下次删除字幕时会再清理。"), null, replayFollows: false);
    }

    private void PickTranscriptExport()
    {
        if (WindowCloseRequested || transcriptBusy || !transcriptionView!.ExportSubtitlesButton.IsEnabled) return;
        // As for the word export: a failure is logged in the meeting of the shown subtitle, also for a search result.
        StartTranscriptWork(PickValidatedTranscriptExportAsync, logDirectory: visibleSegment?.Directory ?? transcriptMeeting, reportReviewErrors: true);
    }

    private async Task PickValidatedTranscriptExportAsync()
    {
        RememberTranscriptDraft();
        var draft = CurrentTranscriptDraft!;
        string directory = visibleSegment?.Directory ?? transcriptMeeting!;
        if (draft.FindTimingError(verifiedAudioDurationMs: VerifiedTranscriptDurationMs(directory)) is { } error)
        {
            await SelectTranscriptTimingErrorAsync(directory, draft.Parent, error);
            ReportReviewError(UiText.T("字幕时间戳有问题，暂不能导出。已选中第一条异常字幕，请纠正浅红色字幕的起止时间，保存字幕后再导出。"));
            return;
        }
        if (draft.HasChanges)
        {
            ReportReviewError(UiText.T("字幕修改尚未保存，请先点击“保存字幕”或“另存为”，再导出字幕。"));
            return;
        }
        var picker = new SaveFileDialog
        {
            Title = UiText.T("保存完整会议时间轴字幕"), Filter = UiText.T("SubRip 字幕|*.srt|WebVTT 字幕|*.vtt"),
            FileName = UiText.T("会议字幕.srt"), DefaultExt = ".srt", AddExtension = true, OverwritePrompt = true
        };
        if (picker.ShowDialog(this) == true) await ExportTranscriptSubtitlesAsync(picker.FileName);
    }

    private async Task ExportTranscriptSubtitlesAsync(string destinationPath)
    {
        var revision = visibleSegment?.Revision ?? visibleRevision ?? throw new InvalidOperationException(UiText.T("先读取带时间的字幕版本。"));
        string directory = ValidateRecordingDirectory(visibleSegment?.Directory ?? transcriptMeeting ?? throw new InvalidOperationException(UiText.T("先选择字幕所属会议。")));
        string result = await Task.Run(() => TranscriptSubtitleExporter.Export(directory, revision.RevisionId, destinationPath, transcriptCancellation!.Token, overwrite: true));
        LogMeeting(directory, "export", "字幕已导出；保留完整会议时间轴和毫秒时间。");
        transcriptionView!.StatusText.Text = UiText.T("字幕已保存：") + result + UiText.T("\n保留完整会议时间轴和毫秒时间；模型/导入字幕的时间为近似值，需结合原录音校对。");
    }

    private void PickWordTimesExport()
    {
        if (WindowCloseRequested || transcriptBusy || !transcriptionView!.ExportWordTimesButton.IsEnabled) return;
        // A failure is logged in the meeting of the shown subtitle, which may be a search result from another meeting.
        StartTranscriptWork(PickWordTimesExportAsync, logDirectory: visibleSegment?.Directory ?? transcriptMeeting, reportReviewErrors: true);
    }

    // M3.3: the word-level JSON of the recognition run the shown subtitle comes from, whatever was edited since.
    private async Task PickWordTimesExportAsync()
    {
        var revision = visibleSegment?.Revision ?? visibleRevision ?? throw new InvalidOperationException(UiText.T("先读取字幕版本。"));
        string? shownAtClick = visibleSegment?.Directory ?? transcriptMeeting;
        string directory = ValidateRecordingDirectory(shownAtClick ?? throw new InvalidOperationException(UiText.T("先选择字幕所属会议。")));
        string? meetingAtClick = selectedMeetingDirectory;
        // The export belongs to what was shown at the click: the meeting chosen in the library and the subtitle on the page,
        // which may be a search result from another meeting. The meeting list stays usable while the source is checked; the
        // export goes on, and says how it went, only while both are still shown. Otherwise it is dropped, also when it failed
        // (its reason would concern a subtitle no longer shown), so one meeting's words or notices never land on another.
        bool StillShown() => !WindowCloseRequested && string.Equals(selectedMeetingDirectory, meetingAtClick, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(visibleSegment?.Directory ?? transcriptMeeting, shownAtClick, StringComparison.OrdinalIgnoreCase) &&
            (visibleSegment?.Revision ?? visibleRevision)?.RevisionId == revision.RevisionId;
        var token = transcriptCancellation!.Token;
        WhisperWordExportSource prepared;
        try { prepared = await Task.Run(() => WhisperWordExporter.Prepare(directory, revision.RevisionId, token), token); }
        catch (Exception ex) when (ex is not OperationCanceledException && !StillShown()) { return; }
        catch (InvalidDataException ex) { ReportReviewError(UiText.T(ex.Message), UiText.T("没有词级时间")); return; }
        if (!StillShown()) return;
        string destination;
        if (wordTimesDestinationForSmoke is { } chosen) destination = chosen(directory);
        else
        {
            var picker = new SaveFileDialog
            {
                Title = UiText.T("保存词级时间（JSON）"), Filter = UiText.T("JSON 文件|*.json"), FileName = UiText.T("词级时间.json"),
                DefaultExt = ".json", AddExtension = true, OverwritePrompt = true
            };
            if (picker.ShowDialog(this) != true) return;
            destination = picker.FileName;
        }
        var result = await Task.Run(() => WhisperWordExporter.Write(prepared, destination, token, overwrite: true), token);
        string source = result.Rebuilt ? "这次识别早于 M3.3 或缺少词表文件，已按识别输出重建，开始时间未按音量对齐。" :
            result.TimeSource == "dtw" ? (result.SpeechOnsetFromAudio ? "时间来自 DTW，词的开始按音量移到了开口处。" : "时间来自 DTW。") :
            result.TimeSource == "mixed" ? "时间来自 DTW，部分段为模型 token 时间。" : "时间来自模型 token 时间（这次识别没有 DTW）。";
        string gaps = result.SegmentsWithoutWords > 0 ? UiText.F($"{result.SegmentsWithoutWords} 段没有可核对的词级时间，这些段只有文字。") : "";
        LogMeeting(directory, "export", $"词级时间已导出（{result.Words} 个词，{result.TimeSource}{(result.Rebuilt ? "，按识别输出重建" : "")}" +
            $"{(result.SegmentsWithoutWords > 0 ? $"，{result.SegmentsWithoutWords} 段无词级时间" : "")}）；内容为原始识别结果。");
        // The outcome is told only while what it was exported from is still shown (the file is written either way).
        if (!StillShown()) return;
        transcriptionView!.StatusText.Text = UiText.T("词级时间已保存：") + result.Path + "\n" + UiText.T(source) +
            (gaps.Length > 0 ? "\n" + gaps : "") + "\n" + UiText.T("内容为原始识别结果，不含人工修改；时间为近似值。");
        // The review page has no status line: segments the file has no word times for are said in a notice.
        if (gaps.Length > 0) ReportReviewError(gaps, UiText.T("词级时间已保存"));
    }

    // Only the synthetic WPF harness supplies this; production always asks with the save dialog.
    private Func<string, string>? wordTimesDestinationForSmoke;

    private void PickTranscriptTextExport()
    {
        if (WindowCloseRequested || transcriptBusy || !transcriptionView!.ExportTextButton.IsEnabled) return;
        var picker = new SaveFileDialog
        {
            Title = UiText.T("保存当前版本全文（不带时间轴）"), Filter = UiText.T("UTF-8 全文|*.txt"), FileName = UiText.T("会议全文.txt"),
            DefaultExt = ".txt", AddExtension = true, OverwritePrompt = true
        };
        if (picker.ShowDialog(this) == true) StartTranscriptWork(() => ExportTranscriptTextAsync(picker.FileName), "export", visibleSegment?.Directory ?? transcriptMeeting);
    }

    private async Task ExportTranscriptTextAsync(string destinationPath)
    {
        var revision = visibleSegment?.Revision ?? visibleRevision ?? throw new InvalidOperationException(UiText.T("先读取文字版本。"));
        string directory = ValidateRecordingDirectory(visibleSegment?.Directory ?? transcriptMeeting ?? throw new InvalidOperationException(UiText.T("先选择文字所属会议。")));
        string result = await Task.Run(() => TranscriptSubtitleExporter.ExportText(directory, revision.RevisionId, destinationPath, transcriptCancellation!.Token, overwrite: true));
        LogMeeting(directory, "export", "当前版本全文已导出（不带时间轴）。");
        transcriptionView!.StatusText.Text = UiText.T("全文已保存（不带时间轴）：") + result;
    }

    private void CopyTranscriptSegment()
    {
        if (!WindowCloseRequested && transcriptionView?.SegmentsBox.SelectedItem is TranscriptRow row)
        {
            string text = DraftFor(row.Directory, row.Revision).InputFor(row.Segment).Text;
            CopySegmentText(new(row.Directory, row.Revision, row.Segment with { Text = text }, row.Title, row.Draft), message =>
            {
                transcriptionView.StatusText.Text = message;
                transcriptionView.CopySegmentButton.ToolTip = message;
                if (message == UiText.T("剪贴板正被其他程序使用，请重试复制。")) ReportReviewError(message);
            });
        }
    }

    private static void CopySegmentText(TranscriptRow row, Action<string> setStatus)
    {
        try { Clipboard.SetText(row.Segment.Text); setStatus(UiText.T("已复制所选句子，不含时间戳。")); }
        catch (System.Runtime.InteropServices.ExternalException) { setStatus(UiText.T("剪贴板正被其他程序使用，请重试复制。")); }
    }

    private async Task SearchTranscriptsAsync()
    {
        var view = transcriptionView!; string query = view.SearchBox.Text.Trim();
        if (query.Length is < 1 or > 200) throw new InvalidDataException(UiText.T("搜索词须为 1–200 字。"));
        bool all = view.AllMeetingsBox.IsChecked == true;
        string? selected = selectedMeetingDirectory; string root = RecordingsRoot;
        var token = transcriptCancellation!.Token;
        view.StatusText.Text = UiText.T("正在本地搜索转写版本…");
        var result = await Task.Run(() =>
        {
            RejectReparseAncestors(root);
            string[] directories = all && Directory.Exists(root) ? Directory.EnumerateDirectories(root).Take(500).ToArray()
                : selected is not null ? [selected] : [];
            var rows = new List<TranscriptRow>(); int skipped = 0;
            foreach (string directory in directories)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    RejectReparseAncestors(directory);
                    var matches = TranscriptService.SearchSegments(directory, query, token);
                    string title = matches.Count > 0 ? MeetingDisplayName(directory) : "";
                    foreach (var hit in matches)
                    {
                        token.ThrowIfCancellationRequested();
                        rows.Add(new(directory, hit.Revision, hit.Segment, title));
                        if (rows.Count >= 2000) break;
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException or ArgumentException) { skipped++; }
                if (rows.Count >= 2000) break;
            }
            return (Rows: rows, Skipped: skipped);
        }, token);
        if (selectedMeetingDirectory != selected || RecordingsRoot != root || WindowCloseRequested) return;
        RememberTranscriptDraft(); visibleSegment = null;
        PruneCleanTranscriptDrafts();
        view.SegmentsBox.ItemsSource = result.Rows.Select(row => new TranscriptRow(row.Directory, row.Revision, row.Segment, row.Title,
            DraftFor(row.Directory, row.Revision), () => VerifiedTranscriptDurationMs(row.Directory))).ToArray(); ClearTranscriptEditor();
        view.StatusText.Text = UiText.F($"找到 {result.Rows.Count} 条（最多 2000 条、500 场）；{result.Skipped} 场无法读取。搜索保留版本信息，不合并或删除重复发言。");
    }

    private void SeekTranscript()
    {
        if (WindowCloseRequested || deletingMeeting || transcriptBusy || !SessionRules.CanPlayback(state) || visibleSegment is not { } row) return;
        RememberTranscriptDraft();
        if (!TryGetSelectedDraftSegment(out var segment, out string? error))
        { transcriptionView!.StatusText.Text = UiText.T(error ?? "时间无效。"); return; }
        if (segment.StartMs is not null) SeekTranscriptRow(new(row.Directory, row.Revision, segment, row.Title, row.Draft));
    }

    private void SeekTranscriptRow(TranscriptRow row)
    {
        if (WindowCloseRequested || deletingMeeting || !SessionRules.CanPlayback(state) || row.Segment.StartMs is not { } milliseconds) return;
        try
        {
            if (TryQueueSavedMixPlayback(milliseconds, row.Directory)) return;
            ValidateRecordingDirectory(row.Directory);
            if (!renderedMeetings.TryGetValue(row.Directory, out var mix))
                throw new InvalidOperationException(UiText.T("请先在会议库选中这场录音，并生成完整混音，再从文字定位回听。"));
            // Import manifests use portable "/" separators. Canonicalize before
            // comparing with MediaPlayer.Source.LocalPath, which uses Windows "\".
            string path = Path.GetFullPath(SelectListeningPath(mix) ?? throw new InvalidOperationException(UiText.T("完整回听文件尚未就绪。")));
            if (milliseconds < 0 || milliseconds * 1000L >= mix.DurationUs) throw new InvalidDataException(UiText.T("这条文字时间不在可回听范围内。"));
            OpenListeningPosition(path, milliseconds, mix.DurationUs, row.Directory);
            transcriptionView!.StatusText.Text = UiText.T("正在定位回听；外部转写时间为近似值，请结合声音核对。");
        }
        catch (Exception ex)
        {
            ResetTranscriptPlayback(); transcriptionView!.StatusText.Text = ex.Message;
            LogMeeting(row.Directory, "diagnostic", UiText.T("回听未启动：") + ex.Message, "error");
        }
    }

    private FrameworkElement[] WhisperValidationFields() =>
    [
        transcriptionView!.MeetingText, transcriptionView.AudioReadinessText,
        transcriptionView.WhisperExeButton, transcriptionView.WhisperModelButton,
        transcriptionView.ModelLicenseBox, transcriptionView.LanguageBox, transcriptionView.HardwareBox,
        transcriptionView.ThreadsBox, transcriptionView.GpuDeviceBox, transcriptionView.InitialPromptBox
    ];

    private bool TryValidateWhisperConfiguration(bool requireAudio, out WhisperConfiguration configuration)
    {
        configuration = null!;
        var view = transcriptionView!;
        var fields = WhisperValidationFields();
        ClearValidationIssues(fields);
        var messages = new List<string>();
        void Issue(FrameworkElement field, string message)
        {
            if (ReferenceEquals(field, view.MeetingText)) view.MeetingText.Visibility = Visibility.Visible;
            string localized = UiText.T(message); SetValidationIssue(field, localized); messages.Add(localized);
        }
        if (requireAudio && selectedMeetingDirectory is null) Issue(view.MeetingText, "先选择一场已保存录音。");
        else if (requireAudio && currentMix is null) Issue(view.AudioReadinessText,
            selectedMeetingDirectory is { } loadingDirectory && IsLoadingSavedMix(loadingDirectory)
                ? "正在校验已有回放文件；不会重新生成混音。" : "请先生成完整混音。");
        if (WhisperFileIssue(whisperExecutable, true) is { } executableIssue) Issue(view.WhisperExeButton, executableIssue);
        if (WhisperFileIssue(whisperModel, false) is { } modelIssue) Issue(view.WhisperModelButton, modelIssue);
        if (view.ModelLicenseBox.IsChecked != true) Issue(view.ModelLicenseBox, "请先确认所选本地模型的来源与许可。");
        if (view.LanguageBox.SelectedItem is not ComboBoxItem) Issue(view.LanguageBox, "语言或 CPU 线程设置无效。");
        if (!Enum.TryParse<LocalTranscriptionHardware>((view.HardwareBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var hardware) || !Enum.IsDefined(hardware))
            Issue(view.HardwareBox, "请选择识别硬件。");
        else if (hardware == LocalTranscriptionHardware.Cuda)
            Issue(view.HardwareBox, "CUDA 已不再提供，请选择 CPU、自动或 Vulkan。");
        if (requireAudio && selectedMeetingDirectory is not null && !meetingWhisperSettingsReady)
            Issue(view.InitialPromptBox, "本场识别配置无法读取；请先处理配置文件错误，避免覆盖原有选项。");
        if (!ValidNumber(view.ThreadsBox.Text, 1, 64)) Issue(view.ThreadsBox, "CPU 线程须为 1–64。");
        if (!ValidNumber(view.GpuDeviceBox.Text, 0, 63)) Issue(view.GpuDeviceBox, "GPU 设备编号须为 0–63。");
        if (view.InitialPromptBox.Text.Length > 4000 || view.InitialPromptBox.Text.Contains('\0'))
            Issue(view.InitialPromptBox, "初始提示词不能超过 4000 字符或包含空字符；模型会按其上下文 token 上限截取。");
        if (messages.Count == 0)
        {
            try
            {
                configuration = CurrentWhisperConfiguration();
                var readiness = WhisperTranscriber.Inspect(configuration);
                if (!readiness.Ready) Issue(view.WhisperModelButton, readiness.Message);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { Issue(view.WhisperExeButton, ex.Message); }
        }
        if (messages.Count == 0) return true;
        string message = string.Join("\n", messages.Distinct());
        view.StatusText.Text = message;
        if (requireAudio) LogMeeting(selectedMeetingDirectory, "asr", message, "error");
        FocusFirstValidationIssue(fields);
        return false;
    }

    private static bool ValidNumber(string text, int minimum, int maximum) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number >= minimum && number <= maximum;

    private static string? WhisperFileIssue(string? path, bool executable)
    {
        if (string.IsNullOrWhiteSpace(path)) return "尚未配置本地 whisper.cpp 或模型；可正常录音、导出及导入转写。";
        try
        {
            string full = Path.GetFullPath(path), root = Path.GetPathRoot(full)!;
            if (full.StartsWith("\\\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType == DriveType.Network || full.AsSpan(root.Length).Contains(':'))
                return "转写仅使用本地磁盘，不接受网络路径或备用数据流。";
            RejectReparseAncestors(full);
            if (!File.Exists(full)) return "本地程序或模型文件不存在；不会自动下载。";
            if (executable && !string.Equals(Path.GetExtension(full), ".exe", StringComparison.OrdinalIgnoreCase))
                return "请选择已信任的 whisper-cli.exe，不能运行脚本或命令行包装器。";
            if (new FileInfo(full).Length == 0) return "程序或模型文件为空。";
            if (!executable && Path.GetFileNameWithoutExtension(full).Length > 200) return "模型显示名称不能超过 200 字符。";
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return ex.Message; }
    }

    private WhisperConfiguration CurrentWhisperConfiguration()
    {
        var view = transcriptionView!;
        if (!int.TryParse(view.ThreadsBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int threads) || threads is < 1 or > 64)
            throw new InvalidDataException(UiText.T("CPU 线程须为 1–64。"));
        if (!int.TryParse(view.GpuDeviceBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int device) || device is < 0 or > 63)
            throw new InvalidDataException(UiText.T("GPU 设备编号须为 0–63。"));
        if (!Enum.TryParse<LocalTranscriptionHardware>((view.HardwareBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var hardware) || !Enum.IsDefined(hardware))
            throw new InvalidDataException(UiText.T("请选择识别硬件。"));
        if (hardware == LocalTranscriptionHardware.Cuda)
            throw new InvalidDataException(UiText.T("CUDA 已不再提供，请选择 CPU、自动或 Vulkan。"));
        string executable = string.IsNullOrWhiteSpace(whisperExecutable) ? "" :
            PortableWhisperConfiguration.SelectBundledExecutable(whisperExecutable, hardware, AppContext.BaseDirectory);
        return new(executable, whisperModel ?? "",
            (view.LanguageBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto", threads,
            ModelName: string.IsNullOrEmpty(whisperModel) ? null : Path.GetFileNameWithoutExtension(whisperModel),
            ModelLicenseAcknowledged: view.ModelLicenseBox.IsChecked == true,
            Hardware: hardware, GpuDeviceIndex: device,
            InitialPrompt: string.IsNullOrWhiteSpace(view.InitialPromptBox.Text) ? null : view.InitialPromptBox.Text,
            WordTimestamps: view.WordTimestampsBox.IsChecked == true);
    }

    private string WhisperConfigurationPath => Path.Combine(dataRoot, "settings", "whisper.json");

    private void SelectBundledWhisperForHardware()
    {
        if (loadingWhisperConfiguration || transcriptBusy || transcriptionView is not { } view || string.IsNullOrWhiteSpace(whisperExecutable) ||
            !Enum.TryParse<LocalTranscriptionHardware>((view.HardwareBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var hardware)) return;
        try
        {
            string selected = PortableWhisperConfiguration.SelectBundledExecutable(whisperExecutable, hardware, AppContext.BaseDirectory);
            if (string.Equals(selected, whisperExecutable, StringComparison.OrdinalIgnoreCase)) return;
            whisperExecutable = selected; view.WhisperExeText.Text = selected;
            ClearValidationIssue(view.WhisperExeButton);
            string message = UiText.T("已按所选硬件切换随包识别程序：") + selected;
            view.StatusText.Text = message;
            LogMeeting(selectedMeetingDirectory, "asr", message,
                exportSummary: UiText.T("已按所选硬件切换随包识别程序：") + hardware);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        { view.StatusText.Text = ex.Message; SetValidationIssue(view.WhisperExeButton, ex.Message); }
    }

    private void LoadWhisperConfiguration()
    {
        if (transcriptionView is not { } view) return;
        FlushMeetingWhisperPrompt();
        asrConfigurationMeeting = null;
        asrConfigurationDataRoot = null;
        try
        {
            var config = ReadDefaultWhisperConfiguration();
            ApplyMeetingWhisperConfiguration(config, null);
            asrConfigurationDataRoot = dataRoot;
            meetingWhisperSettingsReady = true;
        }
        catch (Exception ex)
        {
            ApplyMeetingWhisperConfiguration(null, null); meetingWhisperSettingsReady = false;
            view.StatusText.Text = UiText.T("本地识别配置未加载：") + ex.Message;
        }
    }

    private void SaveWhisperConfiguration()
    {
        try
        {
            EnsureDataRootAvailable();
            if (!TryValidateWhisperConfiguration(requireAudio: false, out var config)) return;
            string? recoveryNotice = EnsureMeetingWhisperBaseline(recoverUnreadableDefaults: true);
            FlushMeetingWhisperPrompt();
            MeetingWhisperSettingsStore.SaveDefaults(WhisperConfigurationPath, config, AppContext.BaseDirectory);
            transcriptionView!.StatusText.Text = UiText.T("默认识别配置已保存，仅应用于新会议；提示词只保存在当前会议。") +
                (recoveryNotice is null ? "" : "\n" + UiText.T(recoveryNotice));
        }
        catch (Exception ex) { transcriptionView!.StatusText.Text = UiText.T("配置未保存：") + ex.Message; }
    }

    private RecognitionProgressDisplay CreateRecognitionDisplay(string directory, CancellationToken token) =>
        new(transcriptionView!, () => !token.IsCancellationRequested &&
                recognitionCancellation?.Token == token && IsRecognitionMeeting(directory),
            () => string.Equals(selectedMeetingDirectory, directory, StringComparison.OrdinalIgnoreCase),
            value => { toolbarRecognitionProgress = value; UpdateRecognitionPill(); });

    private async Task RunWhisperAsync()
    {
        var meeting = SelectedTranscriptMeeting(); var mix = currentMix ?? throw new InvalidOperationException(UiText.T("请先生成完整混音。"));
        ILocalTranscriber transcriber = LocalTranscriptionBackends.Default;
        var whisperConfig = CurrentWhisperConfiguration();
        MeetingWhisperSettingsStore.SaveAttemptConfiguration(meeting.Directory, whisperConfig, AppContext.BaseDirectory);
        meetingWhisperPromptDirty = false;
        pendingWhisperPrompts.Remove(meeting.Directory);
        var config = LocalTranscriptionConfiguration.FromWhisper(whisperConfig); var readiness = transcriber.Inspect(config);
        if (!readiness.Ready) throw new InvalidOperationException(UiText.T(readiness.Message));
        var view = transcriptionView!; var token = recognitionCancellation!.Token;
        SetRecognitionMeeting(meeting.Directory);
        UpdateTranscriptionControls();
        string inputRoot = Path.Combine(meeting.Directory, "transcripts", "asr-inputs");
        AsrAudioInput? audio = null;
        try
        {
            using var display = CreateRecognitionDisplay(meeting.Directory, token);
            view.StatusText.Text = UiText.T("正在校验混音并准备 16 kHz 会后识别副本…");
            audio = await Task.Run(() => AsrAudioPreparation.Prepare(mix.WavePath, mix.WaveSha256, inputRoot, token), token);
            if (string.Equals(selectedMeetingDirectory, meeting.Directory, StringComparison.OrdinalIgnoreCase))
                view.StatusText.Text = UiText.T("本地识别正在运行；可取消，也可开始下一场录音。");
            // Progress<T> marshals engine callbacks to this UI thread. The display also
            // rejects callbacks after this attempt has ended, been cancelled or replaced.
            var progress = new Progress<LocalTranscriptionProgress>(display.Report);
            var result = await Task.Run(() => transcriber.RunAsync(new(meeting.Directory, meeting.Id, meeting.DurationMs,
                audio.Path, audio.Sha256, config, meeting.Synthetic), token, progress), token);
            LogMeeting(meeting.Directory, "asr", $"本地识别 {result.Status}；耗时 {result.ElapsedMilliseconds} ms。\n{result.Message}" +
                (result.Revision is { } loggedRevision ? "\n" + string.Join("\n", loggedRevision.Warnings) : ""),
                result.Status == LocalTranscriptionStatus.Failed ? "error" : result.Status == LocalTranscriptionStatus.Cancelled ? "warning" : "info",
                eventId: "legacy-asr-" + Path.GetFileName(result.AttemptDirectory));
            if (result.Revision is { } revision && selectedMeetingDirectory == meeting.Directory)
                pendingRecognitionRevision = (meeting.Directory, revision.RevisionId);
            if (!transcriptBusy && string.Equals(selectedMeetingDirectory, meeting.Directory, StringComparison.OrdinalIgnoreCase) && !WindowCloseRequested)
                view.StatusText.Text = UiText.F($"{meeting.Id} · {result.Status} · {result.ElapsedMilliseconds / 1000d:F1} 秒\n{UiText.T(result.Message)}");
        }
        finally
        {
            try { if (audio is not null) AsrAudioPreparation.Release(inputRoot, audio); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                LogMeeting(meeting.Directory, "diagnostic", UiText.T("识别临时音频尚未清理。") + " " + ex.GetType().Name, "warning");
            }
            finally { SetRecognitionMeeting(null); }
        }
    }
}
