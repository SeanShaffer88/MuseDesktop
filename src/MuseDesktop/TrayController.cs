using System.Windows.Threading;
using MuseDesktop.Core;
using Forms = System.Windows.Forms;

namespace MuseDesktop;


/// <summary>
/// The tray icon and everything that hangs off it: the context menu
/// (v0.8.0/S4 #32 — complete enough to run the app hidden: window,
/// downloads, settings, profiles, status, exit), the balloons, the
/// composed icon (profile tint #37 + attention badge #31), single- vs
/// double-click restore (#36), and the suspend timer that puts the
/// WebView2 renderer to sleep after the window has been hidden for the
/// configured timeout (#34), skipping while downloads run or a
/// microphone session may be live (#35). The WebView2 operations
/// themselves stay with the window and arrive as delegates.
/// </summary>
public sealed partial class TrayController : IDisposable
{
    private readonly DiagnosticLog _log;
    private readonly Dispatcher _dispatcher;
    private readonly Action _showWindow;
    private readonly Action _reload;
    private readonly Action _exitApp;
    private readonly Func<bool> _suspendEnabled;
    private readonly Func<bool> _webReady;
    private readonly Func<bool> _downloadActive;
    private readonly Func<Task<bool>> _trySuspendAsync;
    private readonly Func<bool> _resume;
    private readonly Func<IReadOnlyList<AccountProfile>> _profiles;
    private readonly Func<string> _activeProfileId;
    private readonly Action<string> _switchProfile;
    private readonly Action _openDownloads;
    private readonly Action _openSettings;
    private readonly Action _openNewWindow;
    private readonly Action<string> _openDownloadFile;
    private readonly Func<IReadOnlyList<DownloadRecord>> _recentDownloads;
    private readonly Func<SuspendTimeout> _suspendTimeout;
    private readonly Func<bool> _microphoneGranted;
    private readonly Func<bool> _singleClickRestore;
    private readonly Func<NotificationSuppression> _notificationGate;
    // App lock (S7 #64): while locked the menu must not leak page
    // titles, unread counts, or download names, and its window actions
    // stay disabled (Open still routes — the window answers with the
    // lock screen). All three are optional: no lock delegates, no lock UI.
    private readonly Func<bool>? _isLocked;
    private readonly Func<bool>? _lockConfigured;
    private readonly Action? _lockNow;
    // Quick dictate (S11 #97): optional like the lock delegates.
    private readonly Action? _quickDictate;
    // Command palette (R1 #110): middle-click opens it compact.
    private readonly Action? _openPalette;
    // Workspaces (R2 #115): optional like the lock delegates — the
    // submenu lists the saved workspaces (glyph + name, #119) and
    // applies one through the main window's own apply path.
    private readonly Func<IReadOnlyList<Workspace>>? _workspaces;
    private readonly Func<string?>? _activeWorkspaceId;
    private readonly Action<string>? _applyWorkspace;
    // Profile groups (R3 #127): optional like the workspace delegates —
    // when supplied, the switch submenu gathers grouped profiles
    // under their group headings.
    private readonly Func<IReadOnlyList<ProfileGroup>>? _profileGroups;
    private readonly Action? _openActivityCenter;
    // Tray icon styles (R6 #155): optional like the groups delegates —
    // when supplied, the icon composition reads the user's style
    // choices live; absent means the long-standing Color + badge face.
    private readonly Func<TrayIconStyle>? _trayIconStyle;
    private readonly Func<TrayOverlayStyle>? _trayOverlayStyle;
    // Quick ask: optional like the dictate delegate — the item
    // exists only when wired, and its visibility follows the
    // feature switch (read live on every menu open).
    private readonly Action? _quickAsk;
    private readonly Func<bool>? _quickAskEnabled;

    private Forms.NotifyIcon? _icon;
    private Forms.ToolStripMenuItem? _openItem;
    private Forms.ToolStripMenuItem? _dictateItem;
    private Forms.ToolStripMenuItem? _quickAskItem;
    private Forms.ToolStripMenuItem? _newWindowItem;
    private Forms.ToolStripMenuItem? _reloadItem;
    private Forms.ToolStripMenuItem? _settingsItem;
    private Forms.ToolStripMenuItem? _lockItem;
    private Forms.ToolStripMenuItem? _switchItem;
    private Forms.ToolStripMenuItem? _workspacesItem;
    private Forms.ToolStripMenuItem? _downloadsItem;
    private Forms.ToolStripMenuItem? _statusItem;
    private bool _locked;
    private DispatcherTimer? _suspendTimer;
    private DispatcherTimer? _clickTimer;
    private bool _hidden;
    private bool _suspended;
    private bool _balloonShown;
    private bool _micBlockLogged;
    private bool _waitingForActivity;

