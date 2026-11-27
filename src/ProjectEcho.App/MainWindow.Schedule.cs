using System.IO;
using System.Windows;
using System.Windows.Threading;
using ProjectEcho.Capture.Windows;
using ProjectEcho.Core;

namespace ProjectEcho.App;

public partial class MainWindow
{
    private ScheduledRecording? reservation;
    private bool scheduleSaving, scheduleStarting, scheduledRemoteOnly;
    private bool ScheduleLocked => reservation is not null || scheduleSaving || scheduleStarting;
    private readonly DispatcherTimer scheduleTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly SemaphoreSlim scheduleCheck = new(1);
    private ReservationSleepRequest? scheduleSleep;
    private DateTimeOffset nextInventoryCheck;
    private Func<DateTimeOffset> scheduleNow = () => DateTimeOffset.Now;
    private string? SchedulePath => isolatedTestWindow ? null : Path.Combine(Path.GetDirectoryName(PreferencesPath)!, "scheduled-recording.json");

    private sealed record ReservationInventory(IReadOnlyList<ProcessIdentity> Roots, IReadOnlyList<AudioDevice> Outputs,
        IReadOnlyList<AudioDevice> Microphones, bool StorageReady = true);
    private Func<ScheduledRecording, ReservationInventory>? scheduleInventoryOverride;
    private Action<string>? scheduleNoticeOverride;

    private void InitializeSchedule()
    {
        StartModeBox.SelectionChanged += (_, _) =>
        {
            if (!initialized) return;
            // Consent for a future microphone must not turn into an immediate preview when leaving setup.
            if (StartModeBox.SelectedIndex == 0 && !scheduleStarting) SetMicrophoneRequested(false);
            UpdateControls();
        };
        ScheduleDateBox.SelectionChanged += (_, _) => UpdateScheduleTime();
        foreach (var box in new[] { ScheduleDateText, ScheduleHourBox, ScheduleMinuteBox })
            box.TextChanged += (_, _) => UpdateScheduleTime();
        ScheduleIn15Button.Click += (_, _) => SetScheduleTime(scheduleNow().AddMinutes(15));
        ScheduleIn30Button.Click += (_, _) => SetScheduleTime(scheduleNow().AddMinutes(30));
        ScheduleNextHourButton.Click += (_, _) => SetScheduleTime(NextScheduleBoundary(60));
        ScheduleNextHalfButton.Click += (_, _) => SetScheduleTime(NextScheduleBoundary(30));
        ScheduleConfirmButton.Click += async (_, _) => await ArmScheduleAsync();
        ScheduleCancelButton.Click += (_, _) => EndSchedule(edit: false);
        ScheduleEditButton.Click += (_, _) => EndSchedule(edit: true);
        ScheduleStartNowButton.Click += async (_, _) => await CheckScheduleAsync(startNow: true);
        scheduleTimer.Tick += async (_, _) => await CheckScheduleAsync();
        if (!isolatedTestWindow) scheduleSleep = ReservationSleepRequest.ForWindows();
        Closed += (_, _) => StopScheduleWait();
    }

    private void ScheduleNotice(string message)
    {
        SetStatus(message);
        if (scheduleNoticeOverride is not null) scheduleNoticeOverride(message);
        else AppDialog.Inform(this, UiText.T("定时录音"), message);
    }

    private void RestoreSchedule()
    {
        if (SchedulePath is not { } path) return;
        try
        {
            if (ScheduledRecording.Load(path) is not { } saved) return;
            if (saved.MissedOnRestart(scheduleNow()))
            {
                ScheduledRecording.Clear(path);
                ScheduleNotice(UiText.T("预约已错过。"));
                return;
            }
            ShowArmedReservation(saved);
            ApplyReservedSelection(saved, saved.Root, saved.Output, saved.Microphone);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or ArgumentException)
        {
            // Keep a malformed file for diagnosis and free the one slot for the next explicit reservation.
            try { RejectReparseAncestors(path); File.Move(path, path + "." + Guid.NewGuid().ToString("N") + ".invalid"); }
            catch (Exception moveError) { ScheduleNotice(UiText.T("无法恢复预约。") + "\n" + moveError.Message); return; }
            ScheduleNotice(UiText.T("无法恢复预约。") + "\n" + ex.Message);
        }
        catch (Exception ex) { ScheduleNotice(UiText.T("无法恢复预约。") + "\n" + ex.Message); }
    }

