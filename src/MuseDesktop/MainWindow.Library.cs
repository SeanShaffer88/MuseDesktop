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
    private void OnSaveToReadingList(object sender, RoutedEventArgs e) => SavePageToReadingList();
    private void OnReadingList(object sender, RoutedEventArgs e) => OpenReadingList();
}