    // Icon composition (S4 #31/#37): the extracted app icon plus the
    // Core-planned overlays, painted by TrayIconRenderer.
    private System.Drawing.Icon? _baseIcon;
    private System.Drawing.Icon? _composedIcon;
    private string _baseText = "MuseDesktop";
    private string? _profileColorHex;
    private string? _timerText;
    private AttentionSignal _attention = AttentionSignal.None;

    public TrayController(
        DiagnosticLog log,
        Dispatcher dispatcher,
        Action showWindow,
        Action reload,
        Action exitApp,
        Func<bool> suspendEnabled,
        Func<bool> webReady,
        Func<bool> downloadActive,
        Func<Task<bool>> trySuspendAsync,
        Func<bool> resume,
        Func<IReadOnlyList<AccountProfile>> profiles,
        Func<string> activeProfileId,
        Action<string> switchProfile,
        Action openDownloads,
        Action openSettings,
        Action openNewWindow,
        Action<string> openDownloadFile,
        Func<IReadOnlyList<DownloadRecord>> recentDownloads,
        Func<SuspendTimeout> suspendTimeout,
        Func<bool> microphoneGranted,
        Func<bool> singleClickRestore,
        Func<NotificationSuppression> notificationGate,
        Func<bool>? isLocked = null,
        Func<bool>? lockConfigured = null,
        Action? lockNow = null,
        Action? quickDictate = null,
        Action? openPalette = null,
        Func<IReadOnlyList<Workspace>>? workspaces = null,
        Func<string?>? activeWorkspaceId = null,
        Action<string>? applyWorkspace = null,
        Func<IReadOnlyList<ProfileGroup>>? profileGroups = null,
        Func<TrayIconStyle>? trayIconStyle = null,
        Func<TrayOverlayStyle>? trayOverlayStyle = null,
        Action? openActivityCenter = null,
        Action? quickAsk = null,
        Func<bool>? quickAskEnabled = null)
    {
        _log = log;
        _dispatcher = dispatcher;
        _showWindow = showWindow;
        _reload = reload;
        _exitApp = exitApp;
        _suspendEnabled = suspendEnabled;
        _webReady = webReady;
        _downloadActive = downloadActive;
        _trySuspendAsync = trySuspendAsync;
        _resume = resume;
        _profiles = profiles;
        _activeProfileId = activeProfileId;
        _switchProfile = switchProfile;
        _openDownloads = openDownloads;
        _openSettings = openSettings;
        _openNewWindow = openNewWindow;
        _openDownloadFile = openDownloadFile;
        _recentDownloads = recentDownloads;
        _suspendTimeout = suspendTimeout;
        _microphoneGranted = microphoneGranted;
        _singleClickRestore = singleClickRestore;
        _notificationGate = notificationGate;
        _isLocked = isLocked;
        _lockConfigured = lockConfigured;
        _lockNow = lockNow;
        _quickDictate = quickDictate;
        _openPalette = openPalette;
        _workspaces = workspaces;
        _activeWorkspaceId = activeWorkspaceId;
        _applyWorkspace = applyWorkspace;
        _profileGroups = profileGroups;
        _openActivityCenter = openActivityCenter;
        _trayIconStyle = trayIconStyle;
        _trayOverlayStyle = trayOverlayStyle;
        _quickAsk = quickAsk;
        _quickAskEnabled = quickAskEnabled;
    }

    public bool IsSuspended => _suspended;

