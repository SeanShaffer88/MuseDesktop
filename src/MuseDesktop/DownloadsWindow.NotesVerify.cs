using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using MuseDesktop.Core;

namespace MuseDesktop;

public partial class DownloadsWindow : Window
{
    // ───────────────────────── R4: notes (#137) + verify (#136) ─────────────────────────

    /// <summary>Attach or edit the selected entry's note (R4 #137). The note persists with the history file, on this PC only.</summary>
    private async void OnEditNote(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row)
            return;
        var prompt = new TextPromptWindow(
            Strings.Get("dl.note_title"),
            Strings.Format("dl.note_body", row.Record.FileName),
            row.Record.Note ?? "",
            multiline: false,
            okText: Strings.Get("save_note"))
        { Owner = this };
        ShellTextScaling.Apply(prompt, _settings.ShellFontScale);
        if (prompt.ShowDialog() != true)
            return;
        try
        {
            if (await DownloadHistoryStore.SetNoteAsync(AppPaths.DownloadsHistoryPath, row.Record, prompt.Text, _historyCap))
                NoteText.Text = Strings.Format("note.note_saved_for", row.Record.FileName);
            else
                NoteText.Text = Strings.Get("ui.that_entry_is_no_longer_in_the_history");
        }
        catch (Exception ex)
        {
            _log.Warn($"Download note save failed: {ex.Message}");
            NoteText.Text = Strings.Get("ui.couldn_t_save_the_note");
        }
        Refresh();
    }

    /// <summary>
    /// Verify the selected file against a pasted SHA-256 (R4 #136). The
    /// hash runs off the UI thread; the verdict persists on the entry so
    /// the pass/fail state survives the window closing.
    /// </summary>
    private async void OnVerifyHash(object sender, RoutedEventArgs e)
    {
        if (_hashCancellation is { } activeHash)
        {
            activeHash.Cancel();
            NoteText.Text = Strings.Get("pr20.cancelling_sha_256_verification");
            return;
        }
        if (Selected is not { } row)
            return;
        if (!File.Exists(row.Record.FullPath))
        {
            NoteText.Text = Strings.Format("note.file_not_at_location", row.Record.FileName);
            return;
        }
        var prompt = new TextPromptWindow(
            Strings.Get("dl.verify_title"),
            Strings.Format("dl.verify_body", row.Record.FileName),
            "",
            multiline: false,
            okText: Strings.Get("dl.verify_ok"))
        { Owner = this };
        ShellTextScaling.Apply(prompt, _settings.ShellFontScale);
        if (prompt.ShowDialog() != true)
            return;
        if (!DownloadHash.TryNormalizeSha256(prompt.Text, out _))
        {
            NoteText.Text = Strings.Get("ui.that_doesn_t_look_like_a_sha_256_hash");
            return;
        }

        var path = row.Record.FullPath;
        var expected = prompt.Text;
        var tokenSource = new CancellationTokenSource();
        _hashCancellation = tokenSource;
        VerifyButton.Content = Strings.Get("pr20.cancel_verify");
        VerifyButton.IsEnabled = true;
        long totalBytes;
        try { totalBytes = new FileInfo(path).Length; }
        catch { totalBytes = 0; }
        long lastShown = 0;
        var hashFinished = false;
        var progress = new Progress<long>(bytesRead =>
        {
            if (hashFinished || !ReferenceEquals(_hashCancellation, tokenSource))
                return;
            if (bytesRead - lastShown < 1024 * 1024 && bytesRead < totalBytes)
                return;
            lastShown = bytesRead;
            NoteText.Text = Strings.Format("pr20.checking_sha_256_0_of_1_read_select_cancel_verify_to_stop", DownloadText.FormatBytes(bytesRead), DownloadText.FormatBytes(totalBytes));
        });
        try
        {
            var result = await DownloadHash.VerifyAsync(path, expected, progress, tokenSource.Token);
            hashFinished = true;
            if (result.Error is not null)
            {
                NoteText.Text = Strings.Format("note.couldnt_check_file", row.Record.FileName, result.Error);
            }
            else
            {
                try
                {
                    await DownloadHistoryStore.SetHashVerifiedAsync(AppPaths.DownloadsHistoryPath, row.Record, result.Matches, _historyCap);
                }
                catch (Exception ex)
                {
                    _log.Warn($"Hash verdict save failed: {ex.Message}");
                }
                _log.Info($"SHA-256 check: {row.Record.FileName} — {(result.Matches ? "match" : "MISMATCH")}");
                NoteText.Text = result.Matches
                    ? $"SHA-256 matches — \"{row.Record.FileName}\" is exactly the file that hash describes."
                    : $"SHA-256 does NOT match — \"{row.Record.FileName}\" is not the file that hash describes. Treat it with care.";
            }
            Refresh();
        }
        catch (OperationCanceledException)
        {
            NoteText.Text = Strings.Format("pr20.sha_256_verification_cancelled_for_0_no_verdict_was_saved", row.Record.FileName);
        }
        finally
        {
            hashFinished = true;
            if (ReferenceEquals(_hashCancellation, tokenSource))
                _hashCancellation = null;
            tokenSource.Dispose();
            VerifyButton.Content = Strings.Get("verify_sha_256");
            UpdateButtons();
        }
    }
}
