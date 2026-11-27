using System.Windows;
using ProjectEcho.Capture.Windows;
using ProjectEcho.Core;

namespace ProjectEcho.App;

public partial class MainWindow
{
    // Real preview is enabled only in normal user windows. Smoke tests explicitly
    // inject fake workers before enabling this flag; merely constructing UI never opens a mic.
    private bool levelPreviewNativeEnabled;
    private bool preparingCapturePreviewStop, microphonePreviewStopping, microphonePreviewActive;
    private IAsyncDisposable? levelPreview;
    private AudioLevelPreviewSelection? levelPreviewSelection;
    private long levelPreviewGeneration;
    private Task levelPreviewTransition = Task.CompletedTask;
    private Func<AudioLevelPreviewSelection, Action<AudioLevelPreviewSnapshot>, IAsyncDisposable> levelPreviewFactory =
        (selection, changed) => new AudioLevelPreview(selection, changed);

    private AudioLevelPreviewSelection? DesiredLevelPreview()
    {
        if (!levelPreviewNativeEnabled || !initialized || WindowCloseRequested || !SessionRules.CanStart(state) ||
            MainTabs.SelectedIndex != 0 || ScheduleLocked || StartModeBox.SelectedIndex == 1 || refreshing || preparingCapturePreviewStop || deletingMeeting)
            return null;
        var process = ModeBox.SelectedIndex == 0 ? SourceBox.SelectedItem as ProcessSource : null;
        string? endpoint = ModeBox.SelectedIndex == 1 ? (EndpointBox.SelectedItem as AudioDevice)?.Id : null;
        string? mic = microphoneRequested ? (MicBox.SelectedItem as AudioDevice)?.Id : null;
        if (process is null && endpoint is null && mic is null) return null;
        return new(ModeBox.SelectedIndex == 0 ? SourceMode.ProcessTree : SourceMode.EndpointLoopback, process, endpoint, mic);
    }

    private void UpdateLevelPreview(bool retryRelease = false)
    {
        var selection = DesiredLevelPreview();
        if (selection == levelPreviewSelection && !(retryRelease && levelPreviewTransition.IsFaulted)) return;
        levelPreviewSelection = selection;
        long generation = ++levelPreviewGeneration;
        Task previous = levelPreviewTransition;
        // Assign before yielding: start/close/MicOff can await the entire release boundary.
        levelPreviewTransition = ChangeLevelPreviewAsync(previous, selection, generation);
    }

    private async Task ChangeLevelPreviewAsync(Task previous, AudioLevelPreviewSelection? selection, long generation)
    {
        await Task.Yield();
        try
        {
            try { await previous; }
            catch (Exception) when (previous.IsFaulted) { /* Retry release on the retained owner below. */ }
            if (levelPreview is { } old)
            {
                // Retain the owner reference on failure. A failed release cannot
                // authorize a new recording client or a false MicOff indication.
                await old.DisposeAsync();
                if (ReferenceEquals(levelPreview, old)) levelPreview = null;
            }
            microphonePreviewActive = false;
            if (!microphoneRequested) microphonePreviewStopping = false;
            if (generation != levelPreviewGeneration) return;
            if (SessionRules.CanStart(state)) ResetRecordingLevelCounters();
            if (selection is not null && selection == DesiredLevelPreview())
            {
                levelPreview = levelPreviewFactory(selection, snapshot =>
                {
                    if (Dispatcher.HasShutdownStarted) return;
                    _ = Dispatcher.BeginInvoke(() => ApplyLevelPreviewSnapshot(generation, snapshot));
                });
            }
            UpdateControls();
        }
        catch (Exception ex)
        {
            if (generation == levelPreviewGeneration && !Dispatcher.HasShutdownStarted)
            {
                SetStatus(UiText.T("声音预览未确认停止：") + ex.Message);
                MicHealth.Text = UiText.T("预览异常，请关闭麦克风或退出后重试");
                _ = Dispatcher.BeginInvoke(new Action(UpdateControls));
            }
            throw;
        }
    }

