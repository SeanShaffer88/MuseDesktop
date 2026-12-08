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
    /// <summary>R6 #154: pause everything currently transferring (the tracker's per-download pause, applied to the live set).</summary>
    private void PauseAllDownloads()
    {
        foreach (var download in _downloads.Snapshot())
        {
            if (download.State == DownloadActivityState.InProgress)
                _downloads.Pause(download.Id);
        }
    }

    /// <summary>R6 #154: resume everything paused that the browser says can resume (requests for the rest are answered NotResumable by the tracker and change nothing).</summary>
    private void ResumeAllDownloads()
    {
        foreach (var download in _downloads.Snapshot())
        {
            if (download.State == DownloadActivityState.Paused)
                _downloads.Resume(download.Id);
        }
    }

    /// <summary>Show the Save-As dialog for one download; null means the user cancelled.</summary>
    private string? ShowSaveDownloadDialog(string suggestedName, string initialDirectory)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = suggestedName,
            InitialDirectory = initialDirectory,
            Title = Strings.Get("ui.save_download"),
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private bool IsDownloadPathInFlight(string path) =>
        _downloads.Snapshot().Any(download =>
            !string.IsNullOrWhiteSpace(download.FullPath) &&
            string.Equals(download.FullPath, path, StringComparison.OrdinalIgnoreCase));

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        if (!IsKnownWebViewEvent(sender, includeRetryView: true))
        {
            e.Cancel = true;
            e.Handled = true;
            return;
        }
        HandleDownloadStarting(e, _settings.EffectiveDownloadsFolder(), allowQuietQueue: true);
    }

    private void OnDualDownloadStarting(string profileId, CoreWebView2DownloadStartingEventArgs e)
    {
        if (_isLocked || _dualWindow is null ||
            _settings.Profiles.FirstOrDefault(p => p.Id == profileId && !p.Archived) is not { } profile)
        { e.Cancel = true; e.Handled = true; return; }
        if (profileId != _settings.ActiveProfileId)
        {
            try { _dualNonActiveDownloadUris.Add(e.DownloadOperation.Uri); }
            catch { e.Cancel = true; e.Handled = true; return; }
        }
        var folder = string.IsNullOrWhiteSpace(profile.DownloadsFolder) ? _settings.DownloadsFolder : profile.DownloadsFolder;
        HandleDownloadStarting(e, folder, allowQuietQueue: profileId == _settings.ActiveProfileId);
    }

    private void HandleDownloadStarting(CoreWebView2DownloadStartingEventArgs e, string? effectiveFolder, bool allowQuietQueue)
    {
        // We report progress in the status bar, so suppress WebView2's own
        // download flyout and follow the operation ourselves. This handler
        // serves BOTH the main web view and the hidden retry view (S2 #15):
        // a retried download gets exactly the same destination policy.
        var suggestedName = Path.GetFileName(e.ResultFilePath);

        // R4 #132: the download quiet-hours gate runs before any
        // destination decision — a held download never starts, so there
        // is nothing to pause or move. The URI is kept in memory only
        // (the S2 #15 discipline) and the pump re-issues it when the
        // window ends; exiting the app forgets held downloads.
        var totalBytes = e.DownloadOperation.TotalBytesToReceive is { } reported ? (long)reported : (long?)null;
        var schedule = DownloadSchedule.Evaluate(
            _settings.DownloadQuietHoursEnabled,
            _settings.DownloadQuietStartMinutes,
            _settings.DownloadQuietEndMinutes,
            (long)_settings.DownloadQuietLargeFileMB * 1024L * 1024L,
            DateTimeOffset.Now,
            totalBytes);
        if (!schedule.Allowed)
        {
            string? heldUri = null;
            try { heldUri = e.DownloadOperation.Uri; }
            catch { /* an unreadable URI just means this one can't be held */ }
            e.Cancel = true;
            if (allowQuietQueue && !string.IsNullOrWhiteSpace(heldUri))
            {
                _heldDownloads.Add((heldUri, suggestedName,
                    schedule.NextChance ?? DateTimeOffset.UtcNow.AddMinutes(5)));
                ArmHeldDownloadWakeup();
                _log.Info($"Download held by quiet hours until {schedule.NextChance?.ToLocalTime():HH:mm}: {suggestedName}");
                SetStatus(Strings.Format("status.download_held_until", schedule.NextChance?.ToLocalTime(), suggestedName));
            }
            else
            {
                SetStatus(Strings.Format("status.download_skipped_quiet_hours", suggestedName));
            }
            return;
        }

        // S2 #20: the effective folder is the active profile's override,
        // else the shared downloads folder, else WebView2's default (the
        // system Downloads folder — e.ResultFilePath already points there).
        if (_settings.AskWhereToSave)
        {
            // v0.2.0: ask where to save every download.
            var chosen = ShowSaveDownloadDialog(suggestedName, effectiveFolder ?? AppPaths.DownloadsHint);
            if (chosen is not null && IsDownloadPathInFlight(chosen))
            {
                e.Cancel = true;
                _log.Warn($"Download cancelled because the chosen path is already in use: {Path.GetFileName(chosen)}");
                SetStatus($"Download cancelled — another download is using {Path.GetFileName(chosen)}");
                return;
            }
            if (chosen is not null)
            {
                e.ResultFilePath = chosen;
            }
            else
            {
                e.Cancel = true;
                _log.Info($"Download cancelled at save prompt: {suggestedName}");
                SetStatus(Strings.Get("status.download_cancelled"));
                return;
            }
        }
        else
        {
            var candidate = e.ResultFilePath;
            if (!string.IsNullOrWhiteSpace(effectiveFolder))
            {
                try
                {
                    Directory.CreateDirectory(effectiveFolder);
                    candidate = Path.Combine(effectiveFolder, suggestedName);
                }
                catch (Exception ex)
                {
                    _log.Warn($"Downloads folder unusable, keeping default: {ex.Message}");
                }
            }

            // S2 #21: filename-collision policy when the target exists.
            try
            {
                if (File.Exists(candidate) || IsDownloadPathInFlight(candidate))
                {
                    if (_settings.CollisionPolicy == DownloadCollisionPolicy.AskWhereToSave)
                    {
                        var dir = Path.GetDirectoryName(candidate) ?? AppPaths.DownloadsHint;
                        var chosen = ShowSaveDownloadDialog(suggestedName, dir);
                        if (chosen is null)
                        {
                            e.Cancel = true;
                            _log.Info($"Download cancelled at collision save prompt: {suggestedName}");
                            SetStatus(Strings.Get("status.download_cancelled"));
                            return;
                        }
                        if (IsDownloadPathInFlight(chosen))
                        {
                            e.Cancel = true;
                            _log.Warn($"Download cancelled because the chosen path is already in use: {Path.GetFileName(chosen)}");
                            SetStatus($"Download cancelled — another download is using {Path.GetFileName(chosen)}");
                            return;
                        }
                        candidate = chosen;
                    }
                    else
                    {
                        candidate = UniqueFileName.ForPath(candidate,
                            path => File.Exists(path) || IsDownloadPathInFlight(path));
                    }
                }
            }
            catch (Exception ex)
            {
                // A failed collision check must never fall back to a path
                // that may already exist; cancel rather than risk replacing it.
                e.Cancel = true;
                _log.Warn($"Collision handling failed; download cancelled to protect the existing file: {ex.Message}");
                SetStatus($"Download cancelled — couldn't choose a safe filename for {suggestedName}");
                return;
            }

            // R4 #133: duplicate guard — a completed history entry with
            // the same name (and size, where known) whose file is still
            // on disk means this almost certainly downloaded before.
            // "Yes" keeps both (the collision step already renamed, or
            // the unique-name pass below does); "No" skips the download.
            // The Ask-where-to-save flow skips the guard: the user is
            // already choosing the destination consciously.
            if (_settings.DownloadDuplicateGuard)
            {
                try
                {
                    var history = DownloadHistoryStore.Load(AppPaths.DownloadsHistoryPath, _settings.DownloadHistoryCap);
                    var dupe = DuplicateDownloadGuard.FindInHistory(suggestedName, totalBytes, history);
                    if (dupe is not null && File.Exists(dupe.FullPath))
                    {
                        var answer = System.Windows.MessageBox.Show(this,
                            Strings.Format("msg.already_downloaded_body", suggestedName,
                                dupe.CompletedUtc.ToLocalTime(), DownloadText.FormatBytes(dupe.SizeBytes)),
                            Strings.Get("msg.already_downloaded"), MessageBoxButton.YesNo, MessageBoxImage.Question);
                        if (answer != MessageBoxResult.Yes)
                        {
                            e.Cancel = true;
                            _log.Info($"Duplicate download skipped: {suggestedName}");
                            SetStatus(Strings.Format("status.skipped_already_downloaded", suggestedName));
                            return;
                        }
                        if (string.Equals(candidate, dupe.FullPath, StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                candidate = UniqueFileName.ForPath(candidate,
                                    path => File.Exists(path) || IsDownloadPathInFlight(path));
                            }
                            catch (Exception ex)
                            {
                                e.Cancel = true;
                                _log.Warn($"Duplicate download couldn't be assigned a safe filename; cancelled to protect the existing file: {ex.Message}");
                                SetStatus($"Download cancelled — couldn't choose a safe filename for {suggestedName}");
                                return;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log.Warn($"Duplicate check failed, continuing: {ex.Message}");
                }
            }
            e.ResultFilePath = candidate;
        }

        e.Handled = true;
        // Destination decided above; the tracker follows the operation
        // (progress, cancel, pause/resume, completion, history) from here.
        _downloads.Attach(e.DownloadOperation);
    }

    /// <summary>
    /// Retry a download that failed in this session (S2 #15): navigate a
    /// hidden WebView2 — created from the SAME environment/profile, so the
    /// sign-in applies — to the failed URI held in memory by the tracker.
    /// Its DownloadStarting is this class's own handler, which takes the
    /// operation over and applies the normal destination policy; the
    /// hidden view itself is never shown, and if the server answers with
    /// a page instead of a file that page loads invisibly and is dropped
    /// when the next retry (or app exit) disposes of it.
    /// </summary>
    private async Task RetryFailedDownloadAsync(string sessionFailedId)
    {
        var failed = _downloads.TakeSessionFailed(sessionFailedId);
        if (failed is null)
        {
            SetStatus(Strings.Get("status.that_download_can_t_be_retried_anymore"));
            return;
        }
        await StartHiddenDownloadAsync(failed.Uri, failed.FileName, Strings.Get("status.verb_retrying"));
    }

    /// <summary>
    /// Navigate the hidden retry view at a URI so its DownloadStarting
    /// (this class's own handler) takes the download over with the
    /// normal destination policy — the shared engine behind session
    /// retries (S2 #15), held downloads (R4 #132), batch capture
    /// (R4 #134), and automatic retries (R4 #139). The URI is logged
    /// host+path only; it may carry a signed token.
    /// </summary>
    private async Task<bool> StartHiddenDownloadAsync(string uri, string fileName, string verb)
    {
        if (_dualNonActiveDownloadUris.Contains(uri))
        { SetStatus(Strings.Get("dual.download_retry")); return false; }
        if (!_webReady || Browser.CoreWebView2 is null)
        {
            SetStatus(Strings.Get("status.wait_for_muse_to_load_then_try_the"));
            return false;
        }
        try
        {
            var retryBrowser = RetryBrowser;
            if (retryBrowser is null)
            {
                retryBrowser = new Microsoft.Web.WebView2.Wpf.WebView2
                {
                    Width = 1,
                    Height = 1,
                    Visibility = Visibility.Hidden,
                    IsHitTestVisible = false,
                    DefaultBackgroundColor = ThemeManager.BrowserBackground,
                };
                RetryBrowser = retryBrowser;
                ContentGrid.Children.Add(retryBrowser);
            }
            if (!_retryWebReady)
            {
                await retryBrowser.EnsureCoreWebView2Async(Browser.CoreWebView2.Environment);
                if (!ReferenceEquals(retryBrowser, RetryBrowser))
                    return false;
                retryBrowser.CoreWebView2.DownloadStarting += OnDownloadStarting;
                _retryWebReady = true;
            }
            _log.Info($"{verb} download: {fileName} from {UrlPolicy.RedactForLog(uri)}");
            SetStatus($"{verb} download: {fileName}…");
            retryBrowser.CoreWebView2.Navigate(uri);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"{verb} download failed to start: {ex.Message}");
            SetStatus(Strings.Format("status.couldnt_start", fileName));
            return false;
        }
    }

    /// <summary>Arm the sole one-shot wakeup for held quiet-hours downloads.</summary>
    private void ArmHeldDownloadWakeup()
    {
        if (_heldDownloadWakeTimer is null)
            return;
        _heldDownloadWakeTimer.Stop();
        if (_heldDownloads.Count == 0)
            return;
        var next = _heldDownloads.Min(h => h.NextChanceUtc);
        var delay = next - DateTimeOffset.UtcNow;
        _heldDownloadWakeTimer.Interval = delay <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : delay;
        _heldDownloadWakeTimer.Start();
    }

    /// <summary>Coalesce tracker events into an active-only governor sample.</summary>
    private void ScheduleBandwidthGovernor()
    {
        if (_bandwidthGovernorTimer is null || _bandwidthGovernorTimer.IsEnabled || !_downloads.IsActive)
            return;
        if (_settings.DownloadBandwidthLimitKBps <= 0 && _bandwidthGovernor.GovernorPausedIds.Count == 0)
            return;
        _bandwidthGovernorTimer.Interval = TimeSpan.FromSeconds(5);
        _bandwidthGovernorTimer.Start();
    }

    private void WakeHeldDownloads()
    {
        if (_heldDownloads.Count == 0)
            return;
        for (var i = 0; i < _heldDownloads.Count; i++)
        {
            var held = _heldDownloads[i];
            _heldDownloads[i] = (held.Uri, held.FileName, DateTimeOffset.UtcNow);
        }
        _heldDownloadWakeTimer?.Stop();
        PumpHeldDownloads();
    }

    /// <summary>
    /// R4 #132: re-issue held downloads whose quiet-hours window has
    /// ended. Each is re-checked against the CURRENT schedule first —
    /// the user may have changed the hours while it waited.
    /// </summary>
    private async void PumpHeldDownloads()
    {
        if (_heldDownloads.Count == 0 || _downloadPumpBusy)
            return;
        _downloadPumpBusy = true;
        try
        {
            var due = _heldDownloads
                .Where(h => h.NextChanceUtc <= DateTimeOffset.UtcNow)
                .ToList();
            foreach (var held in due)
            {
                _heldDownloads.Remove(held);
                var decision = DownloadSchedule.Evaluate(
                    _settings.DownloadQuietHoursEnabled,
                    _settings.DownloadQuietStartMinutes,
                    _settings.DownloadQuietEndMinutes,
                    (long)_settings.DownloadQuietLargeFileMB * 1024L * 1024L,
                    DateTimeOffset.Now,
                    sizeBytes: null);
                if (!decision.Allowed)
                {
                    _heldDownloads.Add((held.Uri, held.FileName,
                        decision.NextChance ?? DateTimeOffset.UtcNow.AddMinutes(5)));
                    continue;
                }
                await StartHiddenDownloadAsync(held.Uri, held.FileName, Strings.Get("status.verb_starting_held"));
            }
        }
        finally
        {
            _downloadPumpBusy = false;
            ArmHeldDownloadWakeup();
            PumpBatchQueue();
        }
    }

    /// <summary>
    /// R4 #134: the Downloads window's batch capture hands its validated
    /// links here. They queue in memory and start under the in-flight
    /// cap; the queue is this session's only (like every other
    /// URI-holding structure in the app).
    /// </summary>
    public Task StartBatchDownloadsAsync(IReadOnlyList<BatchLink> links)
    {
        foreach (var link in links)
            _batchQueue.Enqueue(link);
        SetStatus(Strings.Format("status.batch_download_queued", links.Count));
        PumpBatchQueue();
        return Task.CompletedTask;
    }

    private async void PumpBatchQueue()
    {
        if (_batchQueue.Count == 0 || _downloadPumpBusy)
            return;
        if (!_webReady || Browser.CoreWebView2 is null)
            return; // the pump timer retries once the view is up
        _downloadPumpBusy = true;
        try
        {
            while (_batchQueue.Count > 0)
            {
                var active = _downloads.Snapshot().Count(d =>
                    d.State is DownloadActivityState.InProgress or DownloadActivityState.Paused);
                if (DownloadConcurrency.StartableNow(active, _batchQueue.Count) <= 0)
                    return;
                var link = _batchQueue.Dequeue();
                if (!await StartHiddenDownloadAsync(link.Url, link.FileName, Strings.Get("status.verb_batch")))
                    return;
            }
        }
        finally
        {
            _downloadPumpBusy = false;
            PumpHeldDownloads();
        }
    }

    /// <summary>
    /// R4 #132: one bandwidth-governor step over the live transfers.
    /// The policy lives in Core (<see cref="BandwidthGovernor"/>); this
    /// only applies its verdicts through the tracker's pause/resume.
    /// </summary>
    private void ApplyBandwidthGovernor()
    {
        var limit = (long)_settings.DownloadBandwidthLimitKBps * 1024L;
        var (toPause, toResume) = _bandwidthGovernor.Evaluate(_downloads.Snapshot(), limit);
        foreach (var id in toPause)
        {
            var item = _downloads.Snapshot().FirstOrDefault(d => d.Id == id);
            _downloads.Pause(id);
            _log.Info($"Bandwidth limit reached: paused {item?.FileName}");
            if (item is not null)
                SetStatus(Strings.Format("status.bandwidth_limit_reached_paused", item.FileName));
        }
        foreach (var id in toResume)
        {
            var item = _downloads.Snapshot().FirstOrDefault(d => d.Id == id);
            _downloads.Resume(id);
            _log.Info($"Bandwidth headroom: resumed {item?.FileName}");
        }
    }

    /// <summary>
    /// R4 #139: bounded automatic retry for this session's failures.
    /// Attempt counts key on the target path (a completion clears the
    /// count in <see cref="OnDownloadCompletedPost"/>); the wait is the
    /// Core policy's backoff; the retry rides the session-failed record,
    /// so if the user retried by hand first, the record is gone and the
    /// automatic attempt quietly stands down.
    /// </summary>
    private async void OnDownloadFailedAutoRetry()
    {
        var name = _downloads.LastFailedName;
        var reason = _downloads.LastFailedReason;
        if (name is null || reason is null)
            return;
        var failed = _downloads.SessionFailed.LastOrDefault(f => f.FileName == name);
        if (failed is null)
            return;
        var hasPriorAttempts = _autoRetryAttempts.TryGetValue(failed.FullPath, out var attempts);
        if (!hasPriorAttempts && _autoRetryAttempts.Count >= DownloadRetryPolicy.MaxSessionFailures)
        {
            _log.Warn("Automatic retries paused for this session because the retry-tracking limit was reached");
            SetStatus($"Automatic retry unavailable for {name} — retry it from Downloads");
            return;
        }
        if (!DownloadRetryPolicy.ShouldRetry(
                _settings.DownloadAutoRetryEnabled, reason, attempts, _settings.DownloadAutoRetryMaxAttempts))
            return;
        attempts++;
        _autoRetryAttempts[failed.FullPath] = attempts;
        var delay = DownloadRetryPolicy.DelayForAttempt(attempts);
        var max = DownloadRetryPolicy.SanitizeMaxAttempts(_settings.DownloadAutoRetryMaxAttempts);
        _log.Info($"Auto-retry {attempts} of {max} in {delay.TotalSeconds:0}s: {name} ({reason})");
        SetStatus(Strings.Format("status.download_failed_retrying", name, delay.TotalSeconds, attempts, max));
        var id = failed.Id;
        try
        {
            await Task.Delay(delay, _lifetimeCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return; // The window is really exiting; close-to-tray does not cancel this token.
        }

        // Settings or retry eligibility may have changed while waiting.
        // Re-read the live failed entry and policy before issuing the URI;
        // a hand retry removes the entry, and disabling auto-retry or
        // lowering its limit takes effect immediately.
        var stillFailed = _downloads.SessionFailed.FirstOrDefault(f => f.Id == id);
        if (stillFailed is null)
            return;
        var attemptsNow = _autoRetryAttempts.TryGetValue(stillFailed.FullPath, out var currentAttempts)
            ? currentAttempts
            : 0;
        if (!DownloadRetryPolicy.ShouldRetry(
                _settings.DownloadAutoRetryEnabled,
                reason,
                attemptsNow,
                _settings.DownloadAutoRetryMaxAttempts))
        {
            _log.Info($"Auto-retry no longer eligible; skipped: {stillFailed.FileName}");
            return;
        }

        await RetryFailedDownloadAsync(id);
    }

    /// <summary>
    /// R4 completion follow-ups: clear the auto-retry count, auto-sort
    /// the finished file when the user opted in (#131, journaled so the
    /// Downloads window's Undo covers it), then the per-profile quota
    /// heads-up (#140 — warning only, never a block, never a delete;
    /// deferred a dispatcher turn because the tracker writes its own
    /// completion status right after this callback returns).
    /// </summary>
    private void OnDownloadCompletedPost(DownloadRecord record)
    {
        _autoRetryAttempts.Remove(record.FullPath);

        // R5 #150: count the completion in the weekly stats (the
        // dashboard + digest read the same tally). Best-effort.
        try
        {
            var stats = WeeklyStatsStore.Load(AppPaths.WeeklyStatsPath);
            stats.RecordDownload(_settings.ActiveProfileId, DateTimeOffset.UtcNow);
            WeeklyStatsStore.Save(AppPaths.WeeklyStatsPath, stats);
        }
        catch (Exception ex) { _log.Warn($"Weekly download tally failed: {ex.Message}"); }

        if (_settings.AutoSortDownloads)
        {
            try
            {
                var folder = Path.GetDirectoryName(record.FullPath);
                if (!string.IsNullOrEmpty(folder))
                {
                    var moves = DownloadSortPlanner.Plan(
                        new[] { record }, folder, _settings.DownloadSortRules,
                        _settings.DownloadSortUseCategories, File.Exists);
                    foreach (var move in moves)
                    {
                        var dir = Path.GetDirectoryName(move.DestinationPath);
                        if (!string.IsNullOrEmpty(dir))
                            Directory.CreateDirectory(dir);
                        File.Move(move.SourcePath, move.DestinationPath);
                        DownloadSortJournalStore.Append(AppPaths.DownloadSortJournalPath, new DownloadSortBatch
                        {
                            AppliedUtc = DateTimeOffset.UtcNow,
                            Moves = new List<DownloadMove> { move },
                        });
                        DownloadHistoryStore.RewritePaths(AppPaths.DownloadsHistoryPath,
                            new Dictionary<string, string> { [move.SourcePath] = move.DestinationPath },
                            _settings.DownloadHistoryCap);
                        _downloads.UpdateCompletedPath(move.SourcePath, move.DestinationPath);
                        _log.Info($"Download auto-sorted ({move.RuleName}): {Path.GetFileName(move.SourcePath)}");
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Auto-sort failed for {record.FileName}: {ex.Message}");
            }
        }

        var quota = _settings.Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId)?.DownloadQuotaBytes ?? 0;
        if (quota > 0)
        {
            try
            {
                var folder = Path.GetDirectoryName(record.FullPath);
                if (!string.IsNullOrEmpty(folder) &&
                    DownloadQuota.Describe(DownloadQuota.ForFolder(folder, quota)) is { } warning)
                {
                    _log.Warn($"Download quota: {warning}");
                    Dispatcher.BeginInvoke(() => SetStatus(warning));
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Download quota check failed: {ex.Message}");
            }
        }
    }

    /// <summary>S2 #18: opt-in completion balloon, only while the window is hidden in the tray.</summary>
    private void NotifyDownloadComplete(string fileName)
    {
        // S7 #64: while locked, no balloon naming the file — the
        // download itself finishes normally behind the lock.
        if (_isLocked)
            return;
        if (_settings.NotifyWhenDownloadCompletes && !IsVisible)
            _tray.ShowDownloadComplete(fileName);
    }

    private void OnCancelDownload(object sender, RoutedEventArgs e) => _downloads.Cancel();

    private void OnDownloads(object sender, RoutedEventArgs e)
    {
        var dialog = new DownloadsWindow(_log, _downloads, RetryFailedDownloadAsync, _settings.DownloadHistoryCap,
                _settings, StartBatchDownloadsAsync)
            { Owner = this };
        // S5: transient shell windows follow the theme + text scale too
        // (their brushes resolve at parse; title bar and fonts are ours).
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        // S6 #56: focus returns to the invoker when the manager closes.
        FocusReturn.ShowDialog(dialog);
    }

    /// <summary>Show a downloaded file in Explorer — the Downloads window's own reveal behavior, for the palette's download commands (#102).</summary>
    private void RevealDownload(string fullPath)
    {
        try
        {
            if (File.Exists(fullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"")
                    { UseShellExecute = true });
            }
            else if (Path.GetDirectoryName(fullPath) is { } dir && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"")
                    { UseShellExecute = true });
            }
            else
            {
                SetStatus(Strings.Get("status.that_file_s_folder_no_longer_exists"));
            }
        }
        catch (Exception ex) { _log.Warn($"Palette reveal download failed: {ex.Message}"); }
    }
}
