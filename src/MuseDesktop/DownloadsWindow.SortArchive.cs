using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using MuseDesktop.Core;

namespace MuseDesktop;

public partial class DownloadsWindow : Window
{
    // ───────────────────────── R4: sort / archive / undo (#131, #138) ─────────────────────────

    /// <summary>
    /// Apply a move plan to disk, journal it for undo, and point the
    /// history at the new locations. Returns the moves that actually
    /// happened. File names only in the log — moves are local facts, but
    /// the discipline costs nothing here.
    /// </summary>
    private List<DownloadMove> ApplyMoves(IReadOnlyList<DownloadMove> moves, bool journal = true)
    {
        var execution = DownloadMoveTransaction.Apply(moves, File.Exists, (source, destination) =>
        {
            var dir = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.Move(source, destination);
        });
        var applied = execution.Applied.ToList();
        if (execution.FailedMove is { } failedMove && execution.Failure is { } failure)
        {
            _log.Warn($"Download move failed ({failedMove.RuleName}): {Path.GetFileName(failedMove.SourcePath)} — {failure.Message}");
            foreach (var rollback in execution.RollbackFailures)
                _log.Error($"Download move rollback failed ({rollback.Move.RuleName}): {Path.GetFileName(rollback.Move.DestinationPath)} — {rollback.Error.Message}");
        }

        if (applied.Count == 0)
            return applied;

        if (journal)
        {
            try
            {
                DownloadSortJournalStore.Append(AppPaths.DownloadSortJournalPath, new DownloadSortBatch
                {
                    AppliedUtc = DateTimeOffset.UtcNow,
                    Moves = applied.ToList(),
                });
            }
            catch (Exception ex)
            {
                _log.Warn($"Download sort journal save failed; attempting to roll back moved files: {ex.Message}");
                RollBackMoves(applied);
                if (applied.Count == 0)
                    return applied;

                // If some files could not be restored, make one more attempt
                // to record only those still moved, so Undo can recover them.
                try
                {
                    DownloadSortJournalStore.Append(AppPaths.DownloadSortJournalPath, new DownloadSortBatch
                    {
                        AppliedUtc = DateTimeOffset.UtcNow,
                        Moves = applied.ToList(),
                    });
                }
                catch (Exception retryException)
                {
                    _log.Error($"Could not journal files that remain moved after rollback failed: {retryException.Message}");
                }
            }
        }

        try
        {
            var map = applied.ToDictionary(m => m.SourcePath, m => m.DestinationPath);
            DownloadHistoryStore.RewritePaths(AppPaths.DownloadsHistoryPath, map, _historyCap);
        }
        catch (Exception ex)
        {
            _log.Warn($"Download history path update failed: {ex.Message}");
        }
        return applied;
    }

    /// <summary>Best-effort reverse of moves, retaining only files still at their new locations.</summary>
    private void RollBackMoves(List<DownloadMove> applied)
    {
        for (var i = applied.Count - 1; i >= 0; i--)
        {
            var move = applied[i];
            try
            {
                if (!File.Exists(move.DestinationPath))
                {
                    applied.RemoveAt(i);
                    continue;
                }
                if (File.Exists(move.SourcePath))
                    throw new IOException("The original path is now occupied; refusing to overwrite it during rollback.");
                File.Move(move.DestinationPath, move.SourcePath);
                applied.RemoveAt(i);
            }
            catch (Exception ex)
            {
                _log.Error($"Download move rollback failed ({move.RuleName}): {Path.GetFileName(move.DestinationPath)} — {ex.Message}");
            }
        }
    }

    /// <summary>The preview text for a move plan: one line per move, capped, so the confirm dialog stays readable.</summary>
    private static string PreviewText(IReadOnlyList<DownloadMove> moves)
    {
        var lines = moves.Take(12).Select(m => Strings.Format("dl.sort_line", Path.GetFileName(m.SourcePath), m.DestinationPath));
        var text = string.Join("\n", lines);
        if (moves.Count > 12)
            text += "\n" + Strings.Format("dl.sort_more", moves.Count - 12);
        return text;
    }

