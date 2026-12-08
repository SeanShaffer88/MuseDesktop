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
    private void OnFieldPass(object sender, RoutedEventArgs e) => OpenFieldPass(this);

    private void OnCompareMode(object sender, RoutedEventArgs e) => OpenCompareMode();

    private void OnDualMode(object sender, RoutedEventArgs e) => OpenDualMode();

    /// <summary>One modeless two-chat surface; app lock closes it with all other content windows.</summary>
    private void OpenDualMode()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (_pendingProfileLockRecord is not null)
        { PresentProfileLockWindow(); return; }
        if (_dualWindow is not null)
        {
            if (_dualWindow.WindowState == WindowState.Minimized)
                _dualWindow.WindowState = WindowState.Normal;
            _dualWindow.Activate();
            return;
        }
        var window = new DualWindow(_settings, _log,
            _webReady ? Browser.Source?.ToString() : null,
            ContinueQuickAskInMainWindow, OnDualDownloadStarting) { Owner = this };
        _dualWindow = window;
        window.Closed += (_, _) => _dualWindow = null;
        ThemeManager.ApplyTitleBar(window);
        ShellTextScaling.Apply(window, _settings.ShellFontScale);
        window.Show();
        window.Activate();
    }

    private void MaybeRestoreDualWindow()
    {
        if (_dualRestoreChecked || _isLocked || _pendingProfileLockRecord is not null ||
            _safeMode || !_webReady || !IsVisible) return;
        _dualRestoreChecked = true;
        var session = DualSessionStore.Load(AppPaths.DualSessionPath).Find(_settings.ActiveProfileId);
        if (session is { RestoreOnLaunch: true, WasOpen: true }) OpenDualMode();
    }

    internal async Task<bool> SmokeDualModeAsync(TimeSpan timeout)
    {
        OpenDualMode();
        if (_dualWindow is not { } dual) return false;
        try { return await dual.RunSmokeChecksAsync(timeout); }
        finally { dual.Close(); }
    }

    /// <summary>
    /// Compare mode (v2.1.0): one modeless window, created on first
    /// open and reactivated after — the two panes are a working
    /// surface kept beside the main window while the answers come
    /// in, so it must never be a second instance or a modal block.
    /// The window owns its panes outright (one WebView2 per chosen
    /// profile, on that profile's environment); from here it only
    /// needs the settings and the log.
    /// </summary>
    private void OpenCompareMode()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (_compareWindow is not null)
        {
            _compareWindow.Activate();
            return;
        }
        var window = new CompareWindow(_settings, _log) { Owner = this };
        _compareWindow = window;
        window.Closed += (_, _) => _compareWindow = null;
        ThemeManager.ApplyTitleBar(window);
        ShellTextScaling.Apply(window, _settings.ShellFontScale);
        window.Show();
        window.Activate();
    }

    private void OnQuickAsk(object sender, RoutedEventArgs e) => OpenQuickAsk();

    /// <summary>
    /// Quick ask (post-v2.1.0, Concept B — the corner card): one
    /// modeless popup, created on first summon and reactivated
    /// while it lives; once it has closed, the next summon builds
    /// a new one on a FRESH conversation — the one-off contract,
    /// stated in DECISIONS. Every door lands here (the ⋯ menu, the
    /// tray item, the palette, the global hotkey), and every door
    /// obeys the same two gates in the same order: the feature
    /// switch (off = the door isn't offered; the palette's fixed
    /// list can still name it, so it declines plainly) and the app
    /// lock (locked = the lock screen, never the popup).
    /// </summary>
    private void OpenQuickAsk()
    {
        if (!_settings.QuickAskEnabled)
        {
            SetStatus(Strings.Get("quickask.disabled_status"));
            return;
        }
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (_quickAskWindow is not null)
        {
            _quickAskWindow.Activate();
            return;
        }
        var window = new QuickAskWindow(_settings, _log, ContinueQuickAskInMainWindow) { Owner = this };
        _quickAskWindow = window;
        window.Closed += (_, _) => _quickAskWindow = null;
        ThemeManager.ApplyTitleBar(window);
        ShellTextScaling.Apply(window, _settings.ShellFontScale);
        window.Show();
        window.Activate();
    }

    /// <summary>
    /// The popup's "Continue in main window" hand-off: bring the
    /// main window forward and navigate its current tab to the
    /// address Core's <see cref="QuickAsk.ContinueTarget"/> allowed
    /// (the popup's conversation, or Home). Returns null when the
    /// hand-off happened, or the reason it didn't (M3) — while
    /// locked the lock screen answers instead and the popup stays
    /// open with its conversation; a not-ready refusal is the
    /// popup footer's line to show, never a silent dead button.
    /// </summary>
    private QuickAskContinueRefusal? ContinueQuickAskInMainWindow(string? url)
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return QuickAskContinueRefusal.Locked;
        }
        if (url is null || UrlPolicy.ClassifyNavigation(url) != LinkDisposition.InApp)
            return QuickAskContinueRefusal.PageNotReady;
        if (!IsVisible)
            ShowFromTray();
        if (!IsVisible || !_webReady)
            return QuickAskContinueRefusal.PageNotReady;
        Browser.CoreWebView2.Navigate(url);
        Activate();
        _log.Info($"Quick ask continued in the main window: {UrlPolicy.RedactForLog(url)}");
        return null;
    }

    /// <summary>
    /// The guided field pass (Diagnostics): one modeless window,
    /// owned by whoever opened it (the main window from the ⋯ menu,
    /// the Diagnostics window from its Field pass section). Modeless
    /// on purpose — the checks are performed in the main window, in
    /// Settings, or with the app closed to the tray, none of which a
    /// modal checklist could allow. Reopening reactivates the
    /// existing window; the session itself lives in Core's store
    /// (AppPaths.FieldPassPath), saved on every answer.
    /// </summary>
    private void OpenFieldPass(Window owner)
    {
        if (_fieldPassWindow is not null)
        {
            _fieldPassWindow.Activate();
            return;
        }
        var window = new FieldPassWindow(
            AppPaths.FieldPassPath,
            $"{typeof(App).Assembly.GetName().Version}",
            _log,
            OpenFieldPassTarget)
        { Owner = owner };
        _fieldPassWindow = window;
        window.Closed += (_, _) => _fieldPassWindow = null;
        ThemeManager.ApplyTitleBar(window);
        ShellTextScaling.Apply(window, _settings.ShellFontScale);
        window.Show();
        window.Activate();
    }

    /// <summary>
    /// A field-pass check's "Open the feature": dispatch the app's
    /// own open commands — Settings (the update check lands on the
    /// Behavior section, where its controls live), Diagnostics, or
    /// the Downloads window. Nothing is re-implemented for the pass.
    /// </summary>
    private void OpenFieldPassTarget(FieldPassStep step)
    {
        switch (step.OpenTarget)
        {
            case FieldPassOpenTarget.Settings:
                OpenSettings(step.Id == "update-check" ? SettingsSearch.BehaviorId : null);
                break;
            case FieldPassOpenTarget.Diagnostics:
                OnDiagnostics(this, new RoutedEventArgs());
                break;
            case FieldPassOpenTarget.Downloads:
                OnDownloads(this, new RoutedEventArgs());
                break;
        }
    }
}
