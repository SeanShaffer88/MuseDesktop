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
    /// App hands over the launch profile's PIN record for a hidden
    /// (tray) launch (R3 #122): the first real show presents it via
    /// <see cref="PresentProfileLockWindow"/>, after the global lock.
    /// </summary>
    public void RequireProfileUnlock(AppLockRecord record) =>
        _pendingProfileLockRecord = record;

    /// <summary>The deferred profile-PIN screen (R3 #122): the global lock window's shape, with the profile's own record and throttle.</summary>
    private void PresentProfileLockWindow()
    {
        if (_pendingProfileLockRecord is not { } record)
            return;
        if (_profileLockWindow is not null)
        {
            _profileLockWindow.Activate();
            return;
        }
        var window = new LockWindow(record, _profileLockThrottle, exitOnClose: false) { Owner = this };
        ShellTextScaling.Apply(window, _settings.ShellFontScale);
        _profileLockWindow = window;
        window.Closed += (_, _) =>
        {
            _profileLockWindow = null;
            if (window.Unlocked)
            {
                _pendingProfileLockRecord = null;
                _log.Info("Profile PIN accepted at first show");
                ShowFromTray();
            }
            // Not unlocked: the app stays in the tray — the tray icon
            // reopens this screen (ShowFromTray routes here).
        };
        window.Show();
        window.Activate();
    }

    /// <summary>
    /// The gateway's callback after the RUNNING profile was cleared
    /// (#61): a cookies/all clear signed this profile out, so land on
    /// the home page like the old all-or-nothing clear did; a cache
    /// clear needs no navigation.
    /// </summary>
    private void OnActiveProfileCleared(ClearDataChoice choice)
    {
        if (choice == ClearDataChoice.Cache)
            return;
        foreach (var tab in _tabs.Where(tab => tab.WebReady))
            tab.Browser.CoreWebView2.Navigate(UrlPolicy.HomeUrl);
        SetStatus("Browsing data cleared — sign in to Muse to continue");
    }

    // ─────────────────── #64 app lock ───────────────────
    //
    // The lock gates SURFACES, not the engine: the window hides, every
    // other window closes, the tray goes plain, and downloads in
    // flight keep running behind the lock. WebView2 is never touched
    // by a mid-session lock; at startup it isn't even created until
    // unlock (App's gate for visible launches; the deferred-init path
    // below for tray launches).

    /// <summary>"Lock now" (⋯ menu + tray menu): engage the lock and show the lock screen.</summary>
    private void LockNow()
    {
        if (_isLocked || !AppLock.IsLockActive(_settings))
            return;
        EngageLock(presentUi: true);
    }

    private void OnLockNow(object sender, RoutedEventArgs e) => LockNow();

    /// <summary>
    /// Engage the lock: hide the window (through the tray path, so the
    /// suspend timer arms as usual), close every other window (a
    /// secondary window or the Downloads window must not stay readable
    /// behind the lock), and flip the tray to its locked presentation.
    /// </summary>
    private void EngageLock(bool presentUi)
    {
        if (_isLocked)
            return;
        _isLocked = true;
        // v2.1.0: a locked window neither takes dictation nor
        // reads answers aloud behind the lock.
        StopVoiceFeatures();
        RefreshTabStrip();
        _log.Info("App locked");
        // R6 #156: a locked window is never see-through — the policy
        // forces full opacity from the moment the lock engages (the
        // mini strip, if up, is closed below with every other window).
        ApplyWindowOpacity();
        foreach (var other in System.Windows.Application.Current.Windows.OfType<Window>().ToList())
        {
            if (other == this || other is LockWindow)
                continue;
            try { other.Close(); }
            catch (Exception ex) { _log.Warn($"Closing a window for the app lock failed: {ex.Message}"); }
        }
        _tray.SetLocked(true);
        if (IsVisible)
        {
            Hide();
            _tray.OnHidden(showBalloon: false);
        }
        if (presentUi)
            PresentLockWindow();
    }

    /// <summary>Show (or re-focus) the lock screen. Closing it without unlocking leaves the app locked in the tray.</summary>
    private void PresentLockWindow()
    {
        if (_lockWindow is not null)
        {
            _lockWindow.Activate();
            return;
        }
        if (!AppLock.TryGetRecord(_settings, out var record) || record is null)
        {
            // The record vanished under us (settings edited while
            // running): fail open rather than strand the user.
            _log.Warn("App lock record missing while locked — unlocking (fail-open)");
            _isLocked = false;
            RefreshTabStrip();
            _tray.SetLocked(false);
            ShowFromTray();
            return;
        }
        var window = new LockWindow(record, _lockThrottle, exitOnClose: false) { Owner = this };
        ShellTextScaling.Apply(window, _settings.ShellFontScale);
        _lockWindow = window;
        window.Closed += (_, _) =>
        {
            _lockWindow = null;
            if (window.Unlocked)
                OnAppUnlocked();
            // Not unlocked: the app stays in the tray, locked — the
            // tray icon reopens this screen (ShowFromTray routes here).
        };
        window.Show();
        window.Activate();
    }

    /// <summary>Unlock: restore the tray presentation, run the deferred startup init if this was a locked launch, and show the window.</summary>
    private async void OnAppUnlocked()
    {
        _isLocked = false;
        _tray.SetLocked(false);
        RefreshTabStrip();
        // R6 #156: the window's chosen opacity may render again.
        ApplyWindowOpacity();
        _log.Info("App unlocked");
        if (_initDeferred)
        {
            _initDeferred = false;
            await InitWebViewAsync();
            MaybeAutoCheckForUpdates();
        }
        ReevaluateSchedules();
        // ShowFromTray drains whatever queued behind the lock (S11
        // #99/#100) — one intent, the newest: the queue is last-wins
        // by design, so an unlock never replays a backlog.
        ShowFromTray();
    }
}
