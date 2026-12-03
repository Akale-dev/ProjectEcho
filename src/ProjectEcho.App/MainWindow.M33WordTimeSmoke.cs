using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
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
        // A recognition run as the adapter leaves it: the SRT it imported, its token JSON (with DTW times) and its record.
        string attempt = Path.Combine(directory, "transcripts", "asr", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(attempt);
        string srt = Path.Combine(attempt, "whisper-output.srt");
        File.WriteAllText(srt, "1\n00:00:00,200 --> 00:00:01,800\n合成词级时间\n", new UTF8Encoding(false));
        object Token(string text, long from, long to, int dtw) => new { id = 1000 + (int)from, text, offsets = new { from, to }, p = 0.9, t_dtw = dtw };
        File.WriteAllText(Path.Combine(attempt, "whisper-output.json"), JsonSerializer.Serialize(new
        {
            model = new { multilingual = true }, result = new { language = "zh" },
            transcription = new[] { new { offsets = new { from = 200, to = 1800 }, text = "合成词级时间",
                tokens = new[] { Token("合成", 200, 800, 70), Token("词级", 800, 1300, 120), Token("时间", 1300, 1800, 170) } } }
        }), new UTF8Encoding(false));
        var recognized = TranscriptService.Import(new(directory, Path.GetFileName(directory), 2000, srt, "whisper.cpp（本地，待人工校对）",
            "synthetic-base", IsSynthetic: true, SubtitleName: "synthetic-base"), token);
        File.WriteAllText(Path.Combine(attempt, "attempt.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = "m3-whisper-attempt-2", isSynthetic = true, meetingId = Path.GetFileName(directory), importedAt = DateTimeOffset.UtcNow,
            status = "Succeeded", elapsedMilliseconds = 1, modelName = "synthetic-base", language = "zh", requestedHardware = "Cpu",
            revisionId = recognized.RevisionId, message = "synthetic recognition record"
        }), new UTF8Encoding(false));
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
            // An imported subtitle has no recognition run: one notice, no file.
            await LoadTranscriptVersionsAsync(manual.RevisionId);
            Need(visibleRevision?.RevisionId == manual.RevisionId && view.ExportWordTimesButton.IsEnabled, "The imported subtitle was not shown.");
            view.ExportWordTimesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            Need(prompts.Count == 1 && prompts[0].Contains("不是本机识别", StringComparison.Ordinal) && exports.Count == 1,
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
