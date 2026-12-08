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
}
