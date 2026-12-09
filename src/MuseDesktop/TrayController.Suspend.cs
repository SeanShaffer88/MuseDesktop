using System.Windows.Threading;
using MuseDesktop.Core;
using Forms = System.Windows.Forms;

namespace MuseDesktop;

public sealed partial class TrayController : IDisposable
{
    /// <summary>The window was hidden to the tray: maybe show the balloon once, and arm the suspend timer.</summary>
    public void OnHidden(bool showBalloon)
    {
        _hidden = true;
        _micBlockLogged = false;
        ArmSuspendTimer();
        if (showBalloon && !_balloonShown && _icon is not null
            && NotificationAllowed("First-hide balloon"))
        {
            _balloonShown = true;
            _icon.BalloonTipTitle = Strings.Get("ui.musedesktop_is_still_running");
            _icon.BalloonTipText = _singleClickRestore()
                ? Strings.Get("tray.balloon_hidden_single")
                : Strings.Get("tray.balloon_hidden_double");
            _icon.ShowBalloonTip(4000);
            RecordActivity(ActivityKind.HiddenInTray);
        }
    }

    /// <summary>The window is back: stop any pending suspend and wake the renderer if it slept.</summary>
    public void OnShown()
    {
        _hidden = false;
        _waitingForActivity = false;
        _suspendTimer?.Stop();
        if (_suspended && _resume())
            _suspended = false;
    }

    /// <summary>Settings turned tray suspend off: drop any pending timer or activity wait.</summary>
    public void CancelPendingSuspend()
    {
        _suspendTimer?.Stop();
        _waitingForActivity = false;
    }

    /// <summary>Recheck a blocked tray suspend after a download or microphone state event.</summary>
    public void OnActivityChanged()
    {
        if (!_hidden || !_waitingForActivity || !_webReady() || _suspended)
            return;
        TrySuspendAfterActivityChange();
    }

    private async void TrySuspendAfterActivityChange()
    {
        switch (SuspendPolicy.Decide(
                    _suspendEnabled(), _suspendTimeout(), _downloadActive(), _microphoneGranted()))
        {
            case SuspendDecision.SuspendNow:
                _waitingForActivity = false;
                _suspended = await _trySuspendAsync();
                break;
            case SuspendDecision.BlockedByDownload:
            case SuspendDecision.BlockedByMicrophone:
                // Stay dormant until a state event changes the blocker.
                break;
            default:
                _waitingForActivity = false;
                break;
        }
    }

    private void ArmSuspendTimer()
    {
        if (!_webReady() || _suspended)
            return;
        _waitingForActivity = false;
        // Disabled / Never: no timer at all (S4 #34). The tick handler
        // re-decides anyway, so a setting changed mid-hide still wins.
        var decision = SuspendPolicy.Decide(
            _suspendEnabled(), _suspendTimeout(), _downloadActive(), _microphoneGranted());
        if (decision is SuspendDecision.Disabled or SuspendDecision.NeverSuspend)
            return;
        if (SuspendTimeouts.Delay(_suspendTimeout()) is not { } delay)
            return;
        _suspendTimer?.Stop();
        _suspendTimer = new DispatcherTimer { Interval = delay };
        _suspendTimer.Tick += OnSuspendTimerTick;
        _suspendTimer.Start();
    }

    private async void OnSuspendTimerTick(object? sender, EventArgs e)
    {
        _suspendTimer?.Stop();
        _waitingForActivity = false;
        if (!_hidden || !_webReady() || _suspended)
            return;
        switch (SuspendPolicy.Decide(
                    _suspendEnabled(), _suspendTimeout(), _downloadActive(), _microphoneGranted()))
        {
            case SuspendDecision.SuspendNow:
                _suspended = await _trySuspendAsync();
                break;
            case SuspendDecision.BlockedByDownload:
                // Never sleep mid-download; wait for a tracker state event.
                _waitingForActivity = true;
                break;
            case SuspendDecision.BlockedByMicrophone:
                // S4 #35: the mic was granted this session, so a voice
                // session may be live — don't risk suspending under it.
                // Logged once per hide, not on every recheck.
                if (!_micBlockLogged)
                {
                    _micBlockLogged = true;
                    _log.Info("Tray suspend skipped: the microphone was granted to Muse this session, so a voice session may be active");
                }
                _waitingForActivity = true;
                break;
            // Disabled / NeverSuspend: the setting changed while the
            // timer was armed — let the timer die.
        }
    }
}
