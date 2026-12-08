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
