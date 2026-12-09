using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using MuseDesktop.Core;

namespace MuseDesktop;

public partial class DownloadsWindow : Window
{
    // ───────────────────────── active manager (S2 #13–15) ─────────────────────────

    private void RefreshActive()
    {
        if (_tracker is null)
        {
            ActiveList.ItemsSource = new List<ActiveRow>();
            UpdateActiveButtons();
            return;
        }
        var selectedId = SelectedActive?.Id;
        var now = DateTimeOffset.Now;
        var rows = _tracker.Snapshot()
            .Select(d => new ActiveRow
            {
                Id = d.Id,
                FileName = d.FileName,
                Detail = DownloadLines.ActiveDetail(d, now),
                State = d.State,
                CanResume = d.CanResume,
            })
            .ToList();
        rows.AddRange(_tracker.SessionFailed.Select(f => new ActiveRow
        {
            Id = f.Id,
            FileName = f.FileName,
            Detail = Strings.Get("dl.failed_this_session"),
            State = DownloadActivityState.Failed,
            IsSessionFailed = true,
        }));
        ActiveList.ItemsSource = rows;
        if (selectedId is not null)
            ActiveList.SelectedItem = rows.FirstOrDefault(r => r.Id == selectedId);
        ActiveNote.Text = rows.Count == 0
            ? Strings.Get("nothing_is_downloading_right_now")
            : Strings.Format("dl.active_items_note", rows.Count);
        UpdateActiveButtons();
        // The graph has its own low-frequency sample timer; progress
        // events may arrive in bursts and must not distort the time axis.
    }

    /// <summary>Redraw the speed polyline from the sampled history (R4 #135).</summary>
    private void DrawSpeedGraph()
    {
        if (SpeedPolyline is null || SpeedCanvas is null)
            return;
        var width = SpeedCanvas.ActualWidth > 0 ? SpeedCanvas.ActualWidth : 560;
        const double height = 44;
        var points = new System.Windows.Media.PointCollection();
        foreach (var (x, y) in _speedHistory.NormalizedPoints(120))
            points.Add(new System.Windows.Point(x * width, height - 2 - y * (height - 4)));
        SpeedPolyline.Points = points;
        SpeedGraphLabel.Text = _speedHistory.Peak > 0
            ? Strings.Format("dl.speed_graph",
                DownloadText.FormatSpeed(_tracker?.TotalSpeed ?? 0),
                DownloadText.FormatSpeed(_speedHistory.Peak))
            : Strings.Get("dl.speed_graph_plain");
    }

    private void UpdateActiveButtons()
    {
        var row = SelectedActive;
        PauseButton.IsEnabled = row is { State: DownloadActivityState.InProgress, IsSessionFailed: false };
        ResumeButton.IsEnabled = row is { State: DownloadActivityState.Paused, IsSessionFailed: false };
        CancelButton.IsEnabled = row is { IsSessionFailed: false } &&
                                  row.State is DownloadActivityState.InProgress or DownloadActivityState.Paused;
        RetryButton.IsEnabled = row is { IsSessionFailed: true } && _retryAsync is not null;
        var active = _tracker?.Snapshot() ?? Array.Empty<ActiveDownload>();
        PauseAllButton.IsEnabled = active.Any(download => download.State == DownloadActivityState.InProgress);
        ResumeAllButton.IsEnabled = active.Any(download => download.State == DownloadActivityState.Paused && download.CanResume);
    }

    private void OnPauseAll(object sender, RoutedEventArgs e) => _tracker?.PauseAll();

    private void OnResumeAll(object sender, RoutedEventArgs e) => _tracker?.ResumeAll();

    private void OnActiveSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateActiveButtons();

    private void OnPauseDownload(object sender, RoutedEventArgs e)
    {
        if (SelectedActive is { } row) _tracker?.Pause(row.Id);
        RefreshActive();
    }

    private void OnResumeDownload(object sender, RoutedEventArgs e)
    {
        if (SelectedActive is { } row) _tracker?.Resume(row.Id);
        RefreshActive();
    }

    private void OnCancelDownload(object sender, RoutedEventArgs e)
    {
        if (SelectedActive is { } row) _tracker?.Cancel(row.Id);
        RefreshActive();
    }

    private async void OnRetryDownload(object sender, RoutedEventArgs e)
    {
        if (SelectedActive is not { IsSessionFailed: true } row || _retryAsync is null)
            return;
        RetryButton.IsEnabled = false;
        try
        {
            await _retryAsync(row.Id);
            NoteText.Text = Strings.Format("note.retrying_file", row.FileName);
        }
        catch (Exception ex)
        {
            _log.Warn($"Retry download failed: {ex.Message}");
            NoteText.Text = Strings.Format("note.couldnt_retry_file", row.FileName);
        }
        RefreshActive();
    }
}
