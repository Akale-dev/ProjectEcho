using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ProjectEcho.Core;
using ProjectEcho.Core.Transcription;
using ProjectEcho.Export;

namespace ProjectEcho.App;

// M3.2 WPF check, synthetic files only: project pop-up, subtitle names on import, save / save as / delete from the
// version pop-up, the black import button, a click on a partly hidden long subtitle, and the rewritten setup guide.
public partial class MainWindow
{
    internal async Task<object> M32SubtitleSmokeAsync(string evidence, CancellationToken token)
    {
        static void Need(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
        Need(host is null && !microphoneEnabled && !levelPreviewNativeEnabled, "The M3.2 check must not collect audio.");
        dataRoot = Path.Combine(evidence, "synthetic-data"); Directory.CreateDirectory(dataRoot);
        string directory = Path.Combine(RecordingsRoot, "m32-subtitles");
        WriteCloseFixture(directory);
        await Task.Run(() => M2ExportService.RenderMeeting(directory, encoder: null), token);
        var images = new List<string>(); var prompts = new List<string>(); var view = transcriptionView!;
        reviewErrorForSmoke = prompts.Add;
        player.IsMuted = true; player.Volume = 0;
        var report = new Dictionary<string, object?>();
        try
        {
            Width = 1280; Height = 720;
            SelectMeeting(directory); await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
            Need(currentMix is not null, "The synthetic meeting has no verified mix.");

            // ---- 1. Project: a pop-up with presets, own entries added and removed, earlier free text kept for its meeting. ----
            NavigateTo(1); await RenderAsync();
            var listed = FiledProjectBox.Items.Cast<ProjectChoice>().ToArray();
            Need(listed.Select(item => item.Name).Take(4).SequenceEqual([SessionDefaults.DefaultProject, "业绩会", "NDR", "IPO"]) &&
                listed.Length >= 12 && listed.All(item => !item.IsCustom) && FiledProject == SessionDefaults.DefaultProject,
                "The project pop-up does not start with 未分类, 业绩会, NDR, IPO and the other presets.");
            FiledProjectBox.SelectedItem = listed.First(item => item.Name == "NDR");
            FileMeeting_Click(this, new RoutedEventArgs()); await startupLibraryWork.WaitAsync(token);
            Need(ReadFiling(directory).Project == "NDR", "Choosing a preset project was not filed.");
            Need(ProjectNameProblem("ndr", PresetProjects) is not null && ProjectNameProblem("", PresetProjects) is not null &&
                ProjectNameProblem("宁德时代调研", PresetProjects) is null, "The project name check accepts a duplicate or an empty name.");
            projectNamePromptForSmoke = () => "宁德时代调研";
            AddProject_Click(this, new RoutedEventArgs());
            Need(FiledProject == "宁德时代调研" && FiledProjectBox.SelectedItem is ProjectChoice { IsCustom: true } &&
                customProjects.SequenceEqual(["宁德时代调研"]), "A custom project was not added and chosen.");
            FiledProjectBox.IsDropDownOpen = true; await RenderAsync();
            var popupItems = ProjectContainers();
            Need(popupItems.Count == FiledProjectBox.Items.Count &&
                popupItems.All(pair => DeleteButton(pair.Container)?.IsVisible == pair.Choice.IsCustom) && AddProjectButton.IsVisible,
                "Only custom projects should show a delete button, and the add action must be under the list.");
            await SavePopupAsync("m32-01-project-popup.png", FiledProjectBox);
            var removeButton = DeleteButton(popupItems.Single(pair => pair.Choice.IsCustom).Container)!;
            removeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, removeButton)); await RenderAsync();
            Need(customProjects.Count == 0 && FiledProject == "宁德时代调研" &&
                FiledProjectBox.Items.Cast<ProjectChoice>().Count(item => item.Name == "宁德时代调研" && !item.IsCustom) == 1,
                "Removing a custom project changed the shown meeting's choice or left it offered.");
            FiledProjectBox.IsDropDownOpen = false;
            SetFiledProject("旧版自由填写项目");
            Need(FiledProject == "旧版自由填写项目" && FiledProjectBox.Items.Count == PresetProjects.Length + 1,
                "An earlier free-text project is not shown for its meeting.");
            SetFiledProject("NDR"); await RenderAsync(); Save("m32-02-info-project.png");
            // Codex 107 #8: the keyboard reaches both actions of the pop-up: Down from the last entry to "add", Up back, and
            // the Delete key on a custom entry. Presets are never removed.
            projectNamePromptForSmoke = () => "键盘项目";
            AddProject_Click(this, new RoutedEventArgs());
            FiledProjectBox.IsDropDownOpen = true; await RenderAsync();
            var keyRows = ProjectContainers();
            var lastEntry = keyRows[^1].Container;
            Need(keyRows[^1].Choice is { Name: "键盘项目", IsCustom: true } && AddProjectButton.Focusable && !AddProjectButton.IsTabStop,
                "The add action under the project list cannot take keyboard focus.");
            Activate(); lastEntry.Focus();
            Need(lastEntry.IsKeyboardFocused, "The last project entry could not take keyboard focus for the check.");
            Need(PressKey(lastEntry, Key.Down) && AddProjectButton.IsKeyboardFocused, "Down from the last project does not reach the add action.");
            Need(PressKey(AddProjectButton, Key.Up) && lastEntry.IsKeyboardFocused, "Up from the add action does not return to the list.");
            Need(!PressKey(keyRows[1].Container, Key.Delete) && FiledProjectBox.Items.Count == keyRows.Count, "The Delete key removed a preset project.");
            Need(PressKey(lastEntry, Key.Delete) && customProjects.Count == 0, "The Delete key does not remove a custom project.");
            FiledProjectBox.IsDropDownOpen = false; SetFiledProject("NDR");
            // Codex 107 #7: a full list says why it cannot take another project and keeps every saved one.
            customProjects.AddRange(Enumerable.Range(1, MaximumCustomProjects).Select(index => $"自定义项目{index:000}"));
            string? fullNotice = null; bool promptedWhenFull = false;
            projectNoticeForSmoke = text => fullNotice = text;
            projectNamePromptForSmoke = () => { promptedWhenFull = true; return "第二百零一个"; };
            AddProject_Click(this, new RoutedEventArgs());
            Need(fullNotice is not null && fullNotice.Contains(MaximumCustomProjects.ToString(), StringComparison.Ordinal) && !promptedWhenFull &&
                customProjects.Count == MaximumCustomProjects && customProjects[0] == "自定义项目001" && !customProjects.Contains("第二百零一个"),
                "A full project list dropped a project or took another without saying why.");
            customProjects.Clear(); projectNoticeForSmoke = null; projectNamePromptForSmoke = null; SetFiledProject("NDR");
            // Whatever can be saved reads back: 200 names of 100 characters, half of them made of characters JSON escapes.
            string capacity = Path.Combine(evidence, "projects-capacity.json");
            var longNames = Enumerable.Range(0, ProjectListStore.MaximumNames)
                .Select(index => new string(index % 2 == 0 ? '项' : '<', ProjectListStore.MaximumLength - 4) + index.ToString("0000")).ToArray();
            ProjectListStore.Write(capacity, longNames);
            long capacityBytes = new FileInfo(capacity).Length;
            Need(capacityBytes > 64 * 1024 && ProjectListStore.Read(capacity)?.SequenceEqual(longNames) == true &&
                File.ReadAllText(capacity).Contains(new string('项', 12), StringComparison.Ordinal),
                "A full list of long project names does not read back after saving, or Chinese names are not stored readably.");
            // A list that cannot be read is set aside by the next save, never overwritten.
            string damagedList = Path.Combine(evidence, "projects-damaged.json");
            const string damagedText = "{\"schemaVersion\":1,\"custom\":[\"旧项目\"";
            File.WriteAllText(damagedList, damagedText);
            Need(ProjectListStore.Read(damagedList) is null, "A damaged project list reads as an empty one.");
            ProjectListStore.Write(damagedList, ["新项目"], keepExisting: true);
            var setAside = Directory.GetFiles(evidence, "projects-damaged.json.unreadable-*");
            Need(setAside.Length == 1 && File.ReadAllText(setAside[0]) == damagedText && ProjectListStore.Read(damagedList)?.SequenceEqual(["新项目"]) == true,
                "Saving over a damaged project list did not keep the earlier file.");
            // Codex 108 #6: two windows sharing one list each change it from what they read earlier; every change stays.
            string shared = Path.Combine(evidence, "projects-shared.json");
            ProjectListStore.Write(shared, ["Existing"]);
            IReadOnlyList<string> windowA = ProjectListStore.Read(shared)!, windowB = ProjectListStore.Read(shared)!;
            var savedByA = ProjectListStore.Change(shared, windowA, "Project A", null);
            var savedByB = ProjectListStore.Change(shared, windowB, "Project B", null);
            Need(savedByA?.SequenceEqual(["Existing", "Project A"]) == true && savedByB?.SequenceEqual(["Existing", "Project A", "Project B"]) == true &&
                ProjectListStore.Read(shared)?.SequenceEqual(["Existing", "Project A", "Project B"]) == true,
                "A project one window added was lost when another window saved: " + string.Join(", ", ProjectListStore.Read(shared) ?? []));
            Need(ProjectListStore.Change(shared, windowA, null, "Existing")?.SequenceEqual(["Project A", "Project B"]) == true,
                "Removing a project from an earlier read of the list dropped a project another window had added.");
            // The lock beside the list: held for a moment by another window, a change waits; held past the limit, the change
            // says so and writes nothing. A list that is full by now refuses another name without writing.
            string sharedLock = shared + ".lock";
            var holder = new FileStream(sharedLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var releaseLock = Task.Run(async () => { await Task.Delay(400); holder.Dispose(); });
            long waitStart = Environment.TickCount64;
            var savedAfterWait = await Task.Run(() => ProjectListStore.Change(shared, [], "Project C", null), token);
            long lockWait = Environment.TickCount64 - waitStart;
            await releaseLock;
            Need(lockWait >= 300 && savedAfterWait?.SequenceEqual(["Project A", "Project B", "Project C"]) == true,
                $"A change did not wait for another window's lock on the project list ({lockWait} ms).");
            string? lockedMessage = null;
            ProjectListStore.LockTimeout = TimeSpan.FromMilliseconds(300);
            try
            {
                using var stuck = new FileStream(sharedLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                try { ProjectListStore.Change(shared, [], "Project D", null); }
                catch (IOException ex) { lockedMessage = ex.Message; }
            }
            finally { ProjectListStore.LockTimeout = TimeSpan.FromSeconds(5); }
            Need(lockedMessage == UiText.T("另一个窗口正在修改项目列表，请稍后再试。") && ProjectListStore.Read(shared)?.Contains("Project D") == false,
                "A change past the list lock's time limit did not say why, or wrote anyway: " + lockedMessage);
            var fullShared = Enumerable.Range(1, ProjectListStore.MaximumNames).Select(index => $"共享项目{index:000}").ToArray();
            ProjectListStore.Write(shared, fullShared);
            Need(ProjectListStore.Change(shared, [], "Project E", null) is null && ProjectListStore.Read(shared)?.SequenceEqual(fullShared) == true,
                "A list that another window filled took one more name, or was rewritten.");
            File.WriteAllText(shared, damagedText);
            Need(ProjectListStore.Change(shared, ["Shown here"], "Project F", null)?.SequenceEqual(["Shown here", "Project F"]) == true &&
                Directory.GetFiles(evidence, "projects-shared.json.unreadable-*") is [var sharedAside] && File.ReadAllText(sharedAside) == damagedText,
                "A change to a damaged shared list did not set the file aside and save the names shown.");
            // Codex 109 #4: a list saved in an older Chinese encoding (GBK) is not read with replacement characters, which the
            // next change would save back garbled; it is set aside with its bytes as they were. A list with a UTF-8 or UTF-16
            // mark reads as before.
            string legacyList = Path.Combine(evidence, "projects-legacy-encoding.json");
            byte[] legacyBytes = [.. System.Text.Encoding.ASCII.GetBytes("{\"schemaVersion\":1,\"custom\":[\""),
                0xBA, 0xE3, 0xD0, 0xC7, 0xD1, 0xD0, 0xBE, 0xBF, .. System.Text.Encoding.ASCII.GetBytes("\"]}")];
            File.WriteAllBytes(legacyList, legacyBytes);
            Need(ProjectListStore.Read(legacyList) is null, "A project list that is not UTF-8 was read with replacement characters.");
            Need(ProjectListStore.Change(legacyList, ["Shown here"], "Project G", null)?.SequenceEqual(["Shown here", "Project G"]) == true &&
                Directory.GetFiles(evidence, "projects-legacy-encoding.json.unreadable-*") is [var legacyAside] &&
                File.ReadAllBytes(legacyAside).SequenceEqual(legacyBytes),
                "Changing a project list that is not UTF-8 did not keep its original bytes aside.");
            string markedList = Path.Combine(evidence, "projects-marked.json");
            foreach (var encoding in new System.Text.Encoding[] { new System.Text.UTF8Encoding(true), new System.Text.UnicodeEncoding(false, true), new System.Text.UnicodeEncoding(true, true) })
            {
                File.WriteAllBytes(markedList, [.. encoding.GetPreamble(), .. encoding.GetBytes("{\"schemaVersion\":1,\"custom\":[\"恒星研究\"]}")]);
                Need(ProjectListStore.Read(markedList)?.SequenceEqual(["恒星研究"]) == true, $"A project list saved as {encoding.WebName} with its mark was not read.");
            }
            report["Project"] = new { Presets = PresetProjects, FiledPreset = "NDR", CustomAddedAndRemoved = true, EarlierFreeTextKept = true,
                KeyboardAddAndDelete = true, FullListRefusedWithReason = true, CapacityFileBytes = capacityBytes, DamagedListSetAside = true,
                TwoWindowsKeepBothAdds = savedByB, LockWaitMs = lockWait, LockTimeoutMessage = lockedMessage, UndecodableListSetAsideAsIs = true };

            // ---- 3 and 4. Import: a taken name is numbered (手动导入02), and the import button is the black primary one. ----
            NavigateTo(3); view.WorkspaceTabs.SelectedIndex = 0; await RenderAsync();
            await WaitForAsync(() => view.ProviderBox.Text == UiText.T("手动导入"), "The import name does not start as 手动导入.");
            Need(ReferenceEquals(view.ImportButton.Style, FindResource("PrimaryButton")) &&
                view.ImportButton.Background is SolidColorBrush { Color: var importColor } && importColor == Color.FromRgb(0x14, 0x14, 0x13),
                "The import button is not drawn as the black primary button.");
            var cues = Enumerable.Range(0, 24).Select(index => index == 14
                ? new TranscriptSegment("long", 840, 1120, null, "unknown", string.Join("", Enumerable.Repeat("这是一条很长的字幕，用来检查点击屏幕下方只显示一部分的长字幕时，回听跳到的是它自己。", 4)), "approximate")
                : new TranscriptSegment("c" + index, index * 60L, index * 60L + 50, null, "unknown", $"第 {index + 1} 条字幕", "approximate")).ToArray();
            string first = WriteCues("first-import", cues);
            importFile = first; UpdateControls();
            view.ImportButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            var manual = TranscriptService.ListRevisions(directory).Single();
            Need(manual.Name == "手动导入" && view.RevisionBox.Items.Cast<RevisionRow>().Single().Name == "手动导入", "The first import is not named 手动导入.");
            view.WorkspaceTabs.SelectedIndex = 0; await RenderAsync();
            await WaitForAsync(() => view.ProviderBox.Text == "手动导入02", "After one import the name field does not show 手动导入02.");
            Save("m32-03-import-black-button.png");
            importFile = WriteCues("second-import", cues.Take(3).ToArray()); UpdateControls();
            view.ImportButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            Need(TranscriptService.ListRevisions(directory).Any(revision => revision.Name == "手动导入02"), "The second import is not named 手动导入02.");
            view.WorkspaceTabs.SelectedIndex = 0;
            await WaitForAsync(() => view.ProviderBox.Text == "手动导入03", "After two imports the name field does not show 手动导入03.");
            view.ProviderBox.Text = "手动导入"; // Typed by hand: still numbered when saved, never a second 手动导入.
            importFile = WriteCues("third-import", cues.Take(2).ToArray()); UpdateControls();
            view.ImportButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            var names = TranscriptService.ListRevisions(directory).Select(revision => revision.Name).Order(StringComparer.Ordinal).ToArray();
            Need(names.SequenceEqual(["手动导入", "手动导入02", "手动导入03"]), "Imports did not get unique numbered names: " + string.Join(", ", names));
            report["ImportNames"] = names;

            // ---- 6. Save writes into the selected subtitle; save as asks for a name and leaves the original as it was. ----
            view.WorkspaceTabs.SelectedIndex = 1;
            await LoadTranscriptVersionsAsync(manual.RevisionId); await RenderAsync();
            string originalFile = Path.Combine(directory, manual.OriginalFile.Replace('/', Path.DirectorySeparatorChar));
            string originalHash = CloseFixtureHash(originalFile);
            view.SegmentsBox.SelectedIndex = 0;
            Need(!view.SaveSubtitleButton.IsEnabled && view.SaveRevisionButton.IsEnabled, "Save must wait for an edit; save as is always available.");
            view.EditBox.Text = "第 1 条字幕（已改）";
            Need(view.SaveSubtitleButton.IsEnabled, "An edit did not enable save.");
            Save("m32-04-review-edited.png");
            view.SaveSubtitleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            var overwritten = TranscriptService.Load(directory, manual.RevisionId);
            Need(overwritten.Segments[0].Text == "第 1 条字幕（已改）" && overwritten.Name == "手动导入" && overwritten.ImportedAt == manual.ImportedAt &&
                TranscriptService.ListRevisions(directory).Count == 3 && CloseFixtureHash(originalFile) == originalHash &&
                visibleRevision?.RevisionId == manual.RevisionId && !view.SaveSubtitleButton.IsEnabled && CurrentTranscriptDraft?.HasChanges == false,
                "Save did not write into the same subtitle, or it created a version or touched the imported source.");
            // A list still showing the text from before the save (its re-reading cancelled) must neither throw nor lose
            // edits: they move onto the saved text when the list is read again, and can be saved.
            DisplayRevision(directory, manual);
            view.SegmentsBox.SelectedIndex = 2; view.EditBox.Text = "第 3 条字幕（旧列表上改）";
            DisplayRevision(directory, TranscriptService.Load(directory, manual.RevisionId));
            view.SegmentsBox.SelectedIndex = 2;
            Need(view.EditBox.Text == "第 3 条字幕（旧列表上改）" && CurrentTranscriptDraft?.ChangedSegmentCount == 1,
                "An edit made on the list from before the save was lost when the list was read again.");
            view.EditBox.Text = "第 3 条字幕（刷新后再改）";
            view.SaveSubtitleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            var resaved = TranscriptService.Load(directory, manual.RevisionId);
            Need(resaved.Segments[2].Text == "第 3 条字幕（刷新后再改）" && resaved.Segments[0].Text == "第 1 条字幕（已改）" && prompts.Count == 0,
                "Saving after the list was read again failed or dropped the earlier save.");
            IReadOnlyList<string>? offered = null;
            subtitleNamePromptForSmoke = listedNames => { offered = listedNames; return null; };
            view.SegmentsBox.SelectedIndex = 1; view.EditBox.Text = "第 2 条字幕（另存）";
            view.SaveRevisionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            Need(offered is { Count: 3 } && TranscriptService.ListRevisions(directory).Count == 3 && CurrentTranscriptDraft?.HasChanges == true,
                "Cancelling the name sheet saved something or lost the edit.");
            Need(SubtitleNameProblem("手动导入02", offered!) is not null && SubtitleNameProblem("", offered!) is not null &&
                SubtitleNameProblem("校订版", offered!) is null, "The subtitle name check accepts a taken or empty name.");
            subtitleNamePromptForSmoke = _ => "校订版";
            view.SaveRevisionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            var reviewed = TranscriptService.ListRevisions(directory).Single(revision => revision.Name == "校订版");
            Need(reviewed.ParentRevisionId == manual.RevisionId && reviewed.Segments[1].Text == "第 2 条字幕（另存）" &&
                reviewed.Segments[0].Text == "第 1 条字幕（已改）" && TranscriptService.Load(directory, manual.RevisionId).Segments[1].Text == "第 2 条字幕" &&
                visibleRevision?.RevisionId == reviewed.RevisionId && (view.RevisionBox.SelectedItem as RevisionRow)?.Name == "校订版",
                "Save as did not make a named copy with the edits, or it changed the original subtitle.");
            bool duplicateRefused = false;
            try { TranscriptService.CreateEditedRevision(directory, manual.RevisionId, manual.Segments, name: "校订版"); }
            catch (InvalidDataException ex) when (ex.Message.Contains("同名", StringComparison.Ordinal)) { duplicateRefused = true; }
            Need(duplicateRefused, "Saving under a taken name was not refused.");
            subtitleNamePromptForSmoke = null;
            await SaveDialogAsync("m32-05-save-as-sheet.png", AppDialog.PreviewPrompt(this, UiText.T("另存为新字幕"), UiText.T("字幕名称"), "", UiText.T("保存"), UiText.T("取消")));
            await SaveDialogAsync("m32-06-save-as-taken.png", AppDialog.PreviewPrompt(this, UiText.T("另存为新字幕"), UiText.T("字幕名称"), "手动导入02",
                UiText.T("保存"), UiText.T("取消"), UiText.T("已有同名字幕，请换一个名称。")));
            report["SaveAndSaveAs"] = new { OverwriteKeptIdentityAndSource = true, SaveAsNamed = reviewed.Name, CancelKeptEdits = true, TakenNameRefused = true };

            // ---- 5. Delete from the version pop-up, always after a question; a copy keeps working after its import is deleted. ----
            view.RevisionBox.IsDropDownOpen = true; await RenderAsync();
            var rows = RevisionContainers(view.RevisionBox);
            Need(rows.Count == 4 && rows.All(row => DeleteButton(row.Container)?.IsVisible == true), "Every subtitle row needs a visible delete button.");
            await SavePopupAsync("m32-07-subtitle-popup.png", view.RevisionBox);
            string? asked = null;
            subtitleDeletionConfirmationForSmoke = heading => { asked = heading; return false; };
            ClickDelete(rows.Single(row => row.Row.Name == "手动导入03").Container);
            await transcriptWork.WaitAsync(token);
            Need(asked == UiText.F($"删除字幕“{"手动导入03"}”？") && !view.RevisionBox.IsDropDownOpen && TranscriptService.ListRevisions(directory).Count == 4,
                "Delete did not ask first, or a declined question still deleted.");
            // Codex 107 #8: the Delete key on the highlighted subtitle asks the same question.
            asked = null;
            view.RevisionBox.IsDropDownOpen = true; await RenderAsync();
            Need(PressKey(RevisionContainers(view.RevisionBox).Single(row => row.Row.Name == "手动导入03").Container, Key.Delete) &&
                asked == UiText.F($"删除字幕“{"手动导入03"}”？") && TranscriptService.ListRevisions(directory).Count == 4,
                "The Delete key on a subtitle row does not ask before deleting.");
            await transcriptWork.WaitAsync(token);
            subtitleDeletionConfirmationForSmoke = _ => true;
            view.RevisionBox.IsDropDownOpen = true; await RenderAsync();
            ClickDelete(RevisionContainers(view.RevisionBox).Single(row => row.Row.Name == "手动导入03").Container);
            await transcriptWork.WaitAsync(token);
            Need(TranscriptService.ListRevisions(directory).Count == 3 && view.RevisionBox.Items.Count == 3 &&
                (view.RevisionBox.SelectedItem as RevisionRow)?.Name == "校订版", "Delete did not remove the subtitle or lost the selected one.");
            // The import that 校订版 was saved from: its source moves to a retained copy, and 校订版 still opens and exports.
            view.RevisionBox.IsDropDownOpen = true; await RenderAsync();
            ClickDelete(RevisionContainers(view.RevisionBox).Single(row => row.Row.Name == "手动导入").Container);
            await transcriptWork.WaitAsync(token);
            var copy = TranscriptService.Load(directory, reviewed.RevisionId);
            string exported = Path.Combine(evidence, "after-delete.srt");
            TranscriptSubtitleExporter.Export(directory, reviewed.RevisionId, exported);
            Need(!Directory.Exists(Path.Combine(directory, "transcripts", "original", manual.RevisionId)) &&
                copy.OriginalFile.StartsWith("transcripts/original/source-" + manual.RevisionId + "/", StringComparison.Ordinal) &&
                File.ReadAllText(exported).Contains("第 2 条字幕（另存）"), "Deleting an import broke the subtitles saved from it.");
            await SaveDialogAsync("m32-08-delete-question.png", AppDialog.Preview(this, UiText.F($"删除字幕“{"手动导入"}”？"),
                UiText.T("删除后无法恢复。"), UiText.T("删除"), UiText.T("取消"), destructive: true));
            report["Delete"] = new { AskedFirst = true, DeclinedKeepsAll = true, DependentStillOpens = true, DeleteKeyAsks = true };

            // ---- Codex 107 #6: two earlier unnamed revisions with the same name are told apart, in both lists and in the question. ----
            var imported02 = TranscriptService.ListRevisions(directory).Single(revision => revision.Name == "手动导入02");
            var twinA = TranscriptService.CreateRevision(directory, imported02.RevisionId,
                imported02.Segments.Select((cue, index) => index == 0 ? cue with { Text = "旧版修订甲" } : cue).ToArray());
            var twinB = TranscriptService.CreateRevision(directory, imported02.RevisionId,
                imported02.Segments.Select((cue, index) => index == 0 ? cue with { Text = "旧版修订乙" } : cue).ToArray());
            await LoadTranscriptVersionsAsync(reviewed.RevisionId); await RenderAsync();
            RevisionRow[] Twins(ComboBox box) => box.Items.Cast<RevisionRow>()
                .Where(row => row.Revision.RevisionId == twinA.RevisionId || row.Revision.RevisionId == twinB.RevisionId).ToArray();
            var twins = Twins(view.RevisionBox);
            Need(twins.Length == 2 && twins[0].Name == twins[1].Name && twins[0].Label != twins[1].Label &&
                twins.All(row => row.Ambiguous && row.Label.Contains(row.Revision.RevisionId[..8], StringComparison.Ordinal)) &&
                view.RevisionBox.Items.Cast<RevisionRow>().Except(twins).All(row => !row.Ambiguous) &&
                Twins(ReplayRevisionBox).Count(row => row.Ambiguous) == 2,
                "Same-named subtitles cannot be told apart: " + string.Join(" | ", view.RevisionBox.Items.Cast<RevisionRow>().Select(row => row.Label)));
            view.RevisionBox.IsDropDownOpen = true; await RenderAsync();
            await SavePopupAsync("m32-07b-same-name-popup.png", view.RevisionBox);
            var twinRowA = twins.Single(row => row.Revision.RevisionId == twinA.RevisionId);
            asked = null;
            subtitleDeletionConfirmationForSmoke = heading => { asked = heading; return true; };
            ClickDelete(RevisionContainers(view.RevisionBox).Single(row => row.Row.Revision.RevisionId == twinA.RevisionId).Container);
            await transcriptWork.WaitAsync(token);
            Need(asked == UiText.F($"删除字幕“{twinRowA.Name}”（{twinRowA.TimeLabel}）？") &&
                TranscriptService.ListRevisions(directory).All(revision => revision.RevisionId != twinA.RevisionId) &&
                view.RevisionBox.Items.Cast<RevisionRow>().Single(row => row.Revision.RevisionId == twinB.RevisionId) is { Ambiguous: false },
                "The delete question does not name the exact subtitle, or the remaining one keeps the long label: " + asked);
            report["SameNames"] = new { Labels = twins.Select(row => row.Label).ToArray(), Question = asked };

            // ---- Codex 108 #5: an earlier revision's name is translated, so after a language change it can read the same as a
            // subtitle the user named. Both lists mark the pair again at once and keep the version chosen in each. ----
            var namedLikeEnglish = TranscriptService.CreateEditedRevision(directory, imported02.RevisionId, imported02.Segments, name: "手动导入02 · Revision");
            await LoadTranscriptVersionsAsync(reviewed.RevisionId); await RenderAsync();
            RevisionRow[] Pair(ComboBox box) => box.Items.Cast<RevisionRow>()
                .Where(row => row.Revision.RevisionId == twinB.RevisionId || row.Revision.RevisionId == namedLikeEnglish.RevisionId).ToArray();
            ReplayRevisionBox.SelectedItem = Pair(ReplayRevisionBox).Single(row => row.Revision.RevisionId == twinB.RevisionId); await RenderAsync();
            Need(Pair(view.RevisionBox) is [var chineseA, var chineseB] && chineseA.Name != chineseB.Name && !chineseA.Ambiguous && !chineseB.Ambiguous,
                "In Chinese the earlier revision and the named subtitle should read differently.");
            var languageHeadings = new List<string>();
            var confirmBeforeLanguage = subtitleDeletionConfirmationForSmoke;
            RevisionRow[] englishPair;
            try
            {
                ChangeLanguage("en", persist: false); await RenderAsync();
                englishPair = Pair(view.RevisionBox);
                subtitleDeletionConfirmationForSmoke = heading => { languageHeadings.Add(heading); return false; };
                foreach (var pairRow in englishPair)
                {
                    view.RevisionBox.IsDropDownOpen = true; await RenderAsync();
                    ClickDelete(RevisionContainers(view.RevisionBox).Single(row => row.Row.Revision.RevisionId == pairRow.Revision.RevisionId).Container);
                }
                view.RevisionBox.IsDropDownOpen = true; await RenderAsync();
                await SavePopupAsync("m32-07c-same-name-after-language-change.png", view.RevisionBox);
                Need(englishPair is [var englishA, var englishB] && englishA.Name == englishB.Name && englishA.Ambiguous && englishB.Ambiguous &&
                    englishA.Label != englishB.Label && Pair(ReplayRevisionBox).All(row => row.Ambiguous) &&
                    languageHeadings.Count == 2 && languageHeadings.Distinct().Count() == 2 &&
                    (view.RevisionBox.SelectedItem as RevisionRow)?.Revision.RevisionId == reviewed.RevisionId &&
                    (ReplayRevisionBox.SelectedItem as RevisionRow)?.Revision.RevisionId == twinB.RevisionId,
                    "After switching to English the two subtitles that now read the same are not told apart, or a list lost its choice: " +
                    string.Join(" | ", Pair(view.RevisionBox).Select(row => row.Label)) + " / " + string.Join(" | ", languageHeadings));
            }
            finally
            {
                ChangeLanguage("zh-CN", persist: false); view.RevisionBox.IsDropDownOpen = false;
                subtitleDeletionConfirmationForSmoke = confirmBeforeLanguage;
            }
            await RenderAsync();
            Need(Pair(view.RevisionBox).All(row => !row.Ambiguous) && Pair(ReplayRevisionBox).All(row => !row.Ambiguous),
                "Back in Chinese the two subtitles still carry the long label.");
            TranscriptService.DeleteRevision(directory, namedLikeEnglish.RevisionId);
            await LoadTranscriptVersionsAsync(reviewed.RevisionId); await RenderAsync();
            report["LanguageSameNames"] = new { English = englishPair.Select(row => row.Label).ToArray(), Questions = languageHeadings };

            // ---- Codex 107 #3: once a deletion is written, "cancel" cannot bring the subtitle back; both lists drop it at once,
            // and a list that then fails to read again still shows the deletion as done. ----
            var cancelCheck = TranscriptService.Import(new(directory, Path.GetFileName(directory), 2000, WriteCues("cancel-check", cues.Take(2).ToArray()),
                "Synthetic", IsSynthetic: true, SubtitleName: "取消检查"), token);
            await LoadTranscriptVersionsAsync(cancelCheck.RevisionId); await RenderAsync();
            Need((view.RevisionBox.SelectedItem as RevisionRow)?.Revision.RevisionId == cancelCheck.RevisionId &&
                (ReplayRevisionBox.SelectedItem as RevisionRow)?.Revision.RevisionId == cancelCheck.RevisionId, "The check subtitle is not chosen in both lists.");
            bool cancelledAfterWrite = false;
            subtitleDeletedForSmoke = () => { CurrentTextCancellation()?.Cancel(); cancelledAfterWrite = true; };
            view.RevisionBox.IsDropDownOpen = true; await RenderAsync();
            ClickDelete(RevisionContainers(view.RevisionBox).Single(row => row.Row.Revision.RevisionId == cancelCheck.RevisionId).Container);
            await transcriptWork.WaitAsync(token);
            bool Listed(ComboBox box, string id) => box.Items.Cast<RevisionRow>().Any(row => row.Revision.RevisionId == id);
            Need(cancelledAfterWrite && TranscriptService.ListRevisions(directory).All(revision => revision.RevisionId != cancelCheck.RevisionId) &&
                !Listed(view.RevisionBox, cancelCheck.RevisionId) && !Listed(ReplayRevisionBox, cancelCheck.RevisionId) &&
                visibleRevision?.RevisionId != cancelCheck.RevisionId && view.StatusText.Text == UiText.T("字幕已删除。"),
                "After cancel the lists still show the deleted subtitle, or the status says it was cancelled: " + view.StatusText.Text);
            var failCheck = TranscriptService.Import(new(directory, Path.GetFileName(directory), 2000, WriteCues("refresh-check", cues.Take(2).ToArray()),
                "Synthetic", IsSynthetic: true, SubtitleName: "刷新检查"), token);
            await LoadTranscriptVersionsAsync(failCheck.RevisionId); await RenderAsync();
            string damagedRevision = Path.Combine(directory, "transcripts", "reviewed", Guid.NewGuid().ToString("N"));
            // Codex 108 #3: text that is not UTF-8 is one of the ways the list can fail to read; it is reported like any other.
            subtitleDeletedForSmoke = () => { Directory.CreateDirectory(damagedRevision); File.WriteAllBytes(Path.Combine(damagedRevision, "revision.json"), [(byte)'{', 0xFF]); };
            prompts.Clear();
            view.RevisionBox.IsDropDownOpen = true; await RenderAsync();
            ClickDelete(RevisionContainers(view.RevisionBox).Single(row => row.Row.Revision.RevisionId == failCheck.RevisionId).Container);
            await transcriptWork.WaitAsync(token);
            subtitleDeletedForSmoke = null;
            string failedRefreshStatus = view.StatusText.Text;
            string staleList = UiText.T("字幕列表未能重新读取：");
            // The review page has no status line: the notice there says the deletion is done and offers only the refresh button.
            Need(!Listed(view.RevisionBox, failCheck.RevisionId) && !Listed(ReplayRevisionBox, failCheck.RevisionId) &&
                failedRefreshStatus.StartsWith(UiText.T("字幕已删除。") + "\n" + staleList, StringComparison.Ordinal) &&
                prompts.Count == 1 && prompts[0] == failedRefreshStatus && prompts[0].Contains("UTF-8", StringComparison.Ordinal) &&
                prompts[0].EndsWith(UiText.T("可点字幕列表左边的刷新按钮再读一次。"), StringComparison.Ordinal) &&
                !prompts[0].Contains(UiText.T("文字任务未完成，可修正后重试："), StringComparison.Ordinal),
                "When the list cannot be read again, the deletion is not shown as done with the refresh button to use: " +
                failedRefreshStatus + " / " + string.Join(" | ", prompts));
            Directory.Delete(damagedRevision, recursive: true);
            prompts.Clear();
            report["DeleteThenCancel"] = new { ListsDroppedAtOnce = true, Status = UiText.T("字幕已删除。"), FailedRefreshNotice = failedRefreshStatus };

            // ---- Codex 107 #2: another window saves the same subtitle while this one holds unsaved edits. The stale save is
            // refused; after refreshing, a field only this window changed keeps its edit, one only the other changed keeps
            // the other's save, and a field both changed keeps this window's edit and is reported. ----
            NavigateTo(3); view.WorkspaceTabs.SelectedIndex = 1;
            await LoadTranscriptVersionsAsync(reviewed.RevisionId); await RenderAsync();
            view.SegmentsBox.SelectedIndex = 0; view.EditBox.Text = "第 1 条字幕（这里只改文字）";
            view.SegmentsBox.SelectedIndex = 1; view.EditBox.Text = "第 2 条字幕（这里改的）";
            var onDisk = TranscriptService.Load(directory, reviewed.RevisionId);
            var elsewhere = new TranscriptRevisionDraft(onDisk);
            TranscriptSegment cue0 = onDisk.Segments[0], cue1 = onDisk.Segments[1];
            elsewhere.Set(cue0, cue0.Text, TranscriptRevisionDraft.FormatTimestamp(cue0.StartMs), TranscriptRevisionDraft.FormatTimestamp(cue0.EndMs + 5));
            elsewhere.Set(cue1, "第 2 条字幕（另一个窗口改的）", TranscriptRevisionDraft.FormatTimestamp(cue1.StartMs), TranscriptRevisionDraft.FormatTimestamp(cue1.EndMs));
            await Task.Run(() => TranscriptService.OverwriteRevision(directory, onDisk, elsewhere.BuildSegments()), token);
            prompts.Clear();
            view.SaveSubtitleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            Need(prompts.Count == 1 && prompts[0].Contains("已在别处更新", StringComparison.Ordinal), "A save over a subtitle changed elsewhere was not refused.");
            prompts.Clear();
            view.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token); await RenderAsync();
            string conflictNotice = UiText.F($"有 {1} 条字幕在别处也改过同一处，已保留你的修改；可用“撤销修改”恢复为已保存的内容。");
            Need(prompts.SequenceEqual([conflictNotice]) && view.StatusText.Text == conflictNotice,
                "The refreshed draft did not report the one subtitle changed on both sides: " + string.Join(" | ", prompts) + " / " + view.StatusText.Text);
            view.SaveSubtitleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            var mergedOnDisk = TranscriptService.Load(directory, reviewed.RevisionId);
            Need(mergedOnDisk.Segments[0] is { Text: "第 1 条字幕（这里只改文字）" } first0 && first0.EndMs == cue0.EndMs + 5 &&
                mergedOnDisk.Segments[1].Text == "第 2 条字幕（这里改的）" && prompts.Count == 1,
                "Saving after the refresh reverted the other window's time or lost this window's text.");
            report["RefreshMerge"] = new { StaleSaveRefused = true, OtherWindowsTimeKept = mergedOnDisk.Segments[0].EndMs, ConflictReported = conflictNotice };

            // ---- 2. A click on a subtitle cut off at the bottom acts on that subtitle. Only then does the list scroll: just far
            // enough to show the subtitle's end, or, for one taller than the list, until its start is at the top. ----
            string huge = string.Concat(Enumerable.Repeat("这一条比整个字幕列表还高，点击后应从这句的开头显示在最上面。", 30));
            var tallCues = cues.Select((cue, index) => index == 20 ? cue with { SegmentId = "huge", Text = huge } : cue).ToArray();
            var longRevision = TranscriptService.Import(new(directory, Path.GetFileName(directory), 2000, WriteCues("long-cues", tallCues), "Synthetic",
                IsSynthetic: true, SubtitleName: "长字幕测试"), token);
            await LoadTranscriptVersionsAsync(longRevision.RevisionId);
            Height = MinHeight; await RenderAsync();
            var list = view.SegmentsBox;
            var scroller = Descendants(list).OfType<ScrollViewer>().First();
            double viewport = scroller.ActualHeight;
            bool byRows = scroller.CanContentScroll && VirtualizingPanel.GetScrollUnit(list) == ScrollUnit.Item;
            double unit = byRows ? 1 : 6;
            var longRow = list.Items.Cast<TranscriptRow>().Single(row => row.Segment.SegmentId == "long");
            var hugeRow = list.Items.Cast<TranscriptRow>().Single(row => row.Segment.SegmentId == "huge");
            Rect Bounds(TranscriptRow row)
            {
                list.UpdateLayout();
                var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(row);
                return item.TransformToAncestor(scroller).TransformBounds(new Rect(0, 0, item.ActualWidth, item.ActualHeight));
            }
            // Scroll until the subtitle's start shows near the bottom while its end is still hidden.
            async Task<ListBoxItem> ShowCutOffAsync(TranscriptRow row)
            {
                for (double offset = 0; offset <= scroller.ExtentHeight; offset += byRows ? 1 : 12)
                {
                    scroller.ScrollToVerticalOffset(offset); await RenderAsync();
                    if (list.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem candidate && candidate.IsVisible)
                    {
                        double top = candidate.TranslatePoint(new Point(), scroller).Y;
                        if (top > 0 && top + 24 < viewport && top + candidate.ActualHeight > viewport + 8) return candidate;
                    }
                }
                throw new InvalidDataException("Could not show the subtitle partly hidden at the bottom of the list.");
            }
            var longItem = await ShowCutOffAsync(longRow);
            double before = scroller.VerticalOffset;
            Point press = longItem.TranslatePoint(new Point(40, 8), list);
            // Synthetic mouse events carry the real cursor position; the click guard is told where this pointer is instead.
            Point pointer = press;
            RowClickGuard.PointerForSmoke = _ => pointer;
            Save("m32-09-long-cue-before-click.png");
            RaiseMouse(longItem, UIElement.PreviewMouseLeftButtonDownEvent);
            longItem.BringIntoView(); await RenderAsync(); // what focusing the pressed row asks for
            RaiseMouse(longItem, UIElement.MouseLeftButtonDownEvent); await RenderAsync();
            Need(scroller.VerticalOffset == before, "Pressing the long subtitle scrolled the list.");
            Need(RowAt(list, press) is { } underPointer && ReferenceEquals(underPointer.DataContext, longRow), "The pointer is no longer over the pressed subtitle.");
            RaiseMouse(RowAt(list, press)!, UIElement.PreviewMouseLeftButtonUpEvent);
            // The click acted on the long subtitle; afterwards its end shows, with the fewest rows scrolled away.
            Need(ReferenceEquals(visibleSegment, longRow) && (pendingTranscriptSeek?.Milliseconds == 840 ||
                playbackOpened && Math.Abs(player.Position.TotalMilliseconds - 840) < 60), "The click did not play from the long subtitle.");
            double revealedOffset = scroller.VerticalOffset;
            Rect shown = Bounds(longRow);
            Need(revealedOffset > before && shown.Top >= -0.5 && shown.Bottom <= viewport + 0.5, "After the click the long subtitle's end is still hidden.");
            scroller.ScrollToVerticalOffset(revealedOffset - unit);
            bool minimal = Bounds(longRow).Bottom > viewport + 0.5;
            scroller.ScrollToVerticalOffset(revealedOffset); list.UpdateLayout();
            Need(minimal, "The list scrolled further than needed to show the long subtitle's end.");
            Save("m32-10-long-cue-after-click.png");
            // A double click: its second click lands where the list moved to, and still means the long subtitle.
            var slid = RowAt(list, press)!;
            int selectionChanges = 0;
            SelectionChangedEventHandler countChanges = (_, _) => selectionChanges++;
            list.SelectionChanged += countChanges;
            if (!RaiseMouse(slid, UIElement.PreviewMouseLeftButtonDownEvent)) RaiseMouse(slid, UIElement.MouseLeftButtonDownEvent);
            RaiseMouse(slid, UIElement.PreviewMouseLeftButtonUpEvent);
            list.SelectionChanged -= countChanges;
            Need(ReferenceEquals(visibleSegment, longRow) && ReferenceEquals(list.SelectedItem, longRow) && selectionChanges == 0,
                "The second click of a double click acted on the subtitle that slid under the pointer.");
            // If the subtitle grows right after the click (its text turns bold when it starts playing), its end stays shown.
            longItem = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(longRow);
            longItem.MinHeight = longItem.ActualHeight + 80; list.UpdateLayout();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, token);
            Need(Bounds(longRow).Bottom <= viewport + 0.5, "The subtitle grew after the click and its end was hidden again.");
            longItem.MinHeight = 0; await RenderAsync();
            // Without the guard, focusing the pressed row scrolls the list while the button is still down; with whole-row
            // scrolling that is what moved a later subtitle under the pointer.
            ResetTranscriptPlayback(); scroller.ScrollToVerticalOffset(before); await RenderAsync();
            longItem = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(longRow);
            longItem.BringIntoView(); await RenderAsync();
            var shifted = RowAt(list, press)?.DataContext as TranscriptRow;
            Need(scroller.VerticalOffset > before && shifted is not null && (!byRows || !ReferenceEquals(shifted, longRow)),
                "The fixture did not reproduce the scroll that a press used to cause.");
            // Even if the list does move between press and release, the release acts on the pressed row.
            list.SelectedIndex = 0; scroller.ScrollToVerticalOffset(before); await RenderAsync();
            Need(!ReferenceEquals(visibleSegment, longRow), "The release check did not start from another subtitle.");
            longItem = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(longRow);
            RaiseMouse(longItem, UIElement.PreviewMouseLeftButtonDownEvent); RaiseMouse(longItem, UIElement.MouseLeftButtonDownEvent);
            // Move the list back until the row above the long subtitle is under the pointer.
            ListBoxItem? moved = null;
            for (int step = 1; step <= 12 && moved is null; step++)
            {
                scroller.ScrollToVerticalOffset(Math.Max(0, before - step * unit)); await RenderAsync();
                if (RowAt(list, press) is { } row && !ReferenceEquals(row.DataContext, longRow)) moved = row;
            }
            Need(moved is not null, "The list did not move for the release check.");
            RaiseMouse(moved!, UIElement.PreviewMouseLeftButtonUpEvent); await RenderAsync();
            Need(ReferenceEquals(visibleSegment, longRow), "A release over another row did not act on the pressed long subtitle.");
            ResetTranscriptPlayback();
            // A subtitle taller than the whole list: after the click its start is at the top.
            var hugeItem = await ShowCutOffAsync(hugeRow);
            Need(hugeItem.ActualHeight > viewport, "The tall fixture subtitle is not taller than the list.");
            Point hugePress = hugeItem.TranslatePoint(new Point(40, 8), list);
            pointer = hugePress;
            RaiseMouse(hugeItem, UIElement.PreviewMouseLeftButtonDownEvent); RaiseMouse(hugeItem, UIElement.MouseLeftButtonDownEvent);
            RaiseMouse(RowAt(list, hugePress)!, UIElement.PreviewMouseLeftButtonUpEvent); await RenderAsync();
            Rect hugeShown = Bounds(hugeRow);
            Need(ReferenceEquals(visibleSegment, hugeRow) && Math.Abs(hugeShown.Top) <= 0.5 &&
                (!byRows || scroller.VerticalOffset == list.Items.IndexOf(hugeRow)),
                $"A subtitle taller than the list does not start at the top after the click: selected {visibleSegment?.Segment.SegmentId}, " +
                $"top {hugeShown.Top:F1}, height {hugeShown.Height:F1}, viewport {viewport:F1}, offset {scroller.VerticalOffset}, index {list.Items.IndexOf(hugeRow)}, " +
                $"extent {scroller.ExtentHeight}, viewport rows {scroller.ViewportHeight}.");
            Save("m32-10b-tall-cue-after-click.png");
            ResetTranscriptPlayback();
            // Codex 107 #9: two subtitles already fully shown. A quick second click just across their boundary, within the
            // double-click time and distance, acts on the second one: only a row that the first click's own scroll moved
            // under the pointer is taken as the same click.
            scroller.ScrollToVerticalOffset(0); await RenderAsync();
            TranscriptRow upperRow = (TranscriptRow)list.Items[1], lowerRow = (TranscriptRow)list.Items[2];
            Need(Bounds(upperRow).Top >= 0 && Bounds(lowerRow).Bottom <= viewport, "The two neighbouring subtitles are not fully shown.");
            var upperItem = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(upperRow);
            var lowerItem = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(lowerRow);
            // Half a pixel inside each row, either side of the 2-pixel gap between rows: within the double-click distance.
            Point upperEdge = upperItem.TranslatePoint(new Point(40, upperItem.ActualHeight - 0.5), list);
            Point lowerEdge = lowerItem.TranslatePoint(new Point(40, 0.5), list);
            Need((lowerEdge - upperEdge).Length <= Math.Max(SystemParameters.MinimumVerticalDragDistance, 4),
                $"The two quick clicks are {(lowerEdge - upperEdge).Length:F1} pixels apart, too far for a double click.");
            pointer = upperEdge;
            Need(ReferenceEquals(RowAt(list, pointer), upperItem), "The first quick click is not over the upper subtitle.");
            double quickOffset = scroller.VerticalOffset;
            if (!RaiseMouse(upperItem, UIElement.PreviewMouseLeftButtonDownEvent)) RaiseMouse(upperItem, UIElement.MouseLeftButtonDownEvent);
            RaiseMouse(upperItem, UIElement.PreviewMouseLeftButtonUpEvent);
            Need(ReferenceEquals(visibleSegment, upperRow) && scroller.VerticalOffset == quickOffset, "The first quick click did not act on the upper subtitle in place.");
            pointer = lowerEdge;
            Need(ReferenceEquals(RowAt(list, pointer), lowerItem), "The second quick click is not over the lower subtitle.");
            if (!RaiseMouse(lowerItem, UIElement.PreviewMouseLeftButtonDownEvent)) RaiseMouse(lowerItem, UIElement.MouseLeftButtonDownEvent);
            RaiseMouse(lowerItem, UIElement.PreviewMouseLeftButtonUpEvent);
            Need(ReferenceEquals(visibleSegment, lowerRow) && ReferenceEquals(list.SelectedItem, lowerRow),
                "A quick click on the next subtitle, already fully shown, acted on the previous one.");
            ResetTranscriptPlayback();
            RowClickGuard.PointerForSmoke = null;
            report["LongSubtitleClick"] = new
            {
                ScrollDuringPressWouldShowCue = shifted!.Segment.SegmentId, ClickedCue = "long", ListOffsetDuringPress = before,
                OffsetAfterClick = revealedOffset, OneRowLessHidesEnd = minimal, DoubleClickKeptCue = true, GrowthKeptEndShown = true,
                TallerThanListStartsAtTop = true, ScrollUnit = byRows ? "row" : "pixel", QuickClickOnShownNeighbourActsOnIt = true
            };
            Height = 720;

            // ---- Codex 107 #5: the import name belongs to the meeting shown. Switching meetings resets it at once (before the
            // new meeting's names are read), an immediate import is numbered by the store, and a name typed for the new
            // meeting is not replaced when its names arrive. ----
            string second = Path.Combine(RecordingsRoot, "m32-second-meeting");
            WriteCloseFixture(second);
            await Task.Run(() => M2ExportService.RenderMeeting(second, encoder: null), token);
            await Task.Run(() => TranscriptService.Import(new(second, Path.GetFileName(second), 2000, WriteCues("other-meeting-existing", cues.Take(2).ToArray(), second),
                IsSynthetic: true)), token);
            NavigateTo(3); view.WorkspaceTabs.SelectedIndex = 0; await RenderAsync();
            view.ProviderBox.Text = "A-only working title";
            SelectMeeting(second);
            string afterSwitch = view.ProviderBox.Text;
            importFile = WriteCues("other-meeting-import", cues.Take(2).ToArray(), second); UpdateControls();
            Need(afterSwitch == UiText.T("手动导入") && view.ImportButton.IsEnabled,
                "Switching meetings kept the previous meeting's subtitle name, or import was not available: " + afterSwitch);
            view.ImportButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            var secondNames = TranscriptService.ListNames(second).Order(StringComparer.Ordinal).ToArray();
            Need(secondNames.SequenceEqual(["手动导入", "手动导入02"]),
                "An import right after switching meetings did not get this meeting's numbered name: " + string.Join(", ", secondNames));
            SelectMeeting(directory);
            view.ProviderBox.Text = "本场新名称";
            await Task.Delay(600, token); await RenderAsync();
            Need(view.ProviderBox.Text == "本场新名称", "A name typed right after switching meetings was replaced by the suggestion.");
            await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
            report["MeetingSwitch"] = new { NameAfterSwitch = afterSwitch, ImportedNames = secondNames, TypedNameKept = true };

            // ---- Codex 108 #4: an import that finishes after the user moved to another meeting and typed a name there, or typed
            // the next name in the same meeting, leaves that name alone when the lists are read again. The import waits for
            // the meeting's write lock, held here as another window would hold it. ----
            string secondLock = Path.Combine(second, "transcripts", ".write-lock");
            async Task ImportWhileLockedAsync(string file, Action whileWaiting)
            {
                // A meeting switch on the review page starts reading its list; the import button waits for that, as here.
                await transcriptWork.WaitAsync(token);
                importFile = file; UpdateControls();
                Need(!transcriptBusy && view.ImportButton.IsEnabled, "The import could not be started for the in-flight check.");
                var lockHolder = new FileStream(secondLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                try
                {
                    view.ImportButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(300, token);
                    Need(transcriptBusy && !transcriptWork.IsCompleted, "The import did not wait for the meeting's write lock.");
                    whileWaiting();
                }
                finally { lockHolder.Dispose(); }
                await transcriptWork.WaitAsync(token); await RenderAsync();
            }
            SelectMeeting(second); await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
            NavigateTo(3); view.WorkspaceTabs.SelectedIndex = 0; await RenderAsync();
            await ImportWhileLockedAsync(WriteCues("in-flight-other-meeting", cues.Take(2).ToArray(), second), () =>
            {
                SelectMeeting(directory);
                view.ProviderBox.Text = "给本场输入的名称";
            });
            // Codex 109 #2: the meeting shown says nothing about the import that finished in the meeting left.
            string statusAfterOtherImport = view.StatusText.Text;
            Need(!statusAfterOtherImport.Contains("已导入“", StringComparison.Ordinal),
                "An import that finished in another meeting reported itself in the meeting shown: " + statusAfterOtherImport);
            await LoadTranscriptVersionsAsync(); await RenderAsync();
            string typedElsewhere = view.ProviderBox.Text;
            Need(typedElsewhere == "给本场输入的名称" && TranscriptService.ListNames(second).Count == 3,
                "An import that finished in another meeting replaced the name typed for this one: " + typedElsewhere);
            await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
            SelectMeeting(second); await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
            view.WorkspaceTabs.SelectedIndex = 0; await RenderAsync();
            await ImportWhileLockedAsync(WriteCues("in-flight-same-meeting", cues.Take(2).ToArray(), second),
                () => view.ProviderBox.Text = "下一次导入的名称");
            view.WorkspaceTabs.SelectedIndex = 0; await RenderAsync();
            string typedDuringImport = view.ProviderBox.Text;
            Need(typedDuringImport == "下一次导入的名称" && TranscriptService.ListNames(second).Count == 4,
                "A name typed while the import was saving was replaced afterwards: " + typedDuringImport);
            report["ImportNameDuringImport"] = new { OtherMeetingKept = typedElsewhere, SameMeetingKept = typedDuringImport };

            // ---- Codex 108 #3: the import is written, but the list cannot be read again (another subtitle's file is held by
            // another program). The import is reported as done with the refresh button as the one thing to do, on the review
            // page where it lands; nothing asks to import again. ----
            var heldSubtitle = TranscriptService.ListRevisions(second).First(revision => revision.ParentRevisionId is null);
            string heldFile = Path.Combine(second, "transcripts", "original", heldSubtitle.RevisionId, "revision.json");
            int countBeforeImport = TranscriptService.ListRevisions(second).Count;
            await transcriptWork.WaitAsync(token);
            view.ProviderBox.Text = "刷新失败的导入";
            importFile = WriteCues("import-refresh-fails", cues.Take(2).ToArray(), second); UpdateControls();
            Need(!transcriptBusy && view.ImportButton.IsEnabled, "The import could not be started for the refresh check.");
            prompts.Clear();
            using (new FileStream(heldFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                view.ImportButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            }
            await RenderAsync();
            var afterImport = TranscriptService.ListRevisions(second);
            string importNotice = prompts.FirstOrDefault() ?? "";
            Need(afterImport.Count == countBeforeImport + 1 && afterImport.Count(revision => revision.Name == "刷新失败的导入") == 1 &&
                view.WorkspaceTabs.SelectedIndex == 1 && prompts.Count == 1 &&
                importNotice.StartsWith(UiText.F($"已导入“{"刷新失败的导入"}”，共 {2} 段；原稿已保留。\n").TrimEnd(), StringComparison.Ordinal) &&
                importNotice.Contains("\n" + staleList, StringComparison.Ordinal) &&
                importNotice.EndsWith(UiText.T("可点字幕列表左边的刷新按钮再读一次。"), StringComparison.Ordinal) &&
                !importNotice.Contains(UiText.T("文字任务未完成，可修正后重试："), StringComparison.Ordinal) && view.StatusText.Text == importNotice,
                "An import whose list could not be read again was not reported as done with the refresh button: " + string.Join(" | ", prompts));
            prompts.Clear();
            view.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token); await RenderAsync();
            Need(prompts.Count == 0 && view.RevisionBox.Items.Cast<RevisionRow>().Any(row => row.Name == "刷新失败的导入"),
                "The refresh button did not show the import once the list could be read.");
            // Save as, while another subtitle's file is not text at all: the copy is saved and reported as saved.
            string undecodable = Path.Combine(second, "transcripts", "reviewed", Guid.NewGuid().ToString("N"));
            view.SegmentsBox.SelectedIndex = 0;
            subtitleNamePromptForSmoke = _ => "解码检查副本";
            Directory.CreateDirectory(undecodable); File.WriteAllBytes(Path.Combine(undecodable, "revision.json"), [(byte)'{', 0xFF]);
            try { view.SaveRevisionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token); }
            finally { Directory.Delete(undecodable, recursive: true); subtitleNamePromptForSmoke = null; }
            string saveAsNotice = prompts.FirstOrDefault() ?? "";
            Need(TranscriptService.ListRevisions(second).Count(revision => revision.Name == "解码检查副本") == 1 && prompts.Count == 1 &&
                saveAsNotice.StartsWith(UiText.F($"已另存为“{"解码检查副本"}”；原字幕保持不变。") + "\n" + staleList, StringComparison.Ordinal) &&
                saveAsNotice.Contains("UTF-8", StringComparison.Ordinal), "A save as whose list could not be read again was not reported as saved: " + saveAsNotice);
            prompts.Clear();
            view.RefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token); await RenderAsync();
            report["ChangeDoneListUnread"] = new { ImportNotice = importNotice, SaveAsNotice = saveAsNotice, ImportsOnDisk = 1 };