    private void ApplyLevelPreviewSnapshot(long generation, AudioLevelPreviewSnapshot snapshot)
    {
        if (generation != levelPreviewGeneration || levelPreviewSelection is null ||
            levelPreviewSelection != DesiredLevelPreview() || WindowCloseRequested || !SessionRules.CanStart(state)) return;
        microphonePreviewActive = snapshot.MicrophonePreviewStarted;
        SetLevelMeterTargets(snapshot.Remote.Peak, microphoneRequested ? snapshot.Microphone.Peak : 0);
        RemoteHealth.Text = PreviewStatus(snapshot.Remote, microphone: false);
        MicHealth.Text = PreviewStatus(snapshot.Microphone, microphone: true);
        // A failed explicit opening is visible; it does not choose another mic.
        if (microphoneRequested && snapshot.Microphone.State is AudioLevelPreviewState.Unavailable or AudioLevelPreviewState.StaleSelection)
        {
            SetMicrophoneRequested(false);
            string message = UiText.T("所选麦克风声音预览未开启，请检查设备或权限后重试。");
            SetValidationIssue(MicBox, message); ShowRecordingValidation(message);
            UpdateControls();
            return;
        }
        UpdateMicrophoneIcon(editable: true);
    }

    private static string PreviewStatus(AudioLevelPreviewReading reading, bool microphone)
    {
        string stateText = reading.State switch
        {
            AudioLevelPreviewState.NotSelected => microphone ? UiText.T("已关闭") : UiText.T("未选择来源"),
            AudioLevelPreviewState.Preparing => UiText.T("正在开启…"),
            AudioLevelPreviewState.SignalObserved => UiText.T("有声音"),
            AudioLevelPreviewState.NoActiveSession => UiText.T("暂无声音"),
            AudioLevelPreviewState.NoSignalObserved => reading.Diagnostic == "waiting_for_pcm" ? UiText.T("等待音频") : UiText.T("暂无声音"),
            AudioLevelPreviewState.StaleSelection => UiText.T("来源已变化，请重新选择"),
            _ => UiText.T("电平预览不可用")
        };
        return stateText;
    }

    // The host reports one state sentence per track. The meter line shows the state itself and keeps the
    // notes that call for attention; the session warnings and the log keep the host's full wording.
    private static string MeterStatus(string hostStatus)
    {
        const string clockAnomaly = " · 设备位置异常，完整性降级", limitedClock = " · API QPC计时，设备计数不可用";
        string note = "";
        if (hostStatus.EndsWith(clockAnomaly, StringComparison.Ordinal))
        { hostStatus = hostStatus[..^clockAnomaly.Length]; note = " · " + UiText.T("设备时钟异常"); }
        else if (hostStatus.EndsWith(limitedClock, StringComparison.Ordinal)) hostStatus = hostStatus[..^limitedClock.Length];
        return hostStatus switch
        {
            "已观察到声音" => UiText.T("有声音"),
            "收到有效包 · 尚未观察到声音" => UiText.T("暂无声音"),
            "已收到明确SILENT静音包" => UiText.T("静音"),
            "尚未收到音频包" => UiText.T("等待音频"),
            "超过2秒无音频包 · 不等于静音" => UiText.T("超过 2 秒没有收到音频"),
            "已暂停 · 不采集" => UiText.T("已暂停"),
            "关闭 · 不采集" => UiText.T("已关闭"),
            "麦克风正在初始化，尚未开始采集" => UiText.T("正在开启…"),
            _ => UiText.T(hostStatus)
        } + note;
    }

    private bool recordingSourceFaulted;

    private void ResetRecordingLevelCounters()
    {
        recordingSourceFaulted = false;
        ResetLevelMeterDisplay();
        RemoteHealth.Text = UiText.T("暂无声音");
        MicHealth.Text = UiText.T("暂无声音");
        if (!microphoneRequested && !microphoneEnabled) MicHealth.Text = UiText.T("已关闭");
    }
}
