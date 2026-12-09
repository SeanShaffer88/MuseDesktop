using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using MuseDesktop.Core;

namespace MuseDesktop;

public partial class DownloadsWindow : Window
{
    // ───────────────────────── history ─────────────────────────

    private void Refresh()
    {
        _allRecords = DownloadHistoryStore.Load(AppPaths.DownloadsHistoryPath, _historyCap);
        try { _hasUndoBatch = DownloadSortJournalStore.LastBatch(AppPaths.DownloadSortJournalPath) is not null; }
        catch { _hasUndoBatch = false; }
        ApplyHistoryQuery();
        UpdateButtons();
    }

    /// <summary>
    /// Reload history after a completion/failure event, but only rebind
    /// when something actually changed so a notification cannot steal the
    /// user's selection unnecessarily.
    /// </summary>
    private void RefreshHistoryOnly()
    {
        var loaded = DownloadHistoryStore.Load(AppPaths.DownloadsHistoryPath, _historyCap);
        var changed = loaded.Count != _allRecords.Count || loaded.Zip(_allRecords).Any(pair =>
            pair.First.FullPath != pair.Second.FullPath
            || pair.First.CompletedUtc != pair.Second.CompletedUtc
            || pair.First.State != pair.Second.State
            || pair.First.Note != pair.Second.Note
            || pair.First.HashVerified != pair.Second.HashVerified);
        if (!changed)
            return;
        _allRecords = loaded;
        ApplyHistoryQuery();
        UpdateButtons();
    }

