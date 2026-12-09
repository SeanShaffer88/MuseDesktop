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
    // S6 #58 focus-ring handlers (named so S8 #71's recreated web view
    // control gets the same pair). S11 #98: the same ring doubles as
    // the file-drag highlight — RefreshWebFocusRing owns the brush so
    // the two signals compose instead of fighting over it.
    private void OnBrowserGotKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        _browserFocused = true;
        RefreshWebFocusRing();
    }

    private void OnBrowserLostKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        _browserFocused = false;
        RefreshWebFocusRing();
    }

    private void RefreshWebFocusRing() =>
        _activeTab.Host.BorderBrush = _dropHintOn || _browserFocused
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : System.Windows.Media.Brushes.Transparent;

    // ── tray suspend delegates (v0.2.0; the timer lives in TrayController) ──

    private async Task<bool> TrySuspendWebViewAsync()
    {
        try
        {
            // S8 #74: the "before" half of the suspend memory pair,
            // captured while the renderer is still fully resident.
            _memBeforeSuspend = MemoryCollector.Collect(Browser.CoreWebView2.Environment);
            var ok = await Browser.CoreWebView2.TrySuspendAsync();
            _log.Info(ok
                ? "WebView2 suspended (window hidden in tray)"
                : "WebView2 suspend declined by the page (active media/call?)");
            return ok;
        }
        catch (Exception ex)
        {
            _log.Warn($"WebView2 suspend failed: {ex.Message}");
            return false;
        }
    }

    private bool ResumeWebView()
    {
        if (!_webReady)
            return false;
        try
        {
            Browser.CoreWebView2.Resume();
            _log.Info("WebView2 resumed");
            // S8 #74: the "after" half of the pair (the Diagnostics
            // window shows what suspend actually saved).
            _memAfterResume = MemoryCollector.Collect(Browser.CoreWebView2.Environment);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"WebView2 resume failed: {ex.Message}");
            return false;
        }
    }

    // ───────────────────────── WebView2 ─────────────────────────

    /// <summary>
    /// Build (or, for S8 #71 recovery, rebuild) the web view.
    /// <paramref name="restoreUrl"/> is the recovery path's last page —
    /// when given, it wins over the start-page resolution.
    /// </summary>
    private async Task InitWebViewAsync(string? restoreUrl = null, BrowserTabState? tab = null)
    {
        var targetTab = tab ?? _activeTab;
        var browser = targetTab.Browser;
        _webInitFailed = false;
        try
        {
            Directory.CreateDirectory(_profileDir);
            var environmentTask = _webEnvironmentTask ??= CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: _profileDir);
            var env = await environmentTask;
            await browser.EnsureCoreWebView2Async(env);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            _webInitFailed = true;
            targetTab.WebReady = false;
            targetTab.Status = "WebView2 unavailable";
            if (_webEnvironmentTask?.IsFaulted == true)
                _webEnvironmentTask = null;
            _log.Error("WebView2 Runtime not found");
            if (ReferenceEquals(targetTab, _activeTab))
            {
                ShowOverlay(
                    "The WebView2 Runtime is missing",
                    "MuseDesktop displays Muse with Microsoft's WebView2 Runtime. " +
                    "It ships with Windows 11 and most Windows 10 PCs, but this PC does not have it yet. " +
                    "Download the small Evergreen installer from Microsoft, run it, then retry.",
                    "Download WebView2 Runtime",
                    () => OpenExternal(WebView2BootstrapperUrl));
                SetStatus("WebView2 Runtime missing — see the message above");
            }
            RefreshTabStrip();
            return;
        }
        catch (Exception ex)
        {
            _webInitFailed = true;
            targetTab.WebReady = false;
            targetTab.Status = "Couldn't start";
            if (_webEnvironmentTask?.IsFaulted == true)
                _webEnvironmentTask = null;
            _log.Error($"WebView2 init failed: {ex.GetType().Name}: {ex.Message}");
            if (ReferenceEquals(targetTab, _activeTab))
            {
                ShowOverlay(
                    "Muse could not start",
                    $"Something went wrong starting the web view ({ex.Message}). " +
                    $"The log at {AppPaths.LogPath} has the details.",
                    "Retry", null);
            }
            RefreshTabStrip();
            return;
        }

        var core = browser.CoreWebView2;
        ApprovalAutoAcceptController.Attach(this, browser, _settings.ActiveProfileId);
