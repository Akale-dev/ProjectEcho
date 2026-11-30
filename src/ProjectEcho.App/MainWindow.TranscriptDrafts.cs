using System.IO;
using System.Windows;
using System.Windows.Automation;
using ProjectEcho.Core;
using ProjectEcho.Core.Transcription;

namespace ProjectEcho.App;

public partial class MainWindow
{
    private bool loadingTranscriptEditor;
    private Action<string>? reviewErrorForSmoke;

    // The review page has no status line, so what it must say comes as a notice; the heading says what happened.
    private void ReportReviewError(string message, string? heading = null)
    {
        if (WindowCloseRequested || MainTabs.SelectedIndex != 1 || MeetingTabs.SelectedIndex != 3 ||
            transcriptionView?.WorkspaceTabs.SelectedIndex != 1) return;
        if (reviewErrorForSmoke is { } report) report(message);
        else if (!isolatedTestWindow) AppDialog.Inform(this, heading ?? UiText.T("字幕操作未完成"), message);
    }
    // Only the synthetic WPF harness supplies this; production always shows the dialog.
    private Func<int, bool>? confirmDiscardTranscriptDraftsForSmoke;

    internal void PrepareTranscriptDraftSmokeShutdown() => confirmDiscardTranscriptDraftsForSmoke = _ => true;

    // Revision objects already found to hold the same text as their draft's base (search rows use their own copies).
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<TranscriptRevision, TranscriptRevisionDraft> draftBases = new();

    private TranscriptRevisionDraft DraftFor(string directory, TranscriptRevision revision)
    {
        var key = (directory, revision.RevisionId);
        if (!transcriptDrafts.TryGetValue(key, out var draft)) transcriptDrafts.Add(key, draft = new(revision));
        else if (!ReferenceEquals(draft.Parent, revision) && !(draftBases.TryGetValue(revision, out var known) && ReferenceEquals(known, draft)))
        {
            // "Save subtitles" rewrites a revision under the same ID. A draft begun on the earlier text moves its
            // unsaved edits onto the text shown now, so edits are never applied to segments that no longer exist.
            if (!ReferenceEquals(draft.Parent.Segments, revision.Segments) && !draft.Parent.Segments.SequenceEqual(revision.Segments))
            {
                transcriptDrafts[key] = draft = draft.RebaseOnto(revision);
                // Only fields changed on both sides keep the user's value; say so once, after the list is shown.
                if (draft.ConflictedSegmentCount is > 0 and var conflicts)
                    Dispatcher.BeginInvoke(() =>
                    {
                        string message = UiText.F($"有 {conflicts} 条字幕在别处也改过同一处，已保留你的修改；可用“撤销修改”恢复为已保存的内容。");
                        if (transcriptionView is { } view) view.StatusText.Text = message;
                        ReportReviewError(message, UiText.T("字幕已在别处修改"));
                    });
            }
            else draftBases.AddOrUpdate(revision, draft);
        }
        return draft;
    }

    private TranscriptRevisionDraft? CurrentTranscriptDraft =>
        (visibleSegment?.Directory ?? transcriptMeeting) is { } directory && (visibleSegment?.Revision ?? visibleRevision) is { } revision
            ? DraftFor(directory, revision) : null;

    private void PruneCleanTranscriptDrafts()
    {
        // Keep only edited revisions after leaving a list. Browsing many meetings must
        // not retain every previously loaded full transcript for the rest of the session.
        foreach (var key in transcriptDrafts.Where(pair => !pair.Value.HasChanges).Select(pair => pair.Key).ToArray())
            transcriptDrafts.Remove(key);
    }

    private void TranscriptDraftInputChanged()
    {
        if (loadingTranscriptEditor || visibleSegment is null) return;
        RememberTranscriptDraft();
        visibleSegment.RefreshDraftLabel();
        UpdateTranscriptionControls();
    }

    // Puts the selected subtitle back to the saved revision. Unsaved edits of other subtitles are kept.
    private void RevertSelectedTranscriptSegment()
    {
        if (transcriptionView is not { } view || visibleSegment is not { } row || transcriptBusy) return;
        var draft = DraftFor(row.Directory, row.Revision);
        draft.Revert(row.Segment);
        var saved = draft.InputFor(row.Segment);
        loadingTranscriptEditor = true;
        try { view.EditBox.Text = saved.Text; view.StartTimestampBox.Text = saved.Start; view.EndTimestampBox.Text = saved.End; }
        finally { loadingTranscriptEditor = false; }
        row.RefreshDraftLabel();
        UpdateTranscriptionControls();
    }

