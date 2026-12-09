using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using MuseDesktop.Core;

namespace MuseDesktop;

public partial class DownloadsWindow : Window
{
    // ───────────────────────── R4: batch link capture (#134) ─────────────────────────

    /// <summary>
    /// Paste-a-list batch capture (R4 #134): parse + validate in Core,
    /// show exactly what will download (and what was dropped), then hand
    /// the URLs to the main window, which starts them under the
    /// in-flight cap.
    /// </summary>
    private async void OnAddLinks(object sender, RoutedEventArgs e)
    {
        if (_startBatchAsync is null)
            return;
        var prompt = new TextPromptWindow(
            Strings.Get("dl.batch_title"),
            Strings.Get("dl.batch_body"),
            "",
            multiline: true,
            okText: Strings.Get("dl.batch_ok"))
        { Owner = this };
        ShellTextScaling.Apply(prompt, _settings.ShellFontScale);
        if (prompt.ShowDialog() != true)
            return;
        var parsed = BatchLinkParser.Parse(prompt.Text);
        if (parsed.Links.Count == 0)
        {
            NoteText.Text = parsed.Rejected.Count > 0
                ? Strings.Format("dl.batch_none_usable", parsed.Rejected.Count)
                : Strings.Get("dl.batch_empty");
            return;
        }
        var names = string.Join("\n", parsed.Links.Take(10).Select(l => Strings.Format("msg.batch_link_line", l.FileName)));
        if (parsed.Links.Count > 10)
            names += Strings.Format("msg.batch_more_links", parsed.Links.Count - 10);
        var rejected = parsed.Rejected.Count > 0
            ? Strings.Format("msg.batch_rejected_lines", parsed.Rejected.Count, BatchLinkParser.MaxLinks)
            : "";
        var invoker = FocusReturn.Capture();
        var confirm = System.Windows.MessageBox.Show(this,
            Strings.Format("msg.download_links_body", parsed.Links.Count,
                DownloadConcurrency.MaxConcurrentDownloads, names + rejected),
            Strings.Get("msg.download_links"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            FocusReturn.Restore(invoker);
            return;
        }
        try
        {
            await _startBatchAsync(parsed.Links);
            NoteText.Text = Strings.Format("note.batch_started", parsed.Links.Count);
        }
        catch (Exception ex)
        {
            _log.Warn($"Batch download start failed: {ex.Message}");
            NoteText.Text = Strings.Get("ui.couldn_t_start_the_batch_see_the_log");
        }
        RefreshActive();
    }
}
