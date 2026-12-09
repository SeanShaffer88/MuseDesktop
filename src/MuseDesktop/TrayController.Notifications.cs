using System.Windows.Threading;
using MuseDesktop.Core;
using Forms = System.Windows.Forms;

namespace MuseDesktop;

public sealed partial class TrayController : IDisposable
{
    // ───────────────────────── notifications (S4 #38) ─────────────────────────

    /// <summary>
    /// The quiet-hours gate every tray surface passes through: a
    /// suppression is always logged with its reason (never silent).
    /// </summary>
    private bool NotificationAllowed(string what)
    {
        var suppression = _notificationGate();
        if (suppression == NotificationSuppression.None)
            return true;
        _log.Info($"{what} not shown: {NotificationPolicy.ReasonText(suppression)}");
        return false;
    }

    private void RecordActivity(ActivityKind kind)
    {
        if (!ActivityHistoryStore.Record(AppPaths.ActivityHistoryPath, kind, DateTimeOffset.UtcNow))
            _log.Warn("Recent activity could not be saved; notification content was not logged.");
    }

    /// <summary>
    /// Download-complete balloon (S2 #18): shown only when the caller has
    /// checked the opt-in setting and that the window is hidden, and
    /// quiet hours (S4 #38) allow it. No sound (NotifyIcon balloons are
    /// silent unless the app asks otherwise — it doesn't), and a failure
    /// here is cosmetic.
    /// </summary>
    public void ShowDownloadComplete(string fileName)
    {
        try
        {
            if (_icon is null) return;
            if (!NotificationAllowed("Download-complete balloon"))
                return;
            _icon.BalloonTipTitle = Strings.Get("ui.download_complete");
            _icon.BalloonTipText = fileName;
            _icon.ShowBalloonTip(4000);
            RecordActivity(ActivityKind.DownloadComplete);
        }
        catch (Exception ex)
        {
            _log.Warn($"Download-complete balloon failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The Settings test notification (S10 #92): shown even when the
    /// quiet-hours gate would hold back an AUTOMATIC balloon — a test
    /// the user explicitly asked for that silently does nothing
    /// teaches nothing — and the current suppression is returned so
    /// the caller can SAY that automatic notifications are being held
    /// back right now (see Core's GuidedSelfTests.NotificationLine).
    /// </summary>
    public (NotificationSuppression Suppression, bool Shown) ShowTestNotification()
    {
        var suppression = _notificationGate();
        try
        {
            if (_icon is null)
                return (suppression, false);
            _icon.BalloonTipTitle = Strings.Get("ui.musedesktop_test_notification");
            _icon.BalloonTipText = Strings.Get("ui.this_is_the_test_notification_you_asked");
            _icon.ShowBalloonTip(4000);
            RecordActivity(ActivityKind.TestNotification);
            _log.Info(suppression == NotificationSuppression.None
                ? "Test notification shown (asked for in Settings)"
                : $"Test notification shown (asked for in Settings) while automatic notifications are held back: {NotificationPolicy.ReasonText(suppression)}");
            return (suppression, true);
        }
        catch (Exception ex)
        {
            _log.Warn($"Test notification failed: {ex.Message}");
            return (suppression, false);
        }
    }

    /// <summary>
    /// A gentle reminder balloon (R5 #141/#142): the break suggestion
    /// and session-timer phase changes. Passes through the same
    /// quiet-hours / Do-Not-Disturb gate as every MuseDesktop
    /// balloon — a reminder that ignores quiet hours isn't gentle.
    /// </summary>
    public void ShowReminder(string title, string text)
    {
        try
        {
            if (_icon is null) return;
            if (!NotificationAllowed($"{title} balloon"))
                return;
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = text;
            _icon.ShowBalloonTip(4000);
            RecordActivity(ActivityKind.Reminder);
        }
        catch (Exception ex)
        {
            _log.Warn($"Reminder balloon failed: {ex.Message}");
        }
    }
}