    private void ApplyHistoryQuery()
    {
        // ComboBox IsSelected in XAML can fire SelectionChanged while
        // InitializeComponent is still creating the other controls.
        if (DownloadsList is null || StateFilterCombo is null || SortCombo is null || NoteText is null)
            return;
        var filterTag = (StateFilterCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string;
        var filter = filterTag switch
        {
            "Completed" => DownloadStateFilter.Completed,
            "Failed" => DownloadStateFilter.Failed,
            _ => DownloadStateFilter.All,
        };
        var sortTag = (SortCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string;
        var sort = sortTag switch
        {
            "LargestFirst" => DownloadHistorySort.LargestFirst,
            "NameAscending" => DownloadHistorySort.NameAscending,
            _ => DownloadHistorySort.NewestFirst,
        };
        _historySearchTimer?.Stop();
        var filtered = DownloadHistoryQuery.Apply(_allRecords, SearchText?.Text, filter, sort);
        DownloadsList.ItemsSource = filtered.Select(r => new Row { Record = r }).ToList();
        if (_allRecords.Count == 0)
            NoteText.Text = Strings.Get("ui.nothing_here_yet_files_you_download");
        else if (filtered.Count == 0)
            NoteText.Text = Strings.Get("ui.no_downloads_match_the_current_search");
        else
            NoteText.Text = Strings.Get("ui.files_muse_downloaded_for_you_the_list");
    }

    private void OnSearchOrFilterChanged(object sender, object e) => ApplyHistoryQuery();

    private void OnSearchTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        _historySearchTimer?.Stop();
        _historySearchTimer?.Start();
    }

    private void OnTrackerChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(OnTrackerChanged));
            return;
        }
        if (!IsLoaded)
            return;
        _activeRefreshTimer?.Stop();
        _activeRefreshTimer?.Start();
    }

    private void OnTrackerHistoryChanged()
    {
        if (Dispatcher.CheckAccess())
            RefreshHistoryOnly();
        else
            Dispatcher.BeginInvoke(new Action(RefreshHistoryOnly));
    }

    private void UpdateButtons()
    {
        var enabled = Selected is not null;
        OpenButton.IsEnabled = enabled;
        FolderButton.IsEnabled = enabled;
        CopyPathButton.IsEnabled = enabled;
        OpenWithButton.IsEnabled = enabled;
        DeleteFileButton.IsEnabled = enabled;
        // R4 actions: note/verify act on the selection; sort/archive act
        // on the whole completed history; undo needs a journaled batch.
        NoteButton.IsEnabled = enabled;
        VerifyButton.IsEnabled = enabled && Selected?.Record.State == DownloadRecordState.Completed;
        var anyCompleted = _allRecords.Any(r => r.State == DownloadRecordState.Completed);
        SortButton.IsEnabled = anyCompleted;
        ArchiveButton.IsEnabled = anyCompleted;
        UndoSortButton.IsEnabled = _hasUndoBatch;
    }

    private void OnSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateButtons();

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row)
            return;
        if (!File.Exists(row.Record.FullPath))
        {
            NoteText.Text = Strings.Format("note.file_not_at_location", row.Record.FileName);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(row.Record.FullPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Warn($"Downloads window open failed: {ex.Message}");
            NoteText.Text = Strings.Format("note.couldnt_open_file", row.Record.FileName);
        }
    }

    private void OnShowInFolder(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row)
            return;
        try
        {
            if (File.Exists(row.Record.FullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{row.Record.FullPath}\"")
                    { UseShellExecute = true });
            }
            else if (Path.GetDirectoryName(row.Record.FullPath) is { } dir && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
            else
            {
                NoteText.Text = Strings.Format("note.folder_no_longer_exists", row.Record.FileName);
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Downloads window show-in-folder failed: {ex.Message}");
        }
    }

    /// <summary>Copy the full path of the selected download (S2 #17).</summary>
    private void OnCopyPath(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row)
            return;
        try
        {
            System.Windows.Clipboard.SetText(row.Record.FullPath);
            NoteText.Text = Strings.Format("note.copied_path", row.Record.FullPath);
        }
        catch (Exception ex)
        {
            _log.Warn($"Downloads window copy-path failed: {ex.Message}");
            NoteText.Text = Strings.Get("ui.couldn_t_copy_the_path_the_clipboard_is");
        }
    }

    /// <summary>
    /// Open-with dialog for the selected file (S2 #17): the documented
    /// shell entry point <c>rundll32 shell32.dll,OpenAs_RunDLL</c>.
    /// </summary>
    private void OnOpenWith(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row)
            return;
        if (!File.Exists(row.Record.FullPath))
        {
            NoteText.Text = Strings.Format("note.file_not_at_location", row.Record.FileName);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("rundll32.exe",
                $"shell32.dll,OpenAs_RunDLL \"{row.Record.FullPath}\""));
        }
        catch (Exception ex)
        {
            _log.Warn($"Downloads window open-with failed: {ex.Message}");
            NoteText.Text = Strings.Format("note.couldnt_open_with_dialog", row.Record.FileName);
        }
    }

    /// <summary>
    /// Delete the selected file from disk (S2 #17): confirmed first, and
    /// the history entry goes with it — a history row for a file the user
    /// just deleted from inside this window would only confuse.
    /// </summary>
    private void OnDeleteFile(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row)
            return;
        var invoker = FocusReturn.Capture();
        var confirm = System.Windows.MessageBox.Show(this,
            Strings.Format("msg.delete_downloaded_body", row.Record.FileName),
            Strings.Get("msg.delete_downloaded_file"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            FocusReturn.Restore(invoker);
            return;
        }
        try
        {
            if (File.Exists(row.Record.FullPath))
                File.Delete(row.Record.FullPath);
            DownloadHistoryStore.Remove(AppPaths.DownloadsHistoryPath, row.Record, _historyCap);
            _log.Info($"Downloaded file deleted from Downloads window: {row.Record.FileName}");
            NoteText.Text = Strings.Format("note.deleted_file", row.Record.FileName);
        }
        catch (Exception ex)
        {
            _log.Warn($"Downloads window delete-file failed: {ex.Message}");
            NoteText.Text = Strings.Format("note.couldnt_delete_file", row.Record.FileName, ex.Message);
        }
        Refresh();
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        var invoker = FocusReturn.Capture();
        var confirm = System.Windows.MessageBox.Show(this,
            Strings.Get("msg.clear_history_body"),
            Strings.Get("msg.clear_download_history"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            FocusReturn.Restore(invoker);
            return;
        }
        try
        {
            DownloadHistoryStore.Clear(AppPaths.DownloadsHistoryPath);
            _log.Info("Download history cleared");
        }
        catch (Exception ex)
        {
            _log.Warn($"Download history clear failed: {ex.Message}");
        }
        Refresh();
    }
}
