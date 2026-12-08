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
}