    private void ClearTranscriptEditor()
    {
        if (transcriptionView is not { } view) return;
        loadingTranscriptEditor = true;
        try { view.EditBox.Clear(); view.StartTimestampBox.Clear(); view.EndTimestampBox.Clear(); }
        finally { loadingTranscriptEditor = false; }
        ClearValidationIssues(view.StartTimestampBox, view.EndTimestampBox);
    }

    private bool TryGetSelectedDraftSegment(out TranscriptSegment segment, out string? error)
    {
        segment = null!; error = null;
        if (visibleSegment is not { } row) return false;
        if (!DraftFor(row.Directory, row.Revision).TryGetSegment(row.Segment, out segment, out error)) return false;
        try { ValidateDraftAudioRange(row.Directory, [segment]); return true; }
        catch (InvalidDataException ex) { error = ex.Message; return false; }
    }

    private void ValidateDraftAudioRange(string directory, IReadOnlyList<TranscriptSegment> segments)
    {
        // Meeting duration is the persisted bound; a verified decoded mix gives a tighter bound.
        if (renderedMeetings.TryGetValue(directory, out var mix) &&
            segments.Any(segment => segment.EndMs is { } end && end > (mix.DurationUs + 999) / 1000))
            throw new InvalidDataException("字幕时间不能超过已校验的完整回听音频时长。");
    }

    private void UpdateTranscriptDraftStatus()
    {
        if (transcriptionView is not { } view) return;
        view.FindTimingErrorButton.Content = UiText.T("寻找错误");
        view.FindTimingErrorButton.ToolTip = UiText.T("选中当前版本的下一条时间戳异常字幕；到末尾后从头寻找。");
        AutomationProperties.SetName(view.FindTimingErrorButton, UiText.T("寻找错误"));
        view.StartTimestampLabel.Text = UiText.T("开始"); view.EndTimestampLabel.Text = UiText.T("结束");
        string hint = UiText.T("时:分:秒.百分秒（两位小数）；分隔符固定。× 清空此时间。");
        if (CurrentTranscriptDraft is { } draft)
            hint += "\n" + UiText.F($"本版本时长：{TimelineTimestamp.FromMilliseconds(draft.Parent.MeetingDurationMs)}");
        view.StartTimestampBox.RefreshLanguage(); view.EndTimestampBox.RefreshLanguage();
        view.StartTimestampBox.ToolTip = view.EndTimestampBox.ToolTip = hint;
        AutomationProperties.SetName(view.StartTimestampBox, UiText.T("选中字幕开始时间"));
        AutomationProperties.SetName(view.EndTimestampBox, UiText.T("选中字幕结束时间"));
        ClearValidationIssues(view.StartTimestampBox, view.EndTimestampBox);
        if (visibleSegment is not null && !TryGetSelectedDraftSegment(out _, out string? error))
        {
            string message = UiText.T(error ?? "时间无效。");
            SetValidationIssue(view.StartTimestampBox, message); SetValidationIssue(view.EndTimestampBox, message);
            view.StartTimestampBox.ToolTip = view.EndTimestampBox.ToolTip = message + "\n" + hint;
        }
        int currentCount = CurrentTranscriptDraft?.ChangedSegmentCount ?? 0;
        view.SaveSubtitleButton.ToolTip = currentCount > 0 ? UiText.F($"{currentCount} 段修改未保存") : UiText.T("没有未保存的修改");
        view.SaveRevisionButton.ToolTip = UiText.T("以新名称另存一份字幕");
    }
    private bool ConfirmDiscardTranscriptDrafts()
    {
        RememberTranscriptDraft();
        int count = transcriptDrafts.Values.Count(draft => draft.HasChanges);
        if (count == 0) return true;
        if (confirmDiscardTranscriptDraftsForSmoke is { } confirm) return confirm(count);
        return AppDialog.Confirm(this, UiText.F($"还有 {count} 个字幕版本的修改未保存"), UiText.T("关闭后这些修改会丢失。"),
            UiText.T("放弃并关闭"), UiText.T("返回"), destructive: true);
    }
}
