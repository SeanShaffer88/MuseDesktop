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
    // ── #98 drag & drop ──
    // Verified against the pinned SDK (1.0.4258.31): the windowed
    // WebView2 controller registers its own OLE drop target on its
    // child window and exposes NO drop events or settings to the host
    // (the SDK's only drag member is on the composition controller,
    // which this app doesn't use). Dropping a file on the Muse page
    // therefore already works end-to-end — the page's own upload UI
    // receives it — and nothing in the shell ever blocked it. What the
    // shell adds is guidance: while a file drag is over the app's own
    // chrome (the part WPF can see), the frame ring lights and the
    // status bar points at the page. The shell never reads, accepts,
    // or forwards dropped files.

    // (Media types fully qualified throughout: the WinForms global
    // usings make DragEventArgs/DataFormats ambiguous — the codebase's
    // standing pattern for this collision.)
    private void OnDragEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            SetDropHint(true);
    }

    private void OnDragOver(object sender, System.Windows.DragEventArgs e)
    {
        // Over the shell chrome a drop has nowhere honest to go (the
        // files belong to the page), so the cursor says no while the
        // hint points at the page. Over the page itself WebView2 owns
        // the cursor — WPF never sees that part of the drag.
        e.Effects = System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDragLeave(object sender, System.Windows.DragEventArgs e) => SetDropHint(false);

    private void OnDrop(object sender, System.Windows.DragEventArgs e)
    {
        SetDropHint(false);
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Handled = true;
            SetStatus(Strings.Get("status.files_attach_on_the_muse_page_drop_them"));
        }
    }

    private void SetDropHint(bool on)
    {
        if (_dropHintOn == on)
            return;
        _dropHintOn = on;
        RefreshWebFocusRing();
        if (on)
            SetStatus(Strings.Get("status.drop_on_the_muse_page_to_attach_the"));
        else if (_webReady && !_downloads.IsTransferring)
            SetStatus(Strings.Get("status.ready"));
    }
}
