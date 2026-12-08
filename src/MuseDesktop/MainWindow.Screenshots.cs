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
}
