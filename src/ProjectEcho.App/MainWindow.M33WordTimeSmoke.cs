using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ProjectEcho.Core.Diagnostics;
using ProjectEcho.Core.Transcription;
using ProjectEcho.Export;

namespace ProjectEcho.App;

// M3.3 WPF check, synthetic files only: the 词级时间 switch, the 导出词级时间 button for a recognition result (also with
// unsaved edits), for an imported subtitle (a notice, no dialog), and the review header at the smallest window in three languages.
public partial class MainWindow
{
    internal async Task<object> M33WordTimeSmokeAsync(string evidence, CancellationToken token)
    {
        static void Need(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
        Need(host is null && !microphoneEnabled && !levelPreviewNativeEnabled, "The M3.3 check must not collect audio.");
        dataRoot = Path.Combine(evidence, "synthetic-data"); Directory.CreateDirectory(dataRoot);
        string directory = Path.Combine(RecordingsRoot, "word-times");
        WriteCloseFixture(directory);
        await Task.Run(() => M2ExportService.RenderMeeting(directory, encoder: null), token);
        // A recognition run as the adapter leaves it: the SRT it imported, its token JSON and its record. Cues are
        // (from, to, text, tokens); null tokens stand for a run before token lists were kept (whisper-cli -oj).
        object Token(string text, long from, long to, int dtw) => new { id = 1000 + (int)from, text, offsets = new { from, to }, p = 0.9, t_dtw = dtw };
        TranscriptRevision Recognition(string meeting, string name, params (long From, long To, string Text, object[]? Tokens)[] cues)
        {
            string attempt = Path.Combine(meeting, "transcripts", "asr", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(attempt);
            string srt = Path.Combine(attempt, "whisper-output.srt");
            File.WriteAllText(srt, string.Concat(cues.Select((cue, index) =>
                $"{index + 1}\n00:00:{cue.From / 1000:D2},{cue.From % 1000:D3} --> 00:00:{cue.To / 1000:D2},{cue.To % 1000:D3}\n{cue.Text}\n\n")), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(attempt, "whisper-output.json"), JsonSerializer.Serialize(new
            {
                model = new { multilingual = true }, result = new { language = "zh" },
                transcription = cues.Select(cue => cue.Tokens is null ? (object)new { offsets = new { from = cue.From, to = cue.To }, text = cue.Text }
                    : new { offsets = new { from = cue.From, to = cue.To }, text = cue.Text, tokens = cue.Tokens }).ToArray()
            }), new UTF8Encoding(false));
            var revision = TranscriptService.Import(new(meeting, Path.GetFileName(meeting), 2000, srt, "whisper.cpp（本地，待人工校对）",
                "synthetic-base", IsSynthetic: true, SubtitleName: name), token);
            File.WriteAllText(Path.Combine(attempt, "attempt.json"), JsonSerializer.Serialize(new
            {
                schemaVersion = "m3-whisper-attempt-2", isSynthetic = true, meetingId = Path.GetFileName(meeting), importedAt = DateTimeOffset.UtcNow,
                status = "Succeeded", elapsedMilliseconds = 1, modelName = "synthetic-base", language = "zh", requestedHardware = "Cpu",
                revisionId = revision.RevisionId, message = "synthetic recognition record"
            }), new UTF8Encoding(false));
            return revision;
        }
        // With DTW times.
        var recognized = Recognition(directory, "synthetic-base",
            (200, 1800, "合成词级时间", [Token("合成", 200, 800, 70), Token("词级", 800, 1300, 120), Token("时间", 1300, 1800, 170)]));
        // A second meeting, to change to while an export of the first is being prepared (docs/114 #4). It holds a run whose
        // second segment's tokens spell other text (that segment has no word times), and an early run without token lists.
        string other = Path.Combine(RecordingsRoot, "word-times-other");
        WriteCloseFixture(other);
        await Task.Run(() => M2ExportService.RenderMeeting(other, encoder: null), token);
        var partial = Recognition(other, "synthetic-partial", (200, 1000, "另一场词级时间", [Token("另一场", 200, 600, -1), Token("词级时间", 600, 1000, -1)]),
            (1100, 1800, "另一场没有词的段", [Token("对不上的文字", 1100, 1800, -1)]));
        var early = Recognition(other, "synthetic-early", (300, 1500, "早期识别的字幕", null));
        string manualFile = Path.Combine(evidence, "manual.srt");
        File.WriteAllText(manualFile, "1\n00:00:00,500 --> 00:00:01,500\n手动导入的字幕\n", new UTF8Encoding(false));
        var manual = TranscriptService.Import(new(directory, Path.GetFileName(directory), 2000, manualFile, "手动导入", IsSynthetic: true,
            SubtitleName: "手动导入"), token);
        var images = new List<string>(); var prompts = new List<string>(); var exports = new List<string>(); var view = transcriptionView!;
        reviewErrorForSmoke = prompts.Add;
        wordTimesDestinationForSmoke = _ => { string path = Path.Combine(evidence, $"words-{exports.Count + 1}.json"); exports.Add(path); return path; };
        try
        {
            SelectMeeting(directory); await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
            NavigateTo(3);
            // The switch: on by default, follows the configuration and feeds the recognition request.
            view.WorkspaceTabs.SelectedIndex = 0; await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render, token);
            Need(view.WordTimestampsBox.IsVisible && view.WordTimestampsBox.IsChecked == true, "The word-time switch is not on by default.");
            ApplyMeetingWhisperConfiguration(new WhisperConfiguration("", "", WordTimestamps: false), null);
            Need(view.WordTimestampsBox.IsChecked == false && !CurrentWhisperConfiguration().WordTimestamps, "The switch did not follow a configuration that has it off.");
            view.WordTimestampsBox.IsChecked = true;
            Need(CurrentWhisperConfiguration().WordTimestamps, "Turning the switch on did not reach the configuration.");
            SaveLayoutImage(evidence, "settings-zh-CN.png", 1, images);

            view.WorkspaceTabs.SelectedIndex = 1; await transcriptWork.WaitAsync(token);
            await LoadTranscriptVersionsAsync(recognized.RevisionId);
            Need(view.ExportWordTimesButton.IsEnabled && visibleRevision?.RevisionId == recognized.RevisionId, "The word export is not available for a recognition result.");
            // An unsaved edit does not block it: the export is the original recognition.
            view.SegmentsBox.SelectedIndex = 0; view.EditBox.Text = "未保存的人工修改";
            Need(CurrentTranscriptDraft?.HasChanges == true && view.ExportWordTimesButton.IsEnabled, "An unsaved edit disabled the word export.");
            view.ExportWordTimesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            Need(prompts.Count == 0 && exports.Count == 1 && File.Exists(exports[0]), "The word export did not write its file: " + string.Join(" | ", prompts));
            using (var words = JsonDocument.Parse(File.ReadAllBytes(exports[0])))
            {
                var list = words.RootElement.GetProperty("segments")[0].GetProperty("words").EnumerateArray()
                    .Select(w => (w.GetProperty("word").GetString(), w.GetProperty("start").GetDecimal(), w.GetProperty("end").GetDecimal())).ToArray();
                Need(list.SequenceEqual(new (string?, decimal, decimal)[] { ("合成", 0.2m, 0.7m), ("词级", 0.7m, 1.2m), ("时间", 1.2m, 1.7m) }) &&
                    words.RootElement.GetProperty("projectecho").GetProperty("revisionId").GetString() == recognized.RevisionId,
                    "The exported words are not the recognition's DTW words.");
            }
            Need(view.StatusText.Text.Contains("词级时间已保存", StringComparison.Ordinal) && view.StatusText.Text.Contains("重建", StringComparison.Ordinal),
                "The export did not say what it saved: " + view.StatusText.Text);
            view.EditBox.Text = "合成词级时间";
            // The meeting list stays usable while the source is checked: changing meeting meanwhile drops the export (no
            // save dialog, no file, no notice), so one meeting's words are never saved while another is shown.
            view.ExportWordTimesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var pending = transcriptWork;
            Need(!pending.IsCompleted, "The word export finished before the meeting could change.");
            SelectMeeting(other);
            await pending.WaitAsync(token);
            Need(exports.Count == 1 && prompts.Count == 0 && string.Equals(selectedMeetingDirectory, other, StringComparison.OrdinalIgnoreCase),
                "Changing meeting did not drop the word export: " + string.Join(" | ", prompts));
            // The automatic version loads of both meetings may follow each other; wait until none is left.
            async Task SettleAsync()
            {
                await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
                for (int round = 0; round < 10 && (transcriptBusy || !transcriptWork.IsCompleted); round++) await transcriptWork.WaitAsync(token);
            }
            await SettleAsync();
            // docs/115: an export that cannot be made is dropped the same way. The early run of the other meeting has no
            // token lists; changing meeting right after the click leaves no notice about it on the meeting changed to.
            await LoadTranscriptVersionsAsync(early.RevisionId);
            Need(visibleRevision?.RevisionId == early.RevisionId && view.ExportWordTimesButton.IsEnabled, "The early recognition was not shown.");
            view.ExportWordTimesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            pending = transcriptWork;
            Need(!pending.IsCompleted, "The failing word export finished before the meeting could change.");
            SelectMeeting(directory);
            await pending.WaitAsync(token);
            Need(exports.Count == 1 && prompts.Count == 0 && string.Equals(selectedMeetingDirectory, directory, StringComparison.OrdinalIgnoreCase),
                "The failure of an export the user left was told on another meeting: " + string.Join(" | ", prompts));
            await SettleAsync();
            // docs/115: an export begun from a search result of another meeting tells its outcome while that result is shown.
            // The other meeting's run has a segment without word times: the file is that meeting's, and one notice says so.
            view.AllMeetingsBox.IsChecked = true; view.SearchBox.Text = "没有词的段";
            StartTranscriptWork(SearchTranscriptsAsync); await transcriptWork.WaitAsync(token);
            view.SegmentsBox.SelectedItem = view.SegmentsBox.Items.Cast<TranscriptRow>().Single(row =>
                string.Equals(row.Directory, other, StringComparison.OrdinalIgnoreCase) && row.Revision.RevisionId == partial.RevisionId);
            Need(visibleSegment?.Revision.RevisionId == partial.RevisionId && view.ExportWordTimesButton.IsEnabled &&
                string.Equals(selectedMeetingDirectory, directory, StringComparison.OrdinalIgnoreCase), "The search result of the other meeting was not shown.");
            view.ExportWordTimesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            Need(exports.Count == 2 && File.Exists(exports[1]) && prompts.Count == 1 && prompts[0] == "1 段没有可核对的词级时间，这些段只有文字。",
                "An export from a search result did not tell its missing word times: " + string.Join(" | ", prompts));
            using (var words = JsonDocument.Parse(File.ReadAllBytes(exports[1])))
            {
                var block = words.RootElement.GetProperty("projectecho");
                Need(block.GetProperty("meetingId").GetString() == Path.GetFileName(other) && block.GetProperty("revisionId").GetString() == partial.RevisionId &&
                    block.GetProperty("segmentsWithoutWords").GetInt32() == 1 && block.GetProperty("words").GetInt32() == 2,
                    "The export from a search result is not the other meeting's run.");
            }
            // docs/115 (review of s6) #4: when writing that export fails, the failure is told once and logged in the other
            // meeting, the one the subtitle belongs to, not in the meeting chosen in the list. The file in the way is kept.
            int Failures(string meeting) => MeetingLogStore.Read(meeting).Entries.Count(entry => entry.Level == "error");
            int otherFailures = Failures(other), shownFailures = Failures(directory);
            string blocked = Path.Combine(evidence, "words-blocked.json");
            var choose = wordTimesDestinationForSmoke;
            using (var holder = new FileStream(blocked, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                holder.Write("held"u8);
                wordTimesDestinationForSmoke = _ => blocked;
                view.ExportWordTimesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            }
            wordTimesDestinationForSmoke = choose;
            Need(prompts.Count == 2 && File.ReadAllText(blocked) == "held" && exports.Count == 2,
                "A failed export from a search result was not told once or changed the file in the way: " + string.Join(" | ", prompts));
            Need(Failures(other) == otherFailures + 1 && Failures(directory) == shownFailures,
                $"The failed export was logged in the wrong meeting (other {otherFailures}→{Failures(other)}, shown {shownFailures}→{Failures(directory)}).");
            view.AllMeetingsBox.IsChecked = false; view.SearchBox.Text = "";
            // An imported subtitle has no recognition run: one notice, no file.
            await LoadTranscriptVersionsAsync(manual.RevisionId);
            Need(visibleRevision?.RevisionId == manual.RevisionId && view.ExportWordTimesButton.IsEnabled, "The imported subtitle was not shown.");
            view.ExportWordTimesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            Need(prompts.Count == 3 && prompts[2].Contains("不是本机识别", StringComparison.Ordinal) && exports.Count == 2,
                "An imported subtitle did not explain that it has no word times.");
            // The header at the smallest window: the four actions stay on one row inside it, the version box keeps room.
            foreach (string language in new[] { "zh-CN", "zh-Hant", "en" })
            {
                ChangeLanguage(language, persist: false);
                Width = MinWidth; Height = MinHeight;
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render, token);
                var panel = (Panel)view.ExportSubtitlesButton.Parent;
                Need(panel.Children.IndexOf(view.ExportWordTimesButton) == panel.Children.IndexOf(view.ExportSubtitlesButton) + 1,
                    "The word export is not right after the subtitle export.");
                Point words = view.ExportWordTimesButton.TranslatePoint(new Point(), view.ReviewHeaderPanel);
                Point text = view.ExportTextButton.TranslatePoint(new Point(), view.ReviewHeaderPanel);
                Need(view.ExportWordTimesButton.IsVisible && Math.Abs(words.Y - text.Y) < 1 && words.X + view.ExportWordTimesButton.ActualWidth <= text.X &&
                    text.X + view.ExportTextButton.ActualWidth <= view.ReviewHeaderPanel.ActualWidth + 1 && view.RevisionBox.ActualWidth >= 150,
                    $"The {language} review header is clipped or the version box is too narrow ({view.RevisionBox.ActualWidth:F0}).");
                SaveLayoutImage(evidence, $"review-header-{language}-{(int)MinWidth}.png", 1, images);
            }
        }
        finally
        {
            reviewErrorForSmoke = null; wordTimesDestinationForSmoke = null;
            ChangeLanguage("zh-CN", persist: false); PrepareTranscriptDraftSmokeShutdown();
        }
        return new { Status = "PASS", Version = VersionLabel, Source = "SYNTHETIC TWO-SECOND MEETING / NO CAPTURE", Images = images, Exports = exports };
    }
}