    private async Task ArmScheduleAsync()
    {
        if (ScheduleLocked || !ScheduleConfirmButton.IsEnabled || StartModeBox.SelectedIndex != 1) return;
        if (ReadScheduleTime() is not { } due || due <= scheduleNow())
        { ScheduleNotice(UiText.T("请选择有效的未来时间。")); return; }
        var root = ModeBox.SelectedIndex == 0 ? (SourceBox.SelectedItem as ProcessSource)?.Root : null;
        var output = ModeBox.SelectedIndex == 1 ? EndpointBox.SelectedItem as AudioDevice : null;
        if (root is null && output is null)
        {
            var field = ModeBox.SelectedIndex == 0 ? SourceBox : EndpointBox;
            string hint = UiText.T(ModeBox.SelectedIndex == 0 ? "请选择本次录音的进程声音来源。" : "请选择要录制的输出设备。");
            SetValidationIssue(field, hint); ShowRecordingValidation(hint); return;
        }
        if (microphoneRequested && MicBox.SelectedItem is not AudioDevice) { ShowMissingMicrophone(); return; }
        var saved = new ScheduledRecording(1, due, root, output, MicBox.SelectedItem as AudioDevice, microphoneRequested,
            ScheduleRestartBox.SelectedIndex == 0, ScheduleKeepAwakeBox.IsChecked == true, AutoStopForCurrentSelection(),
            string.IsNullOrWhiteSpace(TitleBox.Text) ? SessionDefaults.Title(due) : TitleBox.Text.Trim(), SessionDefaults.DefaultProject);
        scheduleSaving = true; UpdateControls();
        try
        {
            await levelPreviewTransition;
            if (WindowCloseRequested) return;
            if (due <= scheduleNow()) { ScheduleNotice(UiText.T("请选择有效的未来时间。")); return; }
            saved.Validate();
            if (SchedulePath is { } path) saved.Save(path);
            ShowArmedReservation(saved);
        }
        catch (Exception ex) { ScheduleNotice(UiText.T("无法设定预约。") + "\n" + ex.Message); }
        finally { scheduleSaving = false; UpdateControls(); }
    }

    private void ShowArmedReservation(ScheduledRecording saved)
    {
        reservation = saved;
        nextInventoryCheck = DateTimeOffset.MinValue;
        scheduleReadiness = null;
        scheduleStorageReady = null;
        StartModeBox.SelectedIndex = 1;
        SetScheduleTime(saved.Due);
        ScheduleRestartBox.SelectedIndex = saved.Rematch ? 0 : 1;
        ScheduleKeepAwakeBox.IsChecked = saved.KeepAwake;
        if (!isolatedTestWindow) scheduleTimer.Start();
        UpdateControls();
        if (scheduleSleep?.SetWaiting(saved.KeepAwake) == false) ScheduleNotice(UiText.T("预约已保留，系统未能阻止自动睡眠。"));
    }

    // Consuming the file precedes capture. A crash or a second tick cannot replay a start.
    private bool RemoveReservation()
    {
        try { if (SchedulePath is { } path) ScheduledRecording.Clear(path); }
        catch (Exception ex)
        {
            StopScheduleWait();
            ScheduleNotice(UiText.T("无法清除预约。") + "\n" + ex.Message);
            return false;
        }
        reservation = null;
        StopScheduleWait();
        return true;
    }

    private void StopScheduleWait()
    {
        scheduleTimer.Stop();
        if (scheduleSleep?.SetWaiting(false) == false && !WindowCloseRequested)
            ScheduleNotice(UiText.T("系统未能释放防睡眠请求。"));
    }

    private void EndSchedule(bool edit)
    {
        if (reservation is not { } saved || !RemoveReservation()) return;
        if (edit) SetScheduleTime(saved.Due);
        else
        {
            ClearReservedSelection();
            StartModeBox.SelectedIndex = 0;
        }
        UpdateControls();
    }

    private void ClearReservedSelection()
    {
        SetMicrophoneRequested(false);
        MicBox.SelectedIndex = SourceBox.SelectedIndex = EndpointBox.SelectedIndex = -1;
    }

    private void ApplyReservedSelection(ScheduledRecording saved, ProcessIdentity? root, AudioDevice? output, AudioDevice? mic)
    {
        ModeBox.SelectedIndex = saved.Root is null ? 1 : 0;
        SourceSearchBox.Clear();
        if (root is not null)
        {
            var source = new ProcessSource(root, root, "", "", "", $"{root.Name} · PID {root.ProcessId}");
            var sources = SourceBox.Items.OfType<ProcessSource>().Where(item => item.Root.ProcessId != root.ProcessId).Append(source).ToArray();
            ShowSources(sources, keepSelection: false);
            SourceBox.SelectedItem = source;
        }
        else SourceBox.SelectedIndex = -1;
        SelectDevice(EndpointBox, output);
        SelectDevice(MicBox, mic);
        SetMicrophoneRequested(saved.MicrophoneEnabled && mic is not null);
        TitleBox.Text = saved.Title;
        SetAutoStopSelection(saved.AutoStop);
    }