#if DEBUG
        core.Settings.AreDevToolsEnabled = true;
#else
        // Release builds: DevTools would let anyone script the live,
        // signed-in Muse session from the app's own window.
        core.Settings.AreDevToolsEnabled = false;
#endif
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsBuiltInErrorPageEnabled = false;
        core.Settings.IsZoomControlEnabled = true;
        core.Settings.AreBrowserAcceleratorKeysEnabled = true;
        // S7 #68, hardened by R7F (v1.8.8): general autofill is the
        // user's choice (default off since R7F); password autosave
        // is OFF unconditionally — the owner's rule is that passwords
        // are never saved in the app, so no setting value is read
        // here at all. The value is shared per profile, so this one
        // application covers every web view this profile creates.
        core.Settings.IsGeneralAutofillEnabled = _settings.GeneralAutofillEnabled;
        core.Settings.IsPasswordAutosaveEnabled = false;

        core.NavigationStarting += OnNavigationStarting;
        core.NavigationCompleted += OnNavigationCompleted;
        core.NewWindowRequested += OnNewWindowRequested;
        core.PermissionRequested += OnPermissionRequested;
        // S7 #69: certificate errors get the app's plain-language
        // dialog (ask every time; "continue" is per-host, session-only).
        core.ServerCertificateErrorDetected += OnServerCertificateErrorDetected;
        core.DownloadStarting += OnDownloadStarting;
        core.ContextMenuRequested += OnContextMenuRequested;
        core.DocumentTitleChanged += OnTitleChanged;
        // R6 #154: the mini strip mirrors the page's favicon.
        core.FaviconChanged += OnFaviconChanged;
        core.SourceChanged += OnSourceChanged;
        core.HistoryChanged += OnHistoryChanged;
        try
        {
            // Find in page (v0.5.0, S1 #1): CoreWebView2.Find exists in the
            // pinned SDK 1.0.4258.31 (StartAsync/FindNext/FindPrevious/Stop,
            // MatchCount / ActiveMatchIndex + change events).
            core.Find.MatchCountChanged += (_, _) => UpdateFindCountFor(core);
            core.Find.ActiveMatchIndexChanged += (_, _) => UpdateFindCountFor(core);
        }
        catch (Exception ex) { _log.Warn($"Find wiring failed: {ex.Message}"); }
        core.ContainsFullScreenElementChanged += OnFullScreenElementChanged;
        core.ProcessFailed += OnProcessFailed;
        // R5B: the page bridge (PageScripts) — the conversation
        // tools' one channel into the hosted page. Registered per
        // web view; every later document in it gets the script. A
        // failure here loses the R5B page features and nothing else:
        // the page itself is untouched either way.
        core.WebMessageReceived += OnPageWebMessage;
        try
        {
            await core.AddScriptToExecuteOnDocumentCreatedAsync(PageScripts.DocumentScript);
        }
        catch (Exception ex) { _log.Warn($"Page bridge install failed: {ex.Message}"); }
        browser.ZoomFactorChanged += OnZoomFactorChanged;

        browser.ZoomFactor = EffectiveZoom();
        targetTab.WebReady = true;
        targetTab.NeedsRecreate = false;
        targetTab.Status = "Loading Muse…";
        RefreshTabStrip();
        PumpBatchQueue();
        // S8 #73: the second startup milestone belongs to the first tab only.
        if (ReferenceEquals(targetTab, _tabs[0]))
            _startupClock?.MarkWebViewReady();
        // S8 #78: runtime health — version + channel facts, a warning
        // when the runtime is missing/ancient, and the fixed-version
        // folder note. Evergreen is what CreateAsync resolves with
        // browserExecutableFolder: null above.
        _runtimeHealth = RuntimeHealthCheck.EvaluateCurrent();
        if (_runtimeHealth.Status == RuntimeHealthStatus.Ok)
            _log.Info($"Runtime health: {_runtimeHealth.Message}");
        else
            _log.Warn($"Runtime health: {_runtimeHealth.Message}");
        _log.Info($"WebView2 {envVersion()} ready; profile {_profileDir}");
        // Start page (S5 #47): an invalid custom page falls back to
        // Home and says so — the stored value is logged redacted only.
        var (startupUrl, customFellBack) = _settings.ResolveStartupUrl();
        if (customFellBack)
        {
            var active = ActiveProfile();
            _log.Warn($"Profile {_settings.ActiveProfileId} has an unusable custom start page " +
                      $"({UrlPolicy.RedactForLog(active?.CustomStartUrl)}); starting at the Muse home page");
        }
        // S8 #72: safe mode ignores the start-page resolution entirely
        // and lands on Home; #71 recovery restores the crashed page.
        var navigateTo = restoreUrl ?? SafeModePolicy.StartupUrl(_safeMode, startupUrl);
        if (UrlPolicy.ClassifyNavigation(navigateTo) == LinkDisposition.InApp)
            targetTab.LastGoodUrl = navigateTo;
        RecordTabSessionChange();
        if (_safeMode && restoreUrl is null)
            _log.Info("Safe mode: starting at the Muse home page (no last-page restore, update check skipped)");
        targetTab.Status = _safeMode && ReferenceEquals(targetTab, _tabs[0])
            ? "Safe mode — Loading Muse…"
            : "Loading Muse…";
        core.Navigate(navigateTo);
        RefreshTabStrip();
        if (ReferenceEquals(targetTab, _activeTab))
            SetStatus(targetTab.Status);
        // R2: the startup arrangement (pending workspace apply /
        // crash-journal restore / startup workspace), once, on the
        // first real init — the recovery recreate passes a restore
        // URL and skips it. Dispatched so the window is fully up
        // before anything opens windows or asks a question; a hidden
        // (tray) start defers it to the first real show, so nothing
        // pops at sign-in (the S7/S11 hidden-start contract).
        if (restoreUrl is null && ReferenceEquals(targetTab, _tabs[0]) && !_startupArrangementHandled)
        {
            if (IsVisible)
                _ = Dispatcher.BeginInvoke(new Action(RunStartupArrangement));
            else
                _startupArrangementDeferred = true;
        }

        string envVersion()
        {
            try { return CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch { return Strings.Get("main.unknown_version"); }
        }
    }

    /// <summary>
    /// For the --smoke-test mode: waits until WebView2 initialization has
    /// succeeded (the Loaded handler runs it) or failed, up to a timeout.
    /// Navigation success is deliberately not required — CI networks vary;
    /// what the smoke test proves is that the window constructs AND the
    /// WebView2 environment/controller come up on a real machine image.
    /// </summary>
    public async Task<bool> WaitForWebViewReadyAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (_webReady && Browser.CoreWebView2 is not null)
                return true;
            if (_webInitFailed)
                return false;
            await Task.Delay(250);
        }
        return false;
    }

    private BrowserTabState? FindTabForWebViewEvent(object? sender)
    {
        if (sender is not CoreWebView2 source)
            return null;
        return _tabs.FirstOrDefault(tab => ReferenceEquals(tab.Browser.CoreWebView2, source));
    }

    private bool IsKnownWebViewEvent(object? sender, bool includeRetryView = false) =>
        FindTabForWebViewEvent(sender) is not null
        || includeRetryView
            && sender is CoreWebView2 source
            && RetryBrowser?.CoreWebView2 is { } retry
            && ReferenceEquals(source, retry);

    private bool IsCurrentWebViewEvent(object? sender) =>
        ReferenceEquals(FindTabForWebViewEvent(sender), _activeTab);

    private void OnHistoryChanged(object? sender, object e)
    {
        if (IsCurrentWebViewEvent(sender))
            UpdateNavButtons();
    }

    private void UpdateFindCountFor(CoreWebView2 source)
    {
        if (ReferenceEquals(source, Browser?.CoreWebView2))
            UpdateFindCount();
    }

    private void OnZoomFactorChanged(object? sender, object e)
    {
        if (ReferenceEquals(sender, Browser))
            ZoomLabel.Text = ZoomMath.FormatPercent(Browser.ZoomFactor);
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        var tab = FindTabForWebViewEvent(sender);
        if (tab is null)
        {
            e.Cancel = true;
            return;
        }
        if (UrlPolicy.ClassifyNavigation(e.Uri) == LinkDisposition.Block)
        {
            e.Cancel = true;
            _log.Warn($"Blocked navigation: {UrlPolicy.RedactForLog(e.Uri)}");
            RecordPrivacy(PrivacyEventCategory.BlockedNavigation, SchemeOf(e.Uri), HostOf(e.Uri));
            tab.Status = "Navigation blocked";
            if (ReferenceEquals(tab, _activeTab))
                SetStatus("That link can't open inside MuseDesktop");
        }
        else
        {
            tab.Status = "Loading…";
            if (ReferenceEquals(tab, _activeTab))
                SetStatus("Loading Muse…");
        }
        RefreshTabStrip();
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        var tab = FindTabForWebViewEvent(sender);
        if (tab is null)
            return;
        var src = tab.Browser.Source?.ToString();
        if (e.IsSuccess)
        {
            tab.Status = "Ready";
            tab.PageTitle = tab.Browser.CoreWebView2.DocumentTitle ?? "Muse";
            if (src is not null)
            {
                tab.LastGoodUrl = src;
                tab.History.Record(src, tab.PageTitle);
            }
            if (ReferenceEquals(tab, _tabs[0]))
                RecordFirstNavigation();
            RefreshTabStrip();
            if (!ReferenceEquals(tab, _activeTab))
            {
                RecordTabSessionChange();
                return;
            }

            Overlay.Visibility = Visibility.Collapsed;
            SetStatus(Strings.Get("status.ready"));
            // S8 #71/#76: a successful load closes the recovery
            // incident and refills both automatic budgets.
            _recovery.OnPageLoaded();
            if (_watchdog.OnPageLoaded() == WatchdogDecision.HideHungPrompt)
                WatchdogBanner.Visibility = Visibility.Collapsed;
            if (_journal is { BecameHealthy: false })
            {
                _journal.BecameHealthy = true;
                UpdateSessionJournal();
            }
            _lastGoodUrl = src;
            _micGrantedThisSession = false;
            _tray.OnActivityChanged();
            SaveSettings();
            _ = ApplyPageStyleAsync();
            if (_pendingBookmarkSnippet is not null)
            {
                var snippet = _pendingBookmarkSnippet;
                _pendingBookmarkSnippet = null;
                _ = FindBookmarkedMessageAsync(snippet);
            }
        }
        else
        {
            tab.Status = "Load failed";
            if (src is not null)
                tab.History.NoteClosedPage(src);
            RefreshTabStrip();
            if (!ReferenceEquals(tab, _activeTab))
            {
                RecordTabSessionChange();
                return;
            }
            _recovery.OnLoadFailed();
            _log.Warn($"Navigation failed: {e.WebErrorStatus} for {UrlPolicy.RedactForLog(src)}");
            ShowOverlay(
                Strings.Get("main.couldnt_be_reached"),
                LoadFailureClassifier.MessageFor(e.WebErrorStatus.ToString()),
                "Retry", null);
            SetStatus($"Load failed: {e.WebErrorStatus}");
            RecordTabSessionChange();
        }
        UpdateNavButtons();
    }

    /// <summary>S8 #73: the first navigation of the launch completes the startup timings — record, persist, and log them once.</summary>
    private void RecordFirstNavigation()
    {
        if (_firstNavigationRecorded)
            return;
        _firstNavigationRecorded = true;
        if (_startupClock is null)
            return;
        _startupClock.MarkFirstNavigation();
        try
        {
            var runs = StartupTimingsStore.Load(AppPaths.StartupTimingsPath);
            StartupTimingsStore.Add(runs, _startupClock.Snapshot());
            StartupTimingsStore.Save(AppPaths.StartupTimingsPath, runs);
            _log.Info($"Startup timings: {_startupClock.Snapshot().Describe()}");
            RecordLaunchMeasurement(_startupClock.Snapshot().FirstNavigationMs ?? 0);
        }
        catch (Exception ex)
        {
            _log.Warn($"Saving startup timings failed: {ex.Message}");
        }
    }

    /// <summary>
    /// For the --smoke-test mode: the smoke run waits for WebView2
    /// initialization only and exits before a real first navigation
    /// can complete, so no launch measurement would ever be recorded
    /// in CI. The smoke path calls this once the window is up and
    /// both panes are live. It marks that point as the launch's
    /// startup point and records the measurement through the same
    /// path a real first navigation uses — same Core record, same
    /// log line. No second format.
    /// </summary>
    public void RecordSmokeLaunchMeasurement() => RecordFirstNavigation();

    /// <summary>
    /// Take this launch's one performance measurement. Read the
    /// process memory once. Count the open tabs once. Write one line
    /// to run.log. Keep the record for the Diagnostics report.
    /// No timer. No polling. The cost is one read at launch.
    /// </summary>
    private void RecordLaunchMeasurement(long startupMs)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var measurement = LaunchMeasurement.FromBytes(
                startupMs, process.WorkingSet64, process.PrivateMemorySize64,
                _tabs.Count, DateTimeOffset.UtcNow);
            _lastLaunchMeasurement = measurement;
            _log.Info(measurement.ToLogLine());
        }
        catch (Exception ex)
        {
            _log.Warn($"Launch measurement failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Connectivity is back (S1 #10, unified in S8 #76): network
    /// address/availability changes and resume-from-sleep all land
    /// here, and the recovery coordinator decides whether the failed
    /// page gets its one automatic reload — so a flapping network
    /// cannot cause a retry loop, and no second mechanism can reload
    /// behind the coordinator's back.
    /// </summary>
    private void OnNetworkChanged(object? sender, EventArgs e) =>
        OnConnectivitySignal("Network changed");

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume)
        {
            OnConnectivitySignal("PC resumed from sleep");
            Dispatcher.BeginInvoke(new Action(() =>
            {
                WakeHeldDownloads();
                ReevaluateSchedules();
            }));
        }
    }

    private void OnConnectivitySignal(string source)
    {
        Dispatcher.Invoke(() =>
        {
            if (!_webReady)
                return;
            if (!NetworkInterface.GetIsNetworkAvailable())
                return;
            if (_recovery.OnConnectivityRestored(DateTimeOffset.UtcNow) != RecoveryDecision.ReloadPage)
                return;
            _log.Info($"{source} while a load failure was showing; auto-retrying once");
            OnReload(this, new RoutedEventArgs());
        });
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var sourceTab = FindTabForWebViewEvent(sender);
        if (sourceTab is null)
        {
            e.Handled = true;
            return;
        }
        // Audit (v0.5.0, S1 #11): middle-click and Ctrl+click on a link surface
        // here exactly like target=_blank / window.open — WebView2 exposes no
        // separate gesture path — so they inherit this same UrlPolicy routing.
        // Core tests (S1Tests.NewWindowPolicy_CoversMiddleAndCtrlClickHosts)
        // pin the classification for every host class. No gap found.
        e.Handled = true;
        switch (UrlPolicy.ClassifyNewWindow(e.Uri))
        {
            case LinkDisposition.InApp:
                sourceTab.Browser.CoreWebView2.Navigate(e.Uri);
                break;
            case LinkDisposition.ExternalBrowser:
                OpenExternal(e.Uri);
                if (ReferenceEquals(sourceTab, _activeTab))
                    SetStatus("Opened link in your browser");
                break;
            default:
                _log.Warn($"Blocked new-window request: {UrlPolicy.RedactForLog(e.Uri)}");
                RecordPrivacy(PrivacyEventCategory.BlockedNewWindow, SchemeOf(e.Uri), HostOf(e.Uri));
                if (ReferenceEquals(sourceTab, _activeTab))
                    SetStatus("That link was blocked");
                break;
        }
    }

    private void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        if (FindTabForWebViewEvent(sender) is null)
        {
            e.State = CoreWebView2PermissionState.Deny;
            e.Handled = true;
            return;
        }
        var kind = e.PermissionKind switch
        {
            CoreWebView2PermissionKind.Notifications => "notifications",
            CoreWebView2PermissionKind.Microphone => "microphone",
            _ => "other",
        };
        if (UrlPolicy.IsAutoGrantedPermission(e.Uri, kind))
        {
            e.State = CoreWebView2PermissionState.Allow;
            e.Handled = true;
            _log.Info($"Granted {kind} to {UrlPolicy.RedactForLog(e.Uri)}");
            if (e.PermissionKind == CoreWebView2PermissionKind.Microphone && !_micGrantedThisSession)
            {
                // S4 #35: remember the grant for the session — the
                // pinned SDK has no capture-state signal, so tray
                // suspend treats this as "voice may be live" until the
                // page navigates (which ends any capture it held).
                _micGrantedThisSession = true;
                _tray.OnActivityChanged();
                _log.Info("Microphone granted this session; tray suspend will stay out of the way until the page navigates");
            }
        }
        else
        {
            e.State = CoreWebView2PermissionState.Deny;
            e.Handled = true;
            _log.Info($"Denied {e.PermissionKind} for {UrlPolicy.RedactForLog(e.Uri)}");
            RecordPrivacy(PrivacyEventCategory.DeniedPermission, e.PermissionKind.ToString(), HostOf(e.Uri));
        }
    }

    /// <summary>OS window title: the app name and nothing else
    /// (SEAN, 2026-10-27 — supersedes the S1 #12 composition of page
    /// title + profile name). Kept as a method because callers refresh
    /// it on navigation/profile changes; the value never changes.</summary>
    private void ApplyWindowTitle()
    {
        Title = WindowTitle.Text;
    }

    private void OnSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        var tab = FindTabForWebViewEvent(sender);
        if (tab is null)
            return;
        var src = tab.Browser.Source?.ToString() ?? "";
        if (src.Length > 0 && UrlPolicy.ClassifyNavigation(src) == LinkDisposition.InApp)
            tab.LastGoodUrl = src;
        if (!ReferenceEquals(tab, _activeTab))
            return;
        AddressText.Text = Uri.TryCreate(src, UriKind.Absolute, out var u) ? u.Host : src;
        UpdateNavButtons();
        // v2.1.0: a route change retires a standing tidy offer —
        // it was about the composer the user just left.
        DismissTidyOffer();
        // v2.1.0: and it ends dictation and reading the same way —
        // they were about the conversation the user just left.
        StopVoiceFeatures();
    }

    private void OnFullScreenElementChanged(object? sender, object e)
    {
        if (!IsCurrentWebViewEvent(sender))
            return;
        // Page content (e.g. a video) asked for full screen.
        SetFullScreen(Browser.CoreWebView2.ContainsFullScreenElement);
    }

    /// <summary>
    /// Process failures (S8 #71/#80): the recovery coordinator decides —
    /// one automatic recovery per incident (reload the page for a
    /// renderer exit, recreate the web view for a browser exit), then
    /// the overlay. Non-fatal kinds (GPU, utility…) are WebView2's own
    /// to restart and only get logged; unresponsive renderers get the
    /// native Reload/Wait prompt instead of an automatic reload.
    /// </summary>
    private async void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        var tab = FindTabForWebViewEvent(sender);
        if (tab is null)
            return;
        if (!ReferenceEquals(tab, _activeTab))
        {
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                or CoreWebView2ProcessFailedKind.RenderProcessExited)
            {
                tab.WebReady = false;
                        tab.NeedsRecreate = true;
                tab.Status = "Renderer stopped — reload when selected";
            }
            else
            {
                tab.Status = e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
                    ? "Page not responding"
                    : $"WebView issue: {e.ProcessFailedKind}";
            }
            RefreshTabStrip();
            return;
        }
        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
        {
            if (_isLocked || _tray.IsSuspended)
                return;
            var watchdogDecision = _watchdog.OnRendererUnresponsive(DateTimeOffset.UtcNow);
            if (watchdogDecision == WatchdogDecision.ShowHungPrompt)
            {
                _log.Warn("WebView2 reported an unresponsive renderer — offering Reload / Wait (nothing is reloaded automatically)");
                WatchdogBanner.Visibility = Visibility.Visible;
                _activeTab.Status = "Page not responding";
                RefreshTabStrip();
            }
            return; // the runtime reports this native condition until the renderer recovers
        }
        _log.Error($"WebView2 process failed: {e.ProcessFailedKind} ({e.Reason})");
        var kind = Enum.TryParse<ProcessFailureKind>(e.ProcessFailedKind.ToString(), out var mapped)
            ? mapped
            : ProcessFailureKind.Other;
        var decision = _recovery.OnProcessFailed(kind, DateTimeOffset.UtcNow);
        switch (decision)
        {
            case RecoveryDecision.ReloadPage:
                _log.Info("Recovery: reloading the page automatically (one automatic recovery per incident)");
                SetStatus(Strings.Get("status.the_page_stopped_responding_reloading_it"));
                try { Browser.CoreWebView2.Navigate(_lastGoodUrl ?? UrlPolicy.HomeUrl); }
                catch (Exception ex)
                {
                    _log.Warn($"Recovery reload failed: {ex.Message}");
                    ShowCrashOverlay(e.ProcessFailedKind.ToString());
                }
                break;
            case RecoveryDecision.RecreateWebView:
                _log.Info("Recovery: recreating the web view automatically (one automatic recovery per incident)");
                SetStatus(Strings.Get("status.the_web_view_stopped_rebuilding_it"));
                await RecreateWebViewAsync();
                break;
            case RecoveryDecision.ShowFailureOverlay:
                _log.Warn("Recovery: automatic recovery already used for this incident — showing the failure overlay");
                ShowCrashOverlay(e.ProcessFailedKind.ToString());
                break;
            default:
                SetStatus(Strings.Format("status.web_view_problem", e.ProcessFailedKind));
                break;
        }
    }

    private void ShowCrashOverlay(string kindName)
    {
        _history.NoteClosedPage(_lastGoodUrl);
        ShowOverlay(
            Strings.Get("main.page_stopped_title"),
            Strings.Get("main.page_stopped_body"),
            Strings.Get("main.reload_claude"), null);
        SetStatus(Strings.Format("status.web_view_problem", kindName));
    }

    /// <summary>
    /// Recreate the web view after a browser-process exit (S8 #71):
    /// the WPF controls bound to the dead environment are disposed and
    /// replaced with a fresh control in the same shared environment;
    /// the rest of the window talks through the active tab state. The
    /// normal init then restores the last page. If a retry view exists,
    /// it is disposed too; a new
    /// hidden retry view is created only if a later retry needs it.
    /// </summary>
    private async Task RecreateWebViewAsync()
    {
        var restoreUrl = _lastGoodUrl ?? UrlPolicy.HomeUrl;
        try
        {
            var oldBrowser = Browser;
            _activeTab.Host.Child = null;
            try { oldBrowser.Dispose(); } catch { /* already dead — that's why we're here */ }
            var fresh = new Microsoft.Web.WebView2.Wpf.WebView2
            {
                DefaultBackgroundColor = ThemeManager.BrowserBackground,
            };
            System.Windows.Automation.AutomationProperties.SetName(fresh, Strings.Get("muse_web_content"));
            fresh.GotKeyboardFocus += OnBrowserGotKeyboardFocus;
            fresh.LostKeyboardFocus += OnBrowserLostKeyboardFocus;
            _activeTab.Browser = fresh;
            _activeTab.Host.Child = fresh;

            var oldRetry = RetryBrowser;
            if (oldRetry is not null)
            {
                ContentGrid.Children.Remove(oldRetry);
                try { oldRetry.Dispose(); } catch { /* same dead environment */ }
            }
            RetryBrowser = null; // recreate lazily only if a retry is requested

            _activeTab.WebReady = false;
            _activeTab.Status = "Recovering…";
            _retryWebReady = false;
            RefreshTabStrip();
            await InitWebViewAsync(restoreUrl, _activeTab);
            _log.Info($"Web view recreated; restored {UrlPolicy.RedactForLog(restoreUrl)}");
        }
        catch (Exception ex)
        {
            _log.Error($"Web view recreation failed: {ex}");
            ShowCrashOverlay("BrowserProcessExited");
        }
    }

    // ───────────────────── hung-page watchdog (S8 #80) ─────────────────────

    // WebView2's ProcessFailed event reports RenderProcessUnresponsive
    // natively. No periodic script execution or timeout timer is needed.

    private void OnWatchdogReload(object sender, RoutedEventArgs e)
    {
        _watchdog.OnReloadChosen();
        WatchdogBanner.Visibility = Visibility.Collapsed;
        _log.Info("Watchdog: user chose Reload");
        OnReload(this, new RoutedEventArgs());
    }

    private void OnWatchdogWait(object sender, RoutedEventArgs e)
    {
        _watchdog.Snooze(DateTimeOffset.UtcNow);
        WatchdogBanner.Visibility = Visibility.Collapsed;
        _log.Info("Watchdog: user chose Wait — native unresponsive notifications are snoozed for 2 minutes");
        _activeTab.Status = "Waiting — page not responding";
        RefreshTabStrip();
        SetStatus("Page left as-is — unresponsive notifications are snoozed for 2 minutes");
    }

    // ───────────────────────── context menu (v0.3.0) ─────────────────────────

    /// <summary>
    /// Adds link actions to WebView2's own context menu (which stays
    /// enabled): right-clicking a link gains "Open link in browser" —
    /// the same external-browser route the link policy uses — and
    /// "Copy link address".
    /// </summary>
    private void OnContextMenuRequested(object? sender, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        if (!IsCurrentWebViewEvent(sender))
            return;
        try
        {
            var target = e.ContextMenuTarget;
            if (!target.HasLinkUri || string.IsNullOrWhiteSpace(target.LinkUri))
                return;
            var linkUri = target.LinkUri;
            var env = Browser.CoreWebView2.Environment;

            var openItem = env.CreateContextMenuItem(
                Strings.Get("main.open_link_browser"), null, CoreWebView2ContextMenuItemKind.Command);
            openItem.CustomItemSelected += (_, _) => OpenExternal(linkUri);

            var copyItem = env.CreateContextMenuItem(
                Strings.Get("main.copy_link"), null, CoreWebView2ContextMenuItemKind.Command);
            copyItem.CustomItemSelected += (_, _) =>
            {
                try { System.Windows.Clipboard.SetText(linkUri); }
                catch { /* clipboard busy — nothing sensible to do */ }
            };

            e.MenuItems.Insert(0, openItem);
            e.MenuItems.Insert(1, copyItem);
        }
        catch (Exception ex)
        {
            _log.Warn($"Context menu extension failed: {ex.Message}");
        }
    }

    // ─────────────────── v0.11.0 Slice 7 (privacy & security) ───────────────────

    /// <summary>The host of a URL for the privacy counters ("" when unparsable — the counter then reads as scheme-only).</summary>
    private static string? HostOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;

    /// <summary>The scheme of a URL for the privacy counters ("unknown" when unparsable).</summary>
    private static string SchemeOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Scheme : "unknown";
}
