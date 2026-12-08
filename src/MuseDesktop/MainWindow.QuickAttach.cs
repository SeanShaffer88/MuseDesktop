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

/// <summary>Attachment discovery lifecycle, separate from the main window coordinator.</summary>
public partial class MainWindow
{
    private CancellationTokenSource? _quickAttachScan;
    private int _quickAttachGeneration;
    private bool _quickAttachDisposed;

    private void CancelQuickAttachRefresh()
    {
        _quickAttachDisposed = true;
        _quickAttachGeneration++;
        _quickAttachScan?.Cancel();
        _quickAttachScan?.Dispose();
        _quickAttachScan = null;
    }

    private async void RefreshQuickAttachStrip()
    {
        if (!_quickAttachSetupDone || _quickAttachDisposed) return;
        _quickAttachScan?.Cancel();
        _quickAttachScan?.Dispose();
        _quickAttachScan = new CancellationTokenSource();
        var token = _quickAttachScan.Token;
        var generation = ++_quickAttachGeneration;
        if (_isLocked || !_settings.QuickAttachStripEnabled)
        {
            QuickAttachChips.Children.Clear();
            _quickAttachHasContent = false;
            UpdateQuickAttachStripVisibility();
            return;
        }
        // Clipboard access stays on STA. Directory enumeration does not.
        var hasImage = ClipboardHasImage();
        var folders = RecentFiles.DefaultSourceFolders(_settings.QuickAttachIncludeScreenshots);
        var limit = _settings.QuickAttachMaxFiles;
        try
        {
            var files = await Task.Run(() => RecentFiles.Collect(folders, limit, token), token);
            await Dispatcher.InvokeAsync(() =>
            {
                if (_quickAttachDisposed || token.IsCancellationRequested || generation != _quickAttachGeneration ||
                    _isLocked || !_settings.QuickAttachStripEnabled) return;
                QuickAttachChips.Children.Clear();
                _quickAttachHasContent = hasImage || files.Count > 0;
                if (hasImage) QuickAttachChips.Children.Add(BuildPastedImageChip());
                foreach (var entry in files) QuickAttachChips.Children.Add(BuildFileChip(entry));
                UpdateQuickAttachStripVisibility();
            });
        }
        catch (OperationCanceledException) { /* Superseded scan or window closing. */ }
        catch (Exception ex)
        {
            // File names, paths and clipboard data never enter this log.
            _log.Warn($"Attachment discovery failed: {ex.GetType().Name}");
        }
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
}