    private static void SelectDevice(System.Windows.Controls.Primitives.Selector box, AudioDevice? device)
    {
        if (device is not null && !box.Items.Contains(device))
            box.ItemsSource = box.Items.Cast<AudioDevice>().Where(item => item.Id != device.Id).Append(device).ToArray();
        box.DisplayMemberPath = "Name";
        box.SelectedItem = device;
    }

    private ReservationInventory ReadReservationInventory(ScheduledRecording saved)
    {
        if (scheduleInventoryOverride is not null) return scheduleInventoryOverride(saved);
        if (isolatedTestWindow) throw new InvalidOperationException("A synthetic reservation inventory is required.");
        var devices = SourceDiscovery.Enumerate();
        bool storageReady = DataRootAvailable;
        if (storageReady)
        {
            try { ProbeDataRoot(dataRoot, create: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { storageReady = false; }
        }
        return new(saved.Root is null ? [] : SourceDiscovery.FindReservationRoots(saved.Root), devices.RenderDevices, devices.Microphones, storageReady);
    }

    private async Task CheckScheduleAsync(bool startNow = false)
    {
        if (reservation is not { } saved || WindowCloseRequested) return;
        UpdateScheduleCountdown(saved);
        if (!startNow && scheduleCheck.CurrentCount == 0) return;
        await scheduleCheck.WaitAsync();
        try
        {
            if (!ReferenceEquals(reservation, saved) || WindowCloseRequested) return;
            var now = scheduleNow();
            if (now - saved.Due >= ScheduledRecording.Grace) { MissSchedule(ReservationAction.Expired); return; }
            if (!startNow && now < nextInventoryCheck) return;
            ReservationInventory inventory;
            try { inventory = await Task.Run(() => ReadReservationInventory(saved)); }
            catch (Exception) when (!startNow)
            {
                // An unavailable device service is not evidence that the chosen microphone is absent.
                if (ReferenceEquals(reservation, saved))
                {
                    scheduleReadiness = null; scheduleStorageReady = null;
                    nextInventoryCheck = scheduleNow().AddSeconds(2);
                }
                return;
            }
            if (!ReferenceEquals(reservation, saved) || WindowCloseRequested) return;
            now = scheduleNow();
            nextInventoryCheck = now.AddSeconds(now < saved.Due ? 15 : 2);
            if (now < saved.Due && nextInventoryCheck > saved.Due) nextInventoryCheck = saved.Due;
            var effective = now < saved.Due ? saved with { Due = now } : saved;
            var decision = effective.Evaluate(now, inventory.Roots, inventory.Outputs, inventory.Microphones);
            scheduleReadiness = decision;
            scheduleStorageReady = inventory.StorageReady;
            UpdateScheduleCountdown(saved);
            if (!startNow && now < saved.Due) return;
            if (decision.Action == ReservationAction.Wait)
            {
                if (startNow && now < saved.Due) ScheduleNotice(UiText.T("目标应用尚未运行，预约仍然保留。"));
                return;
            }
            if (decision.Action != ReservationAction.Start) { MissSchedule(decision.Action); return; }
            if (!inventory.StorageReady)
            {
                EndSchedule(edit: false);
                if (reservation is null) ScheduleNotice(UiText.T("保存位置不可用，预约已跳过。"));
                return;
            }
            scheduleStarting = true;
            if (!RemoveReservation()) return;
            ApplyReservedSelection(saved, decision.Root, decision.Output, decision.Microphone);
            scheduledRemoteOnly = saved.MicrophoneEnabled && decision.Microphone is null;
            StartModeBox.SelectedIndex = 0;
            if (!await StartCaptureAsync(trial: false, fromReservation: true) && !WindowCloseRequested)
            {
                string detail = StatusBox.Text;
                ClearReservedSelection();
                ScheduleNotice(UiText.T("预约录音未能开始。") + "\n" + detail);
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(reservation, saved)) EndSchedule(edit: false);
            else if (scheduleStarting && SessionRules.CanStart(state)) ClearReservedSelection();
            if (!WindowCloseRequested) ScheduleNotice(UiText.T("无法检查预约。") + "\n" + ex.Message);
        }
        finally { scheduleStarting = false; scheduleCheck.Release(); UpdateControls(); }
    }

    private void MissSchedule(ReservationAction action)
    {
        EndSchedule(edit: false);
        if (reservation is not null) return;
        ScheduleNotice(UiText.T(action switch
        {
            ReservationAction.Restarted => "目标应用已重启，预约已跳过。",
            ReservationAction.Ambiguous => "找到多个匹配的进程树，预约已跳过。",
            ReservationAction.OutputMissing => "预约的输出设备未连接，预约已跳过。",
            _ => "预约已错过。"
        }));
    }
}
