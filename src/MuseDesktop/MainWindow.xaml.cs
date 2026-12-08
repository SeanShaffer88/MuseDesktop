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

    private void RefreshTabStrip()
    {
        TabButtonsPanel.Children.Clear();
        foreach (var tab in _tabs)
        {
            var title = string.IsNullOrWhiteSpace(tab.PageTitle) ? "New tab" : tab.PageTitle;
            var select = new System.Windows.Controls.Button
            {
                Content = new System.Windows.Controls.TextBlock
                {
                    Text = title,
                    Width = 150,
                    FontSize = 12 * _settings.ShellFontScale,
                    TextTrimming = System.Windows.TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                Tag = tab,
                ToolTip = $"{title} — {tab.Status}",
                Padding = new Thickness(8, 2, 8, 2),
                Style = (Style)FindResource("BarButton"),
                Background = ReferenceEquals(tab, _activeTab)
                    ? (System.Windows.Media.Brush)FindResource("BgBrush")
                    : System.Windows.Media.Brushes.Transparent,
            };
            select.Click += (_, _) => ActivateTab(tab);
            System.Windows.Automation.AutomationProperties.SetName(select,
                $"Tab: {title}, {tab.Status}{(ReferenceEquals(tab, _activeTab) ? ", active" : "")}");

            var close = new System.Windows.Controls.Button
            {
                Content = "×",
                Tag = tab,
                Width = 24,
                FontSize = 12 * _settings.ShellFontScale,
                Padding = new Thickness(0),
                Style = (Style)FindResource("BarButton"),
                ToolTip = $"Close {title}",
            };
            close.Click += (_, _) => CloseTab(tab);
            System.Windows.Automation.AutomationProperties.SetName(close, $"Close tab: {title}");

            var content = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
            };
            content.Children.Add(select);
            content.Children.Add(close);
            TabButtonsPanel.Children.Add(new System.Windows.Controls.Border
            {
                BorderBrush = (System.Windows.Media.Brush)FindResource("HairlineBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(2, 0, 2, 0),
                Child = content,
            });
        }

        PageActivityText.Text = _activeTab.Status;
        PageActivityText.ToolTip = Strings.Get("pr20.shows_browser_activity_such_as_loading_and_errors_conversation_te");
        NewTabButton.IsEnabled = !_isLocked && _tabs.Count < MaxOpenTabs;
    }

    private void ActivateTab(BrowserTabState tab)
    {
        if (ReferenceEquals(tab, _activeTab) || !_tabs.Contains(tab))
            return;
        try { if (_webReady) Browser.CoreWebView2.Find.Stop(); } catch { }
        _activeTab.Host.Visibility = Visibility.Collapsed;
        _browserFocused = false;
        _activeTab = tab;
        // v2.1.0: a tidy offer belongs to the tab it was made in —
        // switching tabs retires it rather than letting it act on
        // the newly shown tab's composer.
        DismissTidyOffer();
        // v2.1.0: dictation and reading belong to the tab they
        // started in too — switching ends both, silently.
        StopVoiceFeatures();
        // v2.1.0: the quick-attach strip re-reads its folders and
        // the clipboard for the newly shown tab.
        RefreshQuickAttachStrip();
        tab.Host.Visibility = Visibility.Visible;
        TitleText.Text = string.IsNullOrWhiteSpace(tab.PageTitle) ? "Muse" : tab.PageTitle;
        var source = tab.Browser.Source?.ToString() ?? "";
        AddressText.Text = Uri.TryCreate(source, UriKind.Absolute, out var uri) ? uri.Host : source;
        ZoomLabel.Text = tab.WebReady ? ZoomMath.FormatPercent(tab.Browser.ZoomFactor) : "100%";
        ApplyWindowTitle();
        if (tab.Status == "Load failed")
            ShowOverlay("Muse couldn't be reached", "This tab couldn't be reached. Retry when you're ready.", "Retry", null);
        else if (tab.WebReady)
            Overlay.Visibility = Visibility.Collapsed;
        WatchdogBanner.Visibility = Visibility.Collapsed;
        UpdateNavButtons();
        UpdateFindCount();
        OnAttentionSignal(AttentionSignal.Parse(tab.PageTitle));
        RefreshWebFocusRing();
        RefreshTabStrip();
        if (tab.WebReady)
            _ = PushPageStateAsync();
        if (FindBar.Visibility == Visibility.Visible)
        {
            FindTextBox.Focus();
            if (!string.IsNullOrEmpty(FindTextBox.Text))
                _ = StartFindAsync();
        }
        else if (tab.NeedsRecreate)
        {
            _ = RecreateWebViewAsync();
        }
        else if (tab.WebReady)
        {
            tab.Browser.Focus();
        }
        RecordTabSessionChange();
    }

    private void OnNewTab(object sender, RoutedEventArgs e)
    {
        if (_isLocked)
            return;
        if (_tabs.Count >= MaxOpenTabs)
        {
            SetStatus($"You can have up to {MaxOpenTabs} tabs open");
            return;
        }
        CreateTab(UrlPolicy.HomeUrl, activate: true);
    }

    private BrowserTabState CreateTab(string url, bool activate)
    {
        if (_tabs.Count >= MaxOpenTabs)
            throw new InvalidOperationException("The tab limit was reached");
        var browser = new Microsoft.Web.WebView2.Wpf.WebView2
        {
            DefaultBackgroundColor = ThemeManager.BrowserBackground,
        };
        System.Windows.Automation.AutomationProperties.SetName(browser, "Muse web content");
        browser.GotKeyboardFocus += OnBrowserGotKeyboardFocus;
        browser.LostKeyboardFocus += OnBrowserLostKeyboardFocus;
        var host = new System.Windows.Controls.Border
        {
            BorderThickness = new Thickness(2),
            BorderBrush = System.Windows.Media.Brushes.Transparent,
            Child = browser,
            Visibility = Visibility.Collapsed,
        };
        var tab = new BrowserTabState(browser, host);
        BrowserHost.Children.Add(host);
        _tabs.Add(tab);
        if (activate)
            ActivateTab(tab);
        RefreshTabStrip();
        RecordTabSessionChange();
        _ = InitWebViewAsync(url, tab);
        return tab;
    }

    private void SelectAdjacentTab(int direction)
    {
        if (_tabs.Count < 2)
            return;
        var index = _tabs.IndexOf(_activeTab);
        ActivateTab(_tabs[(index + direction + _tabs.Count) % _tabs.Count]);
    }

    private void OnNextTab(object sender, RoutedEventArgs e) => SelectAdjacentTab(1);

    private void OnCloseActiveTab(object sender, RoutedEventArgs e) => CloseTab(_activeTab);

    private void CloseTab(BrowserTabState tab, bool rememberClosed = true)
    {
        if (_tabs.Count == 1)
        {
            SetStatus("At least one tab must remain open");
            return;
        }
        var index = _tabs.IndexOf(tab);
        if (index < 0)
            return;
        var closedUrl = tab.LastGoodUrl;
        if (ReferenceEquals(tab, _activeTab))
            ActivateTab(_tabs[index == _tabs.Count - 1 ? index - 1 : index + 1]);
        if (rememberClosed && closedUrl is not null)
            _history.NoteClosedPage(closedUrl);
        _tabs.Remove(tab);
        BrowserHost.Children.Remove(tab.Host);
        try { tab.Browser.Dispose(); } catch { }
        RefreshTabStrip();
        RecordTabSessionChange();
    }

    /// <summary>
    /// Rebuild the toolbar button strips from the saved layout (S5 #45):
    /// the XAML declares the buttons once (handlers, tooltips, styles);
    /// this only re-parents them into the user's order and omits the
    /// hidden ones. The ⋯ menu button is not a layout item — it is
    /// re-added last, always.
    /// </summary>
    private void ApplyToolbarLayout()
    {
        var elements = new Dictionary<string, FrameworkElement>
        {
            ["back"] = BackButton,
            ["forward"] = ForwardButton,
            ["reload"] = ReloadButton,
            ["home"] = HomeButton,
            ["zoomout"] = ZoomOutButton,
            ["zoomlabel"] = ZoomLabel,
            ["zoomin"] = ZoomInButton,
            ["pin"] = PinButton,
            ["browser"] = BrowserButton,
        };
        LeftStrip.Children.Clear();
        foreach (var id in ToolbarLayout.VisibleIds(_settings.ToolbarOrder, _settings.ToolbarHidden, ToolbarGroup.Left))
            LeftStrip.Children.Add(elements[id]);
        RightStrip.Children.Clear();
        foreach (var id in ToolbarLayout.VisibleIds(_settings.ToolbarOrder, _settings.ToolbarHidden, ToolbarGroup.Right))
            RightStrip.Children.Add(elements[id]);
        RightStrip.Children.Add(MenuButton);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnThemeChanged(sender, e)));
            return;
        }
        ApplyDarkTitleBar();
        Browser.DefaultBackgroundColor = ThemeManager.BrowserBackground;
        // R6: a theme (re-)application is also when the backdrop is
        // re-decided, the chrome adapts to it, density re-lands, and
        // the window opacity re-checks its safety rules.
        ThemeManager.ApplyBackdrop(this);
        ApplyChromeBackdrop();
        ApplyDensity();
        ApplyWindowOpacity();
    }

    // ───────────────────── appearance round 2 (R6) ─────────────────────

    /// <summary>
    /// R6 #153: apply Core's density measurements to the chrome —
    /// the toolbar/status row heights and their inner insets. The
    /// root grid's rows are fixed by the XAML layout: 0 = toolbar,
    /// 3 = status bar.
    /// </summary>
    private void ApplyDensity()
    {
        var metrics = ShellLayoutMetrics.For(_settings.ShellLayout, _settings.Density);
        var density = DensityMetrics.For(_settings.Density);
        if (Content is System.Windows.Controls.Grid root && root.RowDefinitions.Count >= 2)
        {
            // Rows: 0 = toolbar, last = status bar. (The tab strip's
            // arrival made the grid 5 rows; indexing the last row is
            // what keeps this working — a fixed row-3 index silently
            // stopped resizing the status row when tabs landed.)
            root.RowDefinitions[0].Height = new GridLength(metrics.ToolbarHeight);
            root.RowDefinitions[root.RowDefinitions.Count - 1].Height = new GridLength(metrics.StatusBarHeight);
        }
        StatusBar.Visibility = metrics.StatusBarVisible && !_focusMode
            ? Visibility.Visible : Visibility.Collapsed;
        StatusPill.Visibility = metrics.StatusPillVisible && !_focusMode
            ? Visibility.Visible : Visibility.Collapsed;
        StandardLayoutItem.IsChecked = _settings.ShellLayout == ShellLayout.Standard;
        CompactFocusItem.IsChecked = _settings.ShellLayout == ShellLayout.CompactFocus;
        LeftRailLayoutItem.IsChecked = _settings.ShellLayout == ShellLayout.LeftRail;
        ApplyRailChrome(metrics);
        // Left Rail (mockup C): the rail carries navigation, Downloads,
        // the pin, the browser button and the ⋯ menu, so the top strip
        // keeps only the title/address and the zoom cluster — the thin
        // strip the mockup shows. Every other layout shows the full
        // strips and the fixed Bookmarks cluster.
        var rail = metrics.RailVisible;
        LeftStrip.Visibility = rail ? Visibility.Collapsed : Visibility.Visible;
        UpperRightCluster.Visibility = rail ? Visibility.Collapsed : Visibility.Visible;
        PinButton.Visibility = rail ? Visibility.Collapsed : Visibility.Visible;
        BrowserButton.Visibility = rail ? Visibility.Collapsed : Visibility.Visible;
        MenuButton.Visibility = rail ? Visibility.Collapsed : Visibility.Visible;
        if (Toolbar.Child is System.Windows.Controls.DockPanel toolbarPanel)
            toolbarPanel.Margin = new Thickness(density.ToolbarInset, 0, density.ToolbarInset, 0);
        if (StatusBar.Child is System.Windows.Controls.DockPanel statusPanel)
            statusPanel.Margin = new Thickness(density.StatusInset, 0, density.StatusInset, 0);
        // v2.1.0: the quick-attach strip's visibility rides the
        // layout too (Compact Focus hides it) — re-resolve it with
        // every density/layout application.
        UpdateQuickAttachStripVisibility();
    }

    /// <summary>
    /// The Left Rail's column and visibility, resolved against the
    /// window's transient states: focus mode and full screen hide ALL
    /// chrome, the rail included, and leaving either restores the rail
    /// when the active layout wants one. Called from ApplyDensity
    /// (layout/density changes), SetFocusMode and SetFullScreen, so
    /// every path that changes any of those inputs re-resolves it.
    /// </summary>
    private void ApplyRailChrome(ShellLayoutMetrics metrics)
    {
        var show = metrics.RailVisible && !_focusMode && !_isFullScreen;
        LeftRail.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        RailColumn.Width = new GridLength(show ? metrics.RailWidth : 0);
    }

    /// <summary>
    /// R6 #151: adapt the chrome to the effective backdrop. With a
    /// material, the window background goes transparent so Mica /
    /// Acrylic shows through; Mica wants fully clear chrome, Acrylic
    /// (busier, blurrier) keeps a translucent surface tint so text
    /// stays calm. Without a material, the shared theme brushes come
    /// straight back.
    /// </summary>
    private void ApplyChromeBackdrop()
    {
        var material = ThemeManager.CurrentBackdrop;
        if (material == BackdropMaterial.None)
        {
            Background = (System.Windows.Media.Brush)FindResource("BgBrush");
            Toolbar.Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush");
            StatusBar.Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush");
            return;
        }
        Background = System.Windows.Media.Brushes.Transparent;
        var baseColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter
            .ConvertFromString(ThemeManager.CurrentPalette.Surface);
        var alpha = material == BackdropMaterial.Acrylic ? (byte)165 : (byte)0;
        var chrome = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
        Toolbar.Background = chrome;
        StatusBar.Background = chrome;
    }

    /// <summary>
    /// R6 #156: render this window at the opacity Core's policy
    /// allows right now (the slider's wish, vetoed by High Contrast
    /// and by the app lock), and keep the menu slider honest about
    /// when it can do anything.
    /// </summary>
    private void ApplyWindowOpacity()
    {
        Opacity = WindowOpacityPolicy.Effective(_windowOpacity, ThemeManager.HighContrastActive, _isLocked);
        if (OpacitySlider is not null)
            OpacitySlider.IsEnabled = !ThemeManager.HighContrastActive;
    }

    private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _windowOpacity = e.NewValue / 100.0;
        if (OpacityLabel is not null)
            OpacityLabel.Text = $"{(int)Math.Round(e.NewValue)}%";
        ApplyWindowOpacity();
    }

    /// <summary>
    /// R6 #159: the per-minute schedule tick also minds the theme
    /// schedule — when FollowSchedule is on and the resolved light /
    /// dark has flipped since the last application, re-apply. Silent
    /// by design (no prompt, unlike the profile schedule below), so
    /// it runs before that method's guards.
    /// </summary>
    private void EvaluateThemeSchedule()
    {
        if (_settings.Theme != Core.ThemeMode.FollowSchedule)
            return;
        var light = ThemeScheduleMath.IsLightNow(_settings, DateTimeOffset.Now);
        if (light == ThemeManager.IsLight)
            return;
        _log.Info($"Theme schedule: the shell is now {(light ? "light" : "dark")}.");
        ThemeManager.Apply(_settings);
    }

    // ───────────────────────── mini mode (R6 #154) ─────────────────────────

    private void OnToggleMiniMode(object sender, RoutedEventArgs e) => ToggleMiniMode();

    /// <summary>
    /// R6 #154: shrink to the mini strip (or back). The strip is
    /// shell chrome only — no second web view; the page keeps living
    /// in this window, which hides while the strip is up. Entering
    /// mini mode while locked would leak the page title and icon
    /// past the lock, so the lock wins and nothing happens.
    /// </summary>
    public void ToggleMiniMode()
    {
        if (_isLocked)
            return;
        if (_miniMode)
        {
            ExitMiniMode(showMain: true);
            return;
        }
        _miniMode = true;
        var active = _settings.Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId);
        var mini = new MiniWindow(
            () => string.IsNullOrWhiteSpace(_pageTitle) ? "Muse" : _pageTitle,
            () => _faviconPng,
            () => ProfileColors.HexFor(active?.DisplayColor),
            () => MiniDownloadSummary.FromDownloads(_downloads.Snapshot()),
            PauseAllDownloads,
            ResumeAllDownloads,
            () => ExitMiniMode(showMain: true));
        _miniWindow = mini;
        mini.Closed += (_, _) =>
        {
            _miniWindow = null;
            if (!_miniMode)
                return;
            // The strip was closed directly (not via Expand): mini
            // mode ends and the main window comes back — unless the
            // app locked meanwhile (EngageLock closes the strip as
            // one of "every other window"; the lock must win).
            _miniMode = false;
            try
            {
                if (!_isLocked)
                {
                    Show();
                    Activate();
                }
            }
            catch { /* shutting down — nothing to restore */ }
        };
        mini.Show();
        Hide();
    }

    private void ExitMiniMode(bool showMain)
    {
        _miniMode = false;
        var mini = _miniWindow;
        _miniWindow = null;
        mini?.Close();
        if (showMain)
        {
            Show();
            Activate();
        }
    }

    /// <summary>R6 #154: pause everything currently transferring (the tracker's per-download pause, applied to the live set).</summary>
    private void PauseAllDownloads()
    {
        foreach (var download in _downloads.Snapshot())
        {
            if (download.State == DownloadActivityState.InProgress)
                _downloads.Pause(download.Id);
        }
    }

    /// <summary>R6 #154: resume everything paused that the browser says can resume (requests for the rest are answered NotResumable by the tracker and change nothing).</summary>
    private void ResumeAllDownloads()
    {
        foreach (var download in _downloads.Snapshot())
        {
            if (download.State == DownloadActivityState.Paused)
                _downloads.Resume(download.Id);
        }
    }

    /// <summary>
    /// The window icon is set in code, never from a XAML attribute: v0.1.0
    /// crashed at startup because XAML's Icon="muse.ico" needed the file as
    /// a pack resource and it was only the exe's Win32 icon. Any failure
    /// here is cosmetic and must never take the app down.
    /// </summary>
    private void SetWindowIcon()
    {
        try
        {
            Icon = new BitmapImage(new Uri("pack://application:,,,/muse.ico"));
            return;
        }
        catch (Exception ex)
        {
            _log.Warn($"Pack icon failed, falling back to exe icon: {ex.Message}");
        }
        try
        {
            var handle = System.Drawing.Icon.ExtractAssociatedIcon(
                Environment.ProcessPath ?? "")?.Handle;
            if (handle is { } h && h != IntPtr.Zero)
            {
                Icon = Imaging.CreateBitmapSourceFromHIcon(
                    h, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Exe icon fallback failed: {ex.Message}");
        }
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
        }
        catch (Exception ex)
        {
            _log.Warn($"Saving startup timings failed: {ex.Message}");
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

    /// <summary>Show the Save-As dialog for one download; null means the user cancelled.</summary>
    private string? ShowSaveDownloadDialog(string suggestedName, string initialDirectory)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = suggestedName,
            InitialDirectory = initialDirectory,
            Title = Strings.Get("ui.save_download"),
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private bool IsDownloadPathInFlight(string path) =>
        _downloads.Snapshot().Any(download =>
            !string.IsNullOrWhiteSpace(download.FullPath) &&
            string.Equals(download.FullPath, path, StringComparison.OrdinalIgnoreCase));

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        if (!IsKnownWebViewEvent(sender, includeRetryView: true))
        {
            e.Cancel = true;
            e.Handled = true;
            return;
        }
        HandleDownloadStarting(e, _settings.EffectiveDownloadsFolder(), allowQuietQueue: true);
    }

    private void OnDualDownloadStarting(string profileId, CoreWebView2DownloadStartingEventArgs e)
    {
        if (_isLocked || _dualWindow is null ||
            _settings.Profiles.FirstOrDefault(p => p.Id == profileId && !p.Archived) is not { } profile)
        { e.Cancel = true; e.Handled = true; return; }
        if (profileId != _settings.ActiveProfileId)
        {
            try { _dualNonActiveDownloadUris.Add(e.DownloadOperation.Uri); }
            catch { e.Cancel = true; e.Handled = true; return; }
        }
        var folder = string.IsNullOrWhiteSpace(profile.DownloadsFolder) ? _settings.DownloadsFolder : profile.DownloadsFolder;
        HandleDownloadStarting(e, folder, allowQuietQueue: profileId == _settings.ActiveProfileId);
    }

    private void HandleDownloadStarting(CoreWebView2DownloadStartingEventArgs e, string? effectiveFolder, bool allowQuietQueue)
    {
        // We report progress in the status bar, so suppress WebView2's own
        // download flyout and follow the operation ourselves. This handler
        // serves BOTH the main web view and the hidden retry view (S2 #15):
        // a retried download gets exactly the same destination policy.
        var suggestedName = Path.GetFileName(e.ResultFilePath);

        // R4 #132: the download quiet-hours gate runs before any
        // destination decision — a held download never starts, so there
        // is nothing to pause or move. The URI is kept in memory only
        // (the S2 #15 discipline) and the pump re-issues it when the
        // window ends; exiting the app forgets held downloads.
        var totalBytes = e.DownloadOperation.TotalBytesToReceive is { } reported ? (long)reported : (long?)null;
        var schedule = DownloadSchedule.Evaluate(
            _settings.DownloadQuietHoursEnabled,
            _settings.DownloadQuietStartMinutes,
            _settings.DownloadQuietEndMinutes,
            (long)_settings.DownloadQuietLargeFileMB * 1024L * 1024L,
            DateTimeOffset.Now,
            totalBytes);
        if (!schedule.Allowed)
        {
            string? heldUri = null;
            try { heldUri = e.DownloadOperation.Uri; }
            catch { /* an unreadable URI just means this one can't be held */ }
            e.Cancel = true;
            if (allowQuietQueue && !string.IsNullOrWhiteSpace(heldUri))
            {
                _heldDownloads.Add((heldUri, suggestedName,
                    schedule.NextChance ?? DateTimeOffset.UtcNow.AddMinutes(5)));
                ArmHeldDownloadWakeup();
                _log.Info($"Download held by quiet hours until {schedule.NextChance?.ToLocalTime():HH:mm}: {suggestedName}");
                SetStatus(Strings.Format("status.download_held_until", schedule.NextChance?.ToLocalTime(), suggestedName));
            }
            else
            {
                SetStatus(Strings.Format("status.download_skipped_quiet_hours", suggestedName));
            }
            return;
        }

        // S2 #20: the effective folder is the active profile's override,
        // else the shared downloads folder, else WebView2's default (the
        // system Downloads folder — e.ResultFilePath already points there).
        if (_settings.AskWhereToSave)
        {
            // v0.2.0: ask where to save every download.
            var chosen = ShowSaveDownloadDialog(suggestedName, effectiveFolder ?? AppPaths.DownloadsHint);
            if (chosen is not null && IsDownloadPathInFlight(chosen))
            {
                e.Cancel = true;
                _log.Warn($"Download cancelled because the chosen path is already in use: {Path.GetFileName(chosen)}");
                SetStatus($"Download cancelled — another download is using {Path.GetFileName(chosen)}");
                return;
            }
            if (chosen is not null)
            {
                e.ResultFilePath = chosen;
            }
            else
            {
                e.Cancel = true;
                _log.Info($"Download cancelled at save prompt: {suggestedName}");
                SetStatus(Strings.Get("status.download_cancelled"));
                return;
            }
        }
        else
        {
            var candidate = e.ResultFilePath;
            if (!string.IsNullOrWhiteSpace(effectiveFolder))
            {
                try
                {
                    Directory.CreateDirectory(effectiveFolder);
                    candidate = Path.Combine(effectiveFolder, suggestedName);
                }
                catch (Exception ex)
                {
                    _log.Warn($"Downloads folder unusable, keeping default: {ex.Message}");
                }
            }

            // S2 #21: filename-collision policy when the target exists.
            try
            {
                if (File.Exists(candidate) || IsDownloadPathInFlight(candidate))
                {
                    if (_settings.CollisionPolicy == DownloadCollisionPolicy.AskWhereToSave)
                    {
                        var dir = Path.GetDirectoryName(candidate) ?? AppPaths.DownloadsHint;
                        var chosen = ShowSaveDownloadDialog(suggestedName, dir);
                        if (chosen is null)
                        {
                            e.Cancel = true;
                            _log.Info($"Download cancelled at collision save prompt: {suggestedName}");
                            SetStatus(Strings.Get("status.download_cancelled"));
                            return;
                        }
                        if (IsDownloadPathInFlight(chosen))
                        {
                            e.Cancel = true;
                            _log.Warn($"Download cancelled because the chosen path is already in use: {Path.GetFileName(chosen)}");
                            SetStatus($"Download cancelled — another download is using {Path.GetFileName(chosen)}");
                            return;
                        }
                        candidate = chosen;
                    }
                    else
                    {
                        candidate = UniqueFileName.ForPath(candidate,
                            path => File.Exists(path) || IsDownloadPathInFlight(path));
                    }
                }
            }
            catch (Exception ex)
            {
                // A failed collision check must never fall back to a path
                // that may already exist; cancel rather than risk replacing it.
                e.Cancel = true;
                _log.Warn($"Collision handling failed; download cancelled to protect the existing file: {ex.Message}");
                SetStatus($"Download cancelled — couldn't choose a safe filename for {suggestedName}");
                return;
            }

            // R4 #133: duplicate guard — a completed history entry with
            // the same name (and size, where known) whose file is still
            // on disk means this almost certainly downloaded before.
            // "Yes" keeps both (the collision step already renamed, or
            // the unique-name pass below does); "No" skips the download.
            // The Ask-where-to-save flow skips the guard: the user is
            // already choosing the destination consciously.
            if (_settings.DownloadDuplicateGuard)
            {
                try
                {
                    var history = DownloadHistoryStore.Load(AppPaths.DownloadsHistoryPath, _settings.DownloadHistoryCap);
                    var dupe = DuplicateDownloadGuard.FindInHistory(suggestedName, totalBytes, history);
                    if (dupe is not null && File.Exists(dupe.FullPath))
                    {
                        var answer = System.Windows.MessageBox.Show(this,
                            Strings.Format("msg.already_downloaded_body", suggestedName,
                                dupe.CompletedUtc.ToLocalTime(), DownloadText.FormatBytes(dupe.SizeBytes)),
                            Strings.Get("msg.already_downloaded"), MessageBoxButton.YesNo, MessageBoxImage.Question);
                        if (answer != MessageBoxResult.Yes)
                        {
                            e.Cancel = true;
                            _log.Info($"Duplicate download skipped: {suggestedName}");
                            SetStatus(Strings.Format("status.skipped_already_downloaded", suggestedName));
                            return;
                        }
                        if (string.Equals(candidate, dupe.FullPath, StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                candidate = UniqueFileName.ForPath(candidate,
                                    path => File.Exists(path) || IsDownloadPathInFlight(path));
                            }
                            catch (Exception ex)
                            {
                                e.Cancel = true;
                                _log.Warn($"Duplicate download couldn't be assigned a safe filename; cancelled to protect the existing file: {ex.Message}");
                                SetStatus($"Download cancelled — couldn't choose a safe filename for {suggestedName}");
                                return;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log.Warn($"Duplicate check failed, continuing: {ex.Message}");
                }
            }
            e.ResultFilePath = candidate;
        }

        e.Handled = true;
        // Destination decided above; the tracker follows the operation
        // (progress, cancel, pause/resume, completion, history) from here.
        _downloads.Attach(e.DownloadOperation);
    }

    /// <summary>
    /// Retry a download that failed in this session (S2 #15): navigate a
    /// hidden WebView2 — created from the SAME environment/profile, so the
    /// sign-in applies — to the failed URI held in memory by the tracker.
    /// Its DownloadStarting is this class's own handler, which takes the
    /// operation over and applies the normal destination policy; the
    /// hidden view itself is never shown, and if the server answers with
    /// a page instead of a file that page loads invisibly and is dropped
    /// when the next retry (or app exit) disposes of it.
    /// </summary>
    private async Task RetryFailedDownloadAsync(string sessionFailedId)
    {
        var failed = _downloads.TakeSessionFailed(sessionFailedId);
        if (failed is null)
        {
            SetStatus(Strings.Get("status.that_download_can_t_be_retried_anymore"));
            return;
        }
        await StartHiddenDownloadAsync(failed.Uri, failed.FileName, Strings.Get("status.verb_retrying"));
    }

    /// <summary>
    /// Navigate the hidden retry view at a URI so its DownloadStarting
    /// (this class's own handler) takes the download over with the
    /// normal destination policy — the shared engine behind session
    /// retries (S2 #15), held downloads (R4 #132), batch capture
    /// (R4 #134), and automatic retries (R4 #139). The URI is logged
    /// host+path only; it may carry a signed token.
    /// </summary>
    private async Task<bool> StartHiddenDownloadAsync(string uri, string fileName, string verb)
    {
        if (_dualNonActiveDownloadUris.Contains(uri))
        { SetStatus(Strings.Get("dual.download_retry")); return false; }
        if (!_webReady || Browser.CoreWebView2 is null)
        {
            SetStatus(Strings.Get("status.wait_for_muse_to_load_then_try_the"));
            return false;
        }
        try
        {
            var retryBrowser = RetryBrowser;
            if (retryBrowser is null)
            {
                retryBrowser = new Microsoft.Web.WebView2.Wpf.WebView2
                {
                    Width = 1,
                    Height = 1,
                    Visibility = Visibility.Hidden,
                    IsHitTestVisible = false,
                    DefaultBackgroundColor = ThemeManager.BrowserBackground,
                };
                RetryBrowser = retryBrowser;
                ContentGrid.Children.Add(retryBrowser);
            }
            if (!_retryWebReady)
            {
                await retryBrowser.EnsureCoreWebView2Async(Browser.CoreWebView2.Environment);
                if (!ReferenceEquals(retryBrowser, RetryBrowser))
                    return false;
                retryBrowser.CoreWebView2.DownloadStarting += OnDownloadStarting;
                _retryWebReady = true;
            }
            _log.Info($"{verb} download: {fileName} from {UrlPolicy.RedactForLog(uri)}");
            SetStatus($"{verb} download: {fileName}…");
            retryBrowser.CoreWebView2.Navigate(uri);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"{verb} download failed to start: {ex.Message}");
            SetStatus(Strings.Format("status.couldnt_start", fileName));
            return false;
        }
    }

    /// <summary>Arm the sole one-shot wakeup for held quiet-hours downloads.</summary>
    private void ArmHeldDownloadWakeup()
    {
        if (_heldDownloadWakeTimer is null)
            return;
        _heldDownloadWakeTimer.Stop();
        if (_heldDownloads.Count == 0)
            return;
        var next = _heldDownloads.Min(h => h.NextChanceUtc);
        var delay = next - DateTimeOffset.UtcNow;
        _heldDownloadWakeTimer.Interval = delay <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : delay;
        _heldDownloadWakeTimer.Start();
    }

    /// <summary>Coalesce tracker events into an active-only governor sample.</summary>
    private void ScheduleBandwidthGovernor()
    {
        if (_bandwidthGovernorTimer is null || _bandwidthGovernorTimer.IsEnabled || !_downloads.IsActive)
            return;
        if (_settings.DownloadBandwidthLimitKBps <= 0 && _bandwidthGovernor.GovernorPausedIds.Count == 0)
            return;
        _bandwidthGovernorTimer.Interval = TimeSpan.FromSeconds(5);
        _bandwidthGovernorTimer.Start();
    }

    private void WakeHeldDownloads()
    {
        if (_heldDownloads.Count == 0)
            return;
        for (var i = 0; i < _heldDownloads.Count; i++)
        {
            var held = _heldDownloads[i];
            _heldDownloads[i] = (held.Uri, held.FileName, DateTimeOffset.UtcNow);
        }
        _heldDownloadWakeTimer?.Stop();
        PumpHeldDownloads();
    }

    /// <summary>
    /// R4 #132: re-issue held downloads whose quiet-hours window has
    /// ended. Each is re-checked against the CURRENT schedule first —
    /// the user may have changed the hours while it waited.
    /// </summary>
    private async void PumpHeldDownloads()
    {
        if (_heldDownloads.Count == 0 || _downloadPumpBusy)
            return;
        _downloadPumpBusy = true;
        try
        {
            var due = _heldDownloads
                .Where(h => h.NextChanceUtc <= DateTimeOffset.UtcNow)
                .ToList();
            foreach (var held in due)
            {
                _heldDownloads.Remove(held);
                var decision = DownloadSchedule.Evaluate(
                    _settings.DownloadQuietHoursEnabled,
                    _settings.DownloadQuietStartMinutes,
                    _settings.DownloadQuietEndMinutes,
                    (long)_settings.DownloadQuietLargeFileMB * 1024L * 1024L,
                    DateTimeOffset.Now,
                    sizeBytes: null);
                if (!decision.Allowed)
                {
                    _heldDownloads.Add((held.Uri, held.FileName,
                        decision.NextChance ?? DateTimeOffset.UtcNow.AddMinutes(5)));
                    continue;
                }
                await StartHiddenDownloadAsync(held.Uri, held.FileName, Strings.Get("status.verb_starting_held"));
            }
        }
        finally
        {
            _downloadPumpBusy = false;
            ArmHeldDownloadWakeup();
            PumpBatchQueue();
        }
    }

    /// <summary>
    /// R4 #134: the Downloads window's batch capture hands its validated
    /// links here. They queue in memory and start under the in-flight
    /// cap; the queue is this session's only (like every other
    /// URI-holding structure in the app).
    /// </summary>
    public Task StartBatchDownloadsAsync(IReadOnlyList<BatchLink> links)
    {
        foreach (var link in links)
            _batchQueue.Enqueue(link);
        SetStatus(Strings.Format("status.batch_download_queued", links.Count));
        PumpBatchQueue();
        return Task.CompletedTask;
    }

    private async void PumpBatchQueue()
    {
        if (_batchQueue.Count == 0 || _downloadPumpBusy)
            return;
        if (!_webReady || Browser.CoreWebView2 is null)
            return; // the pump timer retries once the view is up
        _downloadPumpBusy = true;
        try
        {
            while (_batchQueue.Count > 0)
            {
                var active = _downloads.Snapshot().Count(d =>
                    d.State is DownloadActivityState.InProgress or DownloadActivityState.Paused);
                if (DownloadConcurrency.StartableNow(active, _batchQueue.Count) <= 0)
                    return;
                var link = _batchQueue.Dequeue();
                if (!await StartHiddenDownloadAsync(link.Url, link.FileName, Strings.Get("status.verb_batch")))
                    return;
            }
        }
        finally
        {
            _downloadPumpBusy = false;
            PumpHeldDownloads();
        }
    }

    /// <summary>
    /// R4 #132: one bandwidth-governor step over the live transfers.
    /// The policy lives in Core (<see cref="BandwidthGovernor"/>); this
    /// only applies its verdicts through the tracker's pause/resume.
    /// </summary>
    private void ApplyBandwidthGovernor()
    {
        var limit = (long)_settings.DownloadBandwidthLimitKBps * 1024L;
        var (toPause, toResume) = _bandwidthGovernor.Evaluate(_downloads.Snapshot(), limit);
        foreach (var id in toPause)
        {
            var item = _downloads.Snapshot().FirstOrDefault(d => d.Id == id);
            _downloads.Pause(id);
            _log.Info($"Bandwidth limit reached: paused {item?.FileName}");
            if (item is not null)
                SetStatus(Strings.Format("status.bandwidth_limit_reached_paused", item.FileName));
        }
        foreach (var id in toResume)
        {
            var item = _downloads.Snapshot().FirstOrDefault(d => d.Id == id);
            _downloads.Resume(id);
            _log.Info($"Bandwidth headroom: resumed {item?.FileName}");
        }
    }

    /// <summary>
    /// R4 #139: bounded automatic retry for this session's failures.
    /// Attempt counts key on the target path (a completion clears the
    /// count in <see cref="OnDownloadCompletedPost"/>); the wait is the
    /// Core policy's backoff; the retry rides the session-failed record,
    /// so if the user retried by hand first, the record is gone and the
    /// automatic attempt quietly stands down.
    /// </summary>
    private async void OnDownloadFailedAutoRetry()
    {
        var name = _downloads.LastFailedName;
        var reason = _downloads.LastFailedReason;
        if (name is null || reason is null)
            return;
        var failed = _downloads.SessionFailed.LastOrDefault(f => f.FileName == name);
        if (failed is null)
            return;
        var hasPriorAttempts = _autoRetryAttempts.TryGetValue(failed.FullPath, out var attempts);
        if (!hasPriorAttempts && _autoRetryAttempts.Count >= DownloadRetryPolicy.MaxSessionFailures)
        {
            _log.Warn("Automatic retries paused for this session because the retry-tracking limit was reached");
            SetStatus($"Automatic retry unavailable for {name} — retry it from Downloads");
            return;
        }
        if (!DownloadRetryPolicy.ShouldRetry(
                _settings.DownloadAutoRetryEnabled, reason, attempts, _settings.DownloadAutoRetryMaxAttempts))
            return;
        attempts++;
        _autoRetryAttempts[failed.FullPath] = attempts;
        var delay = DownloadRetryPolicy.DelayForAttempt(attempts);
        var max = DownloadRetryPolicy.SanitizeMaxAttempts(_settings.DownloadAutoRetryMaxAttempts);
        _log.Info($"Auto-retry {attempts} of {max} in {delay.TotalSeconds:0}s: {name} ({reason})");
        SetStatus(Strings.Format("status.download_failed_retrying", name, delay.TotalSeconds, attempts, max));
        var id = failed.Id;
        try
        {
            await Task.Delay(delay, _lifetimeCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return; // The window is really exiting; close-to-tray does not cancel this token.
        }

        // Settings or retry eligibility may have changed while waiting.
        // Re-read the live failed entry and policy before issuing the URI;
        // a hand retry removes the entry, and disabling auto-retry or
        // lowering its limit takes effect immediately.
        var stillFailed = _downloads.SessionFailed.FirstOrDefault(f => f.Id == id);
        if (stillFailed is null)
            return;
        var attemptsNow = _autoRetryAttempts.TryGetValue(stillFailed.FullPath, out var currentAttempts)
            ? currentAttempts
            : 0;
        if (!DownloadRetryPolicy.ShouldRetry(
                _settings.DownloadAutoRetryEnabled,
                reason,
                attemptsNow,
                _settings.DownloadAutoRetryMaxAttempts))
        {
            _log.Info($"Auto-retry no longer eligible; skipped: {stillFailed.FileName}");
            return;
        }

        await RetryFailedDownloadAsync(id);
    }

    /// <summary>
    /// R4 completion follow-ups: clear the auto-retry count, auto-sort
    /// the finished file when the user opted in (#131, journaled so the
    /// Downloads window's Undo covers it), then the per-profile quota
    /// heads-up (#140 — warning only, never a block, never a delete;
    /// deferred a dispatcher turn because the tracker writes its own
    /// completion status right after this callback returns).
    /// </summary>
    private void OnDownloadCompletedPost(DownloadRecord record)
    {
        _autoRetryAttempts.Remove(record.FullPath);

        // R5 #150: count the completion in the weekly stats (the
        // dashboard + digest read the same tally). Best-effort.
        try
        {
            var stats = WeeklyStatsStore.Load(AppPaths.WeeklyStatsPath);
            stats.RecordDownload(_settings.ActiveProfileId, DateTimeOffset.UtcNow);
            WeeklyStatsStore.Save(AppPaths.WeeklyStatsPath, stats);
        }
        catch (Exception ex) { _log.Warn($"Weekly download tally failed: {ex.Message}"); }

        if (_settings.AutoSortDownloads)
        {
            try
            {
                var folder = Path.GetDirectoryName(record.FullPath);
                if (!string.IsNullOrEmpty(folder))
                {
                    var moves = DownloadSortPlanner.Plan(
                        new[] { record }, folder, _settings.DownloadSortRules,
                        _settings.DownloadSortUseCategories, File.Exists);
                    foreach (var move in moves)
                    {
                        var dir = Path.GetDirectoryName(move.DestinationPath);
                        if (!string.IsNullOrEmpty(dir))
                            Directory.CreateDirectory(dir);
                        File.Move(move.SourcePath, move.DestinationPath);
                        DownloadSortJournalStore.Append(AppPaths.DownloadSortJournalPath, new DownloadSortBatch
                        {
                            AppliedUtc = DateTimeOffset.UtcNow,
                            Moves = new List<DownloadMove> { move },
                        });
                        DownloadHistoryStore.RewritePaths(AppPaths.DownloadsHistoryPath,
                            new Dictionary<string, string> { [move.SourcePath] = move.DestinationPath },
                            _settings.DownloadHistoryCap);
                        _downloads.UpdateCompletedPath(move.SourcePath, move.DestinationPath);
                        _log.Info($"Download auto-sorted ({move.RuleName}): {Path.GetFileName(move.SourcePath)}");
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Auto-sort failed for {record.FileName}: {ex.Message}");
            }
        }

        var quota = _settings.Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId)?.DownloadQuotaBytes ?? 0;
        if (quota > 0)
        {
            try
            {
                var folder = Path.GetDirectoryName(record.FullPath);
                if (!string.IsNullOrEmpty(folder) &&
                    DownloadQuota.Describe(DownloadQuota.ForFolder(folder, quota)) is { } warning)
                {
                    _log.Warn($"Download quota: {warning}");
                    Dispatcher.BeginInvoke(() => SetStatus(warning));
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Download quota check failed: {ex.Message}");
            }
        }
    }

    /// <summary>S2 #18: opt-in completion balloon, only while the window is hidden in the tray.</summary>
    private void NotifyDownloadComplete(string fileName)
    {
        // S7 #64: while locked, no balloon naming the file — the
        // download itself finishes normally behind the lock.
        if (_isLocked)
            return;
        if (_settings.NotifyWhenDownloadCompletes && !IsVisible)
            _tray.ShowDownloadComplete(fileName);
    }

    /// <summary>Mirror the aggregate download state onto the taskbar button (S2 #19).</summary>
    private void UpdateTaskbarProgress()
    {
        if (_taskbar is null)
            return;
        if (_downloadError && !_downloads.IsTransferring)
        {
            _taskbar.SetError();
            return;
        }
        if (_downloads.IsTransferring)
        {
            if (_downloads.OverallFraction is { } fraction)
                _taskbar.Set(fraction);
            else
                _taskbar.SetIndeterminate();
        }
        else if (_downloads.AnyPaused)
        {
            _taskbar.SetPaused(_downloads.OverallFraction);
        }
        else
        {
            _taskbar.Clear();
        }
    }

    private void OnCancelDownload(object sender, RoutedEventArgs e) => _downloads.Cancel();

    private void OnStatusTextClick(object sender, MouseButtonEventArgs e)
    {
        // While downloads are running, the status text opens the manager
        // (S2 #13); once one has completed, it keeps its click-to-open.
        if (_downloads.IsActive)
            OnDownloads(this, new RoutedEventArgs());
        else
            _downloads.TryOpenCompleted();
    }

    private void OnTitleChanged(object? sender, object e)
    {
        var tab = FindTabForWebViewEvent(sender);
        if (tab is null)
            return;
        tab.PageTitle = tab.Browser.CoreWebView2.DocumentTitle ?? "Muse";
        RefreshTabStrip();
        if (!ReferenceEquals(tab, _activeTab))
            return;
        TitleText.Text = tab.PageTitle;
        ApplyWindowTitle();
        OnAttentionSignal(AttentionSignal.Parse(tab.PageTitle));
    }

    /// <summary>
    /// R6 #154: cache the page favicon as PNG bytes for the mini
    /// strip. Best-effort — a page without one (or a fetch failure)
    /// just leaves the strip's placeholder glyph. Never logged: the
    /// favicon URI is a full page URL.
    /// </summary>
    private async void OnFaviconChanged(object? sender, object e)
    {
        try
        {
            var core = Browser.CoreWebView2;
            if (core is null)
                return;
            await using var stream = await core.GetFaviconAsync(
                Microsoft.Web.WebView2.Core.CoreWebView2FaviconImageFormat.Png);
            if (stream is null)
            {
                _faviconPng = null;
                return;
            }
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            _faviconPng = memory.ToArray();
        }
        catch (Exception ex)
        {
            _log.Warn($"Favicon fetch for the mini strip failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Attention (S4 #31/#39): the title's leading "(N)" count is the
    /// only signal trusted. It paints the tray badge + taskbar overlay,
    /// and — on the rising edge only, while the user isn't looking at
    /// the window — optionally flashes the taskbar button when the
    /// (default-off) setting allows and quiet hours permit.
    /// </summary>
    private void OnAttentionSignal(AttentionSignal signal)
    {
        _tray.SetAttention(signal);
        UpdateTaskbarOverlay(signal);
        var risingEdge = signal.HasAttention && !_lastAttention.HasAttention;
        _lastAttention = signal;
        if (!risingEdge)
            return;
        if (IsVisible && IsActive && WindowState != WindowState.Minimized)
            return; // the user is already looking at Muse
        if (!_settings.FlashTaskbarOnAttention)
            return;
        // Reduce motion (S6 #55): the flash is the one attention effect
        // the shell produces, and it is exactly the kind of effect the
        // setting exists to quiet.
        if (MotionPolicy.IsReduced(_settings.ReduceMotion, SystemMotion.AnimationsEnabled()))
        {
            _log.Info("Taskbar attention flash not shown: reduce motion is on");
            return;
        }
        var suppression = CurrentNotificationSuppression();
        if (suppression != NotificationSuppression.None)
        {
            _log.Info($"Taskbar attention flash not shown: {NotificationPolicy.ReasonText(suppression)}");
            return;
        }
        FlashTaskbarButton();
    }

    /// <summary>Mirror the attention badge onto the taskbar button (S4 #31) via WPF's TaskbarItemInfo overlay.</summary>
    private void UpdateTaskbarOverlay(AttentionSignal signal)
    {
        try
        {
            TaskbarItemInfo ??= new System.Windows.Shell.TaskbarItemInfo();
            if (signal.HasAttention)
            {
                TaskbarItemInfo.Overlay = TrayIconRenderer.BadgeOverlay(
                    TrayIconPlanner.Plan(false, signal).BadgeText);
                TaskbarItemInfo.Description = signal.Kind == AttentionKind.Count
                    ? TrayIconPlanner.TooltipSuffix(signal).TrimStart(' ', '·')
                    : Strings.Get("main.attention");
            }
            else
            {
                TaskbarItemInfo.Overlay = null;
                TaskbarItemInfo.Description = "MuseDesktop";
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Taskbar attention overlay failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Gentle taskbar flash (S4 #39): three flashes of the taskbar
    /// button at the default rate. FLASHW_* never steals focus or
    /// raises the window; a window hidden in the tray has no taskbar
    /// button, so this only ever fires for a minimized/background one.
    /// </summary>
    private void FlashTaskbarButton()
    {
        try
        {
            if (!IsVisible)
                return;
            var info = new FlashWindowInfo
            {
                Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FlashWindowInfo>(),
                Hwnd = new WindowInteropHelper(this).Handle,
                Flags = FlashwTray,
                Count = 3,
                Timeout = 0,
            };
            FlashWindowEx(ref info);
        }
        catch (Exception ex)
        {
            _log.Warn($"Taskbar flash failed: {ex.Message}");
        }
    }

    private const uint FlashwTray = 0x0002; // FLASHW_TRAY: flash the taskbar button only

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWindowInfo
    {
        public uint Size;
        public IntPtr Hwnd;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashWindowInfo info);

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

    // ───────────────────────── UI actions ─────────────────────────

    private void UpdateNavButtons()
    {
        BackButton.IsEnabled = _webReady && Browser.CanGoBack;
        ForwardButton.IsEnabled = _webReady && Browser.CanGoForward;
        // The Left Rail's twins mirror the same state.
        RailBackButton.IsEnabled = BackButton.IsEnabled;
        RailForwardButton.IsEnabled = ForwardButton.IsEnabled;
    }

    private void SetStatus(string text, string? right = null)
    {
        StatusText.Text = text;
        StatusRight.Text = right ?? "";
        RefreshStatusPill();
    }

    /// <summary>
    /// Compose the Compact Focus pill's line (shell layout,
    /// 2026-11-01): in that layout the pill IS the status bar, so it
    /// carries the status text plus the right-hand segment the bar
    /// would show, and its tooltip keeps the full untruncated text
    /// one hover away. Since v2.1.0 the draft meter rides the same
    /// line when a draft is being metered — the pill is display-only
    /// with the one text element, so the meter appends rather than
    /// taking a second element the design doesn't have.
    /// </summary>
    private void RefreshStatusPill()
    {
        var text = StatusText.Text ?? "";
        var right = StatusRight.Text ?? "";
        var pill = string.IsNullOrEmpty(right) ? text : $"{text}  \u2022  {right}";
        if (_draftMeterText.Length > 0)
            pill = $"{pill}  \u2022  {_draftMeterText}";
        StatusPillText.Text = pill;
        StatusPill.ToolTip = pill;
    }

    private void ShowOverlay(string title, string body, string buttonText, Action? buttonOverride)
    {
        OverlayTitle.Text = title;
        OverlayBody.Text = body;
        OverlayButton.Content = buttonText;
        OverlayButton.Visibility = Visibility.Visible;
        Overlay.Visibility = Visibility.Visible;
        _overlayAction = buttonOverride;
        OverlayButton.Tag = buttonOverride is null ? "reload" : "custom";
    }

    private Action? _overlayAction;

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (_suppressNavClick) { _suppressNavClick = false; return; }
        if (_webReady && Browser.CanGoBack) Browser.GoBack();
    }

    private void OnForward(object sender, RoutedEventArgs e)
    {
        if (_suppressNavClick) { _suppressNavClick = false; return; }
        if (_webReady && Browser.CanGoForward) Browser.GoForward();
    }

    private void OnReload(object sender, RoutedEventArgs e)
    {
        if (sender == OverlayButton && OverlayButton.Tag as string == "custom" && _overlayAction is not null)
        {
            _overlayAction();
            return;
        }
        Overlay.Visibility = Visibility.Collapsed;
        if (_activeTab.NeedsRecreate)
            _ = RecreateWebViewAsync();
        else if (_webReady)
            Browser.Reload();
        else
            _ = InitWebViewAsync(tab: _activeTab);
    }

    private void OnHome(object sender, RoutedEventArgs e)
    {
        if (_webReady) Browser.CoreWebView2.Navigate(UrlPolicy.HomeUrl);
    }

    private void OnZoomIn(object sender, RoutedEventArgs e)
    {
        if (_webReady) Browser.ZoomFactor = ZoomMath.StepUp(Browser.ZoomFactor, _settings.ExtendedZoomRange);
    }

    private void OnZoomOut(object sender, RoutedEventArgs e)
    {
        if (_webReady) Browser.ZoomFactor = ZoomMath.StepDown(Browser.ZoomFactor, _settings.ExtendedZoomRange);
    }

    private void OnOpenInBrowser(object sender, RoutedEventArgs e)
    {
        var src = Browser.Source?.ToString();
        if (!string.IsNullOrEmpty(src)) OpenExternal(src);
    }

    private void OnMenu(object sender, RoutedEventArgs e) => OpenMoreMenu(MenuButton);

    /// <summary>The Left Rail's ⋯ button: the same More menu, anchored to the rail button — in that layout the toolbar's own ⋯ button is hidden.</summary>
    private void OnRailMenu(object sender, RoutedEventArgs e) => OpenMoreMenu(RailMenuButton);

    private void OpenMoreMenu(System.Windows.FrameworkElement target)
    {
        // Pop-up menus live outside the window's tree, so S5 #46 scales
        // this one explicitly each time it opens.
        ShellTextScaling.Apply(MoreMenu, _settings.ShellFontScale);
        // S7 #64: "Lock now" exists only while a lock is set (and this
        // menu can't be open while locked — the window is hidden then).
        LockNowItem.Visibility = AppLock.IsLockActive(_settings) && !_isLocked
            ? Visibility.Visible
            : Visibility.Collapsed;
        // Ask about this page (v2.1.0): offered only while the
        // active tab shows a page the user opened — on a
        // conversation the item disables and its tooltip says why.
        var onConversation = PageContext.IsConversationRoute(Browser.Source?.ToString());
        AskAboutPageItem.IsEnabled = _webReady && !onConversation;
        AskAboutPageItem.ToolTip = Strings.Get(onConversation
            ? "ask_about_this_page_tooltip_conversation"
            : "ask_about_this_page_tooltip");
        // Voice in / voice out (v2.1.0): both items are toggles —
        // while a feature runs, its item names the stop instead.
        DictateItem.Header = Strings.Get(_dictation.IsListening
            ? "stop_dictation" : "dictate_into_the_message_box");
        ReadAloudItem.Header = Strings.Get(_readAloud.IsActive
            ? "stop_reading" : "read_the_last_answer_aloud");
        // Quick-attach strip (v2.1.0): the check IS the setting —
        // the same one the strip's ✕ and the Settings switch drive.
        QuickAttachItem.IsChecked = _settings.QuickAttachStripEnabled;
        // Quick ask: the item exists only while the feature is on —
        // the same switch the Settings checkbox and the hotkey obey.
        QuickAskItem.Visibility = _settings.QuickAskEnabled
            ? Visibility.Visible : Visibility.Collapsed;
        // Pinned conversations: the toggle names the act it will
        // do for the conversation on screen (and disables off one),
        // and the submenu is rebuilt from the store at every open
        // so it can never show a stale list.
        RefreshPinMenuItems();
        // Screenshot → ask (M1): the submenu's screens are the
        // monitors connected right now — rebuilt at every open for
        // the same never-stale reason.
        RefreshScreenshotMenuItems();
        MoreMenu.PlacementTarget = target;
        MoreMenu.IsOpen = true;
    }

    // ───────────────────────── settings (v0.2.0) ─────────────────────────

    /// <summary>
    /// The Settings window's test-notification button (S10 #92): the
    /// tray shows the balloon (sent even under quiet hours/DND because
    /// the user asked) and the Core line reports the outcome — naming
    /// the suppression automatic notifications are under, if any.
    /// </summary>
    private string RunTestNotification()
    {
        var (suppression, shown) = _tray.ShowTestNotification();
        return SelfTestLines.Notification(suppression, shown);
    }

    private void OnSettings(object sender, RoutedEventArgs e) => OpenSettings();

    /// <summary>
    /// Open Settings, optionally landing on a section (S10 #91: the
    /// Help pages point at the section their fix lives in — the clone
    /// carries the section id into the window's own restore-scroll, and
    /// Cancel discards it like every other clone edit).
    /// </summary>
    private void OpenSettings(string? sectionId = null)
    {
        var clone = _settings.Clone();
        if (sectionId is not null && SettingsSearch.IsKnownSection(sectionId))
            clone.SettingsLastSection = sectionId;
        var dialog = new SettingsWindow(clone, _log, _privacyGateway,
            (workingClone, id) => SwitchToProfile(workingClone, id, activeDownloadsConfirmed: true),
            notificationTest: RunTestNotification,
            globalHotkeyStatus: () => _hotkeyManager?.StatusText ?? "",
            applyWorkspace: ApplyWorkspaceFromSettings,
            quickNoteHotkeyStatus: () => _noteHotkeyManager?.StatusText ?? "",
            quickAskHotkeyStatus: () => _quickAskHotkeyManager?.StatusText ?? "",
            openWeeklyDigest: () => OpenProductivity(showStats: false),
            openStatsDashboard: () => OpenProductivity(showStats: true),
            activeDownloadCount: () => _downloads.Snapshot().Count) { Owner = this };
        // S6 #56: closing Settings returns focus to whatever invoked it
        // (usually the page itself).
        var settingsAccepted = FocusReturn.ShowDialog(dialog) == true;
        // R5B #206: snippet edits inside the dialog are live (their
        // own store, like the Privacy section's actions), so the ⋯
        // list follows them even when the dialog itself is cancelled.
        RebuildSnippetsMenu();
        if (!settingsAccepted)
            return;

        var removedProfileIds = _settings.Profiles
            .Select(p => p.Id)
            .Where(id => clone.Profiles.All(p => p.Id != id))
            .ToList();

        _settings.CloseToTray = clone.CloseToTray;
        _settings.StartWithWindows = clone.StartWithWindows;
        _settings.StartMinimizedToTray = clone.StartMinimizedToTray;
        _settings.SuspendWhenInTray = clone.SuspendWhenInTray;
        _settings.TraySuspendTimeout = clone.TraySuspendTimeout;
        _settings.TraySingleClickRestore = clone.TraySingleClickRestore;
        _settings.FlashTaskbarOnAttention = clone.FlashTaskbarOnAttention;
        _settings.ApprovalBeepEnabled = clone.ApprovalBeepEnabled;
        _settings.ApprovalToastEnabled = clone.ApprovalToastEnabled;
        _settings.QuietHoursEnabled = clone.QuietHoursEnabled;
        _settings.QuietHoursStartMinutes = clone.QuietHoursStartMinutes;
        _settings.QuietHoursEndMinutes = clone.QuietHoursEndMinutes;
        _settings.CheckForUpdates = clone.CheckForUpdates;
        // S9: update channel/frequency/snooze + What's New opt-out.
        // (State records — last check, last seen, kept installers —
        // are NOT adopted: they live outside the Settings dialog.)
        _settings.UpdateChannel = clone.UpdateChannel;
        _settings.UpdateCheckFrequency = clone.UpdateCheckFrequency;
        _settings.UpdateSnoozedUntilUtc = clone.UpdateSnoozedUntilUtc;
        _settings.ShowWhatsNew = clone.ShowWhatsNew;
        _settings.AskWhereToSave = clone.AskWhereToSave;
        _settings.NotifyWhenDownloadCompletes = clone.NotifyWhenDownloadCompletes;
        _settings.DownloadHistoryCap = clone.DownloadHistoryCap;
        _settings.CollisionPolicy = clone.CollisionPolicy;
        _settings.DownloadsFolder = clone.DownloadsFolder;
        _settings.ZoomFactor = clone.ZoomFactor;
        _settings.Profiles = clone.Profiles;
        _settings.ActiveProfileId = clone.ActiveProfileId;
        _settings.LastUrlByProfile = clone.LastUrlByProfile;
        _settings.PendingProfileFolderDeletions = clone.PendingProfileFolderDeletions;
        // R2: workspaces + their two choices ride the same adoption.
        // ActiveWorkspaceId / PendingWorkspaceApplyId are session
        // state (like the S9 records) and are NOT adopted.
        _settings.Workspaces = clone.Workspaces;
        _settings.StartupWorkspaceId = clone.StartupWorkspaceId;
        _settings.AutoSaveSession = clone.AutoSaveSession;
        // R3: profile groups, schedule rules, and the ask-vs-auto
        // choice ride the same adoption. The schedule HOLD is state
        // (like the S9 records) and is NOT adopted.
        _settings.ProfileGroups = clone.ProfileGroups;
        _settings.ProfileSwitchRules = clone.ProfileSwitchRules;
        _settings.ProfileScheduleAutoSwitch = clone.ProfileScheduleAutoSwitch;
        // R5B: the drafts switch (the per-profile conversation-view
        // fields ride the Profiles adoption above, like the zoom).
        _settings.DraftsAutosaveEnabled = clone.DraftsAutosaveEnabled;
        // v2.1.0: the draft meter switch rides the same adoption,
        // and turning it off retires the meter + offer immediately.
        _settings.DraftMeterEnabled = clone.DraftMeterEnabled;
        ApplyDraftMeterSetting();
        // v2.1.0: the follow-up chips switch rides along too; the
        // page is re-configured either way (off retires any bar).
        _settings.FollowUpChipsEnabled = clone.FollowUpChipsEnabled;
        ApplyFollowUpChipsSetting();
        // v2.1.0: the quick-attach strip switch rides along too;
        // the strip re-resolves (and re-reads) immediately.
        _settings.QuickAttachStripEnabled = clone.QuickAttachStripEnabled;
        _settings.QuickAttachIncludeScreenshots = clone.QuickAttachIncludeScreenshots;
        _settings.QuickAttachMaxFiles = clone.QuickAttachMaxFiles;
        RefreshQuickAttachStrip();
        // Quick ask: the feature switch rides along too — off
        // retires the hotkey registration on the Apply pass below
        // and hides the menu items; an open popup is left alone
        // (it is a live conversation, not chrome).
        _settings.QuickAskEnabled = clone.QuickAskEnabled;
        _settings.AlwaysOnTop = clone.AlwaysOnTop;
        // S5: appearance + Settings-window memory ride the same adoption.
        _settings.ShellLayout = clone.ShellLayout;
        _settings.Theme = clone.Theme;
        _settings.AccentColor = clone.AccentColor;
        _settings.ShellFontScale = clone.ShellFontScale;
        _settings.ToolbarOrder = clone.ToolbarOrder;
        _settings.ToolbarHidden = clone.ToolbarHidden;
        _settings.SettingsLastSection = clone.SettingsLastSection;
        _settings.SettingsWindowWidth = clone.SettingsWindowWidth;
        _settings.SettingsWindowHeight = clone.SettingsWindowHeight;
        _settings.FirstRunCompleted = clone.FirstRunCompleted;
        // S6: shortcut remaps, reduce motion, extended zoom range.
        _settings.ShortcutOverrides = clone.ShortcutOverrides;
        _settings.ReduceMotion = clone.ReduceMotion;
        _settings.ExtendedZoomRange = clone.ExtendedZoomRange;
        // S7: the autofill toggle (#68, applied live just below) and
        // the app-lock record + switches (#64 — write-through from the
        // Privacy section's own dialogs, adopted here like everything
        // else so Cancel in Settings discards a removal too). The
        // password-autosave value rides along only so the settings
        // file keeps its shape — since R7F it is always false after
        // Sanitized and is never applied to the web view.
        _settings.PasswordAutosaveEnabled = clone.PasswordAutosaveEnabled;
        _settings.GeneralAutofillEnabled = clone.GeneralAutofillEnabled;
        _settings.AppLockEnabled = clone.AppLockEnabled;
        _settings.AppLockSalt = clone.AppLockSalt;
        _settings.AppLockHash = clone.AppLockHash;
        _settings.AppLockIterations = clone.AppLockIterations;
        _settings.AppLockOnTrayHide = clone.AppLockOnTrayHide;
        // S11: the global hotkey (#96) and the musedesktop:// links
        // toggle (#99) — both take effect on OK below, not at the
        // next launch: the hotkey re-registers (freeing the old
        // combination) and the registration syncs to the toggle.
        _settings.GlobalHotkeyEnabled = clone.GlobalHotkeyEnabled;
        _settings.GlobalHotkeyGesture = clone.GlobalHotkeyGesture;
        _settings.RegisterProtocolLinks = clone.RegisterProtocolLinks;
        // R7: the language preference, the announcement switches, and
        // the text-spacing scale ride the same adoption. (Language
        // PACKS are files, written by the section's own Import button
        // like the Privacy section's actions — they are not clone
        // state, so they survive a Cancel, also like Privacy's.)
        _settings.UiLanguage = clone.UiLanguage;
        _settings.AnnouncementKindEnabled = clone.AnnouncementKindEnabled;
        _settings.ShellTextSpacingScale = clone.ShellTextSpacingScale;
        // R7B: the token ring's estimated limit — adopted here, and
        // the ring re-reads at once so the new limit shows immediately.
        _settings.Sanitized();
        if (_webReady)
        {
            // #68 live apply: the value is shared per WebView2
            // profile, so setting it on the running view covers the
            // profile (see DECISIONS). Password autosave is applied
            // as OFF unconditionally (R7F) — never from the setting.
            Browser.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            Browser.CoreWebView2.Settings.IsGeneralAutofillEnabled = _settings.GeneralAutofillEnabled;
        }
        Topmost = _settings.AlwaysOnTop;
        PinItem.IsChecked = _settings.AlwaysOnTop;
        Autostart.Sync(_settings.StartWithWindows);
        // S5 #43/#44/#45/#46 take effect immediately on OK.
        ThemeManager.Apply(_settings);
        _tray.RefreshAppearance();
        ApplyToolbarLayout();
        // R7 live apply: the localizer rebuilds from the adopted
        // settings — windows opened from now on speak the new
        // language, and the text-spacing half of ShellTextScaling's
        // pass below picks up the new scale for THIS window at once.
        // (This window's own strings were resolved when it was built;
        // they follow at the next launch — the Settings note and
        // DECISIONS say exactly that.)
        Strings.Initialize(_settings);
        ShellTextScaling.Apply(this, _settings.ShellFontScale);
        if (_webReady)
            Browser.ZoomFactor = EffectiveZoom();
        if (!_settings.SuspendWhenInTray)
            _tray.CancelPendingSuspend();
        SaveSettings();
        WakeHeldDownloads();
        ScheduleBandwidthGovernor();
        ReevaluateSchedules();
        RefreshProfileIndicator();
        // R2 #115: the workspace accent override re-applies over the
        // (possibly new) settings accent, and the ⋯ menu's list
        // follows the adopted workspaces.
        _workspaceAccentKey = null;
        ApplyWorkspaceAccent();
        RebuildWorkspacesMenu();
        RebuildSnippetsMenu();
        // R5B #201/#205 live apply: the page takes the (possibly
        // changed) profile's CSS right away.
        _ = ApplyPageStyleAsync();
        // S11 #96/#99 live apply (see the adoption above).
        _hotkeyManager?.Apply(_settings);
        // R5 #148: the quick-note hotkey re-registers on the same pass.
        _noteHotkeyManager?.Apply(_settings);
        // Quick ask: its registration follows the feature switch on
        // the same pass (off unregisters; on re-registers).
        _quickAskHotkeyManager?.Apply(_settings);
        ProtocolRegistration.Sync(_settings, _log);

        // Delete the data folders of profiles removed in the dialog. When
        // a folder can't be deleted now — it's the one this process is
        // running (WebView2 holds it open), or the delete fails — the id
        // is queued and the NEXT launch deletes it before any WebView2
        // environment exists (S3 #28).
        var queuedAny = false;
        foreach (var id in removedProfileIds)
        {
            if (AppPaths.ProfileDir(id) == _profileDir)
            {
                _log.Info($"Profile {id} removed while running; folder deletion deferred to next launch");
                Profiles.QueuePendingDeletion(_settings, id);
                queuedAny = true;
                continue;
            }
            try
            {
                var dir = AppPaths.ProfileDir(id);
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
                _log.Info($"Removed profile {id}; deleted its data folder");
            }
            catch (Exception ex)
            {
                _log.Warn($"Removing profile {id} folder failed (deferred to next launch): {ex.Message}");
                Profiles.QueuePendingDeletion(_settings, id);
                queuedAny = true;
            }
        }
        if (queuedAny)
        {
            try { SettingsStore.Save(AppPaths.SettingsPath, _settings); }
            catch (Exception ex) { _log.Warn($"Saving deferred-deletion queue failed: {ex.Message}"); }
        }
        _log.Info("Settings updated");
    }

    /// <summary>
    /// Settings' "Apply now" for a workspace (R2 #120): the same
    /// adoption shape as the profile switch — take the dialog's
    /// workspace state into the live settings, persist, then apply.
    /// The dialog closes itself afterwards, like the switch does.
    /// </summary>
    private void ApplyWorkspaceFromSettings(AppSettings workingClone, string workspaceId)
    {
        _settings.Workspaces = workingClone.Workspaces;
        _settings.StartupWorkspaceId = workingClone.StartupWorkspaceId;
        _settings.AutoSaveSession = workingClone.AutoSaveSession;
        _settings.Sanitized();
        SaveSettings();
        if (Workspaces.Find(_settings, workspaceId) is { } ws)
            ApplyWorkspace(ws, activate: true);
    }

    /// <summary>
    /// Profile switching restarts the app: a WebView2 environment is bound to
    /// its data folder for the process lifetime. Persists the dialog's
    /// profile state, relaunches detached after a short delay (the single-
    /// instance mutex frees as this process exits), and exits.
    /// </summary>
    private void SwitchToProfile(
        AppSettings workingClone, string targetProfileId, bool fromSchedule = false,
        bool activeDownloadsConfirmed = false)
    {
        if (!fromSchedule && !activeDownloadsConfirmed && _downloads.IsActive)
        {
            var activeDownloadCount = _downloads.Snapshot().Count;
            var answer = System.Windows.MessageBox.Show(this,
                Strings.Format("pr20.switch_profiles_and_restart_musedesktop_0_active_download_s_will", activeDownloadCount),
                Strings.Get("active_downloads"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
                return;
        }
        _settings.Profiles = workingClone.Profiles;
        // R3 #123/#127: a switch launched from the Settings dialog
        // also adopts its group + schedule edits (for menu/tray/palette
        // switches the "clone" IS the live settings — a no-op there).
        _settings.ProfileGroups = workingClone.ProfileGroups;
        _settings.ProfileSwitchRules = workingClone.ProfileSwitchRules;
        _settings.ProfileScheduleAutoSwitch = workingClone.ProfileScheduleAutoSwitch;
        _settings.ActiveProfileId = targetProfileId;
        if (!fromSchedule)
        {
            // R3 #123: a switch the user chose by hand holds the
            // schedule off the chosen profile until the current
            // window ends (or the next one begins) — manual wins.
            ProfileSchedule.RecordManualSwitch(_settings, targetProfileId, DateTimeOffset.Now);
        }
        _settings.Sanitized();
        SaveSettings();
        _log.Info($"Switching to profile {targetProfileId}; restarting");
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                Process.Start(new ProcessStartInfo(
                    "cmd.exe",
                    $"/c timeout /t 2 /nobreak > NUL & start \"\" \"{exe}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden,
                });
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Profile-switch relaunch failed (start the app manually): {ex.Message}");
        }
        ExitApp();
    }

    /// <summary>
    /// The ⋯ menu / tray "Switch profile" action (S3 #25): confirms, then
    /// runs the exact same persist-and-restart flow as the Settings
    /// switch. The clone argument SwitchToProfile expects is the live
    /// settings here — it only reads the profile list from it.
    /// </summary>
    private void SwitchToProfileFromMenu(string targetProfileId, bool fromSchedule = false)
    {
        var target = _settings.Profiles.FirstOrDefault(p => p.Id == targetProfileId);
        if (target is null || targetProfileId == _settings.ActiveProfileId)
            return;
        if (fromSchedule)
        {
            // The schedule already asked (or auto mode is on): no
            // second confirmation, and no manual hold is recorded.
            SwitchToProfile(_settings, targetProfileId, fromSchedule: true);
            return;
        }
        var invoker = FocusReturn.Capture();
        var activeDownloadCount = _downloads.Snapshot().Count;
        var downloadWarning = activeDownloadCount == 0
            ? ""
            : $"\n\n{activeDownloadCount} active download(s) will stop during restart; check Downloads before retrying any partial file.";
        var confirm = System.Windows.MessageBox.Show(this,
            Strings.Format("pr20.switch_to_profile_0", target.Name) +
            Strings.Get("pr20.musedesktop_restarts_now_with_that_profile_s_sign_in") + downloadWarning,
            Strings.Get("msg.switch_profile"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            FocusReturn.Restore(invoker);
            return;
        }
        SwitchToProfile(_settings, targetProfileId, activeDownloadsConfirmed: activeDownloadCount > 0);
    }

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

    /// <summary>Rebuild the ⋯ menu's Switch-profile submenu (S3 #25): active checked + disabled, accent dot as a real colored ellipse. R3: archived profiles are hidden (#130), profiles with avatars lead with their glyph (#121), and groups gather their members under a heading (#127) when any exist.</summary>
    private void RebuildSwitchProfileMenu()
    {
        SwitchProfileItem.Items.Clear();
        var visible = Profiles.VisibleProfiles(_settings);
        SwitchProfileItem.IsEnabled = visible.Count > 1;
        var placed = new HashSet<string>();
        foreach (var group in _settings.ProfileGroups)
        {
            var members = ProfileGroups.VisibleMembers(_settings, group.Id);
            if (members.Count == 0)
                continue;
            var header = new MenuItem { Header = group.Name };
            foreach (var member in members)
            {
                header.Items.Add(BuildSwitchProfileMenuItem(member));
                placed.Add(member.Id);
            }
            SwitchProfileItem.Items.Add(header);
        }
        foreach (var p in visible)
        {
            if (placed.Contains(p.Id))
                continue;
            SwitchProfileItem.Items.Add(BuildSwitchProfileMenuItem(p));
        }
    }

    /// <summary>One switchable profile row (S3 #25 shape, R3 label): glyph-or-dot label, accent ellipse, click switches with the usual confirm.</summary>
    private MenuItem BuildSwitchProfileMenuItem(AccountProfile p)
    {
        var id = p.Id;
        var item = new MenuItem
        {
            Header = Profiles.DisplayLabel(p),
            IsChecked = id == _settings.ActiveProfileId,
            IsEnabled = id != _settings.ActiveProfileId,
        };
        if (ProfileColors.HexFor(p.DisplayColor) is { } hex)
        {
            item.Icon = new System.Windows.Shapes.Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = new System.Windows.Media.SolidColorBrush(
                    (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex)),
            };
        }
        item.Click += (_, _) => SwitchToProfileFromMenu(id);
        return item;
    }

    /// <summary>Shows the active profile name in the ⋯ menu and tray tooltip when more than one switchable profile exists.</summary>
    private void RefreshProfileIndicator()
    {
        var active = _settings.Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId);
        var multi = Profiles.VisibleProfiles(_settings).Count > 1;
        ProfileItem.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        ProfileSeparator.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        if (multi && active is not null)
            ProfileItem.Header = Strings.Format("ui.profile_prefix", Profiles.DisplayLabel(active));
        _tray.SetText(multi && active is not null ? $"MuseDesktop — {Profiles.DisplayLabel(active)}" : "MuseDesktop");
        // S4 #37: the tray icon carries the active profile's tint.
        _tray.SetProfileColor(active?.DisplayColor);
        RebuildSwitchProfileMenu();
        ApplyWindowTitle();
        // S4 #33: the Jump List mirrors the profile list.
        JumpListBuilder.Apply(_settings, _log);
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

    /// <summary>
    /// Count one blocked thing for the privacy report (#67) and persist
    /// immediately — the file is tiny and blocks are rare, so durability
    /// beats batching. Counts + host only, by construction of the model.
    /// </summary>
    private void RecordPrivacy(PrivacyEventCategory category, string kind, string? host)
    {
        try
        {
            _privacyStats.Record(category, kind, host, DateTimeOffset.UtcNow);
            PrivacyStatsStore.Save(AppPaths.PrivacyStatsPath, _privacyStats);
        }
        catch (Exception ex)
        {
            _log.Warn($"Privacy report save failed: {ex.Message}");
        }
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

    /// <summary>
    /// Certificate errors (#69): ask, every time, in plain language.
    /// "Continue anyway" is remembered per host for THIS session only
    /// (WebView2 also caches an AlwaysAllow for the session; the app's
    /// own cache mirrors it so repeat errors don't re-ask) — nothing
    /// is persisted, so a restart forgets it. The default is Go back.
    /// </summary>
    private void OnServerCertificateErrorDetected(
        object? sender, CoreWebView2ServerCertificateErrorDetectedEventArgs e)
    {
        if (!IsKnownWebViewEvent(sender))
        {
            e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
            return;
        }
        var deferral = e.GetDeferral();
        try
        {
            var host = HostOf(e.RequestUri) ?? Strings.Get("main.unknown_host");
            if (_certDecisions.TryGetValue(host, out var remembered))
            {
                e.Action = remembered
                    ? CoreWebView2ServerCertificateErrorAction.AlwaysAllow
                    : CoreWebView2ServerCertificateErrorAction.Cancel;
                return;
            }
            _log.Warn($"Certificate error for {host}: {e.ErrorStatus}");
            var details = "";
            try
            {
                var cert = e.ServerCertificate;
                details = Strings.Format("msg.cert_details", cert.Subject, cert.Issuer, cert.ValidFrom, cert.ValidTo);
            }
            catch { /* the explainer + error name still carry the dialog */ }
            var invoker = FocusReturn.Capture();
            var answer = System.Windows.MessageBox.Show(this,
                Strings.Format("msg.cert_problem_body", host,
                    ConnectionInfo.CertificateErrorExplainer,
                    ConnectionInfo.DescribeCertificateError(e.ErrorStatus.ToString()) + details),
                Strings.Get("msg.certificate_warning"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No);
            FocusReturn.Restore(invoker);
            var proceed = answer == MessageBoxResult.Yes;
            _certDecisions[host] = proceed;
            _log.Info(proceed
                ? $"User continued past a certificate error for {host} (this session only)"
                : $"User went back at a certificate error for {host}");
            e.Action = proceed
                ? CoreWebView2ServerCertificateErrorAction.AlwaysAllow
                : CoreWebView2ServerCertificateErrorAction.Cancel;
        }
        catch (Exception ex)
        {
            _log.Warn($"Certificate dialog failed; blocking the page: {ex.Message}");
            e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>The padlock dialog (#69): the current connection's facts, from the ⋯ menu.</summary>
    private async void OnConnectionSecurity(object sender, RoutedEventArgs e)
    {
        var url = _webReady ? Browser.Source?.ToString() : null;
        var lines = ConnectionInfo.SecurityLine(url);
        var version = _privacyGateway.RuntimeVersion;
        lines += Strings.Format("msg.webview2_runtime_line", version ?? Strings.Get("msg.unknown"));
        var continuedHosts = _certDecisions.Where(kv => kv.Value).Select(kv => kv.Key).ToList();
        if (continuedHosts.Count > 0)
        {
            lines += Strings.Format("msg.cert_continued_hosts", string.Join(", ", continuedHosts));
        }
        var canForget = continuedHosts.Count > 0 && _webReady;
        var invoker = FocusReturn.Capture();
        var answer = System.Windows.MessageBox.Show(this, lines, Strings.Get("msg.connection_security"),
            canForget ? MessageBoxButton.YesNo : MessageBoxButton.OK,
            MessageBoxImage.Information);
        FocusReturn.Restore(invoker);
        if (canForget && answer == MessageBoxResult.Yes)
        {
            try
            {
                await Browser.CoreWebView2.ClearServerCertificateErrorActionsAsync();
                _certDecisions.Clear();
                _log.Info("Session certificate-error choices forgotten from the connection dialog");
                SetStatus(Strings.Get("status.certificate_choices_forgotten_you_ll_be"));
            }
            catch (Exception ex)
            {
                _log.Warn($"Forgetting certificate choices failed: {ex.Message}");
            }
        }
    }

    /// <summary>The log viewer (#66): the log itself plus its redaction audit.</summary>
    private void OnViewLog(object sender, RoutedEventArgs e)
    {
        var dialog = new LogViewerWindow { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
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

    // ─────────────────── S11: hotkey, intents, dictate, drop ───────────────────

    /// <summary>
    /// One press of the global hotkey (S11 #96). Core's DecideToggle
    /// owns the matrix (lock > modal > foreground toggle); this only
    /// reads the live state and runs the outcome. "Bring forward" and
    /// "show" are both ShowFromTray — it activates without ever
    /// hiding, which is exactly what the modal case requires.
    /// </summary>
    private void OnGlobalHotkeyPressed()
    {
        var modalOpen = System.Windows.Application.Current.Windows.OfType<Window>()
            .Any(w => w != this && w is not LockWindow && w.IsVisible);
        var foreground = _hotkeyManager?.IsWindowForeground ?? false;
        switch (GlobalHotkey.DecideToggle(_isLocked, modalOpen, IsVisible, foreground))
        {
            case HotkeyToggleAction.ShowLockScreen:
                PresentLockWindow();
                break;
            case HotkeyToggleAction.HideToTray:
                _log.Info("Global hotkey: hiding MuseDesktop to the tray");
                HideToTray(showBalloon: false);
                break;
            case HotkeyToggleAction.BringForwardOnly:
            case HotkeyToggleAction.ShowWindow:
                ShowFromTray();
                break;
        }
    }

    /// <summary>
    /// Apply a launch intent (S11 #99/#100) — the one entry every
    /// outside ask funnels through: a second launch's CLI or link
    /// (via App's wake handler) and this launch's own leftover intent.
    /// While locked, Core's rule queues it (last wins) and the lock
    /// screen is the only answer; OnAppUnlocked applies what queued.
    /// The one exception is exit-for-update (R7D), which Core's rule
    /// applies immediately even while locked — see ApplyLaunchIntentNow.
    /// </summary>
    public void ApplyLaunchIntent(LaunchIntent intent)
    {
        if (LaunchIntentRouting.Decide(intent, _isLocked) == IntentDisposition.QueueBehindLock)
        {
            _pendingIntents.Offer(intent);
            _log.Info($"Launch intent queued behind the app lock: {DescribeIntent(intent)}");
            PresentLockWindow();
            return;
        }
        ApplyLaunchIntentNow(intent);
    }

    private static string DescribeIntent(LaunchIntent intent) =>
        intent.Kind == LaunchIntentKind.SwitchProfile
            ? $"switch profile '{intent.ProfileId}'"
            : intent.Kind.ToString();

    private void ApplyLaunchIntentNow(LaunchIntent intent)
    {
        switch (intent.Kind)
        {
            case LaunchIntentKind.ExitForUpdate:
                // R7D: the installer is waiting to replace this build
                // and will reopen the app when it finishes. Close
                // cleanly through the ordinary exit path — no window
                // is shown for this (the app may be hidden in the
                // tray; the wake reaches here either way), no prompt:
                // the user already accepted this update. Routing
                // (Core) applies this intent immediately, even behind
                // the app lock — exiting reveals nothing, and the
                // lock re-engages at the next launch as after any exit.
                _log.Info("Closing for update — the installer will reopen MuseDesktop");
                ExitApp();
                break;
            case LaunchIntentKind.ShowWindow:
                ShowFromTray();
                break;
            case LaunchIntentKind.GoHome:
                ShowFromTray();
                OnHome(this, new RoutedEventArgs());
                break;
            case LaunchIntentKind.OpenSettings:
                OpenSettingsWindow();
                break;
            case LaunchIntentKind.OpenDownloads:
                OpenDownloadsFromTray();
                break;
            case LaunchIntentKind.OpenCommandPalette:
                ShowFromTray();
                OpenPalette();
                break;
            case LaunchIntentKind.ShowHelp:
                ShowFromTray();
                OnHelp(this, new RoutedEventArgs());
                break;
            case LaunchIntentKind.QuickDictate:
                QuickDictate();
                break;
            case LaunchIntentKind.SwitchProfile:
                if (intent.ProfileId is null || intent.ProfileId == _settings.ActiveProfileId)
                {
                    ShowFromTray();
                }
                else if (_settings.Profiles.All(p => p.Id != intent.ProfileId))
                {
                    // Validated upstream (cold start / link parse), but
                    // a profile can be removed between the two — never
                    // crash on a stale id, just show the window.
                    _log.Warn($"Launch intent named unknown profile '{intent.ProfileId}' — showing the window instead");
                    ShowFromTray();
                }
                else
                {
                    ShowFromTray();
                    SwitchToProfileFromMenu(intent.ProfileId);
                }
                break;
        }
    }

    /// <summary>
    /// Quick dictate (S11 #97): the tray item, the Jump List task, the
    /// --dictate flag, and the dictate intent all land here. Show the
    /// window, give the Muse PAGE the focus, and state the honest
    /// next step in the status bar. The boundary is deliberate:
    /// MuseDesktop never injects script into muse.ai, so it cannot
    /// press Muse's voice button or move the page's own focus onto
    /// the composer — focus enters the page here (WebView2's Focus),
    /// and Muse's own UI takes it from there.
    /// </summary>
    public void QuickDictate()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        ShowFromTray();
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.muse_isn_t_ready_yet_quick_dictate_will"));
            return;
        }
        try { Browser.Focus(); }
        catch (Exception ex) { _log.Warn($"Quick dictate focus failed: {ex.Message}"); }
        if (_micGrantedThisSession)
        {
            SetStatus(Strings.Get("dictate.ready_note"));
            return;
        }
        // Not granted yet this session — but Muse's saved choice (the
        // S7 permission record) may already say Allow, in which case
        // nothing needs granting. Check before sending the user off to
        // grant anything; the provisional line shows meanwhile.
        SetStatus(Strings.Get("dictate.grant_needed_note"));
        _ = RefreshQuickDictateNoteAsync();
    }

    private async Task RefreshQuickDictateNoteAsync()
    {
        try
        {
            var rows = await _privacyGateway.GetPermissionsAsync();
            var saved = rows.FirstOrDefault(r =>
                r.Kind.Equals("Microphone", StringComparison.OrdinalIgnoreCase)
                && r.Host.Equals("muse.ai", StringComparison.OrdinalIgnoreCase));
            if (saved?.State == "Allow")
                SetStatus(Strings.Get("dictate.ready_note"));
        }
        catch (Exception ex) { _log.Warn($"Quick dictate permission check failed: {ex.Message}"); }
    }

    // ── #98 drag & drop ──
    // Verified against the pinned SDK (1.0.4258.31): the windowed
    // WebView2 controller registers its own OLE drop target on its
    // child window and exposes NO drop events or settings to the host
    // (the SDK's only drag member is on the composition controller,
    // which this app doesn't use). Dropping a file on the Muse page
    // therefore already works end-to-end — the page's own upload UI
    // receives it — and nothing in the shell ever blocked it. What the
    // shell adds is guidance: while a file drag is over the app's own
    // chrome (the part WPF can see), the frame ring lights and the
    // status bar points at the page. The shell never reads, accepts,
    // or forwards dropped files.

    // (Media types fully qualified throughout: the WinForms global
    // usings make DragEventArgs/DataFormats ambiguous — the codebase's
    // standing pattern for this collision.)
    private void OnDragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            SetDropHint(true);
    }

    private void OnDragOver(object sender, System.Windows.DragEventArgs e)
    {
        // Over the shell chrome a drop has nowhere honest to go (the
        // files belong to the page), so the cursor says no while the
        // hint points at the page. Over the page itself WebView2 owns
        // the cursor — WPF never sees that part of the drag.
        e.Effects = System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDragLeave(object sender, System.Windows.DragEventArgs e) => SetDropHint(false);

    private void OnDrop(object sender, System.Windows.DragEventArgs e)
    {
        SetDropHint(false);
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Handled = true;
            SetStatus(Strings.Get("status.files_attach_on_the_muse_page_drop_them"));
        }
    }

    private void SetDropHint(bool on)
    {
        if (_dropHintOn == on)
            return;
        _dropHintOn = on;
        RefreshWebFocusRing();
        if (on)
            SetStatus(Strings.Get("status.drop_on_the_muse_page_to_attach_the"));
        else if (_webReady && !_downloads.IsTransferring)
            SetStatus(Strings.Get("status.ready"));
    }

    // ───────────────────────── update check (v0.2.0) ─────────────────────────

    private void OnCheckForUpdates(object sender, RoutedEventArgs e)
    {
        // S9 #81: once an update is known, the ⋯ item opens the in-app
        // update window (download + verify + install, or snooze). The
        // release page remains a button inside that window.
        if (_updateRelease is not null)
        {
            var invoker = FocusReturn.Capture();
            var window = new UpdateWindow(_updateRelease, _settings, _log, SaveSettings)
            { Owner = this };
            ShellTextScaling.Apply(window, _settings.ShellFontScale);
            window.ShowDialog();
            FocusReturn.Restore(invoker);
            return;
        }
        _ = CheckForUpdatesAsync(manual: true);
    }

    /// <summary>
    /// The automatic check's gate (v0.13.0, S9 #83): safe mode and the
    /// master switch first (unchanged), then Core's schedule — the
    /// frequency since the last check plus any active snooze. Manual
    /// checks never pass through here: the user asked, so they run.
    /// </summary>
    private void MaybeAutoCheckForUpdates()
    {
        if (!SafeModePolicy.ShouldCheckForUpdates(_safeMode, _settings.CheckForUpdates))
            return;
        if (!UpdateSchedule.ShouldAutoCheck(
                DateTimeOffset.UtcNow, updatesEnabled: true, _settings.UpdateCheckFrequency,
                _settings.LastUpdateCheckUtc, _settings.UpdateSnoozedUntilUtc))
            return;
        _ = CheckForUpdatesAsync(manual: false);
    }

    /// <summary>
    /// Runs the update check (UpdateService) and applies the outcome to
    /// the menu and status bar. Manual checks report every outcome;
    /// the automatic launch check only speaks up when an update exists.
    /// Every run stamps LastUpdateCheckUtc (the frequency gate's input).
    /// </summary>
    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_checkingUpdate)
            return;
        _checkingUpdate = true;
        try
        {
            if (manual)
                SetStatus(Strings.Get("status.checking_for_updates"));
            _settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
            var version = typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0);
            var outcome = await UpdateService.CheckAsync(version, _settings.UpdateChannel, _log);
            switch (outcome.Kind)
            {
                case UpdateOutcomeKind.Available when AppPaths.IsPortable:
                    // v2.6.0: a portable copy is notify-only — it never
                    // reaches the update window (which downloads and
                    // runs the Setup installer). The prompt offers the
                    // release's portable package download instead.
                    OfferPortableUpdate(outcome);
                    break;
                case UpdateOutcomeKind.Available:
                    _updateTag = outcome.Tag;
                    _updateUrl = outcome.Url;
                    _updateRelease = outcome.Release;
                    UpdateItem.Header = Strings.Format("ui.update_available", outcome.Tag);
                    UpdateItem.ToolTip = Strings.Get("ui.download_and_install_the_update_inside");
                    SetStatus(Strings.Format("announce.update.available", outcome.Tag));
                    // S6 #54: screen readers hear the update notice too.
                    Announcer.Kind(AnnouncementKind.Updates,
                        Strings.Format("announce.update.available", outcome.Tag ?? Strings.Get("announce.new_version")));
                    break;
                case UpdateOutcomeKind.UpToDate:
                    if (manual) SetStatus(Strings.Format("status.youre_up_to_date", version.ToString(3)));
                    break;
                case UpdateOutcomeKind.Unreachable:
                    if (manual) SetStatus(Strings.Get("status.couldn_t_check_for_updates_github_didn"));
                    break;
                case UpdateOutcomeKind.BadData:
                    if (manual) SetStatus(Strings.Get("status.couldn_t_read_the_update_information"));
                    break;
                default:
                    if (manual) SetStatus(Strings.Get("status.couldn_t_check_for_updates_are_you"));
                    break;
            }
            // Persist the check stamp (and anything the update window
            // changed) — SaveSettings is the window's ordinary path.
            SaveSettings();
        }
        finally
        {
            _checkingUpdate = false;
        }
    }

    /// <summary>
    /// The portable copy's update prompt (v2.6.0): a newer release
    /// exists, and the offer is the release's portable package
    /// download in the browser (Core's PortableUpdateOffer picks the
    /// .paf.exe asset, or the release page for releases that predate
    /// the package). Running that installer over this copy is the
    /// update — the package keeps the Data folder. Nothing is ever
    /// downloaded or run by the app itself in portable mode. Yes opens
    /// the download; No snoozes the reminder until tomorrow through
    /// the ordinary snooze setting, so the launch prompt never nags.
    /// The URL is never logged (version + kind only).
    /// </summary>
    private void OfferPortableUpdate(UpdateOutcome outcome)
    {
        var offer = outcome.Release is null ? null : PortableUpdateOffer.Create(outcome.Release);
        if (offer is null)
        {
            SetStatus(Strings.Get("status.couldn_t_read_the_update_information"));
            return;
        }
        SetStatus(Strings.Format("announce.update.available", outcome.Tag));
        Announcer.Kind(AnnouncementKind.Updates,
            Strings.Format("announce.update.available", outcome.Tag ?? Strings.Get("announce.new_version")));
        _log.Info($"Portable update offered: v{offer.Version} ({(offer.IsPackageDownload ? "package download" : "release page")})");
        var answer = System.Windows.MessageBox.Show(this,
            Strings.Format(PortableUpdatePolicy.PromptBodyKey, "v" + offer.Version),
            Strings.Get(PortableUpdatePolicy.PromptTitleKey),
            MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (answer == MessageBoxResult.Yes)
        {
            OpenExternal(offer.DownloadUrl);
        }
        else
        {
            _settings.UpdateSnoozedUntilUtc =
                UpdateSchedule.SnoozeUntil(DateTimeOffset.UtcNow, UpdateSnooze.Tomorrow);
            SaveSettings();
        }
    }


    // ─────────────────── v0.5.0 Slice 1 (items 1–12) ───────────────────

    // #1 Find in page — CoreWebView2.Find (pinned SDK 1.0.4258.31).
    /// <summary>
    /// Run a remappable action (S6 #53): if the pressed gesture matches
    /// an action's effective gesture (the user's override or the
    /// default), run it and report handled. Settings writes overrides
    /// in Core's canonical text and effective gestures are parsed back,
    /// so this is a plain equality check per action.
    /// </summary>
    private bool TryRemappedShortcut(Key key, ModifierKeys modifiers)
    {
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
            return false;
        var gesture = new ShortcutGesture(ToGestureModifiers(modifiers), key.ToString());
        foreach (var action in ShortcutCatalog.Remappable)
        {
            if (!ShortcutBindings.EffectiveGesture(action.Id, _settings.ShortcutOverrides).Equals(gesture))
                continue;
            switch (action.Id)
            {
                case ShortcutCatalog.SettingsId: OnSettings(this, new RoutedEventArgs()); break;
                case ShortcutCatalog.DownloadsId: OnDownloads(this, new RoutedEventArgs()); break;
                case ShortcutCatalog.HomeId: OnHome(this, new RoutedEventArgs()); break;
                default: break;
            }
            return true;
        }
        return false;
    }

    private static GestureModifiers ToGestureModifiers(ModifierKeys modifiers)
    {
        var result = GestureModifiers.None;
        if (modifiers.HasFlag(ModifierKeys.Control)) result |= GestureModifiers.Control;
        if (modifiers.HasFlag(ModifierKeys.Alt)) result |= GestureModifiers.Alt;
        if (modifiers.HasFlag(ModifierKeys.Shift)) result |= GestureModifiers.Shift;
        return result;
    }

    private void OnFind(object sender, RoutedEventArgs e) => ShowFindBar();

    private void ShowFindBar()
    {
        FindBar.Visibility = Visibility.Visible;
        FindTextBox.Focus();
        FindTextBox.SelectAll();
        if (!string.IsNullOrEmpty(FindTextBox.Text))
            _ = StartFindAsync();
    }

    private async Task StartFindAsync()
    {
        if (!_webReady) return;
        try
        {
            var find = Browser.CoreWebView2.Find;
            var term = FindTextBox.Text;
            if (string.IsNullOrEmpty(term))
            {
                find.Stop();
                FindCountText.Text = "";
                return;
            }
            var options = Browser.CoreWebView2.Environment.CreateFindOptions();
            options.FindTerm = term;
            options.ShouldHighlightAllMatches = true;
            options.SuppressDefaultFindDialog = true;
            await find.StartAsync(options);
            UpdateFindCount();
        }
        catch (Exception ex) { _log.Warn($"Find failed: {ex.Message}"); }
    }

    private void UpdateFindCount()
    {
        if (!_webReady || Browser.CoreWebView2 is null) return;
        var find = Browser.CoreWebView2.Find;
        if (string.IsNullOrEmpty(FindTextBox.Text)) { FindCountText.Text = ""; return; }
        if (find.MatchCount == 0) { FindCountText.Text = Strings.Get("ui.no_results"); return; }
        FindCountText.Text = find.ActiveMatchIndex >= 0
            ? Strings.Format("main.find_of", find.ActiveMatchIndex + 1, find.MatchCount)
            : Strings.Format("main.find_found", find.MatchCount);
    }

    private void OnFindTextChanged(object sender, TextChangedEventArgs e) => _ = StartFindAsync();

    private void OnFindTextKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) OnFindPrevious(this, e);
            else OnFindNext(this, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CloseFindBar();
            e.Handled = true;
        }
    }

    private void OnFindNext(object sender, RoutedEventArgs e)
    { if (_webReady) Browser.CoreWebView2.Find.FindNext(); }

    private void OnFindPrevious(object sender, RoutedEventArgs e)
    { if (_webReady) Browser.CoreWebView2.Find.FindPrevious(); }

    private void OnFindClose(object sender, RoutedEventArgs e) => CloseFindBar();

    private void CloseFindBar()
    {
        try { if (_webReady) Browser.CoreWebView2.Find.Stop(); } catch { /* cosmetic */ }
        FindBar.Visibility = Visibility.Collapsed;
        Browser.Focus();
    }

    // #2 Print / Save as PDF.
    private void OnPrint(object sender, RoutedEventArgs e)
    {
        if (!_webReady) return;
        try { Browser.CoreWebView2.ShowPrintUI(); }
        catch (Exception ex) { _log.Warn($"Print failed: {ex.Message}"); SetStatus(Strings.Get("status.printing_isn_t_available_right_now")); }
    }

    private async void OnSaveAsPdf(object sender, RoutedEventArgs e)
    {
        if (!_webReady) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = Strings.Get("dlg.filter_pdf"),
            FileName = "muse-page.pdf",
            Title = Strings.Get("ui.save_page_as_pdf"),
        };
        // S6 #56: even a common dialog returns focus to the invoker.
        var invoker = FocusReturn.Capture();
        var chosen = dialog.ShowDialog(this) == true;
        FocusReturn.Restore(invoker);
        if (!chosen) return;
        try
        {
            var printSettings = Browser.CoreWebView2.Environment.CreatePrintSettings();
            var ok = await Browser.CoreWebView2.PrintToPdfAsync(dialog.FileName, printSettings);
            SetStatus(ok ? Strings.Format("status.saved_pdf_to", Path.GetFileName(dialog.FileName)) : Strings.Get("status.saving_the_pdf_failed"));
            if (!ok) _log.Warn("PrintToPdfAsync reported failure");
        }
        catch (Exception ex)
        {
            _log.Warn($"Save as PDF failed: {ex.Message}");
            SetStatus(Strings.Get("status.saving_the_pdf_failed"));
        }
    }

    // #4 Copy page address (Open in browser already exists as OnOpenInBrowser).
    private void OnCopyPageAddress(object sender, RoutedEventArgs e)
    {
        var src = Browser.Source?.ToString();
        if (string.IsNullOrEmpty(src)) return;
        try { System.Windows.Clipboard.SetText(src); SetStatus(Strings.Get("status.page_address_copied")); }
        catch { SetStatus(Strings.Get("status.couldn_t_copy_the_page_address")); }
    }

    // #7 Open in new window — a secondary window on the SAME environment.
    private void OnOpenInNewWindow(object sender, RoutedEventArgs e)
    {
        if (!_webReady) return;
        var src = Browser.Source?.ToString();
        if (string.IsNullOrEmpty(src)
            || UrlPolicy.ClassifyNavigation(src) != LinkDisposition.InApp)
        {
            SetStatus(Strings.Get("status.there_s_no_in_app_page_to_open_in_a_new"));
            return;
        }
        try
        {
            var window = new SecondaryWindow(Browser.CoreWebView2.Environment, _log, src, _settings.ActiveProfileId) { Owner = this };
            TrackSecondaryWindow(window);
            window.Show();
        }
        catch (Exception ex)
        {
            _log.Warn($"Open in new window failed: {ex.Message}");
            SetStatus(Strings.Get("status.couldn_t_open_a_second_window"));
        }
    }

    /// <summary>
    /// Register a secondary window for the palette/switcher (R1
    /// #102/#103): it gets a stable id for this session, its
    /// activations feed the MRU list, its Ctrl+K asks for the palette
    /// owned by itself, and closing it unregisters it everywhere.
    /// </summary>
    private void TrackSecondaryWindow(SecondaryWindow window)
    {
        var id = $"secondary-{++_secondarySeq}";
        _trackedWindows[window] = id;
        window.PaletteRequested = () => OpenPalette(window);
        window.Activated += (_, _) => _windowMru.Touch(id);
        window.Closed += (_, _) =>
        {
            _trackedWindows.Remove(window);
            _windowMru.Remove(id);
            // R2 #117/#118: the journal follows the arrangement.
            UpdateSessionJournal();
        };
        _windowMru.Touch(id);
        UpdateSessionJournal();
    }

    // #5 Always-on-top pin.
    private void OnTogglePin(object sender, RoutedEventArgs e)
    {
        // A menu click arrives with the check already flipped; the
        // toolbar pin button (and every other caller) means "toggle".
        if (sender is MenuItem)
            SetAlwaysOnTop(PinItem.IsChecked);
        else
            SetAlwaysOnTop(!_settings.AlwaysOnTop);
    }

    /// <summary>The one always-on-top setter (S1 #5): the setting, the menu check, the window, and the status line move together — the palette's window action (R1 #104) lands here too.</summary>
    private void SetAlwaysOnTop(bool on)
    {
        _settings.AlwaysOnTop = on;
        PinItem.IsChecked = on;
        Topmost = on;
        SetStatus(on ? Strings.Get("status.window_will_stay_on_top") : Strings.Get("status.window_no_longer_stays_on_top"));
        SaveSettings();
    }

    // #6 Focus / compact mode (F8). Session-only, never persisted.

    /// <summary>Shell layout choice (2026-11-01; three layouts from 2.0.0 — the More-menu twin of the Settings Appearance picker), persisted at once like the pin toggle. The Compact Focus item keeps its original toggle behaviour: unticking it returns to Standard. The other two items select their layout outright.</summary>
    private void OnToggleCompactFocusLayout(object sender, RoutedEventArgs e) =>
        SetShellLayout(CompactFocusItem.IsChecked ? ShellLayout.CompactFocus : ShellLayout.Standard);

    private void OnSelectStandardLayout(object sender, RoutedEventArgs e) => SetShellLayout(ShellLayout.Standard);

    private void OnSelectLeftRailLayout(object sender, RoutedEventArgs e) => SetShellLayout(ShellLayout.LeftRail);

    private void SetShellLayout(ShellLayout layout)
    {
        _settings.ShellLayout = layout;
        ApplyDensity();
        SaveSettings();
        SetStatus(Strings.Get(layout switch
        {
            ShellLayout.CompactFocus => "status.compact_focus_layout_on",
            ShellLayout.LeftRail => "status.left_rail_layout_on",
            _ => "status.standard_layout_on",
        }));
    }

    private void OnToggleFocusMode(object sender, RoutedEventArgs e) =>
        SetFocusMode(sender is MenuItem ? FocusItem.IsChecked : !_focusMode);

    private void SetFocusMode(bool on)
    {
        _focusMode = on;
        FocusItem.IsChecked = on;
        Toolbar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        TabStrip.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        // Leaving focus mode restores the chrome the LAYOUT wants:
        // the status bar in Standard, the pill in Compact Focus.
        var layoutMetrics = ShellLayoutMetrics.For(_settings.ShellLayout, _settings.Density);
        StatusBar.Visibility = !on && layoutMetrics.StatusBarVisible
            ? Visibility.Visible : Visibility.Collapsed;
        StatusPill.Visibility = !on && layoutMetrics.StatusPillVisible
            ? Visibility.Visible : Visibility.Collapsed;
        // The rail is chrome too: focus mode hides it, and exiting
        // restores it when the layout is Left Rail.
        ApplyRailChrome(layoutMetrics);
        // v2.1.0: the quick-attach strip is chrome too — hidden in
        // focus mode, restored on exit when the layout allows it.
        UpdateQuickAttachStripVisibility();
        if (on)
        {
            // R5 #141: focus mode fills the screen — the window
            // maximizes (its prior state is restored on exit) on top
            // of the chrome hiding. Full screen (F11) manages its own
            // state and is left alone.
            _focusPrevState = WindowState;
            if (!_isFullScreen && WindowState != WindowState.Maximized)
                WindowState = WindowState.Maximized;
            if (_settings.FocusTimerAutoStart)
                StartFocusTimer();
            SetStatus(Strings.Get("status.focus_mode_press_f8_or_esc_to_exit"));
            Announcer.Kind(AnnouncementKind.Focus,
                Strings.Get("status.focus_mode_press_f8_or_esc_to_exit"));
        }
        else
        {
            // Leaving focus mode stops the focus timer; the minutes it
            // banked still count toward the weekly stats.
            if (_focusTimer.State != FocusTimerState.Idle)
            {
                _focusTimer.Stop(DateTimeOffset.Now);
                DrainTimerMinutes();
                UpdateProductivityTimer();
            }
            if (!_isFullScreen && _focusPrevState != WindowState.Maximized
                && WindowState == WindowState.Maximized)
                WindowState = _focusPrevState;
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

    /// <summary>Save the current page to the active profile's reading list (R5 #143). Only Muse pages save — Core's AppRoute gate decides, and the status line says so when it refuses.</summary>
    private void SavePageToReadingList()
    {
        var url = _webReady ? Browser.Source?.ToString() : null;
        try
        {
            var lists = ReadingListStore.Load(AppPaths.ReadingListPath);
            var entry = lists.Add(_settings.ActiveProfileId, _pageTitle, url, DateTimeOffset.UtcNow);
            if (entry is null)
            {
                SetStatus(Strings.Get("status.the_reading_list_only_holds_muse_pages"));
                return;
            }
            ReadingListStore.Save(AppPaths.ReadingListPath, lists);
            SetStatus(Strings.Format("status.saved_to_reading_list", entry.Title));
        }
        catch (Exception ex)
        {
            _log.Warn($"Reading list save failed: {ex.Message}");
            SetStatus(Strings.Get("status.couldn_t_save_to_the_reading_list_see"));
        }
    }

    /// <summary>
    /// Pinned conversations: the ⋯ menu's half. The toggle item
    /// names the act it will do for the conversation on screen —
    /// Pin on an unpinned conversation, Unpin on a pinned one —
    /// and disables anywhere that isn't a conversation (Core's
    /// route rule decides). The submenu lists the active profile's
    /// pins by title, newest first, open-only: unpinning a pin you
    /// aren't looking at lives in the Library's Pinned tab.
    /// </summary>
    private void RefreshPinMenuItems()
    {
        var url = _webReady ? Browser.Source?.ToString() : null;
        PinnedConversations pins;
        try { pins = PinnedConversationStore.Load(AppPaths.PinsPath); }
        catch { pins = new PinnedConversations(); }
        var profileId = _settings.ActiveProfileId;
        PinConversationItem.IsEnabled = _webReady && PinnedConversations.IsPinnableUrl(url);
        PinConversationItem.Header = Strings.Get(
            pins.FindByUrl(profileId, url) is not null ? "unpin_conversation" : "pin_conversation");
        PinnedConversationsItem.Items.Clear();
        var entries = pins.EntriesFor(profileId);
        if (entries.Count == 0)
        {
            PinnedConversationsItem.Items.Add(new MenuItem
            {
                Header = Strings.Get("ui.no_pins_yet"),
                IsEnabled = false,
            });
            return;
        }
        foreach (var pin in entries)
        {
            var captured = pin;
            var item = new MenuItem { Header = PinnedConversationRow.TitleFor(captured) };
            item.Click += (_, _) => OpenPinnedConversation(captured);
            PinnedConversationsItem.Items.Add(item);
        }
    }

    private void OnTogglePinConversation(object sender, RoutedEventArgs e) => TogglePinCurrentConversation();

    /// <summary>
    /// Pin or unpin the conversation on screen (the ⋯ toggle and
    /// the palette action — one path). The title is the page title
    /// the shell already holds, frozen at pin time by the store.
    /// Every outcome gets its own status line, including the plain
    /// refusals: not a conversation, the list is full. An
    /// already-pinned conversation can't reach the pin half — the
    /// toggle unpins it instead — so AlreadyPinned is only a
    /// belt-and-braces answer here.
    /// </summary>
    private void TogglePinCurrentConversation()
    {
        var url = _webReady ? Browser.Source?.ToString() : null;
        if (!PinnedConversations.IsPinnableUrl(url))
        {
            SetStatus(Strings.Get("status.pins_only_on_conversations"));
            return;
        }
        try
        {
            var pins = PinnedConversationStore.Load(AppPaths.PinsPath);
            var profileId = _settings.ActiveProfileId;
            if (pins.FindByUrl(profileId, url) is { } existing)
            {
                pins.Unpin(profileId, existing.Id);
                PinnedConversationStore.Save(AppPaths.PinsPath, pins);
                SetStatus(Strings.Format("status.unpinned_conversation", PinnedConversationRow.TitleFor(existing)));
                return;
            }
            switch (pins.Pin(profileId, _pageTitle, url, DateTimeOffset.UtcNow, out var pin))
            {
                case PinOutcome.Pinned:
                    PinnedConversationStore.Save(AppPaths.PinsPath, pins);
                    SetStatus(Strings.Format("status.pinned_conversation", PinnedConversationRow.TitleFor(pin!)));
                    break;
                case PinOutcome.AlreadyPinned:
                    SetStatus(Strings.Get("status.already_pinned"));
                    break;
                case PinOutcome.Full:
                    SetStatus(Strings.Format("status.pin_list_full", PinnedConversations.MaxPerProfile));
                    break;
                default:
                    SetStatus(Strings.Get("status.pins_only_on_conversations"));
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Pin change failed: {ex.Message}");
            SetStatus(Strings.Get("status.couldnt_change_pins"));
        }
    }

    /// <summary>Open a pinned conversation in the current tab (the ⋯ submenu and the Library's Pinned tab both land here).</summary>
    private void OpenPinnedConversation(PinnedConversation pin)
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        Browser.CoreWebView2.Navigate(pin.Url);
    }

    /// <summary>The reading-list window (R5 #143): store work rides delegates so the window always shows the store's current truth.</summary>
    private void OpenReadingList()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        var profileId = _settings.ActiveProfileId;
        var dialog = new ReadingListWindow(
            refresh: () => ReadingListStore.Load(AppPaths.ReadingListPath).EntriesFor(profileId),
            openRoute: route =>
            {
                if (_webReady)
                    Browser.CoreWebView2.Navigate("https://muse.ai" + route);
            },
            setRead: (id, read) =>
            {
                var lists = ReadingListStore.Load(AppPaths.ReadingListPath);
                if (lists.SetRead(profileId, id, read))
                    ReadingListStore.Save(AppPaths.ReadingListPath, lists);
            },
            remove: id =>
            {
                var lists = ReadingListStore.Load(AppPaths.ReadingListPath);
                if (lists.Remove(profileId, id))
                    ReadingListStore.Save(AppPaths.ReadingListPath, lists);
            })
            { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
    }

    // ─────────────────── R5B: conversation tools (#201–#206) ───────────────────

    /// <summary>
    /// The page bridge's other end (R5B). Everything the page posts
    /// is untrusted input: Core's parser decides the shape, and a
    /// null parse is simply ignored — a changed page can at worst
    /// make these features stop, never fault the shell. Nothing the
    /// page sends is ever logged (a draft is the user's own words; a
    /// snippet is a piece of a conversation).
    /// </summary>
    private async void OnPageWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!IsCurrentWebViewEvent(sender))
            return;
        string json;
        try { json = e.WebMessageAsJson; }
        catch { return; }
        if (PageBridge.TryParse(json) is not { } message)
            return;
        switch (message.Kind)
        {
            case PageBridgeKind.Ready:
                await PushPageStateAsync();
                break;
            case PageBridgeKind.Bookmark:
                if (!_isLocked)
                    PromptAndSaveBookmark(message.Text);
                break;
            case PageBridgeKind.Draft:
                OnPageDraftChanged(message.Text);
                break;
            case PageBridgeKind.DraftSent:
                OnPageDraftSent();
                break;
            case PageBridgeKind.LongPaste:
                OnPageLongPaste();
                break;
            case PageBridgeKind.FollowUpChip:
                OnFollowUpChip(message.Text);
                break;
            case PageBridgeKind.ApprovalAppeared:
                OnApprovalCardAppeared(message.Signal);
                break;
            case PageBridgeKind.ApprovalGone:
                OnApprovalCardGone();
                break;
        }
    }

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

    /// <summary>The alert itself (R7C): the system exclamation sound, then the taskbar flash.</summary>
    private void SoundApprovalAlert()
    {
        try { System.Media.SystemSounds.Exclamation.Play(); }
        catch (Exception ex) { _log.Warn($"Approval beep failed: {ex.Message}"); }
        FlashTaskbarButton();
    }

    /// <summary>The log name of a detection signal (R7C2): which watcher rule matched — never anything the card said.</summary>
    private static string ApprovalSignalName(ApprovalDetectionSignal signal) => signal switch
    {
        ApprovalDetectionSignal.AllowPrefix => "allow-prefix",
        ApprovalDetectionSignal.ButtonPair => "pair",
        _ => "unknown",
    };

    /// <summary>Feed the page everything the profile asks for (R5B #201/#205 style, then the route's saved draft for #204) — called on the bridge's ready handshake, when the document the handshake came from is the one on screen.</summary>
    internal bool CanAutoAcceptApprovals(string profileId) =>
        !_isLocked && _pendingProfileLockRecord is null &&
        _settings.Profiles.Any(p => p.Id == profileId && p.AutoAcceptApprovalCards);

    internal void RecordAutoApprovalAttempt() =>
        _log.Info("Dispatched a one-time Approval-card click; server-side acceptance is not inferred.");

    private async Task PushPageStateAsync()
    {
        await ApplyPageStyleAsync();
        await PushFollowUpChipsConfigAsync();
        if (!_settings.DraftsAutosaveEnabled || _isLocked || !_webReady)
            return;
        var route = AppRoute.FromUrl(Browser.Source?.ToString());
        if (route is null)
            return;
        string? draft;
        try { draft = ConversationDraftStore.Load(AppPaths.DraftsPath).Get(_settings.ActiveProfileId, route); }
        catch { draft = null; }
        if (string.IsNullOrEmpty(draft))
            return;
        try
        {
            await Browser.CoreWebView2.ExecuteScriptAsync(PageScripts.RestoreDraft(draft));
        }
        catch (Exception ex) { _log.Warn($"Draft restore failed: {ex.Message}"); }
    }

    /// <summary>Apply the active profile's conversation CSS (#201/#205) to the current page — the style element is replaced, never stacked, and an all-default profile clears it back to the page as shipped.</summary>
    private async Task ApplyPageStyleAsync()
    {
        if (!_webReady)
            return;
        try
        {
            await Browser.CoreWebView2.ExecuteScriptAsync(
                PageScripts.ApplyStyle(PageStyleCss.Build(ActiveProfile())));
        }
        catch (Exception ex) { _log.Warn($"Page style apply failed: {ex.Message}"); }
    }

    /// <summary>The bookmark save flow (R5B #202, SEAN's design): the nickname comes FIRST and is required — the prompt loops until a usable name is given or the user cancels; there is no path that saves an unnamed bookmark.</summary>
    private void PromptAndSaveBookmark(string snippet)
    {
        if (AppRoute.FromUrl(Browser.Source?.ToString()) is null)
        {
            SetStatus(Strings.Get("status.bookmarks_only_work_on_muse_pages"));
            return;
        }
        while (true)
        {
            var prompt = new TextPromptWindow(Strings.Get("main.bookmark_title"),
                Strings.Get("main.bookmark_body"),
                "", okText: Strings.Get("main.bookmark_ok")) { Owner = this };
            ShellTextScaling.Apply(prompt, _settings.ShellFontScale);
            if (FocusReturn.ShowDialog(prompt) != true)
                return;
            if (MessageBookmarks.CleanNickname(prompt.Text) is null)
            {
                var invoker = FocusReturn.Capture();
                System.Windows.MessageBox.Show(this,
                    Strings.Get("msg.nickname_required_body"),
                    Strings.Get("msg.nickname_required"), MessageBoxButton.OK, MessageBoxImage.Information);
                FocusReturn.Restore(invoker);
                continue;
            }
            try
            {
                var all = MessageBookmarkStore.Load(AppPaths.BookmarksPath);
                var saved = all.Add(_settings.ActiveProfileId, prompt.Text, _pageTitle,
                    Browser.Source?.ToString(), snippet, DateTimeOffset.UtcNow);
                if (saved is null)
                {
                    SetStatus(Strings.Get("status.that_message_couldn_t_be_bookmarked"));
                    return;
                }
                MessageBookmarkStore.Save(AppPaths.BookmarksPath, all);
                SetStatus(Strings.Format("status.bookmarked_as", saved.Nickname));
            }
            catch (Exception ex)
            {
                _log.Warn($"Bookmark save failed: {ex.Message}");
                SetStatus(Strings.Get("status.couldn_t_save_the_bookmark_see_the_log"));
            }
            return;
        }
    }

    /// <summary>The bookmarks window (R5B #202): store work rides delegates, like the reading list's.</summary>
    private void OpenBookmarks()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        var profileId = _settings.ActiveProfileId;
        var dialog = new BookmarksWindow(
            refresh: () => MessageBookmarkStore.Load(AppPaths.BookmarksPath).EntriesFor(profileId),
            jump: JumpToBookmark,
            rename: (id, name) =>
            {
                var all = MessageBookmarkStore.Load(AppPaths.BookmarksPath);
                if (!all.Rename(profileId, id, name))
                    return false;
                MessageBookmarkStore.Save(AppPaths.BookmarksPath, all);
                return true;
            },
            remove: id =>
            {
                var all = MessageBookmarkStore.Load(AppPaths.BookmarksPath);
                if (all.Remove(profileId, id))
                    MessageBookmarkStore.Save(AppPaths.BookmarksPath, all);
            })
            { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
    }

    private void OnBookmarks(object sender, RoutedEventArgs e) => OpenBookmarks();

    /// <summary>Jump to a bookmark (R5B #202): open its conversation, then find + highlight the message by its snippet. Already there = find right away; anywhere else = navigate and let the completed navigation run the find.</summary>
    private void JumpToBookmark(MessageBookmark bookmark)
    {
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet_try_the"));
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        var current = AppRoute.FromUrl(Browser.Source?.ToString());
        if (current == bookmark.Route)
        {
            _ = FindBookmarkedMessageAsync(bookmark.Snippet);
            return;
        }
        _pendingBookmarkSnippet = bookmark.Snippet;
        Browser.CoreWebView2.Navigate(AppRoute.ToUrl(bookmark.Route));
        SetStatus(Strings.Format("status.opening_bookmark", bookmark.Nickname));
    }

    /// <summary>Run the find for a landed bookmark jump (R5B #202) and report honestly: found + highlighted, or landed in the conversation without a match — the message may have been edited since it was marked.</summary>
    private async Task FindBookmarkedMessageAsync(string snippet)
    {
        // The conversation is a live app page: give its renderer a
        // beat to put the messages in before searching for one.
        await Task.Delay(600);
        if (!_webReady)
            return;
        var found = false;
        try
        {
            found = await Browser.CoreWebView2.ExecuteScriptAsync(PageScripts.FindSnippet(snippet)) == "true";
        }
        catch (Exception ex) { _log.Warn($"Bookmark find failed: {ex.Message}"); }
        SetStatus(found
            ? Strings.Get("status.found_bookmarked_message")
            : Strings.Get("status.couldnt_find_bookmarked_message"));
    }

    /// <summary>A draft changed in the page (R5B #204): file it under the current conversation for the active profile. Empty text clears the draft — that IS the sent/cleared signal from the composer's side.</summary>
    private void OnPageDraftChanged(string text)
    {
        // v2.1.0: the meter and the tidy offer read the same report
        // first — they obey their own switch, not the autosave one.
        UpdateDraftMeter(text);
        if (!_settings.DraftsAutosaveEnabled || _isLocked)
            return;
        var route = AppRoute.FromUrl(Browser.Source?.ToString());
        if (route is null)
            return;
        try
        {
            var drafts = ConversationDraftStore.Load(AppPaths.DraftsPath);
            if (drafts.Set(_settings.ActiveProfileId, route, text, DateTimeOffset.UtcNow))
                ConversationDraftStore.Save(AppPaths.DraftsPath, drafts);
        }
        catch (Exception ex) { _log.Warn($"Draft save failed: {ex.Message}"); }
    }

    /// <summary>A send was attempted in the page (R5B #204): the draft for this conversation has done its job — clear it.</summary>
    private void OnPageDraftSent()
    {
        // v2.1.0: the meter empties with the composer, and a tidy
        // offer about a sent draft is moot.
        _currentDraftText = "";
        _longPastePending = false;
        DismissTidyOffer();
        SetDraftMeterText("");
        var route = AppRoute.FromUrl(Browser.Source?.ToString());
        if (route is null)
            return;
        try
        {
            var drafts = ConversationDraftStore.Load(AppPaths.DraftsPath);
            if (drafts.Remove(_settings.ActiveProfileId, route))
                ConversationDraftStore.Save(AppPaths.DraftsPath, drafts);
        }
        catch (Exception ex) { _log.Warn($"Draft clear failed: {ex.Message}"); }
    }

    // ─────────────────── v2.1.0: draft meter + tidy paste ───────────────────

    /// <summary>A long paste landed in the composer (v2.1.0): the report carries only its length, which the shell doesn't even need to keep — the draft channel delivers the text itself a moment later, and Core's rule judges THAT. All this does is arm the offer check for the next draft report.</summary>
    private void OnPageLongPaste()
    {
        if (!_settings.DraftMeterEnabled || _isLocked)
            return;
        _longPastePending = true;
    }

    /// <summary>Read a fresh draft report for the meter and the tidy offer (v2.1.0): refresh the meter line, and — when a long paste is waiting on this very draft — offer the tidy form if Core says the draft needs it. Runs on every draft report, whatever the autosave switch says; the meter switch governs everything here.</summary>
    private void UpdateDraftMeter(string text)
    {
        _currentDraftText = text;
        if (_isLocked)
            return;
        SetDraftMeterText(_settings.DraftMeterEnabled
            ? DraftMeter.Format(
                DraftMeter.Measure(text),
                Strings.Get("status.draft_meter"),
                Strings.Get("status.draft_meter_long"),
                Strings.Get("status.draft_meter_very_long"),
                CultureInfo.GetCultureInfo(Strings.Current.Language))
            : "");
        if (_longPastePending)
        {
            _longPastePending = false;
            if (_settings.DraftMeterEnabled && PasteTidier.NeedsTidying(text))
                ShowTidyOffer();
        }
    }

    /// <summary>Put a meter line in the bar (v2.1.0) and refresh the Compact Focus pill, which appends the same line to the status it mirrors (see SetStatus).</summary>
    private void SetDraftMeterText(string text)
    {
        _draftMeterText = text;
        DraftMeterText.Text = text;
        RefreshStatusPill();
    }

    /// <summary>Show the tidy offer in the status bar (v2.1.0). Non-modal: it waits there until the draft is sent, the route or tab changes, the setting turns off, or the user answers it.</summary>
    private void ShowTidyOffer()
    {
        TidyOfferPanel.Visibility = Visibility.Visible;
    }

    /// <summary>Retire the tidy offer (v2.1.0), whoever asked: answered, sent, navigated away, tab switched, or the feature switched off.</summary>
    private void DismissTidyOffer()
    {
        _longPastePending = false;
        if (TidyOfferPanel is not null)
            TidyOfferPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>"Tidy it" (v2.1.0): replace the composer's text with Core's tidied form of the tracked draft, through the bridge's replace path. The page reports the tidied draft straight back, which refreshes the meter and — carrying the tidied header — can never re-trigger the offer. Sending stays the user's act.</summary>
    private async void OnTidyDraft(object sender, RoutedEventArgs e)
    {
        DismissTidyOffer();
        if (!_webReady || !_settings.DraftMeterEnabled || _isLocked)
            return;
        var tidied = PasteTidier.Tidy(_currentDraftText);
        if (tidied.Length == 0 || tidied == _currentDraftText)
            return;
        var replaced = false;
        try
        {
            replaced = await Browser.CoreWebView2.ExecuteScriptAsync(
                PageScripts.ReplaceDraft(tidied)) == "true";
        }
        catch (Exception ex) { _log.Warn($"Draft tidy failed: {ex.Message}"); }
        SetStatus(replaced
            ? Strings.Get("status.draft_tidied")
            : Strings.Get("status.couldnt_find_message_box_tidy"));
    }

    /// <summary>"Leave it" (v2.1.0): the paste stays exactly as pasted; the offer just goes away.</summary>
    private void OnLeaveDraft(object sender, RoutedEventArgs e) => DismissTidyOffer();

    /// <summary>The meter switch changed in Settings (v2.1.0): off hides the meter and retires any standing offer at once; on lets the next draft report light the meter again.</summary>
    private void ApplyDraftMeterSetting()
    {
        if (_settings.DraftMeterEnabled)
            return;
        DismissTidyOffer();
        SetDraftMeterText("");
    }

    // ─────────────────── v2.1.0: follow-up chips ───────────────────

    /// <summary>Push the chips configuration to the page (v2.1.0): the switch, Core's long-answer threshold, and the six labels in the active language. Called on the bridge's ready handshake (so a fresh document — or a new language — is configured before any answer settles) and whenever the setting changes.</summary>
    private async Task PushFollowUpChipsConfigAsync()
    {
        if (!_webReady)
            return;
        try
        {
            var chips = FollowUpChips.All
                .Select(chip => (chip.Id, Label: Strings.Get(chip.LabelKey)))
                .ToList();
            await Browser.CoreWebView2.ExecuteScriptAsync(
                PageScripts.ConfigureFollowUpChips(
                    _settings.FollowUpChipsEnabled, FollowUpChips.LongAnswerWordThreshold, chips));
        }
        catch (Exception ex) { _log.Warn($"Follow-up chips configure failed: {ex.Message}"); }
    }

    /// <summary>The chips switch changed in Settings (v2.1.0): the page is re-configured — off retires any standing bar at once, on lets the next settled long answer offer the bar again.</summary>
    private void ApplyFollowUpChipsSetting() => _ = PushFollowUpChipsConfigAsync();

    /// <summary>A follow-up chip was clicked (v2.1.0): the bridge carried only the chip's id (Core's parser already refused anything outside the fixed set); resolve it to the prompt text in the active language and drop it into the composer through the snippet insert path — it lands unsent, for the user to edit or send. The answer the chip sat under is never seen here: it was measured on the page, and only there.</summary>
    private async void OnFollowUpChip(string chipId)
    {
        if (_isLocked)
            return;
        if (FollowUpChips.Find(chipId) is not { } chip)
            return;
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        var inserted = false;
        try
        {
            inserted = await Browser.CoreWebView2.ExecuteScriptAsync(
                PageScripts.InsertSnippet(Strings.Get(chip.PromptKey))) == "true";
        }
        catch (Exception ex) { _log.Warn($"Follow-up chip insert failed: {ex.Message}"); }
        SetStatus(inserted
            ? Strings.Get("status.followup_added")
            : Strings.Get("status.couldnt_find_message_box_followup"));
    }

    private void OnAskAboutPage(object sender, RoutedEventArgs e) =>
        _ = AskAboutPageAsync();

    /// <summary>
    /// Ask about this page (v2.1.0): pull the active tab's readable
    /// text — only now, at the user's click, through the same
    /// ExecuteScript channel export uses — and start a NEW
    /// conversation with Core's labelled context block in its
    /// message box, ready for the user's question. Offered on any
    /// page that isn't a conversation (Core's route rule decides);
    /// on a conversation it answers with the reason instead. The
    /// extracted text goes only into that composer: never logged,
    /// never stored, never sent.
    /// </summary>
    private async Task AskAboutPageAsync()
    {
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        var sourceUrl = Browser.Source?.ToString();
        if (PageContext.IsConversationRoute(sourceUrl))
        {
            SetStatus(Strings.Get("status.ask_page_is_a_conversation"));
            return;
        }
        if (_tabs.Count >= MaxOpenTabs)
        {
            SetStatus($"You can have up to {MaxOpenTabs} tabs open");
            return;
        }
        string? extractionJson = null;
        try
        {
            var raw = await Browser.CoreWebView2.ExecuteScriptAsync(PageScripts.ExtractReadableText);
            if (raw is not null && raw != "null")
                extractionJson = JsonSerializer.Deserialize<string>(raw);
        }
        catch (Exception ex) { _log.Warn($"Ask about this page: extraction failed: {ex.Message}"); }
        var page = PageContext.TryParseExtraction(extractionJson);
        var host = Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri) ? uri.Host : "";
        var context = page is null
            ? null
            : PageContext.Compose(page.Title, host, page.Text,
                Strings.Get("page_context.header"),
                Strings.Get("page_context.header_no_title"),
                Strings.Get("page_context.cut_note"));
        if (context is null)
        {
            SetStatus(Strings.Get("status.ask_page_nothing_readable"));
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        var tab = CreateTab(UrlPolicy.HomeUrl, activate: true);
        await InsertPageContextWhenReadyAsync(tab, context);
    }

    /// <summary>
    /// Land the composed context in the new tab's composer (v2.1.0).
    /// A fresh conversation's message box exists only once the page
    /// has rendered, so the insert is retried for a bounded while —
    /// the draft-restore discipline (land when the composer is
    /// there) applied from the shell side. The insert itself
    /// focuses the box. If the user closes the tab meanwhile there
    /// is nothing to add to; if the box never appears, the status
    /// says so honestly rather than claiming the text landed.
    /// </summary>
    private async Task InsertPageContextWhenReadyAsync(BrowserTabState tab, string context) =>
        await InsertContextWhenReadyAsync(
            tab, context,
            Strings.Get("status.ask_page_added"),
            Strings.Get("status.ask_page_no_message_box"));

    /// <summary>
    /// The shared bounded-retry insert for a composed context block
    /// (Ask about this page, and context packs starting a
    /// conversation): land the text in the named tab's composer
    /// when it appears, and report whether it landed. The insert
    /// itself focuses the box; if the user closes the tab meanwhile
    /// there is nothing to add to.
    /// </summary>
    private async Task<bool> InsertContextWhenReadyAsync(
        BrowserTabState tab, string context, string successStatus, string failureStatus)
    {
        for (var attempt = 0; attempt < 45; attempt++)
        {
            if (!_tabs.Contains(tab))
                return false;
            if (tab.WebReady)
            {
                try
                {
                    if (await tab.Browser.CoreWebView2.ExecuteScriptAsync(
                            PageScripts.InsertSnippet(context)) == "true")
                    {
                        if (ReferenceEquals(tab, _activeTab))
                            SetStatus(successStatus);
                        return true;
                    }
                }
                catch (Exception)
                {
                    // The new tab's web view is still starting or
                    // navigating — keep waiting for its composer.
                }
            }
            await Task.Delay(350);
        }
        if (_tabs.Contains(tab) && ReferenceEquals(tab, _activeTab))
            SetStatus(failureStatus);
        return false;
    }

    private void OnContextPacks(object sender, RoutedEventArgs e) => OpenContextPacks();

    /// <summary>
    /// The context packs manager (v2.1.0, Concept A): one modeless
    /// window, reactivated rather than duplicated. Store work rides
    /// delegates (the reading-list/bookmarks pattern), and starting
    /// a conversation rides one too — the window closes only when
    /// the composed pack actually landed in a new conversation.
    /// </summary>
    private void OpenContextPacks()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (_contextPacksWindow is not null)
        {
            _contextPacksWindow.Activate();
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        var profileId = _settings.ActiveProfileId;
        var window = new ContextPacksWindow(
            load: () => ContextPackStore.Load(AppPaths.ContextPacksPath),
            save: library => ContextPackStore.Save(AppPaths.ContextPacksPath, library),
            snippets: () =>
            {
                try { return PromptSnippetStore.Load(AppPaths.SnippetsPath).EntriesFor(profileId); }
                catch (Exception) { return Array.Empty<PromptSnippet>(); }
            },
            readingEntries: () =>
            {
                try { return ReadingListStore.Load(AppPaths.ReadingListPath).EntriesFor(profileId); }
                catch (Exception) { return Array.Empty<ReadingListEntry>(); }
            },
            startConversation: StartConversationWithContextPackAsync)
            { Owner = this };
        _contextPacksWindow = window;
        window.Closed += (_, _) => _contextPacksWindow = null;
        ShellTextScaling.Apply(window, _settings.ShellFontScale);
        window.Show();
        window.Activate();
    }

    /// <summary>
    /// Start a conversation with a context pack (v2.1.0): compose
    /// the pack HERE — file text is read now, at the user's Start
    /// click, and only the composed block crosses into the new
    /// conversation's composer, unsent. File contents, note text,
    /// and snippet text are never logged; a failure is reported as
    /// an outcome, never with the material attached.
    /// </summary>
    private async Task<bool> StartConversationWithContextPackAsync(ContextPack pack)
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return false;
        }
        if (_tabs.Count >= MaxOpenTabs)
        {
            SetStatus($"You can have up to {MaxOpenTabs} tabs open");
            return false;
        }
        string? context;
        try
        {
            var snippets = PromptSnippetStore.Load(AppPaths.SnippetsPath);
            var profileId = _settings.ActiveProfileId;
            var readingLists = ReadingListStore.Load(AppPaths.ReadingListPath);
            var readingTexts = await ResolveContextPackReadingTextsAsync(pack, readingLists, profileId);
            context = ContextPackComposer.Compose(
                pack,
                ReadContextPackFileText,
                snippetId => snippets.Find(profileId, snippetId),
                new ContextPackComposeLabels(
                    Strings.Get("context_pack.header"),
                    Strings.Get("context_pack.file_section"),
                    Strings.Get("context_pack.note_section"),
                    Strings.Get("context_pack.snippet_section"),
                    Strings.Get("context_pack.snippet_unavailable_section"),
                    Strings.Get("context_pack.file_unavailable"),
                    Strings.Get("context_pack.snippet_unavailable"),
                    Strings.Get("context_pack.item_cut_note"),
                    Strings.Get("context_pack.total_cut_note"),
                    Strings.Get("context_pack.reading_section"),
                    Strings.Get("context_pack.reading_unavailable_section"),
                    Strings.Get("context_pack.reading_unavailable"),
                    Strings.Get("context_pack.reading_missing")),
                readingLookup: id => readingLists.EntriesFor(profileId)
                    .FirstOrDefault(e => e.Id == id),
                readingTextResolver: entry => readingTexts.TryGetValue(entry.Id, out var text)
                    ? text
                    : null);
        }
        catch (Exception ex)
        {
            _log.Warn($"Context pack compose failed: {ex.Message}");
            return false;
        }
        if (context is null)
            return false;
        if (!IsVisible)
            ShowFromTray();
        var tab = CreateTab(UrlPolicy.HomeUrl, activate: true);
        return await InsertContextWhenReadyAsync(
            tab, context,
            Strings.Format("status.context_pack_added", pack.Name),
            Strings.Get("status.context_pack_no_message_box"));
    }

    /// <summary>
    /// Read a context-pack file as text for composing: strict
    /// UTF-8 (a file that doesn't decode is not text, and Core
    /// gives it the placeholder), byte-order marks honored, and
    /// only a little past Core's per-file cap is read — a huge
    /// file is context for one conversation, not something to load
    /// whole. Any failure reads as null, which Core also turns
    /// into the placeholder.
    /// </summary>
    private static string? ReadContextPackFileText(string path)
    {
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(
                stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                detectEncodingFromByteOrderMarks: true);
            var buffer = new char[ContextPackComposer.MaxFileTextChars + 1];
            var read = reader.ReadBlock(buffer, 0, buffer.Length);
            return new string(buffer, 0, read);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolve the text of a pack's reading items (M2) at the
    /// Start click: a saved page contributes the readable text of
    /// an OPEN tab showing that page, pulled through the same
    /// extraction ask-about-this-page uses — only now, at the
    /// click; never stored, never logged, and the pack never
    /// navigates anywhere by itself. A page that isn't open (or
    /// yields nothing readable) resolves to null and Core's
    /// one-line placeholder says so in the composed block.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string?>> ResolveContextPackReadingTextsAsync(
        ContextPack pack, ReadingLists lists, string profileId)
    {
        var texts = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var item in pack.Items)
        {
            if (item is null || item.Kind != ContextPackItemKind.Reading
                || texts.ContainsKey(item.ReadingEntryId))
                continue;
            var entry = lists.EntriesFor(profileId)
                .FirstOrDefault(e => e.Id == item.ReadingEntryId);
            if (entry is null)
                continue;
            string? text = null;
            var tab = _tabs.FirstOrDefault(t => t.WebReady
                && string.Equals(
                    AppRoute.FromUrl(t.Browser.Source?.ToString()), entry.Route,
                    StringComparison.Ordinal));
            if (tab is not null)
            {
                try
                {
                    var raw = await tab.Browser.CoreWebView2.ExecuteScriptAsync(
                        PageScripts.ExtractReadableText);
                    if (raw is not null && raw != "null")
                    {
                        var json = JsonSerializer.Deserialize<string>(raw);
                        text = PageContext.TryParseExtraction(json)?.Text;
                    }
                }
                catch (Exception) { /* unreadable here = the placeholder in the block */ }
            }
            texts[entry.Id] = text;
        }
        return texts;
    }

    /// <summary>
    /// The Library window (v2.1.0, design Concept B): snippets,
    /// standing briefs, the reading list, and the pinned
    /// conversations under one roof. The snippets and reading-list tabs ride the same stores and
    /// delegates as their first doors (the Settings editor, the
    /// Reading list window) — one truth, two doors. The briefs tab
    /// is its own store, opened here because starting a conversation
    /// from a brief needs the main window's tabs.
    /// </summary>
    private void OpenLibrary(LibraryTab initialTab)
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        var profileId = _settings.ActiveProfileId;
        var dialog = new LibraryWindow(
            profileId,
            initialTab,
            startConversationWithBrief: brief => _ = StartConversationWithBriefAsync(brief),
            readingRefresh: () => ReadingListStore.Load(AppPaths.ReadingListPath).EntriesFor(profileId),
            readingOpenRoute: route =>
            {
                if (_webReady)
                    Browser.CoreWebView2.Navigate("https://muse.ai" + route);
            },
            readingSetRead: (id, read) =>
            {
                var lists = ReadingListStore.Load(AppPaths.ReadingListPath);
                if (lists.SetRead(profileId, id, read))
                    ReadingListStore.Save(AppPaths.ReadingListPath, lists);
            },
            readingRemove: id =>
            {
                var lists = ReadingListStore.Load(AppPaths.ReadingListPath);
                if (lists.Remove(profileId, id))
                    ReadingListStore.Save(AppPaths.ReadingListPath, lists);
            },
            pinsRefresh: () => PinnedConversationStore.Load(AppPaths.PinsPath).EntriesFor(profileId),
            pinOpen: pin => OpenPinnedConversation(pin),
            pinUnpin: id =>
            {
                var pins = PinnedConversationStore.Load(AppPaths.PinsPath);
                if (pins.Unpin(profileId, id))
                    PinnedConversationStore.Save(AppPaths.PinsPath, pins);
            })
            { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
    }

    /// <summary>
    /// New conversation with a brief (v2.1.0): Core composes the
    /// brief into one opening message and the shell lands it in a
    /// fresh conversation's message box — UNSENT, always. The app
    /// never sends on the user's behalf: the user reads the brief
    /// in the box and presses Send themselves, which is what makes
    /// it the conversation's first message. The brief's words are
    /// never logged; they travel from the user's own file to the
    /// user's own composer and nowhere else.
    /// </summary>
    private async Task StartConversationWithBriefAsync(StandingBrief brief)
    {
        var text = StandingBriefs.Compose(brief,
            Strings.Get("brief.header"), Strings.Get("brief.background"),
            Strings.Get("brief.rules"), Strings.Get("brief.preferences"));
        if (text is null)
            return; // an all-empty brief never reaches here (the window disables the button) — belt and braces
        if (_tabs.Count >= MaxOpenTabs)
        {
            SetStatus($"You can have up to {MaxOpenTabs} tabs open");
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        var tab = CreateTab(UrlPolicy.HomeUrl, activate: true);
        await InsertBriefWhenReadyAsync(tab, text);
    }

    /// <summary>
    /// Land the composed brief in the new tab's composer (v2.1.0):
    /// the same bounded-retry discipline as Ask about this page's
    /// context insert (slice 4) — a fresh conversation's message
    /// box exists only once the page has rendered, and the insert
    /// itself focuses the box. If the user closes the tab meanwhile
    /// there is nothing to add to; if the box never appears, the
    /// status says so.
    /// </summary>
    private async Task InsertBriefWhenReadyAsync(BrowserTabState tab, string text)
    {
        for (var attempt = 0; attempt < 45; attempt++)
        {
            if (!_tabs.Contains(tab))
                return;
            if (tab.WebReady)
            {
                try
                {
                    if (await tab.Browser.CoreWebView2.ExecuteScriptAsync(
                            PageScripts.InsertSnippet(text)) == "true")
                    {
                        if (ReferenceEquals(tab, _activeTab))
                            SetStatus(Strings.Get("status.brief_added"));
                        return;
                    }
                }
                catch (Exception)
                {
                    // The new tab's web view is still starting or
                    // navigating — keep waiting for its composer.
                }
            }
            await Task.Delay(350);
        }
        if (_tabs.Contains(tab) && ReferenceEquals(tab, _activeTab))
            SetStatus(Strings.Get("status.brief_no_message_box"));
    }

    /// <summary>
    /// Screenshot → ask (v2.1.0; the one-screen choices are M1):
    /// the user drags a rectangle anywhere on the screen (the main
    /// window stays put — they may be capturing the app itself);
    /// the app copies that rectangle, opens a NEW conversation,
    /// attaches the picture through the page's own upload control,
    /// and leaves Core's starter line in the message box, focused
    /// and unsent. If the page won't take the file — its shape is
    /// the page's business and can change — the picture goes on the
    /// clipboard instead and the status says to paste it. The PNG
    /// is a vehicle only: it lives in the app's temp folder between
    /// the capture and the attach attempt and is deleted at the end
    /// of every path (Core
    /// <see cref="ScreenshotAsk.TryDeleteTempFile"/>); the image
    /// itself is never logged, measured, or kept.
    /// </summary>
    private async Task ScreenshotAskAsync()
    {
        if (!ScreenshotGatesPass())
            return;
        PhysicalRect? picked;
        _screenshotPicking = true;
        try { picked = RegionPicker.Pick(); }
        finally { _screenshotPicking = false; }
        if (picked is not { } rect)
        {
            SetStatus(Strings.Get(ScreenshotAsk.StatusKey(ScreenshotAskOutcome.Cancelled)));
            return;
        }
        await CaptureRectAndStartAsync(rect);
    }

    /// <summary>
    /// The gates every screenshot entry shares, in the same order:
    /// the app lock (the lock screen answers), a pick already in
    /// flight (a second one would fight over the screen), and the
    /// tab cap (the capture starts a new conversation, so it needs
    /// a tab to give it).
    /// </summary>
    private bool ScreenshotGatesPass()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return false;
        }
        if (_screenshotPicking)
            return false;
        if (_tabs.Count >= MaxOpenTabs)
        {
            SetStatus($"You can have up to {MaxOpenTabs} tabs open");
            return false;
        }
        return true;
    }

    /// <summary>
    /// Screenshot of one whole screen (M1): no drag — the chosen
    /// monitor's own physical rectangle is the capture, for the
    /// common case of "that whole display, exactly".
    /// </summary>
    private async Task WholeScreenAskAsync(MonitorGeometry monitor)
    {
        if (!ScreenshotGatesPass())
            return;
        await CaptureRectAndStartAsync(MonitorRects.PhysicalPixels(monitor.Physical));
    }

    /// <summary>
    /// A region on ONE named screen (M1): the overlay covers that
    /// screen alone and the drag is tracked in its DIPs — the
    /// space that window honestly owns — and Core's
    /// <see cref="ScreenshotRegion.ToPhysicalRect"/> turns the drag
    /// into the physical rectangle (that screen's scale, clamped
    /// to that screen) the capture takes. Esc cancels; a drag under
    /// Core's minimum size is a slip and cancels, the same rule as
    /// the any-screen drag.
    /// </summary>
    private async Task MonitorRegionAskAsync(MonitorGeometry monitor)
    {
        if (!ScreenshotGatesPass())
            return;
        ScreenRect? picked;
        _screenshotPicking = true;
        try { picked = MonitorRegionPicker.Pick(monitor); }
        finally { _screenshotPicking = false; }
        var physical = picked is { } dip
            ? ScreenshotRegion.ToPhysicalRect(
                dip, MonitorRects.PhysicalPixels(monitor.Physical), monitor.DpiScale)
            : null;
        if (physical is not { } rect || !ScreenshotSelection.IsConfirmed(rect))
        {
            SetStatus(Strings.Get(ScreenshotAsk.StatusKey(ScreenshotAskOutcome.Cancelled)));
            return;
        }
        await CaptureRectAndStartAsync(rect);
    }

    /// <summary>
    /// Screenshot → ask's ⋯ submenu (M1), rebuilt at every menu
    /// open from the monitors connected right now (the pin
    /// submenu's never-stale discipline): the any-screen drag
    /// first — still the palette action's one path — then, per
    /// screen, a drag on that screen alone and the whole screen.
    /// </summary>
    private void RefreshScreenshotMenuItems()
    {
        ScreenshotAskItem.Items.Clear();
        var anyScreen = new MenuItem { Header = Strings.Get("screenshot.region_any_screen") };
        anyScreen.Click += (_, _) => _ = ScreenshotAskAsync();
        ScreenshotAskItem.Items.Add(anyScreen);
        var monitors = MonitorRects.AllGeometries();
        ScreenshotAskItem.Items.Add(new System.Windows.Controls.Separator());
        for (var i = 0; i < monitors.Count; i++)
        {
            var monitor = monitors[i];
            var label = Strings.Format("screenshot.screen_label",
                i + 1,
                (int)Math.Round(monitor.Physical.Width),
                (int)Math.Round(monitor.Physical.Height));
            if (monitor.IsPrimary)
                label += Strings.Get("screenshot.screen_primary_suffix");
            var region = new MenuItem { Header = Strings.Format("screenshot.region_on_screen", label) };
            region.Click += (_, _) => _ = MonitorRegionAskAsync(monitor);
            ScreenshotAskItem.Items.Add(region);
            var whole = new MenuItem { Header = Strings.Format("screenshot.whole_screen", label) };
            whole.Click += (_, _) => _ = WholeScreenAskAsync(monitor);
            ScreenshotAskItem.Items.Add(whole);
        }
    }

    /// <summary>
    /// Capture one physical rectangle and start the conversation
    /// with it (the shared tail of every screenshot entry): a
    /// breath for the picker dim to clear, the GDI copy into the
    /// temp PNG, a new tab, the attach attempt — and the temp
    /// file's deletion at the end of every path.
    /// </summary>
    private async Task CaptureRectAndStartAsync(PhysicalRect rect)
    {
        if (!IsVisible)
            ShowFromTray();
        var tempPath = ScreenshotAsk.TempFilePath(AppPaths.TempDir, DateTimeOffset.Now);
        try
        {
            // A breath between the picker closing and the capture,
            // so the dim is fully gone from the screen being copied.
            await Task.Delay(120);
            Directory.CreateDirectory(AppPaths.TempDir);
            ScreenCapture.CapturePng(rect, tempPath);
        }
        catch (Exception ex)
        {
            _log.Warn($"Screenshot → ask: capture failed: {ex.Message}");
            ScreenshotAsk.TryDeleteTempFile(tempPath);
            SetStatus(Strings.Get(ScreenshotAsk.StatusKey(ScreenshotAskOutcome.CaptureFailed)));
            return;
        }
        try
        {
            var tab = CreateTab(UrlPolicy.HomeUrl, activate: true);
            await AttachScreenshotAndStartAsync(tab, tempPath);
        }
        finally
        {
            if (!ScreenshotAsk.TryDeleteTempFile(tempPath) && File.Exists(tempPath))
                _log.Warn("Screenshot → ask: the temp screenshot could not be deleted");
        }
    }

    /// <summary>
    /// Land the captured picture in the new tab (v2.1.0): try the
    /// page's own upload control through the DevTools protocol
    /// while the fresh conversation renders; once the document has
    /// fully loaded with no usable file input — or the protocol
    /// refuses — stop waiting and put the picture on the clipboard
    /// instead. Then the starter line goes in through the snippet
    /// insert path (which focuses the box), and the status reports
    /// the outcome Core mapped. If the tab closes meanwhile there
    /// is nothing to start; the temp file is deleted by the caller
    /// either way.
    /// </summary>
    private async Task AttachScreenshotAndStartAsync(BrowserTabState tab, string tempPath)
    {
        var attached = false;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            if (!_tabs.Contains(tab))
                return;
            if (tab.WebReady)
            {
                try { attached = await TryAttachFileViaDevToolsAsync(tab, tempPath); }
                catch (Exception) { /* the new tab is still starting or navigating */ }
                if (attached)
                    break;
                try
                {
                    // A finished document that offers no usable
                    // input will not grow one by waiting.
                    if (await tab.Browser.CoreWebView2.ExecuteScriptAsync("document.readyState")
                        == "\"complete\"")
                        break;
                }
                catch (Exception) { /* keep waiting for the page */ }
            }
            await Task.Delay(350);
        }
        var outcome = ScreenshotAskOutcome.Attached;
        if (!attached)
        {
            outcome = ScreenshotAskOutcome.ClipboardFallback;
            try
            {
                SetClipboardImage(tempPath);
            }
            catch (Exception ex)
            {
                _log.Warn($"Screenshot → ask: clipboard fallback failed: {ex.Message}");
                outcome = ScreenshotAskOutcome.CaptureFailed;
            }
        }
        var starter = ScreenshotAsk.ComposeStarterLine(Strings.Get("screenshot_ask.starter"));
        if (!await InsertMessageBoxTextWhenReadyAsync(tab, starter))
            outcome = ScreenshotAskOutcome.NoMessageBox;
        if (_tabs.Contains(tab) && ReferenceEquals(tab, _activeTab))
            SetStatus(Strings.Get(ScreenshotAsk.StatusKey(outcome)));
    }

    /// <summary>
    /// Attach a file through the page's own file input (v2.1.0),
    /// via the DevTools protocol: take the document, list its
    /// <c>input[type=file]</c> elements, prefer one that accepts
    /// this file, and set the file on it — the mechanism browser
    /// automation uses, which fires the page's own change handling,
    /// so the file becomes the conversation's attachment by the
    /// page's own rules. This is THE attach path: screenshot → ask
    /// (slice 5) and the quick-attach strip (slice 9) both call it,
    /// so the two features can never drift into two implementations
    /// of the same protocol dance. Best-effort by design: no input,
    /// a protocol error, or an unexpected response shape is a quiet
    /// false and the caller's clipboard fallback takes over. Only
    /// node ids and attribute names are read here — never page
    /// text, and the one attribute value read (an input's
    /// <c>accept</c> list, the control's own declaration) is never
    /// logged.
    /// </summary>
    private async Task<bool> TryAttachFileViaDevToolsAsync(BrowserTabState tab, string filePath)
    {
        var core = tab.Browser.CoreWebView2;
        if (core is null)
            return false;
        var documentJson = await core.CallDevToolsProtocolMethodAsync(
            "DOM.getDocument", "{\"depth\":-1}");
        int rootId;
        using (var document = JsonDocument.Parse(documentJson))
        {
            if (!document.RootElement.TryGetProperty("root", out var root)
                || !root.TryGetProperty("nodeId", out var rootIdElement)
                || !rootIdElement.TryGetInt32(out rootId))
                return false;
        }
        var nodesJson = await core.CallDevToolsProtocolMethodAsync(
            "DOM.querySelectorAll",
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["nodeId"] = rootId,
                ["selector"] = "input[type='file']",
            }));
        var nodeIds = new List<int>();
        using (var nodes = JsonDocument.Parse(nodesJson))
        {
            if (!nodes.RootElement.TryGetProperty("nodeIds", out var ids))
                return false;
            foreach (var idElement in ids.EnumerateArray())
            {
                if (idElement.TryGetInt32(out var id) && id != 0)
                    nodeIds.Add(id);
            }
        }
        if (nodeIds.Count == 0)
            return false;
        var target = nodeIds[0];
        foreach (var id in nodeIds)
        {
            if (await FileInputAcceptsAsync(core, id, filePath))
            {
                target = id;
                break;
            }
        }
        await core.CallDevToolsProtocolMethodAsync(
            "DOM.setFileInputFiles",
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["nodeId"] = target,
                ["files"] = new[] { filePath },
            }));
        return true;
    }

    /// <summary>
    /// Whether one of the page's file inputs takes this file: no
    /// <c>accept</c> attribute (anything goes), an accept list
    /// naming the file's extension or its kind (images), or a
    /// wildcard. Slice 5 asked only "accepts images" for its PNG;
    /// the question is the file's own now that the quick-attach
    /// strip sends documents through the same door — the image
    /// answer for a PNG is unchanged.
    /// </summary>
    private async Task<bool> FileInputAcceptsAsync(CoreWebView2 core, int nodeId, string filePath)
    {
        try
        {
            var attributesJson = await core.CallDevToolsProtocolMethodAsync(
                "DOM.getAttributes",
                JsonSerializer.Serialize(new Dictionary<string, object> { ["nodeId"] = nodeId }));
            using var attributes = JsonDocument.Parse(attributesJson);
            if (!attributes.RootElement.TryGetProperty("attributes", out var flat))
                return false;
            // CDP returns attributes as a flat name, value, name,
            // value… list.
            var pairs = flat.EnumerateArray().Select(e => e.GetString()).ToList();
            string? accept = null;
            for (var i = 0; i + 1 < pairs.Count; i += 2)
            {
                if (pairs[i] == "accept")
                    accept = pairs[i + 1];
            }
            if (accept is null)
                return true;
            var extension = RecentFiles.NormalizeExtension(filePath);
            return accept.Contains("*/*", StringComparison.Ordinal)
                || (extension.Length > 0
                    && accept.Contains(extension, StringComparison.OrdinalIgnoreCase))
                || (RecentFiles.KindOf(filePath) == RecentFileKind.Image
                    && accept.Contains("image", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Land text in a fresh tab's message box once it exists
    /// (v2.1.0) — the bounded retry of the page-context insert,
    /// returning whether the text landed instead of reporting a
    /// status: the caller owns the wording, because what the text
    /// means depends on the feature. The insert focuses the box.
    /// </summary>
    private async Task<bool> InsertMessageBoxTextWhenReadyAsync(BrowserTabState tab, string text)
    {
        for (var attempt = 0; attempt < 45; attempt++)
        {
            if (!_tabs.Contains(tab))
                return false;
            if (tab.WebReady)
            {
                try
                {
                    if (await tab.Browser.CoreWebView2.ExecuteScriptAsync(
                            PageScripts.InsertSnippet(text)) == "true")
                        return true;
                }
                catch (Exception)
                {
                    // The new tab's web view is still starting or
                    // navigating — keep waiting for its composer.
                }
            }
            await Task.Delay(350);
        }
        return false;
    }

    /// <summary>The clipboard fallback's picture (v2.1.0): the captured PNG decoded from the temp file and frozen, so the file can be deleted the moment this returns and the clipboard keeps its own copy.</summary>
    private static void SetClipboardImage(string path)
    {
        var image = new BitmapImage();
        using (var stream = File.OpenRead(path))
        {
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
        }
        image.Freeze();
        System.Windows.Clipboard.SetImage(image);
    }

    // ─────────────────── v2.1.0: quick-attach strip ───────────────────
    //
    // Concept B (SEAN delegated the pick, 2026-11-02): a slim shell
    // strip directly above the status bar — which puts it right
    // over the page's message box — holding the recent files Core's
    // RecentFiles collects from Downloads and Pictures\Screenshots,
    // plus a "Pasted image" chip when the clipboard holds a picture.
    // Clicking a chip attaches its file to the ACTIVE conversation
    // through the page's own upload (TryAttachFileViaDevToolsAsync —
    // the one attach path, shared with screenshot → ask); dragging
    // a chip onto the page does the same. The strip reads names and
    // metadata only, never file contents, remembers nothing, and
    // refreshes on events — window activation, tab switches, and
    // FileSystemWatcher folder events (debounced) — never by
    // polling. No path is ever logged.

    /// <summary>Start the strip: the debounce timer, one watcher per source folder that exists today, and the first refresh. Called once from the constructor; the watchers die with the window (see the Closed hook beside the call).</summary>
    private void SetupQuickAttach()
    {
        _quickAttachDebounce = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(600),
        };
        _quickAttachDebounce.Tick += (_, _) =>
        {
            _quickAttachDebounce.Stop();
            RefreshQuickAttachStrip();
        };
        foreach (var folder in RecentFiles.DefaultSourceFolders())
        {
            try
            {
                if (!Directory.Exists(folder))
                    continue;
                var watcher = new System.IO.FileSystemWatcher(folder)
                {
                    NotifyFilter = System.IO.NotifyFilters.FileName
                        | System.IO.NotifyFilters.LastWrite,
                    EnableRaisingEvents = true,
                };
                watcher.Created += OnQuickAttachFolderChanged;
                watcher.Deleted += OnQuickAttachFolderChanged;
                watcher.Renamed += OnQuickAttachFolderChanged;
                watcher.Changed += OnQuickAttachFolderChanged;
                _quickAttachWatchers.Add(watcher);
            }
            catch (Exception ex)
            {
                _log.Warn($"Quick attach: a recent-files folder couldn't be watched: {ex.Message}");
            }
        }
        _quickAttachSetupDone = true;
        RefreshQuickAttachStrip();
    }

    /// <summary>A watched folder changed (a download landed, a screenshot was saved, a file went away): marshal to the UI thread — the refresh rebuilds chips and reads the clipboard — and debounce there, so a burst of events becomes one refresh.</summary>
    private void OnQuickAttachFolderChanged(object sender, System.IO.FileSystemEventArgs e)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_quickAttachDebounce is null)
                    return;
                _quickAttachDebounce.Stop();
                _quickAttachDebounce.Start();
            }));
        }
        catch (Exception)
        {
            // The dispatcher is going away (the window is closing);
            // the refresh simply never happens.
        }
    }

    private void DisposeQuickAttachWatchers()
    {
        CancelQuickAttachRefresh();
        foreach (var watcher in _quickAttachWatchers)
            watcher.Dispose();
        _quickAttachWatchers.Clear();
        _quickAttachDebounce?.Stop();
    }

    /// <summary>
    /// Rebuild the strip's chips from the world as it is now: the
    /// pasted image first (the freshest thing the user has), then
    /// Core's recent files, newest first. Also the one place
    /// _quickAttachHasContent is recomputed — visibility decisions
    /// elsewhere (layout, focus mode, full screen) read it through
    /// <see cref="UpdateQuickAttachStripVisibility"/>.
    /// </summary>

    /// <summary>
    /// Whether the strip shows at all: the setting is on, it has
    /// something to show, and the window's arrangement has room for
    /// it — Standard and Left Rail yes (in Left Rail the strip
    /// spans column 1, the conversation column, like every other
    /// row); Compact Focus no (that layout's whole point is the
    /// page plus a pill — the strip returns with the layout); focus
    /// mode and full screen no (they hide all chrome).
    /// </summary>
    private void UpdateQuickAttachStripVisibility()
    {
        if (!_quickAttachSetupDone)
            return;
        var pillLayout = ShellLayoutMetrics
            .For(_settings.ShellLayout, _settings.Density).StatusPillVisible;
        var visible = _settings.QuickAttachStripEnabled
            && _quickAttachHasContent
            && !pillLayout
            && !_focusMode
            && !_isFullScreen;
        QuickAttachStrip.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool ClipboardHasImage()
    {
        try { return System.Windows.Clipboard.ContainsImage(); }
        catch (Exception) { return false; }
    }

    private System.Windows.Controls.Button BuildFileChip(RecentFileEntry entry)
    {
        var chip = BuildChipShell(
            QuickAttachKindGlyph(entry.Kind), entry.Name,
            QuickAttachAgeText(entry.ModifiedUtc),
            Strings.Format("ui.quick_attach_chip_tooltip", entry.Name));
        chip.Tag = entry.FullPath;
        chip.Click += OnQuickAttachChipClick;
        WireChipDrag(chip, entry.FullPath, isPastedImage: false);
        return chip;
    }

    private System.Windows.Controls.Button BuildPastedImageChip()
    {
        var name = Strings.Get("ui.quick_attach_pasted_image");
        var chip = BuildChipShell(
            "🖼", name, "", Strings.Format("ui.quick_attach_chip_tooltip", name));
        chip.Click += OnQuickAttachChipClick;
        WireChipDrag(chip, path: null, isPastedImage: true);
        return chip;
    }

    /// <summary>One chip's frame: kind glyph, the file's name (trimmed with an ellipsis past a sane width), and its age in Core's words. The tooltip doubles as the accessible name — it says the whole action.</summary>
    private System.Windows.Controls.Button BuildChipShell(
        string glyph, string name, string age, string toolTip)
    {
        var label = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = glyph,
            FontSize = 12 * _settings.ShellFontScale,
            VerticalAlignment = VerticalAlignment.Center,
        });
        label.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = name,
            FontSize = 11 * _settings.ShellFontScale,
            Margin = new Thickness(5, 0, 0, 0),
            MaxWidth = 170,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (age.Length > 0)
        {
            label.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = age,
                FontSize = 11 * _settings.ShellFontScale,
                Margin = new Thickness(5, 0, 0, 0),
                Foreground = (System.Windows.Media.Brush)FindResource("FaintBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        var chip = new System.Windows.Controls.Button
        {
            Content = label,
            ToolTip = toolTip,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 0),
            Style = (Style)FindResource("BarButton"),
            Background = (System.Windows.Media.Brush)FindResource("BgBrush"),
        };
        System.Windows.Automation.AutomationProperties.SetName(chip, toolTip);
        return chip;
    }

    private static string QuickAttachKindGlyph(RecentFileKind kind) => kind switch
    {
        RecentFileKind.Image => "🖼",
        RecentFileKind.Document => "📄",
        _ => "📎",
    };

    /// <summary>A chip's age in words: Core buckets it (now / minutes / hours / days), the catalog speaks it.</summary>
    private static string QuickAttachAgeText(DateTimeOffset modifiedUtc)
    {
        var (unit, count) = RecentFiles.AgeParts(modifiedUtc, DateTimeOffset.UtcNow);
        return unit switch
        {
            RecentFileAgeUnit.Now => Strings.Get("ui.quick_attach_now"),
            RecentFileAgeUnit.Minutes => Strings.Format("ui.quick_attach_ago_minutes", count),
            RecentFileAgeUnit.Hours => Strings.Format("ui.quick_attach_ago_hours", count),
            _ => Strings.Format("ui.quick_attach_ago_days", count),
        };
    }

    private async void OnQuickAttachChipClick(object sender, RoutedEventArgs e)
    {
        // A completed drag ends in a Click too (the button was
        // pressed and released under capture) — the drag already
        // ran the attach, so this one is swallowed.
        if (_quickAttachSuppressClick)
        {
            _quickAttachSuppressClick = false;
            return;
        }
        if (sender is not System.Windows.Controls.Button chip)
            return;
        if (chip.Tag is string path)
            await AttachQuickFileAsync(path);
        else
            await AttachPastedImageAsync();
    }

    /// <summary>
    /// The chip drag, tracked by the shell itself. OLE drag-and-drop
    /// can't do this job: the WebView2 child window owns its own OLE
    /// drop target, so a drag ending over the page would go to the
    /// page (or nowhere) and the shell would never hear of it.
    /// Instead the chip keeps the mouse captured — capture routes
    /// every move to the chip wherever the pointer wanders — and the
    /// shell judges the drop by position: released over the browser
    /// host's rectangle, it attaches; released anywhere else, it
    /// quietly cancels. While dragging, the page's focus ring lights
    /// when the pointer is over the page, so the target is visible.
    /// A press that never travels is not a drag at all — the Click
    /// handles it.
    /// </summary>
    private void WireChipDrag(System.Windows.Controls.Button chip, string? path, bool isPastedImage)
    {
        chip.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _quickAttachDragChip = chip;
            _quickAttachDragStart = e.GetPosition(this);
            _quickAttachDragging = false;
        };
        chip.MouseMove += (_, e) =>
        {
            if (!ReferenceEquals(_quickAttachDragChip, chip)
                || e.LeftButton != MouseButtonState.Pressed)
                return;
            var now = e.GetPosition(this);
            if (!_quickAttachDragging)
            {
                if (Math.Abs(now.X - _quickAttachDragStart.X) < 6
                    && Math.Abs(now.Y - _quickAttachDragStart.Y) < 6)
                    return;
                _quickAttachDragging = true;
                _webFocusRingBrushBeforeDrag = WebFocusRing.BorderBrush;
                chip.CaptureMouse();
            }
            var over = IsOverBrowser(now);
            WebFocusRing.BorderBrush = over
                ? (System.Windows.Media.Brush)FindResource("AccentBrush")
                : _webFocusRingBrushBeforeDrag;
            Mouse.OverrideCursor = over ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        };
        chip.MouseLeftButtonUp += (_, e) =>
        {
            if (!ReferenceEquals(_quickAttachDragChip, chip))
                return;
            var wasDragging = _quickAttachDragging;
            var over = wasDragging && IsOverBrowser(e.GetPosition(this));
            EndQuickAttachDrag(chip);
            if (!wasDragging)
                return;
            _quickAttachSuppressClick = true;
            if (!over)
                return;
            if (isPastedImage)
                _ = AttachPastedImageAsync();
            else if (path is not null)
                _ = AttachQuickFileAsync(path);
        };
    }

    private bool IsOverBrowser(System.Windows.Point windowPoint)
    {
        var origin = BrowserHost.TranslatePoint(new System.Windows.Point(0, 0), this);
        return windowPoint.X >= origin.X && windowPoint.Y >= origin.Y
            && windowPoint.X <= origin.X + BrowserHost.ActualWidth
            && windowPoint.Y <= origin.Y + BrowserHost.ActualHeight;
    }

    private void EndQuickAttachDrag(System.Windows.Controls.Button chip)
    {
        if (chip.IsMouseCaptured)
            chip.ReleaseMouseCapture();
        if (_webFocusRingBrushBeforeDrag is not null)
        {
            WebFocusRing.BorderBrush = _webFocusRingBrushBeforeDrag;
            _webFocusRingBrushBeforeDrag = null;
        }
        Mouse.OverrideCursor = null;
        _quickAttachDragChip = null;
        _quickAttachDragging = false;
    }

    /// <summary>Attach one of the user's own files to the active conversation (quick-attach strip): every refusal is its own status line — the file went away, its type isn't one the page takes, the tab isn't a Muse page, the page is still loading — and success/failure come back from the one attach path.</summary>
    private async Task AttachQuickFileAsync(string path)
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!File.Exists(path))
        {
            SetStatus(Strings.Get("status.quick_attach_file_gone"));
            RefreshQuickAttachStrip();
            return;
        }
        var name = Path.GetFileName(path);
        if (!RecentFiles.IsAttachable(path))
        {
            SetStatus(Strings.Format("status.quick_attach_failed", name));
            return;
        }
        if (!QuickAttachTargetReady())
            return;
        await AttachFileToActiveConversationAsync(path, name);
    }

    /// <summary>
    /// Attach the clipboard's picture (the strip's first chip): the
    /// image becomes a temp PNG — slice 5's naming and deletion
    /// discipline, in the app's temp folder — because the page's
    /// upload control needs a file; the temp file is deleted at the
    /// end of every path, and the conversation keeps its own copy.
    /// </summary>
    private async Task AttachPastedImageAsync()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!QuickAttachTargetReady())
            return;
        var name = Strings.Get("ui.quick_attach_pasted_image");
        var tempPath = ScreenshotAsk.TempFilePath(AppPaths.TempDir, DateTimeOffset.Now);
        try
        {
            var image = System.Windows.Clipboard.GetImage();
            if (image is null)
            {
                // The clipboard changed under the chip — refresh
                // the strip and say so plainly.
                SetStatus(Strings.Get("status.quick_attach_file_gone"));
                RefreshQuickAttachStrip();
                return;
            }
            Directory.CreateDirectory(AppPaths.TempDir);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var stream = File.Create(tempPath))
                encoder.Save(stream);
            await AttachFileToActiveConversationAsync(tempPath, name);
        }
        catch (Exception ex)
        {
            _log.Warn($"Quick attach: the pasted image couldn't be attached: {ex.Message}");
            SetStatus(Strings.Format("status.quick_attach_failed", name));
        }
        finally
        {
            if (!ScreenshotAsk.TryDeleteTempFile(tempPath) && File.Exists(tempPath))
                _log.Warn("Quick attach: the temp pasted image could not be deleted");
        }
    }

    /// <summary>
    /// Whether the active tab can take an attachment right now: a
    /// Muse page — the home page or a conversation, anywhere the
    /// composer lives (an opened page on another host has no
    /// composer of ours to attach to) — and loaded. The status
    /// names the refusal.
    /// </summary>
    private bool QuickAttachTargetReady()
    {
        if (AppRoute.FromUrl(Browser.Source?.ToString()) is null)
        {
            SetStatus(Strings.Get("status.quick_attach_not_conversation"));
            return false;
        }
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.quick_attach_page_loading"));
            return false;
        }
        return true;
    }

    /// <summary>
    /// The attach itself, shared by file chips, the pasted image
    /// and Add files: a short bounded retry of the one attach path
    /// (the composer may still be rendering after a navigation),
    /// then slice 5's honest fallback — the file goes on the
    /// clipboard (a picture as a picture, anything else as a file
    /// drop list) and the status says to paste it. The status
    /// always says which of the two really happened.
    /// </summary>
    private async Task AttachFileToActiveConversationAsync(string path, string displayName)
    {
        var tab = _activeTab;
        var attached = false;
        for (var attempt = 0; attempt < 8 && !attached; attempt++)
        {
            if (!ReferenceEquals(tab, _activeTab) || !_tabs.Contains(tab))
                return;
            try { attached = await TryAttachFileViaDevToolsAsync(tab, path); }
            catch (Exception) { /* the page is still settling */ }
            if (!attached)
                await Task.Delay(350);
        }
        if (attached)
        {
            SetStatus(Strings.Format("status.quick_attach_attached", displayName));
            return;
        }
        try
        {
            if (RecentFiles.KindOf(path) == RecentFileKind.Image)
                SetClipboardImage(path);
            else
            {
                System.Windows.Clipboard.SetFileDropList(
                    new System.Collections.Specialized.StringCollection { path });
            }
            SetStatus(Strings.Format("status.quick_attach_clipboard", displayName));
        }
        catch (Exception ex)
        {
            _log.Warn($"Quick attach: clipboard fallback failed: {ex.Message}");
            SetStatus(Strings.Format("status.quick_attach_failed", displayName));
        }
    }

    private async void OnQuickAttachAddFiles(object sender, RoutedEventArgs e)
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        var patterns = string.Join(";", RecentFiles.AttachableExtensionList.Select(ext => "*." + ext));
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Strings.Get("ui.quick_attach_picker_title"),
            Filter = $"{Strings.Get("ui.quick_attach_picker_filter")} ({patterns})|{patterns}",
            Multiselect = false,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true)
            await AttachQuickFileAsync(dialog.FileName);
    }

    /// <summary>The strip's ✕: the setting goes off (the ⋯ menu item and the Settings switch will show it), the choice is saved, and the strip hides until one of those doors turns it back on.</summary>
    private void OnQuickAttachClose(object sender, RoutedEventArgs e)
    {
        _settings.QuickAttachStripEnabled = false;
        SaveSettings();
        UpdateQuickAttachStripVisibility();
    }

    /// <summary>The ⋯ menu's checkable item: the same one setting the strip's ✕ and the Settings switch drive — three doors, one switch.</summary>
    private void OnToggleQuickAttachStrip(object sender, RoutedEventArgs e)
    {
        _settings.QuickAttachStripEnabled = QuickAttachItem.IsChecked;
        SaveSettings();
        RefreshQuickAttachStrip();
    }

    // ─────────────────── v2.1.0: voice in, voice out ───────────────────
    //
    // The app's OWN voice paths, beside quick dictate — which is
    // untouched: it still only focuses the page and hands off to
    // Muse's voice button. Dictation here is the app's own
    // engine (Windows speech recognition, on-device) writing
    // through the snippet insert path; read-aloud pulls the last
    // answer through the export channel at the user's click and
    // speaks Core's segments with Windows speech synthesis. No
    // new Settings switches: the ⋯ menu and Ctrl+K are the doors,
    // and both features are toggles on those same doors.

    private void OnDictate(object sender, RoutedEventArgs e) => ToggleDictation();

    /// <summary>Start or stop dictation (v2.1.0). Starting is honest about the machine it finds — no recognizer, no recognizer for this language (a fallback starts, and the status names it), or no microphone are distinct status lines, never a silent nothing.</summary>
    private void ToggleDictation()
    {
        if (_dictation.IsListening)
        {
            _dictation.Stop();
            SetStatus(Strings.Get("status.dictation_stopped"));
            return;
        }
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        var result = _dictation.Start(CultureInfo.GetCultureInfo(Strings.Current.Language));
        switch (result.Outcome)
        {
            case DictationStartOutcome.Started:
                SetStatus(Strings.Get("status.dictation_listening"));
                break;
            case DictationStartOutcome.StartedWithFallbackRecognizer:
                SetStatus(Strings.Format("status.dictation_no_recognizer_language",
                    result.RecognizerCultureName ?? ""));
                break;
            case DictationStartOutcome.NoRecognizerInstalled:
                SetStatus(Strings.Get("status.dictation_no_recognizer"));
                break;
            case DictationStartOutcome.NoMicrophone:
                SetStatus(Strings.Get("status.dictation_no_microphone"));
                break;
            default:
                SetStatus(Strings.Get("status.dictation_failed"));
                break;
        }
    }

    /// <summary>A final dictation result (v2.1.0), arriving on an engine thread: marshal to the window, then append the words to the composer through the snippet insert path — unsent, exactly like a snippet, and kept by the ordinary draft channel from there. Interim hypotheses never reach this handler; the engine only reports finals.</summary>
    private void OnDictatedText(string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnDictatedText(text));
            return;
        }
        _ = InsertDictatedTextAsync(text);
    }

    private async Task InsertDictatedTextAsync(string text)
    {
        if (!_dictation.IsListening || _isLocked || !_webReady)
        {
            _dictation.Stop();
            return;
        }
        var inserted = false;
        try
        {
            inserted = await Browser.CoreWebView2.ExecuteScriptAsync(
                PageScripts.InsertSnippet(text)) == "true";
        }
        catch (Exception ex) { _log.Warn($"Dictation insert failed: {ex.Message}"); }
        if (!inserted)
        {
            // The message box this dictation was aimed at is gone
            // (the page changed shape under it): stop rather than
            // keep listening into the void, and say so.
            _dictation.Stop();
            SetStatus(Strings.Get("status.dictation_couldnt_find_message_box"));
        }
    }

    /// <summary>The recognizer ended on its own (v2.1.0) — an audio problem the restart couldn't absorb. The status says dictation stopped; nothing pretends otherwise.</summary>
    private void OnDictationEnded()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnDictationEnded);
            return;
        }
        if (!_dictation.IsListening)
            SetStatus(Strings.Get("status.dictation_stopped"));
    }

    private void OnReadAloud(object sender, RoutedEventArgs e) => _ = ToggleReadAloudAsync();

    /// <summary>
    /// Read the last answer aloud (v2.1.0): pull the conversation
    /// through the same ExecuteScript channel export uses — only
    /// now, at the user's click — take the newest assistant
    /// message (Core's pick), segment it for the ear (Core's
    /// <see cref="SpeechText.Segment"/>), and speak it segment by
    /// segment with the control bar holding the controls. The text
    /// is spoken and forgotten: never logged, never stored.
    /// Running it again while reading stops the reading.
    /// </summary>
    private async Task ToggleReadAloudAsync()
    {
        if (_readAloud.IsActive)
        {
            StopReading();
            SetStatus(Strings.Get("status.reading_stopped"));
            return;
        }
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        string? extractionJson = null;
        try
        {
            var raw = await Browser.CoreWebView2.ExecuteScriptAsync(PageScripts.ExtractConversation);
            if (raw is not null && raw != "null")
                extractionJson = JsonSerializer.Deserialize<string>(raw);
        }
        catch (Exception ex) { _log.Warn($"Read aloud: extraction failed: {ex.Message}"); }
        var messages = ConversationExport.TryParseExtraction(extractionJson);
        if (messages is null)
        {
            SetStatus(Strings.Get("status.reading_failed"));
            return;
        }
        var segments = SpeechText.Segment(
            SpeechText.LastAssistantAnswer(messages), Strings.Get("speech.code_block"));
        if (segments.Count == 0)
        {
            SetStatus(Strings.Get("status.reading_nothing"));
            return;
        }
        _readAloud.Start(segments,
            CultureInfo.GetCultureInfo(Strings.Current.Language), Dispatcher);
        ShowReadAloudControls();
        SetStatus(Strings.Get("status.reading_started"));
    }

    /// <summary>Show the reading controls (v2.1.0; the floating control bar since M5): build the pill at the first reading and present it docked to this window.</summary>
    private void ShowReadAloudControls()
    {
        if (_readAloudBar is null)
        {
            _readAloudBar = new ReadAloudBarWindow(_readAloud, ToggleReadingPause, StopReadingFromBar)
            { Owner = this };
            _readAloudBar.Closed += (_, _) => _readAloudBar = null;
        }
        _readAloudBar.Present();
    }

    private void HideReadAloudControls() => _readAloudBar?.Retire();

    /// <summary>Stop the reading (v2.1.0) and retire its controls — whoever asked: the user, a tab or route change, the lock, or the window closing.</summary>
    private void StopReading()
    {
        _readAloud.Stop();
        HideReadAloudControls();
    }

    /// <summary>The control bar's Pause/Resume (v2.1.0 as a status-bar button; the bar's delegate since M5): the engine pauses or resumes the synthesizer and the controller together, the bar's face follows the controller, and the status line says which happened.</summary>
    private void ToggleReadingPause()
    {
        if (!_readAloud.IsActive)
            return;
        var paused = _readAloud.TogglePause();
        SetStatus(Strings.Get(paused ? "status.reading_paused" : "status.reading_resumed"));
    }

    /// <summary>The control bar's Stop (M5): stop the reading and say so, as the status-bar button did.</summary>
    private void StopReadingFromBar()
    {
        StopReading();
        SetStatus(Strings.Get("status.reading_stopped"));
    }

    /// <summary>The reading finished on its own (v2.1.0): retire the controls and say so.</summary>
    private void OnReadingFinished()
    {
        HideReadAloudControls();
        SetStatus(Strings.Get("status.reading_finished"));
    }

    /// <summary>The synthesizer failed mid-reading (v2.1.0): retire the controls and say so plainly.</summary>
    private void OnReadingFailed()
    {
        HideReadAloudControls();
        SetStatus(Strings.Get("status.reading_failed"));
    }

    /// <summary>
    /// End both voice features without a word (v2.1.0): a tab
    /// switch, a route change, the lock engaging, or the window
    /// closing. Those changes are the user's own acts and the
    /// status line has their news; the menu headers and the
    /// reading controls follow the engines' state on their own.
    /// </summary>
    private void StopVoiceFeatures()
    {
        if (_dictation.IsListening)
            _dictation.Stop();
        if (_readAloud.IsActive)
            StopReading();
    }

    private void OnExportConversationMarkdown(object sender, RoutedEventArgs e) =>
        _ = ExportConversationAsync(pdf: false);

    private void OnExportConversationPdf(object sender, RoutedEventArgs e) =>
        _ = ExportConversationAsync(pdf: true);

    /// <summary>
    /// Export the current conversation (R5B #203). Markdown: the
    /// page's own messages (read by the bridge's extractor, shaped by
    /// Core) written to the file the user picks. PDF: the pinned
    /// SDK's PrintToPdfAsync over the conversation page as it appears
    /// — the same engine as Save as PDF, offered under the export
    /// name with the conversation's own file name.
    /// </summary>
    private async Task ExportConversationAsync(bool pdf)
    {
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        if (pdf)
        {
            var pdfDialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = Strings.Get("dlg.filter_pdf"),
                FileName = ConversationExport.SuggestFileName(_pageTitle, DateTimeOffset.Now, ".pdf"),
                Title = Strings.Get("ui.export_conversation_as_pdf"),
            };
            var pdfInvoker = FocusReturn.Capture();
            var pdfChosen = pdfDialog.ShowDialog(this) == true;
            FocusReturn.Restore(pdfInvoker);
            if (!pdfChosen) return;
            try
            {
                var printSettings = Browser.CoreWebView2.Environment.CreatePrintSettings();
                var ok = await Browser.CoreWebView2.PrintToPdfAsync(pdfDialog.FileName, printSettings);
                SetStatus(ok
                    ? Strings.Format("status.exported_conversation_to", Path.GetFileName(pdfDialog.FileName))
                    : Strings.Get("status.exporting_the_pdf_failed"));
                if (!ok) _log.Warn("Conversation PDF export: PrintToPdfAsync reported failure");
            }
            catch (Exception ex)
            {
                _log.Warn($"Conversation PDF export failed: {ex.Message}");
                SetStatus(Strings.Get("status.exporting_the_pdf_failed"));
            }
            return;
        }

        string? extractionJson = null;
        try
        {
            var raw = await Browser.CoreWebView2.ExecuteScriptAsync(PageScripts.ExtractConversation);
            if (raw is not null && raw != "null")
                extractionJson = JsonSerializer.Deserialize<string>(raw);
        }
        catch (Exception ex) { _log.Warn($"Conversation extraction failed: {ex.Message}"); }
        var messages = ConversationExport.TryParseExtraction(extractionJson);
        if (messages is null || messages.Count == 0)
        {
            SetStatus(Strings.Get("status.couldn_t_read_this_conversation_from"));
            return;
        }
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = Strings.Get("dlg.filter_md"),
            FileName = ConversationExport.SuggestFileName(_pageTitle, DateTimeOffset.Now, ".md"),
            Title = Strings.Get("ui.export_conversation_as_markdown"),
        };
        var invoker = FocusReturn.Capture();
        var chosen = dialog.ShowDialog(this) == true;
        FocusReturn.Restore(invoker);
        if (!chosen) return;
        try
        {
            File.WriteAllText(dialog.FileName,
                ConversationExport.RenderMarkdown(_pageTitle, DateTimeOffset.Now, messages));
            SetStatus(Strings.Format("status.exported_messages_to", messages.Count, Path.GetFileName(dialog.FileName)));
        }
        catch (Exception ex)
        {
            _log.Warn($"Conversation export failed: {ex.Message}");
            SetStatus(Strings.Get("status.exporting_the_conversation_failed"));
        }
    }

    /// <summary>Insert a snippet into the composer (R5B #206): the text lands in the message box for the user to edit — inserting is all this does; sending stays the user's act. A snippet with {{blanks}} (v2.1.0) asks for them first; cancelling the dialog inserts nothing.</summary>
    private async void InsertSnippetIntoComposer(PromptSnippet snippet)
    {
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        var body = snippet.Body;
        if (SnippetTemplate.HasFields(body))
        {
            var dialog = new SnippetTemplateWindow(snippet.Name, SnippetTemplate.Fields(body)) { Owner = this };
            dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
            ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
            if (dialog.ShowDialog() != true
                || !SnippetTemplate.TryFill(body, dialog.Values, out body, out _))
            {
                SetStatus(Strings.Format("status.snippet_blanks_not_filled", snippet.Name));
                return;
            }
        }
        var inserted = false;
        try
        {
            inserted = await Browser.CoreWebView2.ExecuteScriptAsync(
                PageScripts.InsertSnippet(body)) == "true";
        }
        catch (Exception ex) { _log.Warn($"Snippet insert failed: {ex.Message}"); }
        SetStatus(inserted
            ? Strings.Format("status.inserted_snippet", snippet.Name)
            : Strings.Get("status.couldnt_find_message_box"));
    }

    /// <summary>The ⋯ menu's snippet submenu (R5B #206): one item per snippet in the active profile's library, rebuilt wherever the store may have changed (startup, Settings OK).</summary>
    private void RebuildSnippetsMenu()
    {
        SnippetsItem.Items.Clear();
        IReadOnlyList<PromptSnippet> snippets;
        try { snippets = PromptSnippetStore.Load(AppPaths.SnippetsPath).EntriesFor(_settings.ActiveProfileId); }
        catch { snippets = Array.Empty<PromptSnippet>(); }
        if (snippets.Count == 0)
        {
            SnippetsItem.Items.Add(new MenuItem
            {
                Header = Strings.Get("ui.no_snippets_yet_add_them_in_settings"),
                IsEnabled = false,
            });
            return;
        }
        foreach (var snippet in snippets)
        {
            var captured = snippet;
            var item = new MenuItem { Header = captured.Name };
            item.Click += (_, _) => InsertSnippetIntoComposer(captured);
            SnippetsItem.Items.Add(item);
        }
    }

    /// <summary>Quick note capture (R5 #148) — one dialog for the menu, the palette, and the global hotkey, filed under the active profile.</summary>
    private void ShowQuickNote()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        var dialog = new QuickNoteWindow { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            var notes = ProfileNotesStore.Load(AppPaths.NotesPath);
            if (notes.Add(_settings.ActiveProfileId, dialog.Text, DateTimeOffset.UtcNow) is not null)
            {
                ProfileNotesStore.Save(AppPaths.NotesPath, notes);
                SetStatus(Strings.Get("status.note_saved"));
            }
        }
        catch (Exception ex) { _log.Warn($"Quick note save failed: {ex.Message}"); }
    }

    /// <summary>The quick-note hotkey press (R5 #148): bring the app forward and open the capture — while locked, the lock screen is the only answer, exactly like the show/hide hotkey.</summary>
    private void OnQuickNoteHotkeyPressed()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        ShowQuickNote();
    }

    /// <summary>The notebook window (R5 #148): the active profile's notes, with capture and delete riding delegates.</summary>
    private void OpenNotes(string? selectedNoteId = null)
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        var profileId = _settings.ActiveProfileId;
        var dialog = new NotesWindow(
            refresh: () => ProfileNotesStore.Load(AppPaths.NotesPath).NotesFor(profileId),
            newNote: ShowQuickNote,
            delete: id =>
            {
                var notes = ProfileNotesStore.Load(AppPaths.NotesPath);
                if (notes.Delete(profileId, id))
                    ProfileNotesStore.Save(AppPaths.NotesPath, notes);
            },
            selectedNoteId: selectedNoteId)
            { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
    }

    private void OnActivityCenter(object sender, RoutedEventArgs e) => OpenActivityCenter();

    private void OpenActivityCenter()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        if (!IsVisible)
            return;
        var dialog = new ActivityWindow { Owner = this };
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
    }

    /// <summary>The digest + dashboard window (R5 #146/#150): both reports build fresh from the local stores on every open — the digest is on-demand by definition, never cached, never scheduled.</summary>
    private void OpenProductivity(bool showStats)
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        var digest = WeeklyDigest.Build(
            WeeklyStatsStore.Load(AppPaths.WeeklyStatsPath), _settings,
            ReadingListStore.Load(AppPaths.ReadingListPath),
            ProfileNotesStore.Load(AppPaths.NotesPath),
            DownloadHistoryStore.Load(AppPaths.DownloadsHistoryPath, _settings.DownloadHistoryCap),
            CurrentWindowDescriptors().Count, DateTimeOffset.UtcNow);
        var dialog = new ProductivityWindow(showStats, digest.RenderText(),
            statsSource: () => StatsReport.Build(
                WeeklyStatsStore.Load(AppPaths.WeeklyStatsPath), _settings, DateTimeOffset.UtcNow),
            clearStats: () =>
            {
                try { File.Delete(AppPaths.WeeklyStatsPath); }
                catch (Exception ex) { _log.Warn($"Clearing weekly stats failed: {ex.Message}"); }
            })
            { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
    }

    // ─────────────────────── R5: menu handlers ───────────────────────

    private void OnQuickNote(object sender, RoutedEventArgs e) => ShowQuickNote();
    private void OnNotes(object sender, RoutedEventArgs e) => OpenNotes();
    private void OnSaveToReadingList(object sender, RoutedEventArgs e) => SavePageToReadingList();
    private void OnReadingList(object sender, RoutedEventArgs e) => OpenReadingList();
    private void OnStartFocusTimer(object sender, RoutedEventArgs e) => StartFocusTimer();
    private void OnTakeBreak(object sender, RoutedEventArgs e) => StartFocusBreak();
    private void OnSessionTimer(object sender, RoutedEventArgs e) => ToggleSessionTimer();
    private void OnWeeklyDigest(object sender, RoutedEventArgs e) => OpenProductivity(showStats: false);
    private void OnStatsDashboard(object sender, RoutedEventArgs e) => OpenProductivity(showStats: true);

    // #3 Back/Forward history dropdowns (right-click or long-press).
    private void OnBackHistoryMenu(object sender, MouseButtonEventArgs e)
    { ShowHistoryMenu(back: true, sender as System.Windows.FrameworkElement ?? BackButton); e.Handled = true; }

    private void OnForwardHistoryMenu(object sender, MouseButtonEventArgs e)
    { ShowHistoryMenu(back: false, sender as System.Windows.FrameworkElement ?? ForwardButton); e.Handled = true; }

    private void OnNavButtonPress(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        // The toolbar pair and the Left Rail pair share this press
        // logic; the menu anchors to whichever button was pressed.
        var back = sender == BackButton || sender == RailBackButton;
        _navPressTimer?.Stop();
        _navPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _navPressTimer.Tick += (_, _) =>
        {
            _navPressTimer?.Stop();
            _suppressNavClick = true;
            ShowHistoryMenu(back, (System.Windows.FrameworkElement)sender);
        };
        _navPressTimer.Start();
    }

    private void OnNavButtonRelease(object sender, MouseButtonEventArgs e) => _navPressTimer?.Stop();

    private void ShowHistoryMenu(bool back, System.Windows.FrameworkElement target)
    {
        var entries = back ? _history.BackEntries() : _history.ForwardEntries();
        if (entries.Count == 0)
        {
            SetStatus(back ? Strings.Get("status.no_earlier_pages") : Strings.Get("status.no_forward_pages"));
            return;
        }
        var menu = new ContextMenu { PlacementTarget = target, IsOpen = true };
        foreach (var entry in entries)
        {
            var captured = entry;
            var header = !string.IsNullOrWhiteSpace(captured.Title)
                ? captured.Title
                : UrlPolicy.RedactForLog(captured.Url);
            var item = new MenuItem { Header = header, ToolTip = UrlPolicy.RedactForLog(captured.Url) };
            item.Click += (_, _) =>
            {
                _history.JumpTo(captured);
                if (_webReady) Browser.CoreWebView2.Navigate(captured.Url);
            };
            menu.Items.Add(item);
        }
    }

    // #9 Restore the last closed page (Ctrl+Shift+T).
    private void OnRestoreClosedPage(object sender, RoutedEventArgs e)
    {
        var url = _history.LastClosedPageUrl;
        if (!_webReady || string.IsNullOrEmpty(url)
            || UrlPolicy.ClassifyNavigation(url) != LinkDisposition.InApp)
        {
            SetStatus(Strings.Get("status.no_closed_page_to_restore"));
            return;
        }
        Browser.CoreWebView2.Navigate(url);
        SetStatus(Strings.Get("status.restored_the_last_closed_page"));
    }

    private void OnDownloads(object sender, RoutedEventArgs e)
    {
        var dialog = new DownloadsWindow(_log, _downloads, RetryFailedDownloadAsync, _settings.DownloadHistoryCap,
                _settings, StartBatchDownloadsAsync)
            { Owner = this };
        // S5: transient shell windows follow the theme + text scale too
        // (their brushes resolve at parse; title bar and fonts are ours).
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        // S6 #56: focus returns to the invoker when the manager closes.
        FocusReturn.ShowDialog(dialog);
    }

    /// <summary>The shortcuts window (S6 #52): the Core catalog, rendered with the user's remaps applied.</summary>
    private void OnShortcuts(object sender, RoutedEventArgs e)
    {
        var dialog = new ShortcutsWindow(_settings) { Owner = this };
        FocusReturn.ShowDialog(dialog);
    }

    private void OnOpenLogFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.LogDir) { UseShellExecute = true });
        }
        catch (Exception ex) { _log.Warn($"Open log folder failed: {ex.Message}"); }
    }

    /// <summary>
    /// About (S10 #94): the full panel — version, channel, arch,
    /// Windows/.NET/WebView2 versions, data paths, Check for updates
    /// (routes into the S9 flow), and the licenses view. Replaces the
    /// pre-S10 MessageBox, whose text nobody could copy.
    /// </summary>
    private void OnAbout(object sender, RoutedEventArgs e)
    {
        string webViewVersion;
        try { webViewVersion = CoreWebView2Environment.GetAvailableBrowserVersionString() ?? Strings.Get("main.not_found"); }
        catch { webViewVersion = Strings.Get("main.couldnt_read"); }
        var facts = new AboutFacts(
            Version: $"{typeof(App).Assembly.GetName().Version}",
            ChannelLabel: UpdateChannelText.Label(_settings.UpdateChannel),
            Architecture: $"{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}",
            WindowsVersion: System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            DotNetVersion: System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            WebViewVersion: webViewVersion,
            SettingsPath: AppPaths.SettingsPath,
            LogPath: AppPaths.LogPath,
            ProfileDir: _profileDir);
        var invoker = FocusReturn.Capture();
        var dialog = new AboutWindow(facts,
            () => OnCheckForUpdates(this, new RoutedEventArgs())) { Owner = this };
        ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
        FocusReturn.Restore(invoker);
    }

    /// <summary>
    /// Help &amp; troubleshooting (S10 #91): the offline pages shipped
    /// as Help.md beside the exe. A page's action routes back here —
    /// open Settings at the section the fix lives in, open
    /// Diagnostics, or open the log viewer — and the Help window
    /// stays open behind the target so the steps remain readable
    /// afterwards where focus allows.
    /// </summary>
    private void OnHelp(object sender, RoutedEventArgs e) => OpenHelp(null);

    /// <summary>Open Help, optionally at a specific page (R1: the palette's help commands land on their page, not on page one).</summary>
    private void OpenHelp(string? initialPageId)
    {
        string markdown;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Help.md");
            markdown = File.Exists(path) ? File.ReadAllText(path) : "";
        }
        catch (Exception ex)
        {
            _log.Warn($"Help file couldn't be read: {ex.Message}");
            markdown = "";
        }
        var invoker = FocusReturn.Capture();
        var dialog = new HelpWindow(markdown, HandleHelpAction, initialPageId) { Owner = this };
        ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        dialog.ShowDialog();
        FocusReturn.Restore(invoker);
    }

    // ─────────────────── v1.1.0 R1: palette & switcher (items 101–110) ───────────────────

    /// <summary>
    /// Assemble the palette for one opening (R1 #102): providers wrap
    /// LIVE data (profiles, download history, open windows), so the
    /// palette is rebuilt each time — there is no cache to go stale.
    /// </summary>
    private CommandPalette BuildPalette()
    {
        IReadOnlyList<DownloadRecord> downloads;
        try { downloads = DownloadHistoryStore.Load(AppPaths.DownloadsHistoryPath, _settings.DownloadHistoryCap); }
        catch { downloads = Array.Empty<DownloadRecord>(); }
        // R5 #143/#145: the active profile's reading list and this
        // session's navigation history join the palette — same
        // fail-soft loading as the downloads.
        IReadOnlyList<ReadingListEntry> reading;
        try { reading = ReadingListStore.Load(AppPaths.ReadingListPath).EntriesFor(_settings.ActiveProfileId); }
        catch { reading = Array.Empty<ReadingListEntry>(); }
        // R5B #202/#206: the active profile's bookmarks and snippets
        // join the palette the same fail-soft way.
        IReadOnlyList<MessageBookmark> bookmarks;
        try { bookmarks = MessageBookmarkStore.Load(AppPaths.BookmarksPath).EntriesFor(_settings.ActiveProfileId); }
        catch { bookmarks = Array.Empty<MessageBookmark>(); }
        IReadOnlyList<PromptSnippet> snippets;
        try { snippets = PromptSnippetStore.Load(AppPaths.SnippetsPath).EntriesFor(_settings.ActiveProfileId); }
        catch { snippets = Array.Empty<PromptSnippet>(); }
        IReadOnlyList<NoteEntry> notes;
        try { notes = ProfileNotesStore.Load(AppPaths.NotesPath).NotesFor(_settings.ActiveProfileId); }
        catch { notes = Array.Empty<NoteEntry>(); }
        return CommandRegistry.CreateDefault(
            Profiles.VisibleProfiles(_settings), _settings.ActiveProfileId, downloads, CurrentWindowDescriptors(),
            _settings.Workspaces, _settings.ActiveWorkspaceId, _settings.StartupWorkspaceId,
            groupSettings: _settings,
            readingEntries: reading,
            historyEntries: _history.Entries,
            bookmarks: bookmarks,
            snippets: snippets,
            noteEntries: notes);
    }

    /// <summary>
    /// Open the command palette (#101; compact form from the tray's
    /// middle-click, #110). The palette names profiles, files, and
    /// windows — content surfaces all — so it sits behind the app
    /// lock like the Downloads window: while locked, the lock screen
    /// is the only answer.
    /// </summary>
    public void OpenPalette(Window? owner = null, bool compact = false)
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        if (!IsVisible)
            return; // the lock screen answered instead
        var history = ActionHistoryStore.Load(AppPaths.PaletteHistoryPath);
        var dialog = new PaletteWindow(BuildPalette(), history, ExecutePaletteCommand, PaletteRowColor, compact)
            { Owner = owner ?? this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        dialog.ShowDialog();
    }

    /// <summary>The window switcher overlay (#103): the same MRU-ordered descriptors the palette searches, as a pick-one list.</summary>
    private void OpenSwitcher()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        var windows = CurrentWindowDescriptors();
        if (windows.Count == 0)
            return;
        // R5 #144: groups name live windows only — prune against the
        // current window set before the switcher renders them.
        _windowGroups.Prune(windows.Select(w => w.Id));
        var dialog = new SwitcherWindow(windows, ActivateTrackedWindow,
            _windowGroups, ShowWindowGroup,
            (windowId, preset) =>
            {
                if (FindTrackedWindow(windowId) is { } target)
                    TileWindowToPreset(target, preset);
            })
            { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        dialog.ShowDialog();
    }

    /// <summary>Raise a whole window group (R5 #144): activate every member — last-to-first, so the group's most recently used window ends in front.</summary>
    private void ShowWindowGroup(IReadOnlyList<string> windowIds)
    {
        foreach (var id in windowIds.Reverse())
            ActivateTrackedWindow(id);
    }

    private void OnCommandPalette(object sender, RoutedEventArgs e) => OpenPalette();

    private void OnSwitchWindow(object sender, RoutedEventArgs e) => OpenSwitcher();

    /// <summary>The palette row's profile color dot (#102/#103): a profile command carries its own profile's color; a window command carries the color of the (shared) active profile its windows belong to; a workspace command (R2 #115) carries the workspace's accent override color.</summary>
    private string? PaletteRowColor(PaletteCommand command)
    {
        switch (command.Source)
        {
            case PaletteCommandSource.Profile:
                return ProfileColors.HexFor(
                    _settings.Profiles.FirstOrDefault(p => p.Id == command.Payload)?.DisplayColor);
            case PaletteCommandSource.Window:
                return ProfileColors.HexFor(ActiveProfile()?.DisplayColor);
            case PaletteCommandSource.Workspace:
                return ProfileColors.HexFor(
                    _settings.Workspaces.FirstOrDefault(w => w.Id == command.Payload)?.AccentColor);
            default:
                return null;
        }
    }

    /// <summary>Every open window as a descriptor, MRU-sorted — the main window from its page title, secondaries from theirs (their titles carry a " — MuseDesktop" suffix the switcher doesn't need).</summary>
    private IReadOnlyList<WindowDescriptor> CurrentWindowDescriptors()
    {
        var active = ActiveProfile();
        var list = new List<WindowDescriptor>
        {
            new("main",
                string.IsNullOrWhiteSpace(_pageTitle) ? "Muse" : _pageTitle,
                active?.Name, active?.DisplayColor,
                IsMain: true, SupportsFocusMode: true, IsActive: IsActive,
                ProfileGlyphKey: active?.AvatarGlyph),
        };
        foreach (var (window, id) in _trackedWindows)
        {
            var title = window.Title ?? "";
            const string suffix = " — MuseDesktop";
            if (title.EndsWith(suffix, StringComparison.Ordinal))
                title = title[..^suffix.Length];
            list.Add(new WindowDescriptor(
                id,
                string.IsNullOrWhiteSpace(title) ? Strings.Get("muse_second_window") : title,
                active?.Name, active?.DisplayColor,
                IsMain: false, SupportsFocusMode: false, IsActive: window.IsActive,
                ProfileGlyphKey: active?.AvatarGlyph));
        }
        return _windowMru.Sort(list);
    }

    /// <summary>
    /// Run one palette command. History records FIRST (actions only —
    /// Core refuses everything else, so nothing a command carried is
    /// ever written down), then the source-specific dispatch runs the
    /// exact handler the menus and tray use.
    /// </summary>
    private void ExecutePaletteCommand(PaletteCommand command)
    {
        try { ActionHistoryStore.Record(AppPaths.PaletteHistoryPath, command); }
        catch (Exception ex) { _log.Warn($"Palette history save failed: {ex.Message}"); }

        switch (command.Source)
        {
            case PaletteCommandSource.Action:
                ExecutePaletteAction(command.Id);
                break;
            case PaletteCommandSource.Profile:
                if (command.Id.StartsWith("profile-group.switch.", StringComparison.Ordinal))
                {
                    // R3 #127: the payload is a GROUP id — resolve it
                    // to the group's current switch target, then run
                    // the ordinary profile switch (with its confirm).
                    if (command.Payload is { } groupId
                        && ProfileGroups.SwitchTarget(_settings, groupId) is { } groupTarget)
                        SwitchToProfileFromMenu(groupTarget.Id);
                }
                else if (command.Payload is { } profileId)
                    SwitchToProfileFromMenu(profileId);
                break;
            case PaletteCommandSource.Settings:
                OpenSettings(command.Payload);
                break;
            case PaletteCommandSource.Help:
                OpenHelp(command.Payload);
                break;
            case PaletteCommandSource.Download:
                if (command.Payload is { } path)
                {
                    if (command.Id.StartsWith("download.reveal.", StringComparison.Ordinal))
                        RevealDownload(path);
                    else
                        OpenRecentDownload(path);
                }
                break;
            case PaletteCommandSource.Window:
                ExecuteWindowCommand(command);
                break;
            case PaletteCommandSource.Workspace:
                if (command.Payload is { } workspaceId)
                    ApplyWorkspaceById(workspaceId);
                break;
            case PaletteCommandSource.ReadingList:
                // R5 #143: the payload is an app ROUTE (never a full
                // address — that's all the reading list can hold).
                if (command.Payload is { } route && _webReady)
                    Browser.CoreWebView2.Navigate("https://muse.ai" + route);
                break;
            case PaletteCommandSource.History:
                // R5 #145: the payload is the page URL, in-process
                // only; navigation passes the ordinary link policy,
                // exactly like restoring a closed page.
                if (command.Payload is { } historyUrl && _webReady
                    && UrlPolicy.ClassifyNavigation(historyUrl) == LinkDisposition.InApp)
                    Browser.CoreWebView2.Navigate(historyUrl);
                break;
            case PaletteCommandSource.Bookmark:
                // R5B #202: the payload is the bookmark id — resolve
                // it against the store NOW, so the jump uses the
                // bookmark as it stands, not as the palette found it.
                if (command.Payload is { } bookmarkId
                    && MessageBookmarkStore.Load(AppPaths.BookmarksPath)
                        .Find(_settings.ActiveProfileId, bookmarkId) is { } bookmark)
                    JumpToBookmark(bookmark);
                break;
            case PaletteCommandSource.Snippet:
                // R5B #206: same resolve-at-run-time discipline — an
                // edited snippet inserts its current text.
                if (command.Payload is { } snippetId
                    && PromptSnippetStore.Load(AppPaths.SnippetsPath)
                        .Find(_settings.ActiveProfileId, snippetId) is { } snippet)
                    InsertSnippetIntoComposer(snippet);
                break;
            case PaletteCommandSource.Note:
                if (command.Payload is { } noteId)
                    OpenNotes(noteId);
                break;
        }
    }

    /// <summary>The built-in actions' dispatch — every branch is an existing handler or setter, nothing reimplemented for the palette.</summary>
    private void ExecutePaletteAction(string id)
    {
        switch (id)
        {
            case "action.switch-window": OpenSwitcher(); break;
            case "action.save-workspace": SaveCurrentWorkspace(); break;
            case "action.snapshot-session": TakeSessionSnapshot(); break;
            case "action.restore-session": RestoreSessionSnapshot(); break;
            case "action.settings": OpenSettings(); break;
            case "action.downloads": OnDownloads(this, new RoutedEventArgs()); break;
            case "action.activity-center": OpenActivityCenter(); break;
            case "action.home": OnHome(this, new RoutedEventArgs()); break;
            case "action.reload": OnReload(this, new RoutedEventArgs()); break;
            case "action.find": ShowFindBar(); break;
            case "action.print": OnPrint(this, new RoutedEventArgs()); break;
            case "action.save-pdf": OnSaveAsPdf(this, new RoutedEventArgs()); break;
            case "action.copy-address": OnCopyPageAddress(this, new RoutedEventArgs()); break;
            case "action.open-in-browser": OnOpenInBrowser(this, new RoutedEventArgs()); break;
            case "action.new-window": OnOpenInNewWindow(this, new RoutedEventArgs()); break;
            case "action.focus-mode": SetFocusMode(!_focusMode); break;
            case "action.shell-layout":
                _settings.ShellLayout = ShellLayoutCycle.Next(_settings.ShellLayout);
                ApplyDensity();
                SaveSettings();
                break;
            case "action.mini-mode": ToggleMiniMode(); break;
            case "action.fullscreen": SetFullScreen(!_isFullScreen); break;
            case "action.always-on-top": SetAlwaysOnTop(!_settings.AlwaysOnTop); break;
            case "action.zoom-in": OnZoomIn(this, new RoutedEventArgs()); break;
            case "action.zoom-out": OnZoomOut(this, new RoutedEventArgs()); break;
            case "action.zoom-reset":
                if (_webReady) Browser.ZoomFactor = 1.0;
                break;
            case "action.restore-closed": OnRestoreClosedPage(this, new RoutedEventArgs()); break;
            case "action.shortcuts": OnShortcuts(this, new RoutedEventArgs()); break;
            case "action.commands-help": OpenHelp(HelpCatalog.CommandsPageId); break;
            case "action.diagnostics": OnDiagnostics(this, new RoutedEventArgs()); break;
            case "action.help": OnHelp(this, new RoutedEventArgs()); break;
            case "action.about": OnAbout(this, new RoutedEventArgs()); break;
            case "action.check-updates": OnCheckForUpdates(this, new RoutedEventArgs()); break;
            case "action.lock-now":
                if (AppLock.IsLockActive(_settings))
                    LockNow();
                else
                    SetStatus(Strings.Get("status.no_app_lock_is_set_add_one_in_settings"));
                break;
            case "action.quick-dictate": QuickDictate(); break;
            // R5 #141–#150: focus & productivity — the same handlers
            // the ⋯ menu uses, so the scheduler (#147) runs exactly
            // what a click would.
            case "action.focus-timer": StartFocusTimer(); break;
            case "action.session-timer": ToggleSessionTimer(); break;
            case "action.reading-list-add": SavePageToReadingList(); break;
            case "action.reading-list": OpenReadingList(); break;
            case "action.quick-note": ShowQuickNote(); break;
            case "action.notes": OpenNotes(); break;
            case "action.weekly-digest": OpenProductivity(showStats: false); break;
            case "action.stats-dashboard": OpenProductivity(showStats: true); break;
            // R5B #202/#203: the conversation tools' fixed doors.
            case "action.bookmarks": OpenBookmarks(); break;
            case "action.pin-conversation": TogglePinCurrentConversation(); break;
            case "action.export-conversation": _ = ExportConversationAsync(pdf: false); break;
            case "action.export-conversation-pdf": _ = ExportConversationAsync(pdf: true); break;
            case "action.ask-about-page": _ = AskAboutPageAsync(); break;
            case "action.screenshot-ask": _ = ScreenshotAskAsync(); break;
            case "action.dictate": ToggleDictation(); break;
            case "action.read-aloud": _ = ToggleReadAloudAsync(); break;
            case "action.context-packs": OpenContextPacks(); break;
            case "action.brief-new-conversation": OpenLibrary(LibraryTab.Briefs); break;
            case "action.compare-mode": OpenCompareMode(); break;
            case "action.dual-mode": OpenDualMode(); break;
            case "action.quick-ask": OpenQuickAsk(); break;
            case "action.exit": ExitApp(); break;
        }
    }

    /// <summary>The palette's per-window commands (#104): switch, tile, next monitor, always-on-top, focus mode — each applied to the window the command named.</summary>
    private void ExecuteWindowCommand(PaletteCommand command)
    {
        if (command.Payload is not { } windowId)
            return;
        if (command.Id.StartsWith("window.switch.", StringComparison.Ordinal))
        {
            ActivateTrackedWindow(windowId);
            return;
        }
        if (FindTrackedWindow(windowId) is not { } window)
            return;
        if (command.Id.StartsWith("window.tile-preset.", StringComparison.Ordinal))
        {
            // R5 #149: window.tile-preset.<Preset>.<windowId>
            var rest = command.Id["window.tile-preset.".Length..];
            var presetName = rest[..rest.LastIndexOf('.')];
            if (WindowTilingPresets.TryParse(presetName, out var preset))
                TileWindowToPreset(window, preset);
        }
        else if (command.Id.StartsWith("window.tile-left.", StringComparison.Ordinal))
            TileWindow(window, TileSide.Left);
        else if (command.Id.StartsWith("window.tile-right.", StringComparison.Ordinal))
            TileWindow(window, TileSide.Right);
        else if (command.Id.StartsWith("window.next-monitor.", StringComparison.Ordinal))
            MoveWindowToNextMonitor(window);
        else if (command.Id.StartsWith("window.always-on-top.", StringComparison.Ordinal))
        {
            // The main window's pin is a persisted setting; a second
            // window's is a session toggle on the window itself.
            if (windowId == "main")
                SetAlwaysOnTop(!_settings.AlwaysOnTop);
            else
                window.Topmost = !window.Topmost;
        }
        else if (command.Id.StartsWith("window.focus-mode.", StringComparison.Ordinal))
        {
            if (windowId == "main")
                SetFocusMode(!_focusMode);
        }
    }

    private Window? FindTrackedWindow(string id)
    {
        if (id == "main")
            return this;
        foreach (var (window, wid) in _trackedWindows)
            if (wid == id)
                return window;
        return null;
    }

    private void ActivateTrackedWindow(string id)
    {
        if (id == "main")
        {
            ShowFromTray();
            return;
        }
        if (FindTrackedWindow(id) is { } window)
        {
            if (!window.IsVisible)
                window.Show();
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
            _windowMru.Touch(id);
        }
    }

    private static ScreenRect WindowRectDip(Window window)
    {
        var bounds = window.WindowState == WindowState.Normal
            ? new Rect(window.Left, window.Top, window.Width, window.Height)
            : window.RestoreBounds;
        return new ScreenRect(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
    }

    /// <summary>Tile a window to half of its monitor's work area (#104) — the work area, so the taskbar is never covered.</summary>
    private void TileWindow(Window window, TileSide side)
    {
        var areas = MonitorRects.AllWorkAreasInDip();
        if (areas.Count == 0)
            return;
        var index = WindowTiling.IndexOfLargestOverlap(WindowRectDip(window), areas);
        if (index < 0)
            index = 0;
        var half = WindowTiling.Half(areas[index], side);
        if (window.WindowState != WindowState.Normal)
            window.WindowState = WindowState.Normal;
        window.Left = half.Left;
        window.Top = half.Top;
        window.Width = half.Width;
        window.Height = half.Height;
        window.Activate();
    }

    /// <summary>Apply a tiling preset (R5 #149) to a window: Core's geometry over the work area of the monitor the window mostly sits on — the same discipline as TileWindow.</summary>
    private void TileWindowToPreset(Window window, TilePreset preset)
    {
        var areas = MonitorRects.AllWorkAreasInDip();
        if (areas.Count == 0)
            return;
        var index = WindowTiling.IndexOfLargestOverlap(WindowRectDip(window), areas);
        if (index < 0)
            index = 0;
        var rect = WindowTilingPresets.Rect(areas[index], preset);
        if (window.WindowState != WindowState.Normal)
            window.WindowState = WindowState.Normal;
        window.Left = rect.Left;
        window.Top = rect.Top;
        window.Width = rect.Width;
        window.Height = rect.Height;
        window.Activate();
    }

    /// <summary>Move a window to the next monitor (#104), keeping its size (clamped to the target's work area) and its relative position where it fits.</summary>
    private void MoveWindowToNextMonitor(Window window)
    {
        var areas = MonitorRects.AllWorkAreasInDip();
        if (areas.Count < 2)
        {
            SetStatus(Strings.Get("status.there_s_only_one_monitor"));
            return;
        }
        var rect = WindowRectDip(window);
        var current = WindowTiling.IndexOfLargestOverlap(rect, areas);
        var from = areas[Math.Max(0, current)];
        var to = areas[WindowTiling.NextIndex(current, areas.Count)];
        var width = Math.Min(rect.Width, to.Width);
        var height = Math.Min(rect.Height, to.Height);
        var left = to.Left + Math.Clamp(rect.Left - from.Left, 0, Math.Max(0, to.Width - width));
        var top = to.Top + Math.Clamp(rect.Top - from.Top, 0, Math.Max(0, to.Height - height));
        if (window.WindowState != WindowState.Normal)
            window.WindowState = WindowState.Normal;
        window.Left = left;
        window.Top = top;
        window.Width = width;
        window.Height = height;
        window.Activate();
    }

    // ─────────────────── v1.2.0 R2: workspaces & sessions (items 111–120) ───────────────────

    /// <summary>Every open window as the apply planner sees it (#112): the main window plus the tracked secondaries, routes only — a full URL never leaves this method.</summary>
    private IReadOnlyList<OpenWindowState> CurrentOpenWindowStates()
    {
        var states = new List<OpenWindowState>
        {
            new("main", _settings.ActiveProfileId, CurrentMainRoute(), IsMain: true),
        };
        foreach (var (window, id) in _trackedWindows)
        {
            var route = window is SecondaryWindow secondary
                ? AppRoute.FromUrl(secondary.CurrentUrl) ?? AppRoute.Home
                : AppRoute.Home;
            states.Add(new OpenWindowState(id, _settings.ActiveProfileId, route, IsMain: false));
        }
        return states;
    }

    private string CurrentMainRoute() =>
        _webReady ? AppRoute.FromUrl(Browser.Source?.ToString()) ?? AppRoute.Home : AppRoute.Home;

    /// <summary>The current arrangement as workspace windows (#111 capture): profile, route, and placement per open window.</summary>
    private List<WorkspaceWindow> CurrentWorkspaceWindows()
    {
        var windows = new List<WorkspaceWindow>
        {
            new()
            {
                ProfileId = _settings.ActiveProfileId,
                Route = CurrentMainRoute(),
                Placement = PlacementOf(this),
                IsMain = true,
            },
        };
        foreach (var (window, _) in _trackedWindows)
        {
            windows.Add(new WorkspaceWindow
            {
                ProfileId = _settings.ActiveProfileId,
                Route = window is SecondaryWindow secondary
                    ? AppRoute.FromUrl(secondary.CurrentUrl) ?? AppRoute.Home
                    : AppRoute.Home,
                Placement = PlacementOf(window),
            });
        }
        return windows;
    }

    private static WindowPlacement PlacementOf(Window window)
    {
        var rect = WindowRectDip(window);
        return new WindowPlacement
        {
            Left = rect.Left,
            Top = rect.Top,
            Width = rect.Width,
            Height = rect.Height,
            Maximized = window.WindowState == WindowState.Maximized,
        };
    }

    /// <summary>
    /// Put a window at a saved placement: clamped onto the monitors
    /// connected NOW (S6 #60's rule, via Core's PlacementClamp), size
    /// always applied, position only when the placement has one.
    /// </summary>
    private void ApplyPlacementTo(Window window, WindowPlacement placement)
    {
        ScreenRect? clamped = null;
        if (placement.Left is { } left && placement.Top is { } top)
            clamped = PlacementClamp.Clamp(
                new ScreenRect(left, top, placement.Width, placement.Height),
                MonitorRects.AllInDip());
        if (window.WindowState != WindowState.Normal)
            window.WindowState = WindowState.Normal;
        if (clamped is { } rect)
        {
            window.Left = rect.Left;
            window.Top = rect.Top;
            window.Width = rect.Width;
            window.Height = rect.Height;
        }
        else
        {
            window.Width = placement.Width;
            window.Height = placement.Height;
        }
        if (placement.Maximized)
            window.WindowState = WindowState.Maximized;
    }

    /// <summary>
    /// Save the current arrangement as a workspace (#111) — one click,
    /// no prompt: it takes the next free "Workspace N" name and says
    /// where renaming lives (Settings → Workspaces &amp; sessions).
    /// </summary>
    public void SaveCurrentWorkspace()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (_settings.Workspaces.Count >= Workspaces.MaxWorkspaces)
        {
            SetStatus(Strings.Format("status.too_many_workspaces", Workspaces.MaxWorkspaces));
            return;
        }
        var ws = Workspaces.Capture(Workspaces.NextDefaultName(_settings), CurrentWorkspaceWindows());
        _settings.Workspaces.Add(ws);
        _settings.ActiveWorkspaceId = ws.Id;
        _settings.Sanitized();
        SaveSettings();
        ApplyWorkspaceAccent();
        RebuildWorkspacesMenu();
        _log.Info($"Workspace saved: '{ws.Name}' ({ws.Windows.Count} window(s), routes only)");
        SetStatus(Strings.Format("status.saved_workspace", ws.Name));
    }

    private void OnSaveWorkspace(object sender, RoutedEventArgs e) => SaveCurrentWorkspace();

    /// <summary>Apply a saved workspace by id (tray, palette, ⋯ menu, Settings all land here).</summary>
    public void ApplyWorkspaceById(string id)
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (Workspaces.Find(_settings, id) is not { } ws)
        {
            SetStatus(Strings.Get("status.that_workspace_no_longer_exists"));
            return;
        }
        ApplyWorkspace(ws, activate: true);
    }

    private enum ArrangementOutcome
    {
        Applied,
        Aborted,
        HandedOffToProfileSwitch,
    }

    /// <summary>
    /// Apply a workspace (#112): plan through Core, then execute —
    /// with the two asks the item requires (a profile switch restarts
    /// the app; closing a window mid-download asks first).
    /// </summary>
    private void ApplyWorkspace(Workspace ws, bool activate)
    {
        var outcome = TryApplyArrangement(ws.Windows, ws.Name, ws);
        if (outcome != ArrangementOutcome.Applied)
            return;
        if (activate)
        {
            ws.LastAppliedUtc = DateTimeOffset.UtcNow;
            _settings.ActiveWorkspaceId = ws.Id;
            ApplyWorkspaceAccent();
            RebuildWorkspacesMenu();
        }
        SaveSettings();
        UpdateSessionJournal();
    }

    /// <summary>
    /// Plan + execute one arrangement (a workspace, a snapshot, or a
    /// journal restore share this path). <paramref name="asWorkspace"/>
    /// is non-null when the arrangement IS a saved workspace — only
    /// then can a profile mismatch hand off through a restart (the
    /// pending-apply id names a workspace; a snapshot or journal
    /// belongs to whatever profile is active when it's restored).
    /// </summary>
    private ArrangementOutcome TryApplyArrangement(
        IReadOnlyList<WorkspaceWindow> windows, string displayName, Workspace? asWorkspace)
    {
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.muse_is_still_starting_try_again_in_a"));
            return ArrangementOutcome.Aborted;
        }
        var plan = WorkspaceApplyPlanner.Plan(
            windows, CurrentOpenWindowStates(), _settings.ActiveProfileId, _downloads.IsTransferring);
        if (plan.Kind == WorkspaceApplyKind.SwitchProfileFirst)
        {
            var target = _settings.Profiles.FirstOrDefault(p => p.Id == plan.RequiredProfileId);
            if (asWorkspace is null || target is null)
            {
                SetStatus(Strings.Format("status.workspace_belongs_to_another_profile", displayName));
                return ArrangementOutcome.Aborted;
            }
            var invoker = FocusReturn.Capture();
            var confirm = System.Windows.MessageBox.Show(this,
                Strings.Format("msg.workspace_other_profile_body", displayName, target.Name),
                Strings.Get("msg.apply_workspace"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                FocusReturn.Restore(invoker);
                return ArrangementOutcome.Aborted;
            }
            // The pending apply survives the restart in settings; the
            // new process applies it once its web view is ready (#112).
            _settings.PendingWorkspaceApplyId = asWorkspace.Id;
            SaveSettings();
            SwitchToProfile(_settings, plan.RequiredProfileId!);
            return ArrangementOutcome.HandedOffToProfileSwitch;
        }
        if (plan.RequiresDownloadConfirmation)
        {
            var invoker = FocusReturn.Capture();
            var confirm = System.Windows.MessageBox.Show(this,
                Strings.Get("msg.workspace_download_in_progress_body"),
                Strings.Get("msg.apply_workspace"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
            {
                FocusReturn.Restore(invoker);
                SetStatus(Strings.Get("status.workspace_not_applied"));
                return ArrangementOutcome.Aborted;
            }
        }
        ExecuteApplyPlan(plan);
        if (plan.SkippedOtherProfileCount > 0)
            _log.Info($"Apply '{displayName}': skipped {plan.SkippedOtherProfileCount} window(s) naming other profiles");
        _log.Info($"Applied arrangement '{displayName}': opened {plan.ToOpen.Count}, closed {plan.ToCloseWindowIds.Count}, kept {plan.KeptWindowIds.Count}");
        SetStatus(plan.IsNoOp
            ? Strings.Format("status.workspace_already_applied", displayName)
            : Strings.Format("status.workspace_applied", displayName));
        return ArrangementOutcome.Applied;
    }

    /// <summary>Execute a plan (#112): close the extras, navigate/place the main window (never close it), open the missing windows at their routes and placements.</summary>
    private void ExecuteApplyPlan(WorkspaceApplyPlan plan)
    {
        foreach (var id in plan.ToCloseWindowIds)
            FindTrackedWindow(id)?.Close();
        if (plan.MainWindow is { } mainEntry)
        {
            if (plan.MainRouteChanges && _webReady)
                Browser.CoreWebView2.Navigate(AppRoute.ToUrl(mainEntry.Route));
            if (mainEntry.Placement is { } placement)
                ApplyPlacementTo(this, placement);
        }
        foreach (var entry in plan.ToOpen)
            OpenWorkspaceWindow(entry);
    }

    private void OpenWorkspaceWindow(WorkspaceWindow entry)
    {
        if (!_webReady)
            return;
        try
        {
            var window = new SecondaryWindow(Browser.CoreWebView2.Environment, _log, AppRoute.ToUrl(entry.Route), _settings.ActiveProfileId)
                { Owner = this };
            if (entry.Placement is { } placement)
                ApplyPlacementTo(window, placement);
            TrackSecondaryWindow(window);
            window.Show();
        }
        catch (Exception ex)
        {
            _log.Warn($"Opening a workspace window failed: {ex.Message}");
        }
    }

    /// <summary>The active workspace's accent override (#115): session-only — applied over the settings accent via a clone, so the saved preference is never rewritten by applying a layout.</summary>
    private void ApplyWorkspaceAccent()
    {
        var key = Workspaces.Find(_settings, _settings.ActiveWorkspaceId)?.AccentColor;
        if (key == _workspaceAccentKey)
            return;
        _workspaceAccentKey = key;
        if (key is null)
        {
            ThemeManager.Apply(_settings);
            return;
        }
        var clone = _settings.Clone();
        clone.AccentColor = key;
        ThemeManager.Apply(clone);
        _log.Info($"Workspace accent override in effect: {key}");
    }

    /// <summary>Rebuild the ⋯ menu's Workspaces submenu: glyph labels (#119), the active one checked, then the Settings doorway (#120).</summary>
    private void RebuildWorkspacesMenu()
    {
        WorkspacesItem.Items.Clear();
        if (_settings.Workspaces.Count == 0)
        {
            WorkspacesItem.Items.Add(new MenuItem { Header = Strings.Get("ui.no_workspaces_saved_yet"), IsEnabled = false });
        }
        foreach (var ws in _settings.Workspaces)
        {
            var id = ws.Id;
            var item = new MenuItem
            {
                Header = WorkspaceGlyphs.MenuLabel(ws),
                IsChecked = id == _settings.ActiveWorkspaceId,
            };
            item.Click += (_, _) => ApplyWorkspaceById(id);
            WorkspacesItem.Items.Add(item);
        }
        WorkspacesItem.Items.Add(new System.Windows.Controls.Separator());
        var manage = new MenuItem { Header = Strings.Get("ui.manage_workspaces") };
        manage.Click += (_, _) => OpenSettings(SettingsSearch.WorkspacesId);
        WorkspacesItem.Items.Add(manage);
    }

    // ─────────────────── session snapshot (#114) ───────────────────

    private void OnTakeSessionSnapshot(object sender, RoutedEventArgs e) => TakeSessionSnapshot();
    private void OnRestoreSessionSnapshot(object sender, RoutedEventArgs e) => RestoreSessionSnapshot();

    private (List<string> Routes, int ActiveIndex) CurrentMainTabRoutes()
    {
        var routes = new List<string>();
        var activeIndex = 0;
        foreach (var tab in _tabs)
        {
            var route = AppRoute.FromUrl(tab.Browser.Source?.ToString())
                        ?? AppRoute.FromUrl(tab.LastGoodUrl);
            if (route is null)
                continue;
            if (ReferenceEquals(tab, _activeTab))
                activeIndex = routes.Count;
            routes.Add(route);
        }
        if (routes.Count == 0)
            routes.Add(AppRoute.Home);
        return (routes, activeIndex);
    }

    /// <summary>Take the one-off session snapshot (#114): sanitized main-tab routes and open windows, separate from the crash journal.</summary>
    public void TakeSessionSnapshot()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        var (routes, activeIndex) = CurrentMainTabRoutes();
        var snapshot = SessionSnapshot.Capture(
            CurrentWorkspaceWindows(), DateTimeOffset.UtcNow, routes, activeIndex);
        try
        {
            SessionSnapshotStore.Save(AppPaths.SessionSnapshotPath, snapshot);
        }
        catch (Exception ex)
        {
            _log.Warn($"Session snapshot save failed: {ex.Message}");
            SetStatus(Strings.Get("status.couldn_t_save_the_session_snapshot"));
            return;
        }
        _log.Info($"Session snapshot taken ({snapshot.MainTabRoutes.Count} tab(s), {snapshot.Windows.Count} window(s), routes only)");
        SetStatus($"Session snapshot saved — {snapshot.MainTabRoutes.Count} tab(s), {snapshot.Windows.Count} window(s)");
    }

    /// <summary>Preview and confirm the tab paths and windows before restoring the saved session.</summary>
    public void RestoreSessionSnapshot()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        var snapshot = SessionSnapshotStore.Load(AppPaths.SessionSnapshotPath);
        if (snapshot is null)
        {
            SetStatus(Strings.Get("status.no_session_snapshot_yet_take_one_from"));
            return;
        }
        var clean = snapshot.Sanitized(_settings.Profiles.Select(p => p.Id).ToList());
        if (clean.Windows.Count == 0)
        {
            SetStatus(Strings.Get("status.that_snapshot_s_windows_belong_to"));
            return;
        }

        if (!ConfirmSessionRestore(clean, "Snapshot from"))
        {
            SetStatus("Session restore cancelled");
            return;
        }

        var arrangement = clean.Windows.Select(window => window.Clone()).ToList();
        if (arrangement.FirstOrDefault(window => window.IsMain) is { } main)
            main.Route = clean.MainTabRoutes[0];
        var wasRestoring = _restoringSessionTabs;
        _restoringSessionTabs = true;
        try
        {
            if (TryApplyArrangement(arrangement, "Session snapshot", asWorkspace: null)
                    == ArrangementOutcome.Applied)
            {
                RestoreSnapshotTabs(clean);
                SaveSettings();
                UpdateSessionJournal();
            }
        }
        finally
        {
            _restoringSessionTabs = wasRestoring;
        }
    }

    private bool ConfirmSessionRestore(SessionSnapshot snapshot, string sourceLabel)
    {
        var window = new Window
        {
            Title = "Preview session restore",
            Width = 680,
            Height = 540,
            MinWidth = 520,
            MinHeight = 360,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize,
            ShowInTaskbar = false,
            Background = (System.Windows.Media.Brush)FindResource("BgBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"),
        };
        var layout = new System.Windows.Controls.Grid { Margin = new Thickness(16) };
        layout.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });
        var taken = snapshot.TakenUtc == default
            ? "an unknown time"
            : snapshot.TakenUtc.ToLocalTime().ToString("g");
        var intro = new System.Windows.Controls.TextBlock
        {
            Text = $"{sourceLabel} {taken}. Review the paths and windows below; restoring replaces the current main-window tabs.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        };
        layout.Children.Add(intro);

        var list = new System.Windows.Controls.StackPanel();
        list.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = $"Main window — {snapshot.MainTabRoutes.Count} tab(s)",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4),
        });
        for (var i = 0; i < snapshot.MainTabRoutes.Count; i++)
            list.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = $"{(i == snapshot.ActiveMainTabIndex ? "● Active" : $"Tab {i + 1}")}: {snapshot.MainTabRoutes[i]}",
                TextWrapping = TextWrapping.NoWrap,
                Margin = new Thickness(8, 2, 0, 2),
            });
        var secondaries = snapshot.Windows.Where(item => !item.IsMain).ToList();
        list.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = $"Secondary windows — {secondaries.Count}",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 4),
        });
        if (secondaries.Count == 0)
            list.Children.Add(new System.Windows.Controls.TextBlock { Text = "None" });
        else
            for (var i = 0; i < secondaries.Count; i++)
                list.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = $"Window {i + 1}: {AppRoute.Sanitize(secondaries[i].Route) ?? AppRoute.Home}",
                    TextWrapping = TextWrapping.NoWrap,
                    Margin = new Thickness(8, 2, 0, 2),
                });
        var scroll = new System.Windows.Controls.ScrollViewer
        {
            Content = list,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 0, 0, 10),
        };
        Grid.SetRow(scroll, 1);
        layout.Children.Add(scroll);

        var footer = new System.Windows.Controls.Grid();
        footer.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition
            { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition
            { Width = GridLength.Auto });
        var privacy = new System.Windows.Controls.TextBlock
        {
            Text = "Only sanitized Muse paths are stored. Sign-in/provider pages, titles, and query strings are omitted.",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        footer.Children.Add(privacy);
        var buttons = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
        };
        var restore = new System.Windows.Controls.Button
        {
            Content = "Restore",
            MinWidth = 90,
            Margin = new Thickness(4, 0, 0, 0),
            Padding = new Thickness(12, 6, 12, 6),
            IsDefault = true,
            Style = (Style)FindResource("BarButton"),
        };
        restore.Click += (_, _) => window.DialogResult = true;
        var cancel = new System.Windows.Controls.Button
        {
            Content = "Cancel",
            MinWidth = 90,
            Margin = new Thickness(4, 0, 0, 0),
            Padding = new Thickness(12, 6, 12, 6),
            IsCancel = true,
            Style = (Style)FindResource("BarButton"),
        };
        buttons.Children.Add(restore);
        buttons.Children.Add(cancel);
        Grid.SetColumn(buttons, 1);
        footer.Children.Add(buttons);
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);

        window.Content = layout;
        window.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(window);
        ShellTextScaling.Apply(window, _settings.ShellFontScale);
        return FocusReturn.ShowDialog(window) == true;
    }

    private void RestoreSnapshotTabs(SessionSnapshot snapshot)
    {
        var wasRestoring = _restoringSessionTabs;
        _restoringSessionTabs = true;
        try
        {
            foreach (var tab in _tabs.Where(tab => !ReferenceEquals(tab, _activeTab)).ToList())
                CloseTab(tab, rememberClosed: false);
            var firstRoute = snapshot.MainTabRoutes[0];
            if (AppRoute.FromUrl(Browser.Source?.ToString()) != firstRoute)
                Browser.CoreWebView2.Navigate(AppRoute.ToUrl(firstRoute));
            for (var i = 1; i < snapshot.MainTabRoutes.Count; i++)
                CreateTab(AppRoute.ToUrl(snapshot.MainTabRoutes[i]), activate: false);
            if (snapshot.ActiveMainTabIndex > 0)
                ActivateTab(_tabs[snapshot.ActiveMainTabIndex]);
        }
        finally
        {
            _restoringSessionTabs = wasRestoring;
        }
    }

    // ─────────────────── session journal, crash restore, startup (#113/#117/#118) ───────────────────

    /// <summary>
    /// Rewrite this session's journal with the current arrangement
    /// (#117/#118). Rides the settings-save cadence (saves already
    /// happen per navigation), plus window open/close — the journal is
    /// never more than one change stale, which is all crash evidence
    /// needs to be.
    /// </summary>
    private void UpdateSessionJournal(bool cleanExit = false)
    {
        try
        {
            _journal ??= new SessionJournal();
            _journal.Windows = CurrentWorkspaceWindows();
            var (routes, activeIndex) = CurrentMainTabRoutes();
            _journal.MainTabRoutes = routes;
            _journal.ActiveMainTabIndex = activeIndex;
            _journal.CleanExit = cleanExit;
            _journal.UpdatedUtc = DateTimeOffset.UtcNow;
            SessionJournalStore.Save(AppPaths.SessionJournalPath, _journal);
        }
        catch (Exception ex)
        {
            _log.Warn($"Session journal save failed: {ex.Message}");
        }
    }

    private void RecordTabSessionChange()
    {
        if (_startupArrangementHandled && !_restoringSessionTabs)
            UpdateSessionJournal();
    }

    /// <summary>
    /// The startup arrangement, run once when the web view is first
    /// ready (and, for a hidden start, deferred to the first real
    /// show — nothing pops at sign-in). Precedence: a pending
    /// workspace apply (a profile switch just restarted us for it)
    /// &gt; the crash journal (offer once / auto-save) &gt; the
    /// startup workspace (#113). Safe mode skips all of it — it
    /// starts at Home, by definition.
    /// </summary>
    private void RunStartupArrangement()
    {
        if (_startupArrangementHandled)
            return;
        _startupArrangementHandled = true;
        if (_safeMode)
        {
            _journal = new SessionJournal();
            UpdateSessionJournal();
            return;
        }
        if (_settings.PendingWorkspaceApplyId is { } pendingId
            && Workspaces.Find(_settings, pendingId) is { } pending)
        {
            _settings.PendingWorkspaceApplyId = null;
            _journal = new SessionJournal();
            ApplyWorkspace(pending, activate: true);
            UpdateSessionJournal();
            return;
        }
        _settings.PendingWorkspaceApplyId = null;

        var journal = SessionJournalStore.Load(AppPaths.SessionJournalPath);
        var decision = CrashRestorePolicy.Decide(journal, _settings.AutoSaveSession);
        var restored = false;
        switch (decision)
        {
            case CrashRestoreDecision.RestoreSilently:
                restored = TryRestoreJournalWindows(journal!);
                if (restored)
                    _log.Info("Session tabs and windows restored silently from the journal (auto-save enabled)");
                break;
            case CrashRestoreDecision.OfferRestore:
            {
                var safeJournal = journal!.Sanitized(_settings.Profiles.Select(p => p.Id).ToList());
                if (safeJournal.Windows.Count == 0)
                {
                    _log.Info("Crash-session restore skipped: no saved windows belong to profiles that still exist");
                    break;
                }
                var preview = new SessionSnapshot
                {
                    TakenUtc = safeJournal.UpdatedUtc,
                    Windows = safeJournal.Windows,
                    MainTabRoutes = safeJournal.MainTabRoutes,
                    ActiveMainTabIndex = safeJournal.ActiveMainTabIndex,
                };
                if (ConfirmSessionRestore(preview, "Previous session; MuseDesktop didn't shut down cleanly. Last saved"))
                    restored = TryRestoreJournalWindows(safeJournal);
                else
                    _log.Info("Crash-session restore offered once and declined");
                break;
            }
            case CrashRestoreDecision.SuppressRestoreLoop:
                _log.Warn("Crash-session restore skipped: the previous session was itself a restore " +
                          "and never loaded a page — starting fresh so it can't loop");
                break;
            default:
                if (_settings.StartupWorkspaceId is { } startupId
                    && Workspaces.Find(_settings, startupId) is { } startup)
                {
                    _journal = new SessionJournal();
                    ApplyWorkspace(startup, activate: true);
                    UpdateSessionJournal();
                    return;
                }
                break;
        }
        _journal = new SessionJournal { WasRestored = restored };
        UpdateSessionJournal();
    }

    /// <summary>Restore a journal's windows and tabs through the existing arrangement planner.</summary>
    private bool TryRestoreJournalWindows(SessionJournal journal)
    {
        var wasRestoring = _restoringSessionTabs;
        _restoringSessionTabs = true;
        try
        {
            var clean = journal.Sanitized(_settings.Profiles.Select(p => p.Id).ToList());
            if (clean.Windows.Count == 0)
                return false;
            var arrangement = clean.Windows.Select(window => window.Clone()).ToList();
            if (arrangement.FirstOrDefault(window => window.IsMain) is { } main)
                main.Route = clean.MainTabRoutes[0];
            var plan = WorkspaceApplyPlanner.Plan(
                arrangement, CurrentOpenWindowStates(), _settings.ActiveProfileId, downloadsInFlight: false);
            if (plan.Kind != WorkspaceApplyKind.Apply)
            {
                _log.Info("Session restore skipped: the saved windows belong to another profile");
                return false;
            }
            ExecuteApplyPlan(plan);
            RestoreSnapshotTabs(new SessionSnapshot
            {
                TakenUtc = clean.UpdatedUtc,
                Windows = clean.Windows,
                MainTabRoutes = clean.MainTabRoutes,
                ActiveMainTabIndex = clean.ActiveMainTabIndex,
            });
            return true;
        }
        finally
        {
            _restoringSessionTabs = wasRestoring;
        }
    }

    /// <summary>Show a downloaded file in Explorer — the Downloads window's own reveal behavior, for the palette's download commands (#102).</summary>
    private void RevealDownload(string fullPath)
    {
        try
        {
            if (File.Exists(fullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"")
                    { UseShellExecute = true });
            }
            else if (Path.GetDirectoryName(fullPath) is { } dir && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"")
                    { UseShellExecute = true });
            }
            else
            {
                SetStatus(Strings.Get("status.that_file_s_folder_no_longer_exists"));
            }
        }
        catch (Exception ex) { _log.Warn($"Palette reveal download failed: {ex.Message}"); }
    }

    private void HandleHelpAction(HelpPage page)
    {
        switch (page.Action)
        {
            case HelpAction.OpenSettings:
                OpenSettings(page.SettingsSectionId);
                break;
            case HelpAction.OpenDiagnostics:
                OnDiagnostics(this, new RoutedEventArgs());
                break;
            case HelpAction.OpenLogViewer:
                OnViewLog(this, new RoutedEventArgs());
                break;
        }
    }

    /// <summary>The current log file's text ("" when missing/unreadable) — the one read every support surface shares (S10 #89/#90/#93).</summary>
    private string ReadLogText()
    {
        try { return File.Exists(AppPaths.LogPath) ? File.ReadAllText(AppPaths.LogPath) : ""; }
        catch (Exception ex)
        {
            _log.Warn($"Log read failed: {ex.Message}");
            return "";
        }
    }

    /// <summary>Open the log file itself in the default text editor (S10 #93) — the Diagnostics window's "Open today's log".</summary>
    private void OpenTodaysLog()
    {
        try
        {
            if (!File.Exists(AppPaths.LogPath))
            {
                SetStatus(Strings.Get("status.there_s_no_log_file_yet"));
                return;
            }
            Process.Start(new ProcessStartInfo(AppPaths.LogPath) { UseShellExecute = true });
        }
        catch (Exception ex) { _log.Warn($"Open today's log failed: {ex.Message}"); }
    }

    /// <summary>
    /// Diagnostics (S8): the lite readout surface — runtime health
    /// (#78), Windows proxy (#77), memory (#74 incl. the suspend
    /// pair), and startup timings (#73) — composed from the Core
    /// models each time it opens or refreshes, so S10's fuller
    /// diagnostics can reuse the same pieces.
    /// </summary>
    private void OnDiagnostics(object sender, RoutedEventArgs e)
    {
        var invoker = FocusReturn.Capture();
        // S9 #84: the rollback offer rides along when the updater has
        // a usable previous installer (kept, on-disk, this arch).
        // v2.6.0: never in a portable copy — a rollback launches that
        // same Setup installer the portable gate exists to keep out.
        var rollbackPath = PortableUpdatePolicy.SetupInstallerAllowed(AppPaths.IsPortable)
            ? RollbackOffer.UsableInstallerPath(
                _settings.PreviousInstaller, AppPaths.UpdatesDir, UpdateService.ArchToken, File.Exists)
            : null;
        var rollbackLabel = rollbackPath is not null && _settings.PreviousInstaller is not null
            ? RollbackOffer.Describe(_settings.PreviousInstaller)
            : null;
        DiagnosticsWindow window = null!;
        window = new DiagnosticsWindow(
            BuildDiagnosticsReportAsync,
            rollbackLabel,
            rollbackPath is not null
                ? () => ReinstallPreviousVersion(rollbackPath, _settings.PreviousInstaller!.Version)
                : null,
            // S10 #90/#93: the support actions.
            onExportBundle: () => StartSupportBundleExport(window),
            onOpenLog: OpenTodaysLog,
            lastErrorProvider: () => LogReading.LastError(ReadLogText()),
            pageHealthProvider: RunPageHealthCheckAsync,
            onOpenFieldPass: () => OpenFieldPass(window))
        { Owner = this };
        ThemeManager.ApplyTitleBar(window);
        ShellTextScaling.Apply(window, _settings.ShellFontScale);
        window.ShowDialog();
        FocusReturn.Restore(invoker);
    }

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

    /// <summary>The quick-ask hotkey press: the same door as the menu — while locked, the lock screen is the only answer, exactly like the other global hotkeys.</summary>
    private void OnQuickAskHotkeyPressed() => OpenQuickAsk();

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

    /// <summary>
    /// Roll back (S9 #84): run the kept previous installer after a
    /// plain confirm — it reinstalls that version in place (sign-in
    /// and settings carry over, as with any in-place install), then
    /// the app exits so setup can take over. The kept-installer
    /// records are NOT rotated by a rollback: the newer installer
    /// stays in the current slot.
    /// </summary>
    private void ReinstallPreviousVersion(string installerPath, string version)
    {
        var answer = System.Windows.MessageBox.Show(this,
            Strings.Format("msg.reinstall_body", version),
            Strings.Get("msg.reinstall_previous_version"), MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
            return;
        try
        {
            Process.Start(new ProcessStartInfo(installerPath) { UseShellExecute = true });
            _log.Info($"Rollback: previous-version installer launched ({version}) — exiting so setup can take over");
        }
        catch (Exception ex)
        {
            _log.Warn($"Rollback installer launch failed: {ex.Message}");
            System.Windows.MessageBox.Show(this,
                Strings.Format("msg.reinstall_failed_body", installerPath),
                Strings.Get("msg.reinstall_previous_version"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ExitApp();
    }

    /// <summary>
    /// The Diagnostics Page health check: probe the main window's
    /// page through the bridge (PageScripts.ProbePageHealth) and let
    /// Core's PageHealth judge the markers. The probe only observes —
    /// it reads no message, draft, or card text and changes nothing
    /// on the page. Returns null when no page is loaded yet (the
    /// Diagnostics window says so and offers a re-run); a page that
    /// loads but whose bridge never answers yields the bridge-missing
    /// findings, which is itself the diagnosis.
    /// </summary>
    private async Task<IReadOnlyList<PageHealthFinding>?> RunPageHealthCheckAsync()
    {
        if (!_webReady || Browser.CoreWebView2 is null)
            return null;
        string? probeJson = null;
        try
        {
            var raw = await Browser.CoreWebView2.ExecuteScriptAsync(PageScripts.ProbePageHealth);
            if (raw is not null && raw != "null")
                probeJson = JsonSerializer.Deserialize<string>(raw);
        }
        catch (Exception ex) { _log.Warn($"Page health probe failed: {ex.Message}"); }
        var findings = PageHealth.Evaluate(PageHealth.TryParseProbe(probeJson));
        // Statuses only in the log — never the page's content (the
        // probe carries none to begin with).
        _log.Info("Page health: " + string.Join("; ",
            findings.Select(f => $"{PageHealth.FeatureName(f.Feature)}={PageHealth.StatusWord(f.Status)}")));
        return findings;
    }

    private Task<string> BuildDiagnosticsReportAsync() => BuildDiagnosticsReportAsync(redactLocalPaths: false);

    private async Task<string> BuildDiagnosticsReportAsync(bool redactLocalPaths)
    {
        var profileDir = _profileDir;
        var appDataDir = AppPaths.RootDir;
        var sizes = await Task.Run(() => new (string Label, long? Bytes)[]
        {
            ("Active profile data", ProfileDataInfo.MeasureFolderBytes(profileDir)),
            ("Settings & app data", ProfileDataInfo.MeasureFolderBytes(appDataDir)),
        });
        return DiagnosticsReport.Compose(BuildDiagnosticsData(sizes, redactLocalPaths));
    }

    private DiagnosticsData BuildDiagnosticsData(
        IReadOnlyList<(string Label, long? Bytes)> dataSizes,
        bool redactLocalPaths = false)
    {
        MemorySnapshot? currentMemory = null;
        if (_webReady)
        {
            try { currentMemory = MemoryCollector.Collect(Browser.CoreWebView2.Environment); }
            catch (Exception ex) { _log.Warn($"Diagnostics memory collection failed: {ex.Message}"); }
        }
        List<StartupTimings> runs = new();
        try { runs = StartupTimingsStore.Load(AppPaths.StartupTimingsPath); }
        catch (Exception ex) { _log.Warn($"Diagnostics startup-timings read failed: {ex.Message}"); }
        var logText = ReadLogText();
        return new DiagnosticsData
        {
            AppVersion = $"{typeof(App).Assembly.GetName().Version}",
            SafeMode = _safeMode,
            SettingsPath = AppPaths.SettingsPath,
            LogPath = AppPaths.LogPath,
            ProfileDir = _profileDir,
            RedactLocalPaths = redactLocalPaths,
            RedactProfileName = redactLocalPaths,
            Runtime = _runtimeHealth ?? RuntimeHealthCheck.EvaluateCurrent(),
            Proxy = ProxyReader.Read(),
            Memory = currentMemory,
            MemoryBeforeSuspend = _memBeforeSuspend,
            MemoryAfterResume = _memAfterResume,
            StartupRuns = runs,
            // S10 #89: the full-panel facts.
            Architecture = $"{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}",
            WindowsVersion = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            DotNetVersion = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            ActiveProfileName = _settings.Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId)?.Name
                                ?? _settings.ActiveProfileId,
            UpdateChannelLabel = UpdateChannelText.Label(_settings.UpdateChannel),
            AppLockOn = AppLock.IsLockActive(_settings),
            DataSizes = dataSizes,
            RecentErrors = redactLocalPaths
                ? LogReading.RecentErrors(logText, 5).Select(SupportBundle.RedactLocalPaths).ToList()
                : LogReading.RecentErrors(logText, 5),
            // R7 #164/#169: the language coverage report and the
            // announcement history, composed by Core from the merged
            // catalog and the recorded history.
            ActiveLanguageLine = $"{Strings.Current.Language} ({Strings.ActiveLanguageName})",
            LanguageCoverageLines = LocalizationCoverage.ReportLines(Strings.MergedTables()),
            RecentAnnouncements = _announcementHistory.Recent(10)
                .Select(AnnouncementHistory.DescribeLine).ToList(),
        };
    }

    // ───────────────────────── support bundle (S10 #90/#95) ─────────────────────────

    private void OnExportSupportBundle(object sender, RoutedEventArgs e) =>
        StartSupportBundleExport(this);

    /// <summary>
    /// Export the support bundle: preview first (exactly what's in
    /// it, plus the opt-in screenshot offer), then a save dialog,
    /// then the zip. The zip's contents are Core's
    /// <see cref="SupportBundle"/> set: manifest, diagnostics, the
    /// REDACTED log tail, bundle-sanitized settings (no lock record,
    /// no full URLs), and download history. Nothing is uploaded; the
    /// file lands where the user saves it.
    /// </summary>
    private async void StartSupportBundleExport(Window owner)
    {
        // The screenshot renders THIS window's own visual tree, so it
        // needs the window visible and unlocked — a locked window's
        // content never enters a bundle, by construction.
        var screenshotAvailable = IsVisible && !_isLocked && ActualWidth > 0 && ActualHeight > 0;
        var unavailableReason = _isLocked
            ? Strings.Get("main.shot_locked")
            : Strings.Get("main.shot_invisible");
        var preview = new SupportBundlePreviewWindow(
            screenshotAvailable,
            screenshotAvailable ? null : unavailableReason,
            CaptureMainWindowPng)
        { Owner = owner };
        ThemeManager.ApplyTitleBar(preview);
        ShellTextScaling.Apply(preview, _settings.ShellFontScale);
        if (preview.ShowDialog() != true || !preview.Confirmed)
            return;

        var save = new Microsoft.Win32.SaveFileDialog
        {
            Title = Strings.Get("ui.save_support_bundle"),
            FileName = SupportBundle.DefaultFileName(DateTimeOffset.Now),
            Filter = Strings.Get("dlg.filter_zip"),
            InitialDirectory = AppPaths.DownloadsHint,
        };
        if (save.ShowDialog(owner) != true)
            return;

        var includeScreenshot = preview.IncludeScreenshot;
        var screenshot = includeScreenshot ? preview.ScreenshotPng : null;
        var destinationPath = save.FileName;
        var temporaryBundlePath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            SetStatus("Preparing support bundle…");
            var version = $"{typeof(App).Assembly.GetName().Version}";
            var downloadsJson = DownloadHistoryStore.ExportJson(
                AppPaths.DownloadsHistoryPath, _settings.DownloadHistoryCap);
            var diagnosticsText = await BuildDiagnosticsReportAsync(redactLocalPaths: true);
            var logText = SupportBundle.LogExcerpt(ReadLogText());
            var settingsText = SupportBundle.SettingsJson(_settings);
            var manifestText = SupportBundle.ComposeManifest(version, DateTimeOffset.Now, includeScreenshot);

            await Task.Run(() =>
            {
                using (var stream = new FileStream(temporaryBundlePath, FileMode.CreateNew, FileAccess.Write))
                using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create))
                {
                    WriteBundleEntry(zip, SupportBundle.ManifestFile, manifestText);
                    WriteBundleEntry(zip, SupportBundle.DiagnosticsFile, diagnosticsText);
                    WriteBundleEntry(zip, SupportBundle.LogFile, logText);
                    WriteBundleEntry(zip, SupportBundle.SettingsFile, settingsText);
                    WriteBundleEntry(zip, SupportBundle.DownloadsFile, downloadsJson);
                    if (screenshot is { } png)
                    {
                        var entry = zip.CreateEntry(SupportBundle.ScreenshotFile);
                        using var entryStream = entry.Open();
                        entryStream.Write(png, 0, png.Length);
                    }
                }
                var archiveBytes = new FileInfo(temporaryBundlePath).Length;
                if (archiveBytes > SupportBundle.MaxArchiveBytes)
                    throw new InvalidDataException("The support bundle exceeds the 64 MB size limit.");
                File.Move(temporaryBundlePath, destinationPath, overwrite: true);
            });

            var fileCount = SupportBundle.Contents(includeScreenshot).Count;
            _log.Info($"Support bundle exported: {Path.GetFileName(destinationPath)} ({fileCount} files, screenshot {(includeScreenshot ? "included" : "not included")})");
            SetStatus(Strings.Get("status.support_bundle_saved"));
            Announcer.Polite(Strings.Get("ui.support_bundle_saved"));
        }
        catch (Exception ex)
        {
            _log.Error($"Support bundle export failed: {ex.Message}");
            System.Windows.MessageBox.Show(owner,
                Strings.Get("pr20.the_support_bundle_couldn_t_be_written_it_must_be_smaller_than_64"),
                Strings.Get("export_support_bundle_2"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryBundlePath))
                    File.Delete(temporaryBundlePath);
            }
            catch { /* best-effort cleanup; the target bundle is never a partial archive */ }
        }
    }

    private static void WriteBundleEntry(System.IO.Compression.ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(text);
    }

    /// <summary>
    /// Render THIS window's own visual tree to a PNG (S10 #95).
    /// RenderTargetBitmap draws the tree itself, not the screen, so
    /// other windows and the desktop cannot appear — and the caller
    /// shows the result for review before it enters any bundle.
    /// </summary>
    private byte[]? CaptureMainWindowPng()
    {
        try
        {
            var width = (int)Math.Ceiling(ActualWidth);
            var height = (int)Math.Ceiling(ActualHeight);
            if (width <= 0 || height <= 0)
                return null;
            if ((long)width * height > SupportBundle.MaxScreenshotPixels)
            {
                _log.Warn("Support screenshot declined because the window exceeds the 8-megapixel capture limit");
                return null;
            }
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(this);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            if (stream.Length > SupportBundle.MaxScreenshotBytes)
            {
                _log.Warn("Support screenshot declined because its PNG exceeds the 32 MB capture limit");
                return null;
            }
            return stream.ToArray();
        }
        catch (Exception ex)
        {
            _log.Warn($"Window screenshot capture failed: {ex.Message}");
            return null;
        }
    }

    private static void OpenExternal(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { /* no default browser configured etc. — nothing sensible to do */ }
    }

    // ───────────────────────── keyboard & full screen ─────────────────────────

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && FindBar.Visibility == Visibility.Visible)
        {
            CloseFindBar();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F8)
        {
            SetFocusMode(!_focusMode);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _focusMode)
        {
            SetFocusMode(false);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F11)
        {
            SetFullScreen(!_isFullScreen);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _isFullScreen)
        {
            SetFullScreen(false);
            e.Handled = true;
            return;
        }
        // S6 #52/#53: normalized key (Alt-held keys arrive as Key.System
        // with the real key in SystemKey) and the remappable actions.
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        // R1 #101: Ctrl+K opens the command palette. A fixed binding,
        // deliberately not in the remappable catalog — K is the
        // convention for this surface, and Core's conflict rules keep
        // every remappable gesture clear of it in the other direction.
        if (key == Key.K && modifiers == ModifierKeys.Control)
        {
            OpenPalette();
            e.Handled = true;
            return;
        }
        if (key == Key.T && modifiers == ModifierKeys.Control)
        {
            OnNewTab(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (key == Key.W && modifiers == ModifierKeys.Control)
        {
            CloseTab(_activeTab);
            e.Handled = true;
            return;
        }
        if (key == Key.Tab
            && (modifiers == ModifierKeys.Control
                || modifiers == (ModifierKeys.Control | ModifierKeys.Shift)))
        {
            SelectAdjacentTab(modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            e.Handled = true;
            return;
        }
        // "?" alone opens the shortcuts list too — but never while the
        // user is typing (in the page or in a shell text box).
        if (key == Key.OemQuestion && modifiers == ModifierKeys.Shift
            && !Browser.IsKeyboardFocusWithin
            && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
        {
            OnShortcuts(this, e);
            e.Handled = true;
            return;
        }
        // Remappable actions dispatch on their EFFECTIVE gesture before
        // the fixed bindings. Core guarantees an override can never
        // equal a fixed gesture, so this cannot shadow a built-in; and
        // every effective gesture carries Ctrl or Alt, so plain typing
        // in the find box can't trigger one.
        if (TryRemappedShortcut(key, modifiers))
        {
            e.Handled = true;
            return;
        }
        // R1 #105: go-to-profile chords (Ctrl+Shift+1..9), in-app
        // only. Checked AFTER the remappable actions on purpose: a
        // user who deliberately remapped an action onto a chord
        // gesture keeps their binding, and the chord steps aside.
        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift)
            && ProfileChords.TryIndex(
                new ShortcutGesture(ToGestureModifiers(modifiers), key.ToString()), out var chordIndex)
            && ProfileChords.ProfileIdAt(Profiles.Visible(_settings.Profiles), chordIndex) is { } chordProfileId)
        {
            if (chordProfileId != _settings.ActiveProfileId)
                SwitchToProfileFromMenu(chordProfileId);
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            switch (e.Key)
            {
                case Key.R: OnReload(this, e); e.Handled = true; break;
                case Key.F: ShowFindBar(); e.Handled = true; break;
                case Key.P: OnPrint(this, e); e.Handled = true; break;
                case Key.T when Keyboard.Modifiers.HasFlag(ModifierKeys.Shift):
                    OnRestoreClosedPage(this, e); e.Handled = true; break;
                case Key.OemQuestion: OnShortcuts(this, e); e.Handled = true; break;
                case Key.OemPlus or Key.Add: OnZoomIn(this, e); e.Handled = true; break;
                case Key.OemMinus or Key.Subtract: OnZoomOut(this, e); e.Handled = true; break;
                case Key.D0 or Key.NumPad0:
                    if (_webReady) Browser.ZoomFactor = 1.0;
                    e.Handled = true; break;
            }
        }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            if (e.Key == Key.Left) { OnBack(this, e); e.Handled = true; }
            if (e.Key == Key.Right) { OnForward(this, e); e.Handled = true; }
        }
        if (e.Key == Key.F5) { OnReload(this, e); e.Handled = true; }
    }

    private void SetFullScreen(bool on)
    {
        if (on == _isFullScreen) return;
        if (on)
        {
            _preFullScreenState = WindowState;
            _preFullScreenStyle = WindowStyle;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            Toolbar.Visibility = Visibility.Collapsed;
        }
        else
        {
            WindowStyle = _preFullScreenStyle;
            WindowState = _preFullScreenState;
            Toolbar.Visibility = _focusMode ? Visibility.Collapsed : Visibility.Visible;
        }
        _isFullScreen = on;
        // Full screen hides the rail with the rest of the chrome;
        // leaving it restores the rail when the layout wants one.
        ApplyRailChrome(ShellLayoutMetrics.For(_settings.ShellLayout, _settings.Density));
        // v2.1.0: the quick-attach strip hides and returns with
        // the rest of the chrome.
        UpdateQuickAttachStripVisibility();
    }

    // ───────────────────────── title bar ─────────────────────────
    // Since S5 the title bar follows the shell theme (dark OR light);
    // the DWM call itself lives in ThemeManager with the other theming.

    private void ApplyDarkTitleBar() => ThemeManager.ApplyTitleBar(this);
}
