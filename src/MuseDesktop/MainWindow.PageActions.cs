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
    // #2 Print / Save as PDF.
    private void OnPrint(object sender, RoutedEventArgs e)
    {
        if (!_webReady) return;
        try { Browser.CoreWebView2.ShowPrintUI(); }
        catch (Exception ex) { _log.Warn($"Print failed: {ex.Message}"); SetStatus(Strings.Get("status.printing_isn_t_available_right_now")); }
    }

    private async void OnSaveAsPdf(object sender, RoutedEventArgs e)
    {
        if (!_webReady) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = Strings.Get("dlg.filter_pdf"),
            FileName = "muse-page.pdf",
            Title = Strings.Get("ui.save_page_as_pdf"),
        };
        // S6 #56: even a common dialog returns focus to the invoker.
        var invoker = FocusReturn.Capture();
        var chosen = dialog.ShowDialog(this) == true;
        FocusReturn.Restore(invoker);
        if (!chosen) return;
        try
        {
            var printSettings = Browser.CoreWebView2.Environment.CreatePrintSettings();
            var ok = await Browser.CoreWebView2.PrintToPdfAsync(dialog.FileName, printSettings);
            SetStatus(ok ? Strings.Format("status.saved_pdf_to", Path.GetFileName(dialog.FileName)) : Strings.Get("status.saving_the_pdf_failed"));
            if (!ok) _log.Warn("PrintToPdfAsync reported failure");
        }
        catch (Exception ex)
        {
            _log.Warn($"Save as PDF failed: {ex.Message}");
            SetStatus(Strings.Get("status.saving_the_pdf_failed"));
        }
    }

    // #4 Copy page address (Open in browser already exists as OnOpenInBrowser).
    private void OnCopyPageAddress(object sender, RoutedEventArgs e)
    {
        var src = Browser.Source?.ToString();
        if (string.IsNullOrEmpty(src)) return;
        try { System.Windows.Clipboard.SetText(src); SetStatus(Strings.Get("status.page_address_copied")); }
        catch { SetStatus(Strings.Get("status.couldn_t_copy_the_page_address")); }
    }

    // #7 Open in new window — a secondary window on the SAME environment.
    private void OnOpenInNewWindow(object sender, RoutedEventArgs e)
    {
        if (!_webReady) return;
        var src = Browser.Source?.ToString();
        if (string.IsNullOrEmpty(src)
            || UrlPolicy.ClassifyNavigation(src) != LinkDisposition.InApp)
        {
            SetStatus(Strings.Get("status.there_s_no_in_app_page_to_open_in_a_new"));
            return;
        }
        try
        {
            var window = new SecondaryWindow(Browser.CoreWebView2.Environment, _log, src, _settings.ActiveProfileId) { Owner = this };
            TrackSecondaryWindow(window);
            window.Show();
        }
        catch (Exception ex)
        {
            _log.Warn($"Open in new window failed: {ex.Message}");
            SetStatus(Strings.Get("status.couldn_t_open_a_second_window"));
        }
    }

    /// <summary>
    /// Register a secondary window for the palette/switcher (R1
    /// #102/#103): it gets a stable id for this session, its
    /// activations feed the MRU list, its Ctrl+K asks for the palette
    /// owned by itself, and closing it unregisters it everywhere.
    /// </summary>
    private void TrackSecondaryWindow(SecondaryWindow window)
    {
        var id = $"secondary-{++_secondarySeq}";
        _trackedWindows[window] = id;
        window.PaletteRequested = () => OpenPalette(window);
        window.Activated += (_, _) => _windowMru.Touch(id);
        window.Closed += (_, _) =>
        {
            _trackedWindows.Remove(window);
            _windowMru.Remove(id);
            // R2 #117/#118: the journal follows the arrangement.
            UpdateSessionJournal();
        };
        _windowMru.Touch(id);
        UpdateSessionJournal();
    }
}
