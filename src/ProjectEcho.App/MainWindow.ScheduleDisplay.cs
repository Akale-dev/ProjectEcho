using System.Globalization;
using System.Windows;
using ProjectEcho.Capture.Windows;
using ProjectEcho.Core;

namespace ProjectEcho.App;

public partial class MainWindow
{
    private ReservationDecision? scheduleReadiness;
    private bool? scheduleStorageReady;

    private DateTimeOffset NextScheduleBoundary(int minute)
    {
        var now = scheduleNow().LocalDateTime;
        var hour = now.Date.AddHours(now.Hour);
        return minute == 30 && now.Minute < 30 ? hour.AddMinutes(30)
            : hour.AddHours(1).AddMinutes(minute == 30 ? 30 : 0);
    }

    private void SetScheduleTime(DateTimeOffset time)
    {
        var local = time.LocalDateTime;
        var today = scheduleNow().LocalDateTime.Date;
        ScheduleDateBox.SelectedIndex = local.Date == today ? 0 : local.Date == today.AddDays(1) ? 1 : 2;
        ScheduleDateText.Text = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        ScheduleHourBox.Text = local.ToString("HH", CultureInfo.InvariantCulture);
        ScheduleMinuteBox.Text = local.ToString("mm", CultureInfo.InvariantCulture);
        UpdateScheduleTime();
    }

    private DateTimeOffset? ReadScheduleTime()
    {
        var date = scheduleNow().LocalDateTime.Date;
        if (ScheduleDateBox.SelectedIndex == 1) date = date.AddDays(1);
        if (ScheduleDateBox.SelectedIndex == 2 && !DateTime.TryParseExact(ScheduleDateText.Text.Trim(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return null;
        if (!int.TryParse(ScheduleHourBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int hour) || hour > 23 ||
            !int.TryParse(ScheduleMinuteBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int minute) || minute > 59) return null;
        var local = DateTime.SpecifyKind(date.Date.AddHours(hour).AddMinutes(minute), DateTimeKind.Unspecified);
        if (TimeZoneInfo.Local.IsInvalidTime(local) || TimeZoneInfo.Local.IsAmbiguousTime(local)) return null;
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    private void UpdateScheduleTime()
    {
        if (!initialized) return;
        ScheduleDateText.Visibility = ScheduleDateBox.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        var due = ReadScheduleTime();
        ScheduleSummaryText.Text = due is { } shown ? UiText.F($"{ScheduleTimeText(shown)} 开始") : "—";
        ScheduleRelativeText.Text = due is { } time && time > scheduleNow()
            ? ScheduleWaitText(time - scheduleNow()) : UiText.T("请选择有效的未来时间。");
    }

    // "11月27日 周五 09:30" in the interface language. The year is shown only when it is not the current one.
    private string ScheduleTimeText(DateTimeOffset time)
    {
        var local = time.LocalDateTime;
        bool thisYear = local.Year == scheduleNow().LocalDateTime.Year;
        if (UiText.Language == "en")
            return local.ToString(thisYear ? "ddd, MMM d, HH:mm" : "ddd, MMM d, yyyy, HH:mm", CultureInfo.GetCultureInfo("en-US"));
        return local.ToString(thisYear ? "M月d日 ddd HH:mm" : "yyyy年M月d日 ddd HH:mm",
            CultureInfo.GetCultureInfo(UiText.Language == "zh-Hant" ? "zh-TW" : "zh-CN"));
    }

    private static string ScheduleWaitText(TimeSpan wait)
    {
        long minutes = (long)Math.Ceiling(wait.TotalMinutes);
        if (minutes < 60) return UiText.F($"{minutes:0} 分钟后");
        long hours = minutes / 60; minutes %= 60;
        if (hours < 24) return minutes == 0 ? UiText.F($"{hours} 小时后") : UiText.F($"{hours} 小时 {minutes} 分钟后");
        long days = hours / 24; hours %= 24;
        return hours == 0 ? UiText.F($"{days} 天后") : UiText.F($"{days} 天 {hours} 小时后");
    }

    private void UpdateScheduleControls(bool selectionEditable)
    {
        bool idle = SessionRules.CanStart(state) && !starting;
        bool armed = reservation is not null;
        bool setup = idle && !armed && StartModeBox.SelectedIndex == 1;
        StartModeBox.Visibility = idle && !armed ? Visibility.Visible : Visibility.Collapsed;
        StartModeBox.IsEnabled = selectionEditable;
        SchedulePanel.Visibility = ScheduleConfirmButton.Visibility = setup ? Visibility.Visible : Visibility.Collapsed;
        SchedulePanel.IsEnabled = selectionEditable;
        ScheduleConfirmButton.IsEnabled = selectionEditable && DataRootAvailable;
        ScheduleArmedPanel.Visibility = ScheduleArmedActions.Visibility = armed ? Visibility.Visible : Visibility.Collapsed;
        ScheduleArmedActions.IsEnabled = !WindowCloseRequested && !scheduleStarting && !scheduleSaving && !refreshing;
        RecorderLivePanel.Visibility = RecorderStatePanel.Visibility = setup || armed ? Visibility.Collapsed : Visibility.Visible;
        if (setup || armed) StartButton.Visibility = Visibility.Collapsed;
        if (setup) UpdateScheduleTime();
        if (reservation is { } saved) UpdateScheduleCountdown(saved);
    }

    private void UpdateScheduleCountdown(ScheduledRecording saved)
    {
        var remaining = saved.Due - scheduleNow();
        // Past the appointed time the application is being waited for: the clock then shows how long that can last.
        bool waiting = remaining <= TimeSpan.Zero;
        var shown = waiting ? remaining + ScheduledRecording.Grace : remaining;
        if (shown < TimeSpan.Zero) shown = TimeSpan.Zero;
        ScheduleCountdownLabel.Text = UiText.T(waiting ? "还可等待" : "距开始还有");
        ScheduleCountdownText.Text = $"{(long)shown.TotalHours:00}:{shown.Minutes:00}:{shown.Seconds:00}";
        ScheduleArmedTimeText.Text = UiText.F($"{ScheduleTimeText(saved.Due)} 开始");
        string source = saved.Root?.Name ?? saved.Output!.Name;
        ScheduleCheckSourceText.Text = scheduleReadiness is { Action: ReservationAction.Wait } && remaining <= TimeSpan.Zero
            ? UiText.F($"正在等待 {source} · 最多 10 分钟") : UiText.F($"来源 · {source}");
        ScheduleCheckMicrophoneText.Text = !saved.MicrophoneEnabled ? UiText.T("麦克风已关闭")
            : scheduleReadiness is { Action: ReservationAction.Start, Microphone: null } ? UiText.T("预约麦克风未连接，仅录远端。")
            : UiText.F($"麦克风 · {saved.Microphone!.Name}");
        ScheduleCheckStorageText.Text = DataRootAvailable && scheduleStorageReady != false ? UiText.F($"保存位置 · {dataRoot}") : UiText.T("保存位置不可用");
        ScheduleSourceCheck.Visibility = scheduleReadiness?.Action == ReservationAction.Start ? Visibility.Visible : Visibility.Hidden;
        ScheduleMicCheck.Visibility = !saved.MicrophoneEnabled || scheduleReadiness?.Microphone is not null ? Visibility.Visible : Visibility.Hidden;
        ScheduleStorageCheck.Visibility = scheduleStorageReady == true ? Visibility.Visible : Visibility.Hidden;
    }
}
