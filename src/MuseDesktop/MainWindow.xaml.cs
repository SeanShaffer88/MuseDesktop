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
    // Microsoft's official Evergreen bootstrapper link (see DECISIONS.md).
    private const string WebView2BootstrapperUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    private readonly AppSettings _settings;
    private readonly DiagnosticLog _log;
    private readonly DownloadTracker _downloads;
    private readonly TrayController _tray;
    private bool _reallyExit;

    // Each tab owns its live WebView2 and navigation state; the window
    // exposes only one active page at a time.
    private sealed class BrowserTabState
    {
        public BrowserTabState(
            Microsoft.Web.WebView2.Wpf.WebView2 browser,
            System.Windows.Controls.Border host)
        {
            Browser = browser;
            Host = host;
        }
        public Microsoft.Web.WebView2.Wpf.WebView2 Browser { get; set; }
        public System.Windows.Controls.Border Host { get; }
        public NavigationHistory History { get; } = new();
        public string PageTitle { get; set; } = "New tab";
        public bool WebReady { get; set; }
        public bool NeedsRecreate { get; set; }
        public string Status { get; set; } = "Starting…";
        public string? LastGoodUrl { get; set; }
    }

    private const int MaxOpenTabs = 10;
    private readonly List<BrowserTabState> _tabs = new();
    private BrowserTabState _activeTab = null!;
    private bool _restoringSessionTabs;
    private Task<CoreWebView2Environment>? _webEnvironmentTask;
    private Microsoft.Web.WebView2.Wpf.WebView2 Browser => _activeTab.Browser;
    private NavigationHistory _history => _activeTab.History;
    private bool _webReady
    {
        get => _activeTab.WebReady;
        set => _activeTab.WebReady = value;
    }
    private string _pageTitle
    {
        get => _activeTab.PageTitle;
        set => _activeTab.PageTitle = value;
    }
    private string? _lastGoodUrl
    {
        get => _activeTab.LastGoodUrl;
        set => _activeTab.LastGoodUrl = value;
    }

    // v0.5.0 (S1) — focus mode, find, auto-retry.
    private bool _focusMode;
    private bool _suppressNavClick;
    private DispatcherTimer? _navPressTimer;
    // R6 #154/#156: the mini window's state (open strip + a flag so
    // its Closed handler can tell "user closed the strip" from "the
    // app closed it"), the page favicon's PNG bytes mirrored for the
    // strip, and this window's session-only opacity (never persisted;
    // Core's policy decides what may actually render).
    private MiniWindow? _miniWindow;
    private bool _miniMode;
    private byte[]? _faviconPng;
    private double _windowOpacity = 1.0;
    private bool _webInitFailed;
    // R5B #202: the snippet a bookmark jump is hunting, set when the
    // jump navigates and consumed by the next completed navigation.
    private string? _pendingBookmarkSnippet;
    // v2.1.0: the draft meter + tidy paste state. The tracked text is
    // the latest the bridge's draft channel delivered (the user's own
    // unsent words — held in memory only, never logged); the pending
    // flag is the length-only long-paste report waiting for that
    // draft to arrive; the meter line is what the status bar shows
    // and the Compact Focus pill appends.
    private string _currentDraftText = "";
    private string _draftMeterText = "";
    private bool _longPastePending;
    // v2.1.0: the app's own voice paths — Windows speech
    // recognition dictating into the composer, Windows speech
    // synthesis reading the last answer aloud. The engines live
    // in VoiceEngines.cs; dictated words and answer text pass
    // through them and are never logged.
    private readonly DictationEngine _dictation = new();
    private readonly ReadAloudEngine _readAloud = new();
    // M5: the read-aloud control bar (Concept A) — one pill per
    // main window, built at the first reading, hidden between
    // readings, and null again if it is ever closed on its own.
    private ReadAloudBarWindow? _readAloudBar;
    // v2.1.0: the quick-attach strip's live bits — watchers on the
    // two recent-file folders (events only, never polling), the
    // debounce that turns a burst of folder events into one strip
    // refresh, and the manual chip-drag state (see the quick-attach
    // section below for why the drag is the shell's own tracking
    // rather than OLE drag-and-drop).
    private readonly List<System.IO.FileSystemWatcher> _quickAttachWatchers = new();
    private System.Windows.Threading.DispatcherTimer? _quickAttachDebounce;
    private bool _quickAttachSetupDone;
    private bool _quickAttachHasContent;
    private System.Windows.Controls.Button? _quickAttachDragChip;
    private bool _quickAttachDragging;
    private bool _quickAttachSuppressClick;
    private System.Windows.Point _quickAttachDragStart;
    private System.Windows.Media.Brush? _webFocusRingBrushBeforeDrag;
    // R7C: the approval-beep policy (Core) — fed by the bridge
    // watcher's appeared/gone reports; it decides, the shell sounds.
    // R7C2: a slow tick asks the policy for reminder beeps while a
    // card waits; every verdict is logged (presence/reason only).
    private readonly ApprovalAttentionPolicy _approvalAttention = new();
    // R8: the approval toast channel — the beep's sibling, fed by
    // the same policy verdicts. Its own failures are logged inside
    // the notifier, which then disables itself for the session.
    private readonly NotifyKitToastNotifier _approvalToastNotifier;
    private DispatcherTimer? _approvalTimer;
    private ApprovalBeepOutcome? _lastApprovalTickOutcome;
    private bool _isFullScreen;
    private WindowState _preFullScreenState;
    private WindowStyle _preFullScreenStyle;

    // v0.2.0 — update check (the check itself lives in UpdateService)
    private bool _checkingUpdate;
    private string? _updateTag;
    private string? _updateUrl;
    // v0.13.0 (S9 #81/#88) — the full selected release (assets included),
    // so the ⋯ item opens the in-app update window instead of the
    // browser; the page URL stays as the window's fallback.
    private GitHubRelease? _updateRelease;

    // v0.3.0 — the active profile's WebView2 data folder (per-profile sign-ins).
    private readonly string _profileDir;

    // v0.6.0 (S2) — taskbar progress mirror (#19), its latched failure
    // state, and the hidden retry web view's readiness (#15).
    private TaskbarProgress? _taskbar;
    private bool _downloadError;
    private bool _retryWebReady;
    private bool _screenshotPicking;
    private Microsoft.Web.WebView2.Wpf.WebView2? RetryBrowser;

    // v1.4.0 (R4) — downloads round 2: downloads held by the quiet-hours
    // gate (#132; URIs in memory only, the S2 #15 discipline — exiting
    // forgets them), the batch queue (#134), auto-retry attempt counts
    // per target path (#139), the bandwidth governor (#132), and the
    // event-driven queues and their one-shot deadline wakeup.
    private readonly List<(string Uri, string FileName, DateTimeOffset NextChanceUtc)> _heldDownloads = new();
    private readonly Queue<BatchLink> _batchQueue = new();
    private readonly Dictionary<string, int> _autoRetryAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly BandwidthGovernor _bandwidthGovernor = new();
    private DispatcherTimer? _heldDownloadWakeTimer;
    private DispatcherTimer? _bandwidthGovernorTimer;
    private bool _downloadPumpBusy;

    // v0.8.0 (S4) — attention signal from the page title (#31/#39) and
    // the microphone-grant heuristic for tray suspend (#35). The pinned
    // WebView2 SDK exposes no microphone-capture state (see DECISIONS),
    // so a grant is remembered for the session and treated as "a voice
    // session may be live" until the page navigates.
    private AttentionSignal _lastAttention = AttentionSignal.None;
    private bool _micGrantedThisSession;

    // v0.11.0 (S7) — privacy: the Settings gateway to the live profile,
    // the counts-only privacy report state, and this session's
    // certificate-error decisions (#69: per host, session-only, never
    // persisted — a restart forgets every "continue anyway").
    private readonly WebPrivacyGateway _privacyGateway;
    private readonly PrivacyStats _privacyStats;
    private readonly Dictionary<string, bool> _certDecisions = new();

    // S7 #64 — app lock state. _isLocked is the gate every surface
    // checks; _initDeferred marks the startup case (locked before the
    // web view ever initialized — unlock runs the deferred init, so no
    // page ever renders or navigates pre-unlock); _lockThrottle is
    // shared by every lock screen this session, so closing and
    // reopening one doesn't reset the wrong-try count.
    private bool _isLocked;
    private bool _initDeferred;
    private readonly AppLockThrottle _lockThrottle = new();
    private LockWindow? _lockWindow;

    // The guided field pass (Diagnostics): one modeless window,
    // created on first open and reactivated after — its checks are
    // done in this window (or with it closed to the tray), so it
    // must never be a second instance or a modal block.
    private FieldPassWindow? _fieldPassWindow;

    // The context packs manager (v2.1.0): one modeless window,
    // created on first open and reactivated after — packs are
    // edited alongside conversations, not behind a modal block.
    private ContextPacksWindow? _contextPacksWindow;

    // Compare mode (v2.1.0): one modeless window, reactivated on
    // reopen like the field pass — the two panes are a working
    // surface the user keeps beside the main window, not a dialog.
    private CompareWindow? _compareWindow;
    private DualWindow? _dualWindow;
    private bool _dualRestoreChecked;
    // Session-only signed URIs; never logged or persisted. The hidden retry
    // view belongs to the main account and must not retry another account.
    private readonly HashSet<string> _dualNonActiveDownloadUris = new(StringComparer.Ordinal);

    // Quick ask: one modeless corner card, reactivated on re-summon
    // while open; a fresh summon after it closed starts a fresh
    // conversation (the one-off contract). Its global hotkey is a
    // third RegisterHotKey on this handle, beside show/hide and
    // quick note.
    private QuickAskWindow? _quickAskWindow;
    private GlobalHotkeyManager? _quickAskHotkeyManager;

    // R3 #122/#123 — the per-profile PIN gate for hidden launches
    // (App hands over the launch profile's record; the first real
    // show presents it, after the global lock) and the profile
    // schedule's one-shot timer. The profile throttle is separate from
    // the app lock's: they are different credentials.
    private AppLockRecord? _pendingProfileLockRecord;
    private readonly AppLockThrottle _profileLockThrottle = new();
    private LockWindow? _profileLockWindow;
    private DispatcherTimer? _scheduleTimer;
    private bool _schedulePromptOpen;
    private bool _scheduleWaitingForDownloads;

    // v1.0.0 (S11) — the global show/hide hotkey (#96: its manager
    // owns the RegisterHotKey registration on this window's handle),
    // the launch intent queued behind the lock (#99/#100: one slot,
    // last wins), and the drop-hint/focus state of the web frame ring
    // (#98 + the S6 #58 focus ring share the one border).
    private GlobalHotkeyManager? _hotkeyManager;
    private readonly PendingIntentQueue _pendingIntents = new();

    // v1.5.0 (R5) — focus & productivity (#141–#150): the focus timer
    // and the per-profile session timer (both Core state machines,
    // ticked only while a timer is active), the session-only window groups
    // (#144), the command scheduler's bookkeeping (#147: startup rules
    // stay pending until the first unlocked tick), and the quick-note
    // hotkey's manager (#148 — a second registration on this handle).
    private readonly FocusTimer _focusTimer = new();
    private SessionTimer? _sessionTimer;
    private readonly WindowGroupSet _windowGroups = new();
    private GlobalHotkeyManager? _noteHotkeyManager;
    private DispatcherTimer? _productivityTimer;
    private bool _schedulerStartupPending = true;
    private int _focusMinutesDrained;
    private int _sessionMinutesDrained;
    private WindowState _focusPrevState = WindowState.Normal;
    private string _lastTimerTrayText = "";
    private bool _browserFocused;
    private bool _dropHintOn;

    // v1.1.0 (R1) — the command palette (#101), the window switcher
    // (#103), and the window tracking both stand on: secondary
    // windows register in _trackedWindows so the palette and the
    // switcher see every open window, and the MRU list remembers the
    // order the windows were last used in.
    private readonly WindowMruList _windowMru = new();
    private readonly Dictionary<Window, string> _trackedWindows = new();
    private int _secondarySeq;

    // v1.2.0 (R2) — workspaces & sessions (#111–#120): the session
    // journal this launch maintains (rewritten as the arrangement
    // changes; its CleanExit flag is the next launch's crash
    // evidence), the one-shot startup arrangement (pending apply /
    // crash restore / auto-save / startup workspace — deferred while
    // the window starts hidden, like the S11 intent queue), and the
    // active workspace's accent override (#115: session-only, applied
    // over the settings accent via a clone, never written into it).
    private SessionJournal? _journal;
    private bool _startupArrangementHandled;
    private bool _startupArrangementDeferred;
    private string? _workspaceAccentKey;

    // v0.12.0 (S8) — reliability: ONE recovery coordinator (#71/#76)
    // decides every automatic reload/recreate (the S1 network retry
    // and the ProcessFailed handler used to keep separate flags); the
    // hung-page watchdog (#80); safe mode (#72); startup timings
    // (#73); the tray-suspend memory pair (#74); runtime health (#78).
    private AnnouncementHistory _announcementHistory = new();
    private readonly RecoveryCoordinator _recovery = new();
    private readonly WatchdogPolicy _watchdog = new();
    private readonly bool _safeMode;
    private readonly StartupClock? _startupClock;
    private bool _firstNavigationRecorded;
    private LaunchMeasurement? _lastLaunchMeasurement;
    private MemorySnapshot? _memBeforeSuspend;
    private MemorySnapshot? _memAfterResume;
    private RuntimeHealthResult? _runtimeHealth;

    /// <summary>True while the app lock is engaged (the shell checks this before showing any content surface).</summary>
    public bool IsLocked => _isLocked;

    public MainWindow(AppSettings settings, DiagnosticLog log, bool lockedAtStart = false,
        bool safeMode = false, StartupClock? startupClock = null)
    {
        _settings = settings;
        _log = log;
        _approvalToastNotifier = new NotifyKitToastNotifier(log);
        _safeMode = safeMode;
        _startupClock = startupClock;
        // Locked-at-start is only ever the background (tray) launch
        // path — visible launches pass App's modal startup gate first.
        // The double check keeps a stray flag from locking an app
        // whose lock was removed.
        _isLocked = lockedAtStart && AppLock.IsLockActive(settings);
        _profileDir = AppPaths.ProfileDir(settings.ActiveProfileId);
        InitializeComponent();
        _activeTab = new BrowserTabState(InitialBrowser, WebFocusRing);
        _tabs.Add(_activeTab);
        InitialBrowser.GotKeyboardFocus += OnBrowserGotKeyboardFocus;
        InitialBrowser.LostKeyboardFocus += OnBrowserLostKeyboardFocus;
        RefreshTabStrip();

        // v0.9.0 (S5): the web view's pre-load background follows the
        // shell palette (App applied the theme before constructing us),
        // the toolbar strips are rebuilt from the user's layout (#45),
        // shell text is scaled (#46), and later theme changes re-sync
        // the title bar + web background.
        Browser.DefaultBackgroundColor = ThemeManager.BrowserBackground;
        ApplyToolbarLayout();
        ApplyDensity();
        ShellTextScaling.Apply(this, _settings.ShellFontScale);
        // R6 #153: chrome density rides with the text scale (Core's
        // DensityMetrics owns the numbers).
        ApplyDensity();
        ThemeManager.Changed += OnThemeChanged;

        // S7: the privacy gateway Settings talks to (clear data,
        // permissions, site data), and the privacy report's counters.
        _privacyGateway = new WebPrivacyGateway(
            () => _webReady ? Browser.CoreWebView2 : null,
            () => _settings.ActiveProfileId,
            () => new System.Windows.Interop.WindowInteropHelper(this).Handle,
            _log,
            OnActiveProfileCleared);
        try { _privacyStats = PrivacyStatsStore.Load(AppPaths.PrivacyStatsPath); }
        catch { _privacyStats = new PrivacyStats(); }

        _downloads = new DownloadTracker(_log, SetStatus, record =>
        {
            // Completed AND failed records land in history (S2 #16),
            // honoring the configured cap.
            try { DownloadHistoryStore.Add(AppPaths.DownloadsHistoryPath, record, _settings.DownloadHistoryCap); }
            catch (Exception ex) { _log.Warn($"Download history save failed: {ex.Message}"); }
            // R4: completion follow-ups (auto-sort #131, quota #140).
            if (record.State == DownloadRecordState.Completed)
                OnDownloadCompletedPost(record);
        }, NotifyDownloadComplete);
        _downloads.ActiveChanged += active =>
        {
            CancelDownloadButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            if (active) StatusText.ToolTip = "";
        };
        _downloads.Completed += () => StatusText.ToolTip = Strings.Get("ui.click_to_open_the_file");
        // S2 #19: taskbar progress mirror. A failure latches the Error
        // state until the next download starts.
        _downloads.Started += () => { _downloadError = false; UpdateTaskbarProgress(); };
        _downloads.Failed += () => { _downloadError = true; UpdateTaskbarProgress(); };
        _downloads.Changed += UpdateTaskbarProgress;
        // R4: queue work follows tracker lifecycle events; quiet-hours
        // holds use one one-shot wakeup for their earliest deadline. The
        // governor has its own active-transfer-only sampling wakeup.
        _downloads.Failed += OnDownloadFailedAutoRetry;
        _downloads.Completed += PumpBatchQueue;
        _downloads.Failed += PumpBatchQueue;
        _downloads.CapacityChanged += PumpBatchQueue;
        _downloads.Started += PumpBatchQueue;
        _downloads.Started += ScheduleBandwidthGovernor;
        _downloads.Changed += ScheduleBandwidthGovernor;
        _downloads.ActiveChanged += active =>
        {
            if (!active)
            {
                _bandwidthGovernorTimer?.Stop();
                PumpHeldDownloads();
                PumpBatchQueue();
                Dispatcher.BeginInvoke(new Action(ReevaluateSchedules));
            }
        };
        _heldDownloadWakeTimer = new DispatcherTimer { IsEnabled = false };
        _heldDownloadWakeTimer.Tick += (_, _) =>
        {
            _heldDownloadWakeTimer.Stop();
            PumpHeldDownloads();
        };
        _bandwidthGovernorTimer = new DispatcherTimer { IsEnabled = false };
        _bandwidthGovernorTimer.Tick += (_, _) =>
        {
            _bandwidthGovernorTimer.Stop();
            ApplyBandwidthGovernor();
            if (_downloads.IsTransferring || _bandwidthGovernor.GovernorPausedIds.Count > 0)
                ScheduleBandwidthGovernor();
        };

        _tray = new TrayController(
            _log, Dispatcher,
            ShowFromTray,
            () => { if (_webReady) Browser.Reload(); },
            ExitApp,
            () => _settings.SuspendWhenInTray,
            () => _webReady,
            () => _downloads.IsTransferring,
            TrySuspendWebViewAsync,
            ResumeWebView,
            () => _settings.Profiles,
            () => _settings.ActiveProfileId,
            id => SwitchToProfileFromMenu(id),
            OpenDownloadsFromTray,
            OpenSettingsWindow,
            () => OnOpenInNewWindow(this, new RoutedEventArgs()),
            OpenRecentDownload,
            RecentDownloadsForTray,
            () => _settings.TraySuspendTimeout,
            () => _micGrantedThisSession,
            () => _settings.TraySingleClickRestore,
            CurrentNotificationSuppression,
            () => _isLocked,
            () => AppLock.IsLockActive(_settings),
            LockNow,
            quickDictate: QuickDictate,
            openPalette: () => OpenPalette(compact: true),
            workspaces: () => _settings.Workspaces,
            activeWorkspaceId: () => _settings.ActiveWorkspaceId,
            applyWorkspace: id => ApplyWorkspaceById(id),
            profileGroups: () => _settings.ProfileGroups,
            trayIconStyle: () => _settings.TrayIconStyle,
            trayOverlayStyle: () => _settings.TrayCountOverlay,
            openActivityCenter: OpenActivityCenter,
            quickAsk: OpenQuickAsk,
            quickAskEnabled: () => _settings.QuickAskEnabled);
        _downloads.Started += _tray.OnActivityChanged;
        _downloads.CapacityChanged += _tray.OnActivityChanged;
        _downloads.TransferStateChanged += _tray.OnActivityChanged;


        // S6 #54: live regions for assistive-tech announcements, and
        // the download events that feed them (the wording is Core's).
        Announcer.Register(LiveRegionPolite, LiveRegionAssertive);
        // R7 #169: the announcement center — the per-type switches
        // and the history live here now; download news is kinded so
        // the Downloads switch governs it. The wording still mirrors
        // Core's AnnouncementText (pinned against the catalog).
        _announcementHistory = AnnouncementHistoryStore.Load(AppPaths.AnnouncementHistoryPath);
        Announcer.Configure(() => _settings, _announcementHistory);
        _downloads.Completed += () =>
        {
            if (_downloads.CompletedPath is { } path)
                Announcer.Kind(AnnouncementKind.Downloads,
                    Strings.Format("announce.download.completed", Path.GetFileName(path)));
        };
        _downloads.Failed += () =>
            Announcer.Kind(AnnouncementKind.Downloads,
                _downloads.LastFailedReason is { } reason
                    ? Strings.Format("announce.download.failed_reason",
                        _downloads.LastFailedName ?? Strings.Get("announce.a_download"), reason)
                    : Strings.Format("announce.download.failed",
                        _downloads.LastFailedName ?? Strings.Get("announce.a_download")),
                assertive: true);

        // S6 #58: the ring around the web view lights up while
        // keyboard focus is inside the page, so a keyboard user can
        // always tell page focus from shell focus. (Named handlers,
        // not lambdas: the S8 #71 recreate path re-attaches them to
        // the replacement control.)
        Browser.GotKeyboardFocus += OnBrowserGotKeyboardFocus;
        Browser.LostKeyboardFocus += OnBrowserLostKeyboardFocus;

        PinItem.IsChecked = _settings.AlwaysOnTop;
        Topmost = _settings.AlwaysOnTop;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        // S8 #76: availability changes and resume-from-sleep feed the
        // same recovery signal as address changes — one coordinator
        // decides whether a failed page gets its one automatic reload.
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SetWindowIcon();
        ApplySavedPlacement();
        _tray.Build();
        if (_isLocked)
            _tray.SetLocked(true);
        RefreshProfileIndicator();
        // R2 #115/#119: the ⋯ menu's workspace list, and the active
        // workspace's accent override if the last session left one.
        RebuildWorkspacesMenu();
        // R5B #206: the ⋯ menu's snippet list, from the active profile's store.
        RebuildSnippetsMenu();
        ApplyWorkspaceAccent();
        // Schedule scans are replaced by one wakeup at the nearest actual
        // rule boundary (or command deadline); time changes, resume,
        // unlock, settings edits, and relevant lifecycle events re-evaluate.
        _scheduleTimer = new DispatcherTimer { IsEnabled = false };
        _scheduleTimer.Tick += (_, _) =>
        {
            _scheduleTimer.Stop();
            ReevaluateSchedules();
        };

        // Countdown rendering runs at one-second resolution only while
        // a focus/session countdown is active; it is stopped when idle.
        _productivityTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1), IsEnabled = false };
        _productivityTimer.Tick += (_, _) => OnProductivityTick();
        Microsoft.Win32.SystemEvents.TimeChanged += OnSystemTimeChanged;


        // R7C2: reminder beeps — while an approval card waits and
        // the user is elsewhere, Core's policy is asked every few
        // seconds whether the 20 s reminder is due.
        _approvalTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _approvalTimer.Tick += (_, _) => OnApprovalAttentionTick();
        _approvalTimer.Start();
        Loaded += OnLoaded;
        Closing += OnClosing;
        // v2.1.0: the quick-attach strip — folder watchers start
        // here (the settings are loaded, the tree exists) and die
        // with the window; activation refreshes the strip, since
        // arriving back is when new files and a freshly copied
        // image matter.
        SetupQuickAttach();
        Closed += (_, _) => DisposeQuickAttachWatchers();
        // v2.1.0: the voice engines' events — dictation results
        // arrive on engine threads (the handlers marshal), the
        // reader's arrive on this dispatcher by its own contract.
        _dictation.Recognized += OnDictatedText;
        _dictation.Ended += OnDictationEnded;
        _readAloud.Finished += OnReadingFinished;
        _readAloud.Failed += OnReadingFailed;
        Closed += (_, _) => _hotkeyManager?.Dispose();
        Closed += (_, _) => _noteHotkeyManager?.Dispose();
        Closed += (_, _) => _quickAskHotkeyManager?.Dispose();
        Closed += (_, _) => _lifetimeCancellation.Dispose();
        Closed += (_, _) => _approvalToastNotifier.Dispose();
        // R8: the toast identity errand — the Start Menu shortcut
        // stamped with the app's AppUserModelID, ensured off the UI
        // thread. Toasts are its only reason to exist, so it runs
        // only when the toast channel is on.
        // A portable copy skips it: the shortcut is a host file the
        // PortableApps.com Launcher cannot clean up (PAL owns
        // registry keys, not files the app creates on the host), and
        // it would point at a path that moves with the stick.
        // Portable toasts fall back to NotifyKit's own channel.
        if (_settings.ApprovalToastEnabled && !AppPaths.IsPortable)
            _ = Task.Run(() => AppUserModelId.Ensure(_log));
        PreviewKeyDown += OnPreviewKeyDown;
        // R1 #103: the main window is the MRU list's permanent first
        // citizen — touched here so the switcher always knows it.
        _windowMru.Touch("main");
        Activated += (_, _) =>
        {
            _windowMru.Touch("main");
            ReevaluateSchedules();
            RefreshQuickAttachStrip();
        };
    }

    /// <summary>
    /// S11 #96: the global hotkey hooks this window's handle — the
    /// handle that lives for the whole process (closing hides to the
    /// tray; it doesn't destroy the window), so the registration
    /// survives every hide/show cycle and is re-applied here and after
    /// each Settings OK.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hotkeyManager = new GlobalHotkeyManager(_log, OnGlobalHotkeyPressed,
            featureName: Strings.Get("hotkey.feature.global"));
        _hotkeyManager.Attach(this);
        _hotkeyManager.Apply(_settings);
        // R5 #148: the quick-note hotkey — a second registration on
        // the same handle, resolved by Core's QuickNoteHotkey (its own
        // id, its own gesture, never the show/hide combination).
        _noteHotkeyManager = new GlobalHotkeyManager(_log, OnQuickNoteHotkeyPressed,
            HotkeyNative.RegistrationIdQuickNote,
            settings => QuickNoteHotkey.Resolve(
                settings.QuickNoteHotkeyEnabled, settings.QuickNoteHotkeyGesture,
                settings.ShortcutOverrides, settings.GlobalHotkeyGesture),
            gesture => Strings.Format("hotkey.active_quick_note", gesture.DisplayText()),
            Strings.Get("hotkey.feature.quick_note"));
        _noteHotkeyManager.Attach(this);
        _noteHotkeyManager.Apply(_settings);
        // Quick ask: a third registration on the same handle. Its
        // gesture is FIXED (Ctrl+Shift+Space, Core's QuickAskHotkey)
        // and its enable is the feature switch itself — off retires
        // the registration along with the menu items.
        _quickAskHotkeyManager = new GlobalHotkeyManager(_log, OnQuickAskHotkeyPressed,
            HotkeyNative.RegistrationIdQuickAsk,
            settings => QuickAskHotkey.Resolve(
                settings.QuickAskEnabled, settings.ShortcutOverrides,
                settings.GlobalHotkeyGesture,
                settings.QuickNoteHotkeyEnabled, settings.QuickNoteHotkeyGesture),
            gesture => Strings.Format("quickask.hotkey_active", gesture.DisplayText()),
            Strings.Get("hotkey.feature.quick_ask"));
        _quickAskHotkeyManager.Attach(this);
        _quickAskHotkeyManager.Apply(_settings);
    }

    // ───────────────────────── lifecycle ─────────────────────────

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyDarkTitleBar();
        // S8 #73: the window is up — the first startup milestone.
        _startupClock?.MarkWindowShown();
        try
        {
            _taskbar = new TaskbarProgress(new WindowInteropHelper(this).Handle, _log);
        }
        catch (Exception ex) { _log.Warn($"Taskbar progress init failed: {ex.Message}"); }
        // S7 #64: locked at start (background launch) — the web view
        // does not initialize, let alone navigate, until unlock. The
        // deferred work runs in OnAppUnlocked.
        if (_isLocked)
        {
            _initDeferred = true;
            _log.Info("App lock is on — web view initialization waits for unlock");
            return;
        }
        await InitWebViewAsync();
        ReevaluateSchedules();
        // S8 #72: safe mode skips the automatic update check.
        MaybeAutoCheckForUpdates();
        MaybeRestoreDualWindow();
    }

    /// <summary>Started via --background: create the window, then park it in the tray.</summary>
    public void StartHidden()
    {
        Show();
        HideToTray(showBalloon: false);
    }

    public void ShowFromTray()
    {
        // S7 #64: while locked, "show the window" means the lock
        // screen — the main window (and its page) stays hidden.
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        // R6 #154: showing the main window ends mini mode — the
        // strip's whole job was to stand in for it.
        if (_miniMode)
            ExitMiniMode(showMain: false);
        // R3 #122: a profile PIN deferred from a hidden launch gates
        // the first real show — after the global lock above, so the
        // global credential is always asked first.
        if (_pendingProfileLockRecord is not null)
        {
            PresentProfileLockWindow();
            return;
        }
        _tray.OnShown();
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Focus();
        // S11: an intent that queued (behind the lock, or behind a
        // hidden cold start) applies once the window is actually up.
        DrainPendingIntent();
        // R2: a hidden start's deferred startup arrangement runs at
        // the first real show, once the web view exists to hold it.
        if (_startupArrangementDeferred && _webReady)
        {
            _startupArrangementDeferred = false;
            RunStartupArrangement();
        }
        MaybeRestoreDualWindow();
    }

    /// <summary>
    /// Apply the queued launch intent, if any (S11 #99/#100). The
    /// queue is single-slot last-wins and Take clears it first, so
    /// the re-entry through ApplyLaunchIntentNow → ShowFromTray
    /// finds an empty queue and stops.
    /// </summary>
    private void DrainPendingIntent()
    {
        if (_pendingIntents.Take() is not { } queued)
            return;
        _log.Info($"Applying the queued launch intent: {DescribeIntent(queued)}");
        ApplyLaunchIntentNow(queued);
    }

    /// <summary>
    /// File a launch intent away without acting on it or showing
    /// anything (S11): a cold start that begins hidden in the tray
    /// must not pop the lock screen or a window at sign-in (the S7
    /// hidden-start contract) — the intent applies at the first real
    /// show (or right after unlock, via the same drain).
    /// </summary>
    public void QueueLaunchIntent(LaunchIntent intent)
    {
        _pendingIntents.Offer(intent);
        _log.Info($"Launch intent queued for the first show: {DescribeIntent(intent)}");
    }

    private void HideToTray(bool showBalloon)
    {
        Hide();
        _tray.OnHidden(showBalloon);
        // S7 #64 trigger (c): hiding to the tray locks the app when
        // the sub-setting is on (it is by default). No lock UI yet —
        // it appears when the user next asks for the window.
        if (!_isLocked && _settings.AppLockOnTrayHide && AppLock.IsLockActive(_settings))
            EngageLock(presentUi: false);
    }

    // ── tray delegates (v0.8.0, S4 #32): the tray menu's window actions.
    // Each shows the window first where the action needs a visible
    // owner, then runs the exact handler the ⋯ menu uses — no
    // duplicated logic behind the tray's back.

    private void OpenDownloadsFromTray()
    {
        // S7 #64: the Downloads window is behind the lock too.
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        ShowFromTray();
        OnDownloads(this, new RoutedEventArgs());
    }

    /// <summary>Open Settings on a visible window (tray menu and the --settings launch flag, S4 #32/#33).</summary>
    public void OpenSettingsWindow()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        ShowFromTray();
        OnSettings(this, new RoutedEventArgs());
    }

    /// <summary>Open a finished download from the tray's recent list — the Downloads window's own open behavior.</summary>
    private void OpenRecentDownload(string fullPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Warn($"Tray open-download failed: {ex.Message}");
        }
    }

    private IReadOnlyList<DownloadRecord> RecentDownloadsForTray()
    {
        try { return DownloadHistoryStore.Load(AppPaths.DownloadsHistoryPath, 5); }
        catch (Exception ex)
        {
            _log.Warn($"Tray recent-downloads load failed: {ex.Message}");
            return Array.Empty<DownloadRecord>();
        }
    }

    /// <summary>
    /// The quiet-hours gate (S4 #38): Windows' Do Not Disturb state
    /// (best-effort registry read) plus the in-app schedule, decided in
    /// Core. Every MuseDesktop-owned notification surface — balloons
    /// via the tray, the attention flash here — consults this.
    /// </summary>
    private NotificationSuppression CurrentNotificationSuppression() =>
        NotificationPolicy.Evaluate(
            SystemNotificationState.DoNotDisturbActive(),
            _settings.QuietHoursEnabled,
            _settings.QuietHoursStartMinutes,
            _settings.QuietHoursEndMinutes,
            DateTimeOffset.Now);

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        // v2.1.0: any close — the tray hide included — ends
        // dictation and reading; neither outlives its window.
        StopVoiceFeatures();
        SaveSettings();
        if (!_reallyExit && _settings.CloseToTray)
        {
            e.Cancel = true;
            HideToTray(showBalloon: true);
            return;
        }
        // A true exit (unlike a close-to-tray hide) ends delayed shell
        // work as well; no retry should start while the app is closing.
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.TimeChanged -= OnSystemTimeChanged;
        _scheduleTimer?.Stop();
        _heldDownloadWakeTimer?.Stop();
        _bandwidthGovernorTimer?.Stop();
        _productivityTimer?.Stop();
        _lifetimeCancellation.Cancel();

        // R2 #117/#118: a graceful exit marks the journal clean — the
        // next launch tells it apart from a crash by this flag alone.
        // (A hide-to-tray above is not an exit: the app is still
        // running, and the journal stays live.)
        UpdateSessionJournal(cleanExit: true);
        _tray.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    private void ExitApp()
    {
        _reallyExit = true;
        Close();
    }

    /// <summary>The active profile object (never null after Sanitized).</summary>
    private AccountProfile? ActiveProfile() =>
        _settings.Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId);

    /// <summary>The zoom this launch runs at (S3 #26): the active profile's override, else the shared zoom. S6 #57: clamped to the extended range when that setting is on.</summary>
    private double EffectiveZoom() =>
        Profiles.EffectiveZoom(ActiveProfile(), _settings.ZoomFactor, _settings.ExtendedZoomRange);

    /// <summary>
    /// Where a zoom value belongs (S3 #26): when the active profile has a
    /// zoom override, zoom changes update the OVERRIDE and the shared
    /// zoom is left alone; without an override they update the shared
    /// zoom, as they always have.
    /// </summary>
    private void PersistZoom(double zoom)
    {
        var active = ActiveProfile();
        if (active?.ZoomFactor is not null)
            active.ZoomFactor = ZoomMath.Clamp(zoom, _settings.ExtendedZoomRange);
        else
            _settings.ZoomFactor = ZoomMath.Clamp(zoom, _settings.ExtendedZoomRange);
    }

    // ───────────────────────── placement / settings ─────────────────────────

    private void ApplySavedPlacement()
    {
        // Per-profile placement (v0.5.0, S1 #8): the active profile's entry,
        // migrated from the legacy global fields by Sanitized().
        var placement = _settings.ActivePlacement;
        Width = placement.Width;
        Height = placement.Height;
        if (placement.Left is { } left && placement.Top is { } top)
        {
            // Multi-monitor clamp (S6 #60): the saved spot is checked
            // against the monitors connected NOW (each converted to
            // DIPs at its own scale). A monitor that has gone away
            // since the placement was saved pulls the window onto the
            // primary instead of restoring it into the void; the
            // 80x40 minimum-visible rule matches the old virtual-screen
            // check this replaces.
            var saved = new ScreenRect(left, top, placement.Width, placement.Height);
            var clamped = PlacementClamp.Clamp(saved, MonitorRects.AllInDip());
            Left = clamped.Left;
            Top = clamped.Top;
            if (clamped != saved)
                _log.Info("Saved window placement was off the connected monitors; clamped onto the primary monitor");
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        if (placement.Maximized)
            WindowState = WindowState.Maximized;
        ZoomLabel.Text = ZoomMath.FormatPercent(EffectiveZoom());
    }

    private void SaveSettings()
    {
        try
        {
            var bounds = RestoreBounds;
            if (!bounds.IsEmpty)
            {
                _settings.SetActivePlacement(new WindowPlacement
                {
                    Left = bounds.Left,
                    Top = bounds.Top,
                    Width = bounds.Width,
                    Height = bounds.Height,
                    Maximized = WindowState == WindowState.Maximized,
                });
            }
            if (_webReady)
            {
                PersistZoom(Browser.ZoomFactor);
                var source = Browser.Source?.ToString();
                if (source is not null
                    && UrlPolicy.ClassifyNavigation(source) == LinkDisposition.InApp
                    && Uri.TryCreate(source, UriKind.Absolute, out var u)
                    && UrlPolicy.IsInAppHost(u.Host))
                {
                    // Per-profile restore (v0.3.1): never record one
                    // profile's page as another profile's start page.
                    _settings.LastUrlByProfile[_settings.ActiveProfileId] = source;
                }
            }
            SettingsStore.Save(AppPaths.SettingsPath, _settings);
            // R2 #117/#118: the session journal rides the same
            // cadence — the arrangement it records is never more than
            // one navigation stale.
            UpdateSessionJournal();
            // S8 #79: saves are frequent (every navigation), so the
            // backup service applies its once-a-day throttle itself.
            BackupService.MaybeAutoBackup(_log);
        }
        catch (Exception ex)
        {
            _log.Warn($"Settings save failed: {ex.Message}");
        }
    }
}
