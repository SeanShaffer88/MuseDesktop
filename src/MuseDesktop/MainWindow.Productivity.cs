using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Windows.Threading;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using TextChangedEventArgs = System.Windows.Controls.TextChangedEventArgs;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using Grid = System.Windows.Controls.Grid;
using ScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using MuseDesktop.Core;

namespace MuseDesktop;

public partial class MainWindow : Window
{
    private void OnSystemTimeChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(ReevaluateSchedules));

    /// <summary>Evaluate deadlines after a lifecycle/settings/time event and arm only the next real deadline.</summary>
    private void ReevaluateSchedules()
    {
        if (!IsLoaded)
            return;
        if (_isLocked)
        {
            _scheduleTimer?.Stop();
            return;
        }
        _scheduleTimer?.Stop();
        var now = DateTimeOffset.Now;
        if (!RunDueSchedules(now))
        {
            // A failed policy evaluation gets one delayed retry, not an
            // immediate rearm loop and not a permanent startup loss.
            if (_scheduleTimer is not null)
            {
                _scheduleTimer.Interval = TimeSpan.FromSeconds(15);
                _scheduleTimer.Start();
            }
            return;
        }
        EvaluateSchedule();
        ArmScheduleWakeup(now);
    }

    private void ArmScheduleWakeup(DateTimeOffset now)
    {
        if (_scheduleTimer is null)
            return;
        _scheduleTimer.Stop();
        if (_isLocked)
            return;

        DateTimeOffset? next = CommandScheduler.NextDue(
            _settings.CommandSchedules, now, _schedulerStartupPending);
        void Consider(DateTimeOffset? candidate)
        {
            if (candidate is not null && candidate.Value > now
                && (next is null || candidate.Value < next.Value))
                next = candidate;
        }

        if (_settings.ScheduleHoldUntilUtc is { } holdUntil)
            Consider(holdUntil.ToLocalTime());

        foreach (var rule in _settings.ProfileSwitchRules)
        {
            if (!ProfileSchedule.IsValid(rule)
                || _settings.Profiles.All(p => p.Id != rule.ProfileId || p.Archived))
                continue;
            Consider(ProfileSchedule.NextWindowStart(rule, now));
            if (ProfileSchedule.Contains(rule, now))
                Consider(ProfileSchedule.WindowEnd(rule, now));
        }

        if (next is null)
            return;
        var delay = next.Value - DateTimeOffset.Now;
        _scheduleTimer.Interval = delay <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : delay;
        _scheduleTimer.Start();
    }

    /// <summary>
    /// One event-triggered schedule evaluation (R3 #123): Core's verdict for right now. Ask
    /// first (the default) proposes the switch in a dialog and records
    /// the manual hold on No; auto mode switches straight away.
    /// Locked, safe-mode, a dialog already open, or a prompt already
    /// showing skip this evaluation; lifecycle events retry when clear.
    /// </summary>
    private void EvaluateSchedule()
    {
        // R6 #159: the theme schedule flips silently, so it is
        // evaluated before the profile schedule's guards (a dialog
        // being open must not hold the shell's light/dark hostage).
        EvaluateThemeSchedule();
        if (_isLocked || _safeMode || _schedulePromptOpen || _pendingProfileLockRecord is not null)
            return;
        if (System.Windows.Application.Current.Windows.OfType<Window>()
                .Any(w => w != this && w is not LockWindow && w.IsVisible))
            return; // a dialog or second window is up; don't stack a prompt on it
        if (_downloads.IsActive)
        {
            if (!_scheduleWaitingForDownloads)
                _log.Info("Scheduled profile switch is waiting for active downloads to finish or be cancelled");
            _scheduleWaitingForDownloads = true;
            return;
        }
        _scheduleWaitingForDownloads = false;
        var decision = ProfileSchedule.Evaluate(_settings, DateTimeOffset.Now, _settings.ActiveProfileId);
        if (!decision.ShouldSwitch || decision.ProfileId is not { } targetId)
            return;
        var target = _settings.Profiles.FirstOrDefault(p => p.Id == targetId);
        if (target is null)
            return;
        var rule = ProfileSchedule.ActiveRule(_settings, DateTimeOffset.Now);
        var when = rule is null ? "" : $" ({ProfileSchedule.Describe(rule)})";
        if (_settings.ProfileScheduleAutoSwitch)
        {
            _log.Info($"Profile schedule: auto-switching to profile {targetId}{when}");
            SwitchToProfileFromMenu(targetId, fromSchedule: true);
            return;
        }
        _schedulePromptOpen = true;
        try
        {
            var invoker = FocusReturn.Capture();
            var answer = System.Windows.MessageBox.Show(this,
                Strings.Format("msg.scheduled_switch_body", target.Name, when),
                Strings.Get("msg.scheduled_switch"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            FocusReturn.Restore(invoker);
            if (answer == MessageBoxResult.Yes)
            {
                SwitchToProfileFromMenu(targetId, fromSchedule: true);
            }
            else
            {
                // Declining is a manual choice: the hold keeps the
                // schedule quiet until this window ends.
                ProfileSchedule.RecordManualSwitch(_settings, _settings.ActiveProfileId, DateTimeOffset.Now);
                SaveSettings();
                _log.Info("Profile schedule: suggestion declined — the manual choice holds until the window ends");
            }
        }
        finally
        {
            _schedulePromptOpen = false;
        }
    }

    // ─────────────────────── R5: focus & productivity ───────────────────────

    /// <summary>Start (or restart) a focus block with the saved length (R5 #141). Focus mode comes on with it — a focus timer without the focused window is just a clock.</summary>
    private void StartFocusTimer()
    {
        if (!_focusMode)
            SetFocusMode(true);
        _focusTimer.Start(DateTimeOffset.Now, _settings.FocusTimerMinutes);
        UpdateProductivityTimer();
        SetStatus(Strings.Format("status.timer_started", TimerLines.Focus(_focusTimer, DateTimeOffset.Now)));
    }

    /// <summary>The session timer toggle (R5 #142): start a fresh Pomodoro session for the active profile, or stop the running one (banking its elapsed work minutes).</summary>
    private void ToggleSessionTimer()
    {
        var now = DateTimeOffset.Now;
        if (_sessionTimer is { IsRunning: true })
        {
            _sessionTimer.Stop(now);
            DrainTimerMinutes();
            _sessionTimer = null;
            _tray.SetTimerText(null);
            UpdateProductivityTimer();
            SetStatus(Strings.Get("status.session_timer_stopped"));
            return;
        }
        _sessionTimer = new SessionTimer(new SessionTimerConfig(
            _settings.SessionWorkMinutes, _settings.SessionBreakMinutes,
            _settings.SessionLongBreakMinutes, _settings.SessionCyclesBeforeLongBreak));
        _sessionMinutesDrained = 0;
        _sessionTimer.Start(now);
        UpdateProductivityTimer();
        SetStatus(Strings.Format("status.session_timer_prefix", TimerLines.Session(_sessionTimer, now)));
    }

    /// <summary>
    /// The active countdown tick (R5): advance Core timers, surface
    /// phase events, update the tray countdown, and drain completed
    /// focus minutes. It is stopped whenever no countdown is active;
    /// command schedules use their own one-shot deadline wakeup.
    /// </summary>
    private void OnProductivityTick()
    {
        var now = DateTimeOffset.Now;

        var focus = _focusTimer.Tick(now);
        if (focus.FocusJustCompleted)
        {
            // Gentle by construction (R5 #141): the balloon fires on
            // this tick only (completion is reported exactly once),
            // the suggestion then waits in the status line until the
            // user takes the break (⋯ menu), dismisses it by starting
            // something else, or leaves focus mode. Nothing blocks.
            if (_settings.FocusBreakReminders)
                _tray.ShowReminder(Strings.Get("ui.focus_block_done"),
                    Strings.Format("tray.focus_done_body", _settings.FocusTimerMinutes));
            SetStatus(Strings.Format("status.focus_block_done_take_break", _settings.FocusBreakMinutes));
            Announcer.Kind(AnnouncementKind.Timers,
                Strings.Format("status.focus_block_done_take_break", _settings.FocusBreakMinutes));
        }
        if (focus.BreakJustCompleted)
        {
            SetStatus(Strings.Get("status.break_over_start_a_focus_block_whenever"));
            Announcer.Kind(AnnouncementKind.Timers,
                Strings.Get("status.break_over_start_a_focus_block_whenever"));
        }

        if (_sessionTimer is { IsRunning: true } session)
        {
            var tick = session.Tick(now);
            if (tick.PhaseChanged)
            {
                var line = TimerLines.Session(session, now);
                SetStatus(Strings.Format("status.session_timer_prefix", line));
                Announcer.Kind(AnnouncementKind.Timers,
                    Strings.Format("status.session_timer_prefix", line));
                _tray.ShowReminder(Strings.Get("ui.session_timer"),
                    tick.EnteredPhase == SessionPhase.Work
                        ? Strings.Get("tray.session_back_to_work")
                        : Strings.Get("tray.session_take_break"));
            }
        }

        DrainTimerMinutes();
        UpdateTimerTrayText(now);

        if (!_focusTimer.IsRunning && _sessionTimer is not { IsRunning: true })
            _productivityTimer?.Stop();
    }

    private void UpdateProductivityTimer()
    {
        if (_focusTimer.IsRunning || _sessionTimer is { IsRunning: true })
            _productivityTimer?.Start();
        else
            _productivityTimer?.Stop();
    }

    /// <summary>The tray tooltip's countdown (R5 #141/#142): the session timer wins when both run — it's the one with cycles to report.</summary>
    private void UpdateTimerTrayText(DateTimeOffset now)
    {
        var text = _sessionTimer is { IsRunning: true } session
            ? TimerLines.Session(session, now)
            : _focusTimer.State != FocusTimerState.Idle
                ? TimerLines.Focus(_focusTimer, now)
                : "";
        if (text == _lastTimerTrayText)
            return;
        _lastTimerTrayText = text;
        _tray.SetTimerText(string.IsNullOrEmpty(text) ? null : text);
    }

    /// <summary>Move newly banked focus minutes from both timers into the weekly stats file (R5 #150). Best-effort: a failed tally never disturbs a timer.</summary>
    private void DrainTimerMinutes()
    {
        var focusDelta = _focusTimer.FocusMinutesBanked - _focusMinutesDrained;
        var sessionDelta = _sessionTimer is null
            ? 0
            : _sessionTimer.FocusMinutesBanked - _sessionMinutesDrained;
        if (focusDelta <= 0 && sessionDelta <= 0)
            return;
        _focusMinutesDrained += Math.Max(0, focusDelta);
        _sessionMinutesDrained += Math.Max(0, sessionDelta);
        try
        {
            var stats = WeeklyStatsStore.Load(AppPaths.WeeklyStatsPath);
            if (focusDelta > 0)
                stats.RecordFocusMinutes(_settings.ActiveProfileId, focusDelta, DateTimeOffset.UtcNow);
            if (sessionDelta > 0)
                stats.RecordFocusMinutes(_settings.ActiveProfileId, sessionDelta, DateTimeOffset.UtcNow);
            WeeklyStatsStore.Save(AppPaths.WeeklyStatsPath, stats);
        }
        catch (Exception ex) { _log.Warn($"Weekly focus tally failed: {ex.Message}"); }
    }

    /// <summary>Run the scheduled commands that are due (R5 #147). Core stamps each due rule before it runs, so the settings are saved FIRST — a command that fails can't refire in a loop.</summary>
    private bool RunDueSchedules(DateTimeOffset now)
    {
        List<ScheduledCommand> due;
        try
        {
            due = CommandScheduler.Evaluate(_settings.CommandSchedules, now, _schedulerStartupPending).ToList();
        }
        catch (Exception ex)
        {
            _log.Warn($"Command schedule check failed: {ex.Message}");
            return false;
        }
        _schedulerStartupPending = false;
        if (due.Count == 0)
            return true;
        SaveSettings();
        foreach (var rule in due)
        {
            _log.Info($"Scheduled command running: {rule.CommandId} ({rule.Trigger})");
            ExecutePaletteAction(rule.CommandId);
        }
        return true;
    }

    /// <summary>Take the suggested break (R5 #141): offered when a focus block has just finished; the break counts down in the status bar and the tray.</summary>
    private void StartFocusBreak()
    {
        var now = DateTimeOffset.Now;
        if (_focusTimer.StartBreak(now, _settings.FocusBreakMinutes))
        {
            UpdateProductivityTimer();
            SetStatus(TimerLines.Focus(_focusTimer, now));
        }
        else
            SetStatus(Strings.Get("status.no_break_is_waiting_one_is_offered_when"));
    }
    private void OnStartFocusTimer(object sender, RoutedEventArgs e) => StartFocusTimer();
    private void OnTakeBreak(object sender, RoutedEventArgs e) => StartFocusBreak();
    private void OnSessionTimer(object sender, RoutedEventArgs e) => ToggleSessionTimer();
    private void OnWeeklyDigest(object sender, RoutedEventArgs e) => OpenProductivity(showStats: false);
    private void OnStatsDashboard(object sender, RoutedEventArgs e) => OpenProductivity(showStats: true);
}
