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
    /// <summary>
    /// An approval card appeared on the page (R7C; detection rebuilt
    /// in R7C2): Core's policy judges the appearance — setting on,
    /// window not the active one, once per card, global cooldown —
    /// and only a "beep" verdict makes a sound and flashes the
    /// taskbar button (the S4 flash helper; it stops on activation
    /// like any flash). Every verdict is logged with the signal that
    /// fired and, when the beep is skipped, the reason — presence
    /// and reasons only, never anything the card said. (The v1.8.3
    /// failure was undiagnosable in the field because nothing was
    /// logged.) A window hidden in the tray counts as not-looking:
    /// the flash then no-ops (a tray-hidden window has no taskbar
    /// button) and the sound carries the alert. NOTHING here can
    /// answer the card — noticing it is all this feature does.
    /// </summary>
    private void OnApprovalCardAppeared(ApprovalDetectionSignal signal)
    {
        var userLooking = IsActive && WindowState != WindowState.Minimized;
        var outcome = _approvalAttention.ObserveAppeared(
            signal, _settings.ApprovalBeepEnabled || _settings.ApprovalToastEnabled, userLooking, DateTimeOffset.UtcNow);
        switch (outcome)
        {
            case ApprovalBeepOutcome.Beep:
                _log.Info($"Approval card detected (signal: {ApprovalSignalName(signal)}) — beep sounded.");
                FireApprovalAlert();
                break;
            case ApprovalBeepOutcome.SuppressedWindowActive:
                _log.Info($"Approval card detected (signal: {ApprovalSignalName(signal)}); no beep — the window is active.");
                break;
            case ApprovalBeepOutcome.SuppressedSettingOff:
                _log.Info($"Approval card detected (signal: {ApprovalSignalName(signal)}); no beep — the beep setting is off.");
                break;
            case ApprovalBeepOutcome.SuppressedCooldown:
                _log.Info($"Approval card detected (signal: {ApprovalSignalName(signal)}); no beep — inside the cooldown after the last beep.");
                break;
        }
    }

    /// <summary>The card went away (R7C2): re-arm the policy, and leave one log line for the transition.</summary>
    private void OnApprovalCardGone()
    {
        if (_approvalAttention.CardPresent)
            _log.Info("Approval card gone.");
        _approvalAttention.ObserveGone();
        _lastApprovalTickOutcome = null;
    }

    /// <summary>
    /// The reminder tick (R7C2): while a card waits, Core's policy
    /// is asked whether a reminder beep is due (every 20 s, only
    /// while the window isn't active and this card's first beep
    /// sounded). The cycle ends when the card clears or the window
    /// gains focus. Verdicts are logged when they change or when a
    /// reminder sounds; the steady states (not due yet, nothing
    /// alerting) stay silent, so the log keeps one line per event,
    /// not one per tick.
    /// </summary>
    private void OnApprovalAttentionTick()
    {
        if (!_approvalAttention.CardPresent)
            return;
        var userLooking = IsActive && WindowState != WindowState.Minimized;
        var outcome = _approvalAttention.ObserveStillPresent(
            _settings.ApprovalBeepEnabled || _settings.ApprovalToastEnabled, userLooking, DateTimeOffset.UtcNow);
        if (outcome == ApprovalBeepOutcome.Beep)
        {
            _log.Info($"Approval card still waiting (signal: {ApprovalSignalName(_approvalAttention.CurrentSignal)}) — reminder beep sounded.");
            FireApprovalAlert();
        }
        else if (outcome != _lastApprovalTickOutcome)
        {
            if (outcome == ApprovalBeepOutcome.SuppressedWindowActive)
                _log.Info("Approval reminders stopped — the window is active now.");
            else if (outcome == ApprovalBeepOutcome.SuppressedSettingOff)
                _log.Info("Approval reminders stopped — the beep setting was turned off.");
        }
        _lastApprovalTickOutcome = outcome;
    }

    /// <summary>
    /// Fan one judged alert out to its channels (R8). The policy
    /// was asked with the beep and toast settings OR-ed — a verdict
    /// can therefore arrive for either channel — and each channel
    /// still honors only its own switch: the beep sounds only when
    /// the beep setting is on, the toast shows only when the toast
    /// setting is on, and the taskbar flash rides along unchanged
    /// either way (it is inside the beep path, and stands in for it
    /// when the beep is off). No channel can answer the card.
    /// </summary>
    private void FireApprovalAlert()
    {
        if (_settings.ApprovalBeepEnabled)
            SoundApprovalAlert();
        else
            FlashTaskbarButton();
        if (_settings.ApprovalToastEnabled)
            _approvalToastNotifier.Show();
    }

    /// <summary>The alert itself (R7C): the included approval sound the user picked (2026-12-08), then the taskbar flash. A missing or bad sound file logs one line and stays silent — the flash still fires, and the alert never takes the app down.</summary>
    private void SoundApprovalAlert()
    {
        ApprovalSoundPlayer.Play(_settings.ApprovalSoundName, message => _log.Warn(message));
        FlashTaskbarButton();
    }

    /// <summary>The log name of a detection signal (R7C2): which watcher rule matched — never anything the card said.</summary>
    private static string ApprovalSignalName(ApprovalDetectionSignal signal) => signal switch
    {
        ApprovalDetectionSignal.AllowPrefix => "allow-prefix",
        ApprovalDetectionSignal.ButtonPair => "pair",
        _ => "unknown",
    };

    /// <summary>Whether the named profile explicitly opted into one-time approval automation.</summary>
    internal bool IsAutoAcceptApprovalEnabled(string profileId) =>
        _settings.Profiles.Any(p => p.Id == profileId && p.AutoAcceptApprovalCards);

    /// <summary>Whether the app or a profile-lock transition currently pauses approval actions.</summary>
    internal bool IsApprovalAutomationLocked =>
        _isLocked || _pendingProfileLockRecord is not null;

    /// <summary>Current native consent gate for one-time approval automation.</summary>
    internal bool CanAutoAcceptApprovals(string profileId) =>
        !_isLocked && _pendingProfileLockRecord is null &&
        IsAutoAcceptApprovalEnabled(profileId);

    internal void RecordAutoApprovalAttempt() =>
        _log.Info("Dispatched a one-time Approval-card click; server-side acceptance is not inferred.");
}
