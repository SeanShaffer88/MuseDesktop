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
}