            // ---- Codex 109 #2: an import is written and, while its list is being read again, the user moves to another meeting;
            // then that read fails. Neither the import nor the failed read shows in the meeting now shown, on its status line
            // or as a notice; both are in the log of the meeting the import belongs to. ----
            await transcriptWork.WaitAsync(token);
            view.WorkspaceTabs.SelectedIndex = 0; await RenderAsync();
            await transcriptWork.WaitAsync(token);
            view.ProviderBox.Text = "切走后完成的导入";
            importFile = WriteCues("import-then-leave", cues.Take(2).ToArray(), second); UpdateControls();
            Need(!transcriptBusy && view.ImportButton.IsEnabled, "The import could not be started for the meeting-change check.");
            int UnreadListLogged() => ProjectEcho.Core.Diagnostics.MeetingLogStore.Read(second).Entries
                .Count(entry => entry.Message.Contains("修改已完成，但字幕列表未能重新读取", StringComparison.Ordinal));
            int unreadLoggedBefore = UnreadListLogged();
            prompts.Clear();
            bool left = false;
            SelectionChangedEventHandler leave = (_, e) =>
            {
                if (left || !ReferenceEquals(e.OriginalSource, view.WorkspaceTabs) || view.WorkspaceTabs.SelectedIndex != 1) return;
                left = true;
                // As a click on another meeting would, once the import is written and its list is being read again.
                Dispatcher.InvokeAsync(() => SelectMeeting(directory), DispatcherPriority.Send);
            };
            view.WorkspaceTabs.SelectionChanged += leave;
            try
            {
                using var held = new FileStream(heldFile, FileMode.Open, FileAccess.Read, FileShare.None);
                view.ImportButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await transcriptWork.WaitAsync(token);
            }
            finally { view.WorkspaceTabs.SelectionChanged -= leave; }
            await RenderAsync();
            string statusAfterLeaving = view.StatusText.Text;
            Need(left && string.Equals(selectedMeetingDirectory, directory, StringComparison.OrdinalIgnoreCase) && prompts.Count == 0 &&
                !statusAfterLeaving.Contains("切走后完成的导入", StringComparison.Ordinal) &&
                TranscriptService.ListNames(second).Contains("切走后完成的导入") && !TranscriptService.ListNames(directory).Contains("切走后完成的导入") &&
                UnreadListLogged() == unreadLoggedBefore + 1,
                "An import that finished after the user moved to another meeting showed there, or its failed list read was not logged: " +
                statusAfterLeaving + " / " + string.Join(" | ", prompts));
            await transcriptWork.WaitAsync(token); await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
            report["OtherMeetingOutcome"] = new { StatusAfterImportElsewhere = statusAfterOtherImport, StatusAfterReadFailedElsewhere = statusAfterLeaving, Notices = 0 };
            SelectMeeting(directory); await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);

            // ---- Codex 109 #3 and #5: the project list as other windows leave it. Adding judges room on the list as saved now;
            // a list another window holds is waited for in the background while this window keeps answering, and one that
            // cannot be saved is said in a notice with nothing chosen. A project is chosen only for the meeting it was added
            // for. Removing waits the same way. ----
            NavigateTo(1); await RenderAsync();
            string windowList = Path.Combine(evidence, "projects-window.json"), windowLock = windowList + ".lock";
            var projectNotices = new List<string>();
            projectsPathForSmoke = windowList; projectNoticeForSmoke = projectNotices.Add;
            // Another window removed one of 200; this window still shows all 200.
            var listedHere = Enumerable.Range(1, MaximumCustomProjects).Select(index => $"窗口项目{index:000}").ToArray();
            ProjectListStore.Write(windowList, listedHere[1..]);
            customProjects.Clear(); customProjects.AddRange(listedHere); SetFiledProject("NDR");
            int sheets = 0;
            projectNamePromptForSmoke = () => { sheets++; return "腾出名额后添加"; };
            AddProject_Click(this, new RoutedEventArgs()); await projectListWork.WaitAsync(token);
            string[] expectedAfterFreed = [.. listedHere[1..], "腾出名额后添加"];
            Need(sheets == 1 && projectNotices.Count == 0 && FiledProject == "腾出名额后添加" && customProjects.SequenceEqual(expectedAfterFreed) &&
                ProjectListStore.Read(windowList)?.SequenceEqual(expectedAfterFreed) == true,
                "A place another window freed in the project list could not be used: " + string.Join(" | ", projectNotices));
            // Held by another window past the time limit: this window keeps answering; then a notice says why, nothing is chosen.
            ProjectListStore.Write(windowList, ["共享项目"]);
            SetFiledProject("NDR");
            string busy = UiText.T("另一个窗口正在修改项目列表，请稍后再试。");
            long clickMs, inputWaitMs; bool waitedInBackground;
            ProjectListStore.LockTimeout = TimeSpan.FromMilliseconds(800);
            using (new FileStream(windowLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                bool named = false;
                projectNamePromptForSmoke = () => { named = true; return "等锁时添加"; };
                var clock = System.Diagnostics.Stopwatch.StartNew();
                AddProject_Click(this, new RoutedEventArgs());
                clickMs = clock.ElapsedMilliseconds;
                await WaitForAsync(() => named, "The project name was not asked for while another window held the list.");
                await Task.Delay(150, token);
                long posted = clock.ElapsedMilliseconds;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input, token);
                inputWaitMs = clock.ElapsedMilliseconds - posted;
                waitedInBackground = !projectListWork.IsCompleted;
                await projectListWork.WaitAsync(token);
            }
            Need(clickMs < 300 && inputWaitMs < 300 && waitedInBackground && projectNotices.SequenceEqual([busy]) && FiledProject == "NDR" &&
                !customProjects.Contains("等锁时添加") && ProjectListStore.Read(windowList)?.SequenceEqual(["共享项目"]) == true,
                $"Adding a project while another window held the list stalled this window (click {clickMs} ms, input {inputWaitMs} ms), " +
                "chose the project anyway or did not say why: " + string.Join(" | ", projectNotices));
            // Saved only after the user moved to another meeting: that meeting keeps its project and is offered the new one;
            // the meeting it was added for is not changed behind the user's back.
            ProjectListStore.LockTimeout = TimeSpan.FromSeconds(5);
            string secondProject;
            var listHolder = new FileStream(windowLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                bool named = false;
                projectNamePromptForSmoke = () => { named = true; return "切换会议时添加"; };
                AddProject_Click(this, new RoutedEventArgs());
                await WaitForAsync(() => named, "The project name was not asked for before the meeting change.");
                SelectMeeting(second);
                secondProject = FiledProject;
                Need(!projectListWork.IsCompleted, "The project was saved before the meeting change, so the check proves nothing.");
            }
            finally { listHolder.Dispose(); }
            await projectListWork.WaitAsync(token);
            Need(FiledProject == secondProject && customProjects.Contains("切换会议时添加") &&
                FiledProjectBox.Items.Cast<ProjectChoice>().Any(choice => choice is { Name: "切换会议时添加", IsCustom: true }),
                "A project saved after moving to another meeting was chosen there, or is not offered: " + FiledProject);
            await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
            SelectMeeting(directory); await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
            Need(FiledProject == "NDR", "A project saved after leaving its meeting was chosen for that meeting: " + FiledProject);
            // A removal waits the same way; one that cannot be saved keeps the project and says why, and goes through later.
            projectNotices.Clear();
            ProjectListStore.LockTimeout = TimeSpan.FromMilliseconds(300);
            try
            {
                using (new FileStream(windowLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    await (projectListWork = RemoveCustomProjectAsync("切换会议时添加"));
            }
            finally { ProjectListStore.LockTimeout = TimeSpan.FromSeconds(5); }
            Need(projectNotices.SequenceEqual([busy]) && customProjects.Contains("切换会议时添加") &&
                ProjectListStore.Read(windowList)?.Contains("切换会议时添加") == true, "A removal that could not be saved removed the project or did not say why.");
            await (projectListWork = RemoveCustomProjectAsync("切换会议时添加"));
            Need(!customProjects.Contains("切换会议时添加") && ProjectListStore.Read(windowList)?.SequenceEqual(["共享项目"]) == true,
                "The removal did not go through once the other window let go of the list.");
            await SaveDialogAsync("m32-14-project-list-busy.png", AppDialog.Preview(this, busy, null, UiText.T("好"), null, destructive: false));

            // ---- Codex 110: an add stays with the meeting it was begun in; a change made just before closing is saved before
            // the window goes; a meeting's information waits for the project confirmed for it. ----
            // #1: "add" clicked here while a removal holds the list, then the user moves to another meeting before the name
            // sheet could open. No sheet opens there and that meeting keeps its project, also once saved; the removal goes through.
            ProjectListStore.Write(windowList, ["共享项目", "等待删除的项目"]);
            customProjects.Clear(); customProjects.AddRange(["共享项目", "等待删除的项目"]); SetFiledProject(FiledProject);
            string? sheetOpenedIn = null;
            projectNamePromptForSmoke = () => { sheetOpenedIn = selectedMeetingDirectory; return "切会前点的添加"; };
            Task removalAhead, addBehind; string otherProject;
            var raceHolder = new FileStream(windowLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                FiledProjectBox.IsDropDownOpen = true; await RenderAsync();
                ClickDelete(ProjectContainers().Single(pair => pair.Choice.Name == "等待删除的项目").Container);
                removalAhead = projectListWork;
                AddProject_Click(this, new RoutedEventArgs());
                addBehind = projectListWork;
                Need(!removalAhead.IsCompleted && !addBehind.IsCompleted && !ReferenceEquals(removalAhead, addBehind) && sheetOpenedIn is null,
                    "The add did not wait behind the removal, so the meeting change proves nothing.");
                SelectMeeting(second);
                otherProject = FiledProject;
            }
            finally { raceHolder.Dispose(); }
            await Task.WhenAll(removalAhead, addBehind).WaitAsync(TimeSpan.FromSeconds(8), token);
            await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
            Need(sheetOpenedIn is null && FiledProject == otherProject && !customProjects.Contains("切会前点的添加") &&
                ProjectListStore.Read(windowList)?.SequenceEqual(["共享项目"]) == true && FileMeetingButton.IsEnabled,
                $"An add begun in another meeting asked for a name here ({sheetOpenedIn}) or chose a project here ({FiledProject}), " +
                "or the removal ahead of it did not go through.");
            FileMeeting_Click(this, new RoutedEventArgs()); await startupLibraryWork.WaitAsync(token);
            Need(ReadFiling(second).Project == otherProject, "Saving this meeting filed a project begun in another one: " + ReadFiling(second).Project);
            SelectMeeting(directory); await savedMixWork.WaitAsync(token); await replayLoadWork.WaitAsync(token);
            Need(FiledProject == "NDR" && ReadFiling(directory).Project == "NDR", "The meeting the dropped add began in changed its project: " + FiledProject);
            // #3: a project confirmed for this meeting while another window holds the list, with the title edited. Until the
            // project is saved, the meeting's information cannot be saved with the project it replaces; then both are saved.
            string filingFile = Path.Combine(directory, "filing.json"), filedBefore = File.ReadAllText(filingFile), titleBefore = FiledTitleBox.Text;
            FiledTitleBox.Text = "同场改名并添加项目";
            bool confirmedHere = false, saveOfferedWhilePending;
            projectNamePromptForSmoke = () => { confirmedHere = true; return "同场确认的项目"; };
            using (new FileStream(windowLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                AddProject_Click(this, new RoutedEventArgs());
                await WaitForAsync(() => confirmedHere, "The project name was not asked for.");
                saveOfferedWhilePending = FileMeetingButton.IsEnabled;
                FileMeeting_Click(this, new RoutedEventArgs());
                Need(!projectListWork.IsCompleted && FiledProject == "NDR" && File.ReadAllText(filingFile) == filedBefore,
                    "The meeting's information was saved with the project being replaced while the new one was still being saved.");
            }
            await projectListWork.WaitAsync(token);
            Need(!saveOfferedWhilePending && FiledProject == "同场确认的项目" && FileMeetingButton.IsEnabled,
                "Saving the meeting's information stayed available while its confirmed project was being saved, or not afterwards.");
            FileMeeting_Click(this, new RoutedEventArgs()); await startupLibraryWork.WaitAsync(token);
            Need(ReadFiling(directory) is { Title: "同场改名并添加项目", Project: "同场确认的项目" },
                "The edited title and the confirmed project were not saved together.");
            FiledTitleBox.Text = titleBefore; SetFiledProject("NDR");
            FileMeeting_Click(this, new RoutedEventArgs()); await startupLibraryWork.WaitAsync(token);
            // #2: a second window is closed right after a project is confirmed there, while another window holds the list,
            // with a removal queued behind it. It stays open until both are saved and takes no new change meanwhile.
            string closeList = Path.Combine(evidence, "projects-close.json");
            ProjectListStore.Write(closeList, ["保留的项目", "关窗前删除的项目"]);
            var closingWindow = new MainWindow(enumerateSourcesOnLoad: false) { dataRoot = dataRoot };
            var closeNotices = new List<string>();
            var windowGone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool closingNamed = false, goneEarly, changesTakenWhileClosing;
            closingWindow.projectsPathForSmoke = closeList; closingWindow.projectNoticeForSmoke = closeNotices.Add;
            closingWindow.projectNamePromptForSmoke = () => { closingNamed = true; return "关窗前确认的项目"; };
            closingWindow.customProjects.AddRange(["保留的项目", "关窗前删除的项目"]);
            closingWindow.Closed += (_, _) => windowGone.TrySetResult();
            closingWindow.Show(); closingWindow.NavigateTo(1); closingWindow.SetFiledProject(SessionDefaults.DefaultProject);
            using (new FileStream(closeList + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                closingWindow.AddProject_Click(closingWindow, new RoutedEventArgs());
                await WaitForAsync(() => closingNamed, "The closing window did not ask for the project name.");
                var confirmedAdd = closingWindow.projectListWork;
                _ = closingWindow.TrackProjectChange(closingWindow.RemoveCustomProjectAsync("关窗前删除的项目"));
                closingWindow.Close();
                changesTakenWhileClosing = closingWindow.FiledProjectBox.IsEnabled;
                await Task.Delay(300, token);
                goneEarly = windowGone.Task.IsCompleted || !closingWindow.IsVisible;
                Need(!confirmedAdd.IsCompleted, "The project was saved before the window was closed, so the check proves nothing.");
            }
            await windowGone.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            Activate();
            var savedOnClose = ProjectListStore.Read(closeList) ?? [];
            Need(!goneEarly && !changesTakenWhileClosing && closeNotices.Count == 0 && savedOnClose.SequenceEqual(["保留的项目", "关窗前确认的项目"]),
                "Closing right after a project change did not wait for it to be saved, or took another change: " + string.Join(", ", savedOnClose) +
                " | " + string.Join(" | ", closeNotices));
            // Codex 111: delete pressed again on a row (and the Delete key) while its removal still waits for the list joins
            // that removal, so closing would wait once and one notice says why; after it failed, a new press tries again.
            ProjectListStore.Write(windowList, ["共享项目", "连点删除的项目"]);
            customProjects.Clear(); customProjects.AddRange(["共享项目", "连点删除的项目"]); SetFiledProject("NDR");
            projectNotices.Clear();
            int removalsWaiting;
            ProjectListStore.LockTimeout = TimeSpan.FromMilliseconds(400);
            try
            {
                using (new FileStream(windowLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    FiledProjectBox.IsDropDownOpen = true; await RenderAsync();
                    var repeatedRow = ProjectContainers().Single(pair => pair.Choice.Name == "连点删除的项目").Container;
                    ClickDelete(repeatedRow);
                    var firstRemoval = projectListWork;
                    await Task.Delay(100, token);
                    ClickDelete(repeatedRow);
                    PressKey(repeatedRow, Key.Delete);
                    removalsWaiting = projectListChanges.Count(work => !work.IsCompleted);
                    Need(!firstRemoval.IsCompleted && ReferenceEquals(projectListWork, firstRemoval) && removalsWaiting == 1,
                        $"Pressing delete again on a row whose removal still waits queued another removal ({removalsWaiting} waiting).");
                    await firstRemoval.WaitAsync(token);
                }
            }
            finally { ProjectListStore.LockTimeout = TimeSpan.FromSeconds(5); }
            Need(projectNotices.SequenceEqual([busy]) && customProjects.Contains("连点删除的项目"),
                "A removal pressed three times did not end in exactly one notice: " + string.Join(" | ", projectNotices));
            FiledProjectBox.IsDropDownOpen = true; await RenderAsync();
            ClickDelete(ProjectContainers().Single(pair => pair.Choice.Name == "连点删除的项目").Container);
            await projectListWork.WaitAsync(token);
            FiledProjectBox.IsDropDownOpen = false;
            Need(!customProjects.Contains("连点删除的项目") && ProjectListStore.Read(windowList)?.SequenceEqual(["共享项目"]) == true,
                "After a removal failed, pressing delete again did not remove the project.");
            projectsPathForSmoke = null; projectNoticeForSmoke = null; projectNamePromptForSmoke = null;
            customProjects.Clear(); SetFiledProject("NDR");
            report["ProjectListShared"] = new { FreedPlaceUsed = true, ClickMs = clickMs, InputWaitMs = inputWaitMs, BusyNotice = busy,
                OtherMeetingKeptItsProject = secondProject, RemovalWaitsAndReports = true };
            report["ProjectChanges110"] = new { AddDroppedAfterMeetingChange = true, OtherMeetingFiledAs = otherProject,
                FilingWaitedForConfirmedProject = true, CloseWaitedForChanges = savedOnClose, RepeatedRemovalsWaiting = removalsWaiting };

            // ---- 7. The setup guide: the app's own sheet, both topics, both package kinds, three languages. ----
            foreach (bool bundledPackage in new[] { true, false })
                foreach (int topic in new[] { 0, 1 })
                {
                    var guide = new AsrSetupHelpWindow(topic, bundledPackage) { Owner = this };
                    foreach (object key in Resources.Keys) guide.Resources[key] = Resources[key];
                    try
                    {
                        guide.Show(); await RenderAsync();
                        Need(guide.WindowStyle == WindowStyle.None && guide.ActualHeight <= SystemParameters.WorkArea.Height &&
                            guide.TopicTabs.SelectedIndex == topic, "The guide is not the app's own sheet or opened on the wrong topic.");
                        var links = Descendants(guide).OfType<Button>().Where(button => button.Tag is string url && url.StartsWith("https://", StringComparison.Ordinal)).ToArray();
                        Need(links.Length == 1 && links.All(link => new Uri((string)link.Tag).Host is "github.com" or "huggingface.co"),
                            "The guide page needs its one official download link.");
                        string kind = bundledPackage ? "bundled" : "standalone";
                        SaveWindow(guide, $"m32-11-guide-{kind}-{(topic == 0 ? "engine" : "model")}-top.png");
                        guide.HelpScroller.ScrollToVerticalOffset(guide.HelpScroller.ViewportHeight * 0.9); await RenderAsync();
                        SaveWindow(guide, $"m32-11-guide-{kind}-{(topic == 0 ? "engine" : "model")}-middle.png");
                        guide.HelpScroller.ScrollToEnd(); await RenderAsync();
                        SaveWindow(guide, $"m32-11-guide-{kind}-{(topic == 0 ? "engine" : "model")}-end.png");
                    }
                    finally { guide.Close(); }
                }
            // The other two languages: both topics and both package kinds each (Codex 107, T350). English pages show no Chinese.
            var guideLanguages = new List<object>();
            foreach (string language in new[] { "zh-Hant", "en" })
            {
                ChangeLanguage(language, persist: false);
                foreach (bool bundledPackage in new[] { true, false })
                    foreach (int topic in new[] { 0, 1 })
                    {
                        var guide = new AsrSetupHelpWindow(topic, bundledPackage) { Owner = this };
                        foreach (object key in Resources.Keys) guide.Resources[key] = Resources[key];
                        try
                        {
                            guide.Show(); await RenderAsync();
                            var links = Descendants(guide).OfType<Button>().Count(button => button.Tag is string url && url.StartsWith("https://", StringComparison.Ordinal));
                            var chinese = Descendants(guide).OfType<TextBlock>().Select(block => block.Text)
                                .Where(text => text.Any(ch => ch is >= '一' and <= '鿿')).ToArray();
                            Need(guide.TopicTabs.SelectedIndex == topic && links == 1 && (language != "en" || chinese.Length == 0),
                                $"The {language} guide page is on the wrong topic, lacks its one download link, or shows Chinese: " + string.Join(" | ", chinese.Take(3)));
                            string kind = bundledPackage ? "bundled" : "standalone", page = topic == 0 ? "engine" : "model";
                            SaveWindow(guide, $"m32-12-guide-{language}-{kind}-{page}.png");
                            guideLanguages.Add(new { Language = language, Package = kind, Topic = page });
                        }
                        finally { guide.Close(); }
                    }
            }
            ChangeLanguage("zh-CN", persist: false);
            report["Guide"] = new { SimplifiedChinese = "both packages x both topics, top/middle/end", OtherLanguages = guideLanguages };
            useDarkTheme = true; ApplyVisualTheme(); NavigateTo(3); view.WorkspaceTabs.SelectedIndex = 1; await RenderAsync();
            Save("m32-13-review-dark.png");
            useDarkTheme = false; ApplyVisualTheme();
            Need(host is null && !microphoneEnabled, "The check started capture.");
            return new { Status = "PASS", Version = VersionLabel, Source = "SYNTHETIC TWO-SECOND MEETING / NO CAPTURE / MUTED PLAYBACK", Images = images, Checks = report };
        }
        finally
        {
            reviewErrorForSmoke = null; subtitleNamePromptForSmoke = null; subtitleDeletionConfirmationForSmoke = null; projectNamePromptForSmoke = null;
            subtitleDeletedForSmoke = null; projectNoticeForSmoke = null; projectsPathForSmoke = null; RowClickGuard.PointerForSmoke = null;
            ProjectListStore.LockTimeout = TimeSpan.FromSeconds(5);
            ResetTranscriptPlayback(); useDarkTheme = false; ApplyVisualTheme();
        }

        // Returns whether a handler took the key, as the pop-up's own key handling would see it.
        static bool PressKey(UIElement target, Key key)
        {
            var source = PresentationSource.FromVisual(target) ?? throw new InvalidDataException("The element for the key press is not shown.");
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            target.RaiseEvent(args);
            return args.Handled;
        }

        string WriteCues(string name, TranscriptSegment[] segments, string? meeting = null)
        {
            string file = Path.Combine(evidence, name + ".json");
            File.WriteAllText(file, JsonSerializer.Serialize(new { schemaVersion = 1, isSynthetic = true,
                meetingId = Path.GetFileName(meeting ?? directory), revisionId = "fixture", parentRevisionId = (string?)null,
                provider = "Synthetic M3.2", inputExportId = (string?)null, segments },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return file;
        }
        List<(ProjectChoice Choice, ComboBoxItem Container)> ProjectContainers() => FiledProjectBox.Items.Cast<ProjectChoice>()
            .Select(choice => (choice, FiledProjectBox.ItemContainerGenerator.ContainerFromItem(choice) as ComboBoxItem))
            .Where(pair => pair.Item2 is not null).Select(pair => (pair.choice, pair.Item2!)).ToList();
        static List<(RevisionRow Row, ComboBoxItem Container)> RevisionContainers(ComboBox box) => box.Items.Cast<RevisionRow>()
            .Select(row => (row, box.ItemContainerGenerator.ContainerFromItem(row) as ComboBoxItem))
            .Where(pair => pair.Item2 is not null).Select(pair => (pair.row, pair.Item2!)).ToList();
        static Button? DeleteButton(DependencyObject container) =>
            Descendants(container).OfType<Button>().FirstOrDefault(button => button.Tag as string == Ui.DeleteItemTag);
        static void ClickDelete(ComboBoxItem container)
        {
            var button = DeleteButton(container) ?? throw new InvalidDataException("A subtitle row has no delete button.");
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        }
        // Returns whether a handler marked the event handled; as with real input, a handled preview press means the
        // row never receives the press itself.
        static bool RaiseMouse(UIElement target, RoutedEvent kind)
        {
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = kind, Source = target };
            target.RaiseEvent(args);
            return args.Handled;
        }
        static ListBoxItem? RowAt(ListBox list, Point point)
        {
            for (var hit = list.InputHitTest(point) as DependencyObject; hit is not null; hit = VisualTreeHelper.GetParent(hit))
                if (hit is ListBoxItem item) return item;
            return null;
        }
        async Task WaitForAsync(Func<bool> condition, string message)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!condition() && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(25, token);
            Need(condition(), message);
        }
        void Save(string name) => SaveLayoutImage(evidence, name, 1, images);
        void SaveBitmap(FrameworkElement element, string name)
        {
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(element);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            string path = Path.Combine(evidence, name);
            using (var output = File.Create(path)) encoder.Save(output);
            images.Add(path);
        }
        void SaveWindow(Window window, string name)
        {
            var surface = (Grid)window.Content;
            surface.SetResourceReference(Panel.BackgroundProperty, "ToolbarLineBrush"); // stands in for the window behind
            surface.UpdateLayout();
            SaveBitmap(surface, name);
        }
        async Task SavePopupAsync(string name, ComboBox box)
        {
            await RenderAsync();
            var popup = (Popup)box.Template.FindName("PART_Popup", box);
            Need(popup.IsOpen && popup.Child is FrameworkElement, "The pop-up is not open.");
            SaveBitmap((FrameworkElement)popup.Child, name);
        }
        async Task SaveDialogAsync(string name, Window dialog)
        {
            try
            {
                dialog.Show(); await RenderAsync();
                var surface = (Grid)dialog.Content;
                surface.SetResourceReference(Panel.BackgroundProperty, "ToolbarLineBrush");
                surface.UpdateLayout(); await RenderAsync();
                SaveBitmap(surface, name);
            }
            finally { dialog.Close(); }
        }
        async Task RenderAsync()
        {
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render, token);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render, token);
        }
    }
}