    /// <summary>Sort finished downloads into subfolders (R4 #131): plan per downloads folder, preview, then move.</summary>
    private void OnSortDownloads(object sender, RoutedEventArgs e)
    {
        var completed = _allRecords.Where(r => r.State == DownloadRecordState.Completed).ToList();
        var moves = new List<DownloadMove>();
        foreach (var group in completed.GroupBy(
                     r => Path.GetDirectoryName(r.FullPath) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            if (group.Key.Length == 0)
                continue;
            var archive = _settings.DownloadArchiveAfterDays > 0
                ? new DownloadArchiveOptions(
                    _settings.DownloadArchiveFolder ?? Path.Combine(group.Key, "Archive"),
                    _settings.DownloadArchiveAfterDays)
                : null;
            moves.AddRange(DownloadSortPlanner.Plan(
                group, group.Key, _settings.DownloadSortRules, _settings.DownloadSortUseCategories,
                File.Exists, archive, DateTimeOffset.Now));
        }
        if (moves.Count == 0)
        {
            NoteText.Text = Strings.Get("ui.nothing_to_sort_every_finished_download");
            return;
        }
        var invoker = FocusReturn.Capture();
        var confirm = System.Windows.MessageBox.Show(this,
            Strings.Format("msg.sort_downloads_body", moves.Count, PreviewText(moves)),
            Strings.Get("msg.sort_downloads"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            FocusReturn.Restore(invoker);
            return;
        }
        var applied = ApplyMoves(moves);
        NoteText.Text = applied.Count == moves.Count
            ? Strings.Format("note.sorted_all", applied.Count)
            : Strings.Format("note.sorted_some", applied.Count, moves.Count);
        Refresh();
    }

    /// <summary>Archive finished downloads into dated folders (R4 #138): same preview + journal discipline as Sort.</summary>
    private void OnArchiveDownloads(object sender, RoutedEventArgs e)
    {
        var completed = _allRecords.Where(r => r.State == DownloadRecordState.Completed).ToList();
        var moves = new List<DownloadMove>();
        foreach (var group in completed.GroupBy(
                     r => Path.GetDirectoryName(r.FullPath) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            if (group.Key.Length == 0)
                continue;
            var root = _settings.DownloadArchiveFolder ?? Path.Combine(group.Key, "Archive");
            moves.AddRange(DownloadSortPlanner.PlanArchive(group, root, File.Exists));
        }
        if (moves.Count == 0)
        {
            NoteText.Text = Strings.Get("ui.nothing_to_archive_every_finished");
            return;
        }
        var invoker = FocusReturn.Capture();
        var confirm = System.Windows.MessageBox.Show(this,
            Strings.Format("msg.archive_downloads_body", moves.Count, PreviewText(moves)),
            Strings.Get("msg.archive_downloads"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            FocusReturn.Restore(invoker);
            return;
        }
        var applied = ApplyMoves(moves);
        NoteText.Text = Strings.Format("note.archived_some", applied.Count, moves.Count);
        Refresh();
    }

    /// <summary>Undo the newest sort/archive batch (R4 #131): reverse its moves, then consume the batch.</summary>
    private void OnUndoSort(object sender, RoutedEventArgs e)
    {
        var journalPath = AppPaths.DownloadSortJournalPath;
        var batch = DownloadSortJournalStore.LastBatch(journalPath);
        if (batch is null)
        {
            NoteText.Text = Strings.Get("ui.nothing_to_undo");
            Refresh();
            return;
        }
        var undo = DownloadSortPlanner.PlanUndo(batch, File.Exists);
        if (undo.Count == 0)
        {
            DownloadSortJournalStore.RemoveLast(journalPath);
            NoteText.Text = Strings.Get("ui.those_files_aren_t_where_the_sort_left");
            Refresh();
            return;
        }
        var invoker = FocusReturn.Capture();
        var confirm = System.Windows.MessageBox.Show(this,
            Strings.Format("msg.undo_sort_body", undo.Count, PreviewText(undo)),
            Strings.Get("msg.undo_sort"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            FocusReturn.Restore(invoker);
            return;
        }
        var applied = ApplyMoves(undo, journal: false);
        if (applied.Count == undo.Count)
            DownloadSortJournalStore.RemoveLast(journalPath);
        NoteText.Text = applied.Count == undo.Count
            ? $"Put {applied.Count} of {undo.Count} file(s) back."
            : $"Put {applied.Count} of {undo.Count} file(s) back; the undo entry was kept so you can retry the remaining move(s).";
        Refresh();
    }
}
