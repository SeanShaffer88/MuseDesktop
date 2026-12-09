using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using MuseDesktop.Core;

namespace MuseDesktop;


/// <summary>
/// Downloads: the live manager on top (S2 #13 — every active download
/// with its own progress, pause/resume where WebView2 allows it,
/// cancel, and retry for this session's failures) and the finished-
/// downloads history below (v0.4.0; S2 #16 search/filter/sort, S2 #17
/// Copy path / Open with… / Delete file). History loads with the
/// configured cap each time it is read so it matches Settings.
/// R4 (v1.4.0) adds the downloads round-2 surface: the speed graph
/// (#135), per-entry notes (#137), Verify SHA-256 (#136), Sort + Undo
/// (#131), Archive (#138), and batch link capture (#134).
/// </summary>
public partial class DownloadsWindow : Window
{
    private readonly DiagnosticLog _log;
    private readonly DownloadTracker? _tracker;
    private readonly Func<string, Task>? _retryAsync;
    private readonly Func<IReadOnlyList<BatchLink>, Task>? _startBatchAsync;
    private readonly AppSettings _settings;
    private readonly int _historyCap;
    private readonly DispatcherTimer? _historySearchTimer;
    private readonly DispatcherTimer? _activeRefreshTimer;
    private readonly DispatcherTimer? _speedSampleTimer;
    private readonly DownloadSpeedHistory _speedHistory = new();
    private CancellationTokenSource? _hashCancellation;
    private List<DownloadRecord> _allRecords = new();
    private bool _hasUndoBatch;

    /// <summary>One history row: the record plus its pre-formatted detail line.</summary>
    public sealed class Row
    {
        public required DownloadRecord Record { get; init; }
        public string FileName => Record.FileName;
        public string Detail
        {
            get
            {
                var state = Record.State == DownloadRecordState.Failed
                    ? string.IsNullOrWhiteSpace(Record.FailureReason)
                        ? Strings.Get("dl.row_failed") + " · "
                        : Strings.Format("dl.row_failed_reason", Record.FailureReason)
                    : "";
                // R4 #137/#136: the user's note and the hash verdict ride
                // the same line — both are facts about THIS entry.
                var note = string.IsNullOrWhiteSpace(Record.Note) ? "" : Strings.Format("dl.row_note", Record.Note);
                var hash = Record.HashVerified switch
                {
                    true => Strings.Get("dl.row_hash_ok"),
                    false => Strings.Get("dl.row_hash_failed"),
                    null => "",
                };
                return state + Strings.Format("dl.row_main",
                    DownloadText.FormatBytes(Record.SizeBytes),
                    Record.CompletedUtc.ToLocalTime(), Record.FullPath, note, hash);
            }
        }
    }

    /// <summary>One active/session-failed row in the manager list.</summary>
    public sealed class ActiveRow
    {
        public required string Id { get; init; }
        public required string FileName { get; init; }
        public required string Detail { get; init; }
        public required DownloadActivityState State { get; init; }
        public bool IsSessionFailed { get; init; }
        public bool CanResume { get; init; }
    }

    public DownloadsWindow(
        DiagnosticLog log,
        DownloadTracker? tracker = null,
        Func<string, Task>? retryAsync = null,
        int historyCap = DownloadHistoryStore.MaxEntries,
        AppSettings? settings = null,
        Func<IReadOnlyList<BatchLink>, Task>? startBatchAsync = null)
    {
        _log = log;
        _tracker = tracker;
        _retryAsync = retryAsync;
        _startBatchAsync = startBatchAsync;
        _settings = (settings ?? new AppSettings()).Sanitized();
        _historyCap = DownloadHistoryStore.SanitizeCap(historyCap);
        InitializeComponent();
        AddLinksButton.IsEnabled = _startBatchAsync is not null;
        _historySearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _historySearchTimer.Tick += (_, _) =>
        {
            _historySearchTimer?.Stop();
            ApplyHistoryQuery();
        };
        _activeRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _activeRefreshTimer.Tick += (_, _) =>
        {
            _activeRefreshTimer?.Stop();
            RefreshActive();
        };
        _speedSampleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _speedSampleTimer.Tick += (_, _) =>
        {
            if (_tracker is not null)
            {
                _speedHistory.Add(DateTimeOffset.Now, _tracker.TotalSpeed);
                DrawSpeedGraph();
            }
        };
        Refresh();
        RefreshActive();
        if (_tracker is { } activeTracker)
        {
            // Tracker events refresh rows/history; the separate 750 ms
            // timer samples only the visible in-memory speed graph.
            activeTracker.Changed += OnTrackerChanged;
            activeTracker.Completed += OnTrackerHistoryChanged;
            activeTracker.Failed += OnTrackerHistoryChanged;
            _speedHistory.Add(DateTimeOffset.Now, activeTracker.TotalSpeed);
            DrawSpeedGraph();
            _speedSampleTimer?.Start();
            Closed += (_, _) =>
            {
                _historySearchTimer?.Stop();
                _activeRefreshTimer?.Stop();
                _speedSampleTimer?.Stop();
                activeTracker.Changed -= OnTrackerChanged;
                activeTracker.Completed -= OnTrackerHistoryChanged;
                activeTracker.Failed -= OnTrackerHistoryChanged;
            };
        }
        else
        {
            Closed += (_, _) =>
            {
                _historySearchTimer?.Stop();
                _activeRefreshTimer?.Stop();
                _speedSampleTimer?.Stop();
            };
        }
    }

    private Row? Selected => DownloadsList.SelectedItem as Row;
    private ActiveRow? SelectedActive => ActiveList.SelectedItem as ActiveRow;
}
