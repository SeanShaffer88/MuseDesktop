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
}
