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
    private void OnExportConversationMarkdown(object sender, RoutedEventArgs e) =>
        _ = ExportConversationAsync(pdf: false);

    private void OnExportConversationPdf(object sender, RoutedEventArgs e) =>
        _ = ExportConversationAsync(pdf: true);

    /// <summary>
    /// Export the current conversation (R5B #203). Markdown: the
    /// page's own messages (read by the bridge's extractor, shaped by
    /// Core) written to the file the user picks. PDF: the pinned
    /// SDK's PrintToPdfAsync over the conversation page as it appears
    /// — the same engine as Save as PDF, offered under the export
    /// name with the conversation's own file name.
    /// </summary>
    private async Task ExportConversationAsync(bool pdf)
    {
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        if (pdf)
        {
            var pdfDialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = Strings.Get("dlg.filter_pdf"),
                FileName = ConversationExport.SuggestFileName(_pageTitle, DateTimeOffset.Now, ".pdf"),
                Title = Strings.Get("ui.export_conversation_as_pdf"),
            };
            var pdfInvoker = FocusReturn.Capture();
            var pdfChosen = pdfDialog.ShowDialog(this) == true;
            FocusReturn.Restore(pdfInvoker);
            if (!pdfChosen) return;
            try
            {
                var printSettings = Browser.CoreWebView2.Environment.CreatePrintSettings();
                var ok = await Browser.CoreWebView2.PrintToPdfAsync(pdfDialog.FileName, printSettings);
                SetStatus(ok
                    ? Strings.Format("status.exported_conversation_to", Path.GetFileName(pdfDialog.FileName))
                    : Strings.Get("status.exporting_the_pdf_failed"));
                if (!ok) _log.Warn("Conversation PDF export: PrintToPdfAsync reported failure");
            }
            catch (Exception ex)
            {
                _log.Warn($"Conversation PDF export failed: {ex.Message}");
                SetStatus(Strings.Get("status.exporting_the_pdf_failed"));
            }
            return;
        }

        string? extractionJson = null;
        try
        {
            var raw = await Browser.CoreWebView2.ExecuteScriptAsync(PageScripts.ExtractConversation);
            if (raw is not null && raw != "null")
                extractionJson = JsonSerializer.Deserialize<string>(raw);
        }
        catch (Exception ex) { _log.Warn($"Conversation extraction failed: {ex.Message}"); }
        var messages = ConversationExport.TryParseExtraction(extractionJson);
        if (messages is null || messages.Count == 0)
        {
            SetStatus(Strings.Get("status.couldn_t_read_this_conversation_from"));
            return;
        }
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = Strings.Get("dlg.filter_md"),
            FileName = ConversationExport.SuggestFileName(_pageTitle, DateTimeOffset.Now, ".md"),
            Title = Strings.Get("ui.export_conversation_as_markdown"),
        };
        var invoker = FocusReturn.Capture();
        var chosen = dialog.ShowDialog(this) == true;
        FocusReturn.Restore(invoker);
        if (!chosen) return;
        try
        {
            File.WriteAllText(dialog.FileName,
                ConversationExport.RenderMarkdown(_pageTitle, DateTimeOffset.Now, messages));
            SetStatus(Strings.Format("status.exported_messages_to", messages.Count, Path.GetFileName(dialog.FileName)));
        }
        catch (Exception ex)
        {
            _log.Warn($"Conversation export failed: {ex.Message}");
            SetStatus(Strings.Get("status.exporting_the_conversation_failed"));
        }
    }

    /// <summary>Insert a snippet into the composer (R5B #206): the text lands in the message box for the user to edit — inserting is all this does; sending stays the user's act. A snippet with {{blanks}} (v2.1.0) asks for them first; cancelling the dialog inserts nothing.</summary>
    private async void InsertSnippetIntoComposer(PromptSnippet snippet)
    {
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        var body = snippet.Body;
        if (SnippetTemplate.HasFields(body))
        {
            var dialog = new SnippetTemplateWindow(snippet.Name, SnippetTemplate.Fields(body)) { Owner = this };
            dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
            ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
            if (dialog.ShowDialog() != true
                || !SnippetTemplate.TryFill(body, dialog.Values, out body, out _))
            {
                SetStatus(Strings.Format("status.snippet_blanks_not_filled", snippet.Name));
                return;
            }
        }
        var inserted = false;
        try
        {
            inserted = await Browser.CoreWebView2.ExecuteScriptAsync(
                PageScripts.InsertSnippet(body)) == "true";
        }
        catch (Exception ex) { _log.Warn($"Snippet insert failed: {ex.Message}"); }
        SetStatus(inserted
            ? Strings.Format("status.inserted_snippet", snippet.Name)
            : Strings.Get("status.couldnt_find_message_box"));
    }

    /// <summary>The ⋯ menu's snippet submenu (R5B #206): one item per snippet in the active profile's library, rebuilt wherever the store may have changed (startup, Settings OK).</summary>
    private void RebuildSnippetsMenu()
    {
        SnippetsItem.Items.Clear();
        IReadOnlyList<PromptSnippet> snippets;
        try { snippets = PromptSnippetStore.Load(AppPaths.SnippetsPath).EntriesFor(_settings.ActiveProfileId); }
        catch { snippets = Array.Empty<PromptSnippet>(); }
        if (snippets.Count == 0)
        {
            SnippetsItem.Items.Add(new MenuItem
            {
                Header = Strings.Get("ui.no_snippets_yet_add_them_in_settings"),
                IsEnabled = false,
            });
            return;
        }
        foreach (var snippet in snippets)
        {
            var captured = snippet;
            var item = new MenuItem { Header = captured.Name };
            item.Click += (_, _) => InsertSnippetIntoComposer(captured);
            SnippetsItem.Items.Add(item);
        }
    }
}
