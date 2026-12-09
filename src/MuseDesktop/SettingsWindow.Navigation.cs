using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MuseDesktop.Core;

namespace MuseDesktop;

public partial class SettingsWindow
{
    // ── R7E: the rail ──

    /// <summary>One rail entry: the Core page plus its title in the window's language (the glyph comes from the page).</summary>
    private sealed class SettingsNavItem
    {
        public SettingsNavItem(SettingsPageInfo page, string title)
        {
            Page = page;
            Title = title;
        }

        public SettingsPageInfo Page { get; }
        public string Title { get; }
        public string Glyph => Page.IconGlyph;
    }
    private SettingsPageInfo CurrentPage =>
        SettingsPages.PageForId(_currentPageId) ?? SettingsPages.Default;
    private bool SearchActive => !string.IsNullOrWhiteSpace(SettingsSearchText.Text);
    private void OnSettingsLoaded(object sender, RoutedEventArgs e)
    {
        // S5 #48 + R7E: reopen where Settings was left. The memory
        // still stores a SECTION id (deep links name sections too);
        // the window opens on the page carrying it and scrolls its
        // card into view within the page.
        var last = _working.SettingsLastSection;
        SelectPage(SettingsPages.PageForSection(last), userDriven: false);
        if (last is not null)
        {
            foreach (var (id, container, _) in _sections)
            {
                if (id == last)
                {
                    _currentSectionId = last;
                    Dispatcher.BeginInvoke(new Action(() => container.BringIntoView()));
                    break;
                }
            }
        }
    }
    private void OnNavSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingNav)
            return;
        if (NavList.SelectedItem is SettingsNavItem item)
            SelectPage(item.Page, userDriven: true);
    }
    /// <summary>
    /// Show one page (R7E): its title over the pane, its rail entry
    /// picked, its cards the only ones visible (an active search's
    /// filter still governs the cards — see RefreshSectionVisibility).
    /// A deliberate pick from the rail ends any search in progress:
    /// the box clears and the page shows whole — the topic the user
    /// just named is a clearer intent than the stale query. Search's
    /// own jump calls this with userDriven: false and keeps its
    /// filter. Switching pages never touches control state — every
    /// control lives in its card for the window's whole life, so the
    /// working copy notices nothing.
    /// </summary>
    private void SelectPage(SettingsPageInfo page, bool userDriven, bool scrollToTop = true)
    {
        if (userDriven && SearchActive)
            SettingsSearchText.Text = ""; // ApplySearch (blank) runs; visibility re-applies below
        _currentPageId = page.Id;
        PageTitleText.Text = Strings.Get(page.NavTitleKey);
        _syncingNav = true;
        NavList.SelectedItem = _navItems.FirstOrDefault(i => i.Page.Id == page.Id);
        _syncingNav = false;
        RefreshSectionVisibility();
        if (_currentSectionId is null || !page.SectionIds.Contains(_currentSectionId))
            _currentSectionId = page.SectionIds[0];
        if (scrollToTop)
            SettingsScroller.ScrollToTop();
        if (userDriven)
            Announcer.Polite(PageTitleText.Text);
    }
    /// <summary>
    /// The one place card visibility is decided (R7E): an active
    /// search shows exactly its matched sections' cards (the S5 #41
    /// filter, unchanged in spirit); otherwise the current page's
    /// cards — and only those. Row visibility inside the cards is
    /// decided in the same pass (ApplyRowVisibility).
    /// </summary>
    private void RefreshSectionVisibility()
    {
        if (SearchActive)
        {
            foreach (var (id, container, _) in _sections)
                container.Visibility = _matchIds.Contains(id)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
        }
        else
        {
            var page = CurrentPage;
            foreach (var (id, container, _) in _sections)
                container.Visibility = page.SectionIds.Contains(id)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
        }
        ApplyRowVisibility();
    }

    // ── row-level search (2026-12-09): rows hide inside their cards ──

    private readonly List<(string SectionId, string RowKey, System.Windows.FrameworkElement Row)> _searchRows = new();
    private List<SettingsRowEntry> _searchRowEntries = new();
    private bool _searchRowsBuilt;
    private IReadOnlySet<string> _visibleRowKeys = new HashSet<string>();
    private IReadOnlySet<string> _sectionSearchIds = new HashSet<string>();

    /// <summary>
    /// Build the row index once, from the live controls: one row per
    /// direct child of a section's panel (the header excluded), its
    /// text read from the controls themselves — labels, check and
    /// radio text, button text, notes, and tool tips, all in the
    /// window's language. The window is rebuilt per open and control
    /// text never changes while it lives, so one build serves the
    /// window's whole life.
    /// </summary>
    private void BuildSearchRows()
    {
        if (_searchRowsBuilt)
            return;
        _searchRowsBuilt = true;
        foreach (var (id, container, header) in _sections)
        {
            if (container.Child is not System.Windows.Controls.StackPanel panel)
                continue;
            var sectionText = header.Text ?? "";
            for (var i = 0; i < panel.Children.Count; i++)
            {
                if (panel.Children[i] is not System.Windows.FrameworkElement row)
                    continue;
                if (ReferenceEquals(row, header))
                    continue;
                var rowKey = $"{id}#{i}";
                _searchRows.Add((id, rowKey, row));
                var text = new StringBuilder();
                CollectRowText(row, text);
                _searchRowEntries.Add(new SettingsRowEntry(id, rowKey, sectionText, text.ToString()));
            }
        }
    }

    /// <summary>The visible words of one row: its own text and tool tip, and its children's, depth-first.</summary>
    private static void CollectRowText(System.Windows.DependencyObject node, StringBuilder text)
    {
        switch (node)
        {
            case System.Windows.Controls.TextBlock block:
                AppendRowText(text, block.Text);
                break;
            case System.Windows.Controls.ContentControl content when content.Content is string label:
                AppendRowText(text, label);
                break;
        }
        if (node is System.Windows.FrameworkElement element && element.ToolTip is string tip)
            AppendRowText(text, tip);
        foreach (var child in LogicalTreeChildren(node))
            CollectRowText(child, text);
    }

    private static void AppendRowText(StringBuilder text, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        if (text.Length > 0)
            text.Append(' ');
        text.Append(value);
    }

    private static IEnumerable<System.Windows.DependencyObject> LogicalTreeChildren(System.Windows.DependencyObject node)
    {
        foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(node))
        {
            if (child is System.Windows.DependencyObject dependencyChild)
                yield return dependencyChild;
        }
    }

    /// <summary>
    /// Apply the row half of an active search: inside a card the
    /// section-level search matched, every row stays; inside a card
    /// only a row matched, the non-matching rows hide. No search —
    /// or no row index yet — leaves every row as it was.
    /// </summary>
    private void ApplyRowVisibility()
    {
        if (!_searchRowsBuilt)
            return;
        var searching = SearchActive;
        foreach (var (sectionId, rowKey, row) in _searchRows)
        {
            row.Visibility = !searching
                             || _sectionSearchIds.Contains(sectionId)
                             || _visibleRowKeys.Contains(rowKey)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }
    private void OnSettingsScrolled(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
    {
        // The current section is the last visible one whose top has
        // reached the viewport top (within a small slack) — the same
        // "where am I" a reader would report.
        try
        {
            string? current = null;
            foreach (var (id, container, _) in _sections)
            {
                if (container.Visibility != Visibility.Visible)
                    continue;
                if (container.TranslatePoint(new System.Windows.Point(0, 0), SettingsScroller).Y <= 24)
                    current = id;
            }
            if (current is not null)
                _currentSectionId = current;
        }
        catch { /* layout not ready — the previous value stands */ }
    }
    // ── #41 search: section-level filter + highlight, rows too ──

    private void OnSearchTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        ApplySearch();
    private void ApplySearch()
    {
        var query = SettingsSearchText.Text;
        if (string.IsNullOrWhiteSpace(query))
        {
            // Back to page view: the current page's cards (R7E), the
            // highlights gone, the count line cleared, every row back.
            _matchIds = new HashSet<string>();
            _visibleRowKeys = new HashSet<string>();
            _sectionSearchIds = new HashSet<string>();
            foreach (var (_, _, header) in _sections)
                header.Background = null;
            SearchSummary.Text = "";
            RefreshSectionVisibility();
            return;
        }
        var matches = SettingsSearch.Search(query);
        _sectionSearchIds = new HashSet<string>(matches.Select(m => m.Id));
        // The row half: rows whose visible text matches keep their
        // section visible too — a setting the keyword list does not
        // name is still findable by its own label.
        BuildSearchRows();
        var rowResult = SettingsRowFilter.Filter(query, _searchRowEntries);
        _visibleRowKeys = rowResult.VisibleRowKeys;
        _matchIds = new HashSet<string>(_sectionSearchIds);
        _matchIds.UnionWith(rowResult.VisibleSectionIds);
        foreach (var (id, _, header) in _sections)
            header.Background = _matchIds.Contains(id) ? SearchHighlightBrush() : null;
        SearchSummary.Text = _matchIds.Count == 0
            ? Strings.Get("set.search_none")
            : Strings.Format("set.search_some", _matchIds.Count, _sections.Length);
        RefreshSectionVisibility();
        if (_matchIds.Count > 0)
        {
            // R1 #108: results are ranked — land on the BEST match.
            // R7E: its page takes the rail and the title, its card
            // scrolls into view; the matched cards stay the visible
            // set (RefreshSectionVisibility's search branch). A
            // row-only match has no rank: its first section in
            // layout order is the landing spot.
            var bestId = matches.Count > 0
                ? matches[0].Id
                : _sections.First(s => _matchIds.Contains(s.Id)).Id;
            var page = SettingsPages.PageForSection(bestId);
            if (page.Id != _currentPageId)
                SelectPage(page, userDriven: false, scrollToTop: false);
            _currentSectionId = bestId;
            var card = _sections.First(s => s.Id == bestId).Container;
            Dispatcher.BeginInvoke(new Action(() => card.BringIntoView()));
        }
    }
    /// <summary>A translucent wash of the current accent behind a matched section's header.</summary>
    private static System.Windows.Media.Brush SearchHighlightBrush()
    {
        if (System.Windows.Application.Current?.Resources["AccentBrush"] is System.Windows.Media.SolidColorBrush accent)
        {
            var color = accent.Color;
            color.A = 0x40;
            return new System.Windows.Media.SolidColorBrush(color);
        }
        return System.Windows.Media.Brushes.Transparent;
    }
}