    /// <summary>Create the icon. Failure is logged, never fatal — the window must still start.</summary>
    public void Build()
    {
        try
        {
            _baseIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? "")
                       ?? System.Drawing.SystemIcons.Application;
            _icon = new Forms.NotifyIcon
            {
                Text = _baseText,
                Visible = true,
                Icon = _baseIcon,
            };
            var menu = new Forms.ContextMenuStrip();
            _openItem = new Forms.ToolStripMenuItem(Strings.Get("tray.open_claude"));
            _openItem.Click += (_, _) => _dispatcher.Invoke(_showWindow);
            menu.Items.Add(_openItem);
            // Quick dictate (S11 #97): one click to a window whose
            // page has focus, ready for Muse's voice button. Gated
            // while locked like the other content actions (its
            // handler answers with the lock screen too, belt and
            // braces — a voice session is content).
            if (_quickDictate is not null)
            {
                _dictateItem = new Forms.ToolStripMenuItem(Strings.Get("tray.quick_dictate"));
                _dictateItem.Click += (_, _) => _dispatcher.Invoke(_quickDictate);
                menu.Items.Add(_dictateItem);
            }
            // Quick ask: one click to the corner card. Gated while
            // locked like dictate (its handler answers with the lock
            // screen too), and hidden entirely while the feature
            // switch is off (refreshed on every open).
            if (_quickAsk is not null)
            {
                _quickAskItem = new Forms.ToolStripMenuItem(Strings.Get("tray.quick_ask"));
                _quickAskItem.Click += (_, _) => _dispatcher.Invoke(_quickAsk);
                menu.Items.Add(_quickAskItem);
            }
            _newWindowItem = new Forms.ToolStripMenuItem(Strings.Get("tray.new_window"));
            _newWindowItem.Click += (_, _) => _dispatcher.Invoke(_openNewWindow);
            menu.Items.Add(_newWindowItem);
            _reloadItem = new Forms.ToolStripMenuItem(Strings.Get("tray.reload"));
            _reloadItem.Click += (_, _) => _dispatcher.Invoke(_reload);
            menu.Items.Add(_reloadItem);
            menu.Items.Add(new Forms.ToolStripSeparator());
            // Downloads (S4 #32): the window action plus the newest
            // completed files, rebuilt on every open.
            _downloadsItem = new Forms.ToolStripMenuItem(Strings.Get("tray.downloads"));
            menu.Items.Add(_downloadsItem);
            if (_openActivityCenter is not null)
            {
                var activityItem = new Forms.ToolStripMenuItem("Recent activity");
                activityItem.Click += (_, _) => _dispatcher.Invoke(_openActivityCenter);
                menu.Items.Add(activityItem);
            }
            _settingsItem = new Forms.ToolStripMenuItem(Strings.Get("tray.settings"));
            _settingsItem.Click += (_, _) => _dispatcher.Invoke(_openSettings);
            menu.Items.Add(_settingsItem);
            // App lock (S7 #64): visible only while a lock is set and
            // the app isn't already locked (refreshed on every open).
            if (_lockNow is not null)
            {
                _lockItem = new Forms.ToolStripMenuItem(Strings.Get("tray.lock_now"));
                _lockItem.Click += (_, _) => _dispatcher.Invoke(_lockNow);
                menu.Items.Add(_lockItem);
            }
            // Switch profile (S3 #25): rebuilt on every open so it always
            // reflects the current list/active profile.
            _switchItem = new Forms.ToolStripMenuItem(Strings.Get("tray.switch_profile"));
            menu.Items.Add(_switchItem);
            // Workspaces (R2 #115): same rebuild-on-open pattern; the
            // item exists only when the window wired the delegates.
            if (_workspaces is not null && _applyWorkspace is not null)
            {
                _workspacesItem = new Forms.ToolStripMenuItem(Strings.Get("tray.workspaces"));
                menu.Items.Add(_workspacesItem);
            }
            // Suspend status (S4 #32): informational, refreshed on open.
            _statusItem = new Forms.ToolStripMenuItem { Enabled = false };
            menu.Items.Add(_statusItem);
            menu.Opening += (_, _) =>
            {
                RebuildDownloadsMenu();
                RebuildSwitchMenu();
                RebuildWorkspacesMenu();
                RefreshLockState();
                RefreshStatusItem();
            };
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(Strings.Get("tray.exit"), null, (_, _) => _dispatcher.Invoke(_exitApp));
            _icon.ContextMenuStrip = menu;
            _icon.MouseClick += (_, e) =>
            {
                if (e.Button == Forms.MouseButtons.Left)
                    OnIconLeftClick();
                // R1 #110: middle-click opens the command palette in
                // its compact form. The main window's handler owns
                // the lock gate — while locked it answers with the
                // lock screen, like every other tray surface.
                else if (e.Button == Forms.MouseButtons.Middle && _openPalette is not null)
                    _dispatcher.Invoke(_openPalette);
            };
            _icon.DoubleClick += (_, _) =>
            {
                // A double-click always opens — and cancels any pending
                // single-click restore so the window doesn't open twice.
                _clickTimer?.Stop();
                _dispatcher.Invoke(_showWindow);
            };
        }
        catch (Exception ex)
        {
            _log.Warn($"Tray creation failed: {ex.Message}");
            _icon = null;
        }
    }

    /// <summary>
    /// Single-click restore (S4 #36): when the setting is on, a left
    /// click schedules the restore just past the double-click window —
    /// if a second click turns it into a double-click, that handler
    /// cancels the timer and opens immediately. When the setting is
    /// off, clicks do nothing (the double-click handler owns restore),
    /// which is the behavior the app has always had.
    /// </summary>
    private void OnIconLeftClick()
    {
        if (!_singleClickRestore())
            return;
        _clickTimer?.Stop();
        _clickTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Forms.SystemInformation.DoubleClickTime + 80),
        };
        _clickTimer.Tick += (_, _) =>
        {
            _clickTimer?.Stop();
            _dispatcher.Invoke(_showWindow);
        };
        _clickTimer.Start();
    }

    public void Dispose()
    {
        _waitingForActivity = false;
        _suspendTimer?.Stop();
        _clickTimer?.Stop();
        _icon?.Dispose();
        _icon = null;
        _composedIcon?.Dispose();
        _composedIcon = null;
        _baseIcon?.Dispose();
        _baseIcon = null;
    }
}
