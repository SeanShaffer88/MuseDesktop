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
    /// <summary>The log viewer (#66): the log itself plus its redaction audit.</summary>
    private void OnViewLog(object sender, RoutedEventArgs e)
    {
        var dialog = new LogViewerWindow { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
    }

    /// <summary>The shortcuts window (S6 #52): the Core catalog, rendered with the user's remaps applied.</summary>
    private void OnShortcuts(object sender, RoutedEventArgs e)
    {
        var dialog = new ShortcutsWindow(_settings) { Owner = this };
        FocusReturn.ShowDialog(dialog);
    }

    private void OnOpenLogFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.LogDir) { UseShellExecute = true });
        }
        catch (Exception ex) { _log.Warn($"Open log folder failed: {ex.Message}"); }
    }

    /// <summary>
    /// About (S10 #94): the full panel — version, channel, arch,
    /// Windows/.NET/WebView2 versions, data paths, Check for updates
    /// (routes into the S9 flow), and the licenses view. Replaces the
    /// pre-S10 MessageBox, whose text nobody could copy.
    /// </summary>
    private void OnAbout(object sender, RoutedEventArgs e)
    {
        string webViewVersion;
        try { webViewVersion = CoreWebView2Environment.GetAvailableBrowserVersionString() ?? Strings.Get("main.not_found"); }
        catch { webViewVersion = Strings.Get("main.couldnt_read"); }
        var facts = new AboutFacts(
            Version: $"{typeof(App).Assembly.GetName().Version}",
            ChannelLabel: UpdateChannelText.Label(_settings.UpdateChannel),
            Architecture: $"{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}",
            WindowsVersion: System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            DotNetVersion: System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            WebViewVersion: webViewVersion,
            SettingsPath: AppPaths.SettingsPath,
            LogPath: AppPaths.LogPath,
            ProfileDir: _profileDir);
        var invoker = FocusReturn.Capture();
        var dialog = new AboutWindow(facts,
            () => OnCheckForUpdates(this, new RoutedEventArgs())) { Owner = this };
        ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
        FocusReturn.Restore(invoker);
    }

    /// <summary>
    /// Help &amp; troubleshooting (S10 #91): the offline pages shipped
    /// as Help.md beside the exe. A page's action routes back here —
    /// open Settings at the section the fix lives in, open
    /// Diagnostics, or open the log viewer — and the Help window
    /// stays open behind the target so the steps remain readable
    /// afterwards where focus allows.
    /// </summary>
    private void OnHelp(object sender, RoutedEventArgs e) => OpenHelp(null);

    /// <summary>Open Help, optionally at a specific page (R1: the palette's help commands land on their page, not on page one).</summary>
    private void OpenHelp(string? initialPageId)
    {
        string markdown;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Help.md");
            markdown = File.Exists(path) ? File.ReadAllText(path) : "";
        }
        catch (Exception ex)
        {
            _log.Warn($"Help file couldn't be read: {ex.Message}");
            markdown = "";
        }
        var invoker = FocusReturn.Capture();
        var dialog = new HelpWindow(markdown, HandleHelpAction, initialPageId) { Owner = this };
        ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        dialog.ShowDialog();
        FocusReturn.Restore(invoker);
    }

    private void HandleHelpAction(HelpPage page)
    {
        switch (page.Action)
        {
            case HelpAction.OpenSettings:
                OpenSettings(page.SettingsSectionId);
                break;
            case HelpAction.OpenDiagnostics:
                OnDiagnostics(this, new RoutedEventArgs());
                break;
            case HelpAction.OpenLogViewer:
                OnViewLog(this, new RoutedEventArgs());
                break;
        }
    }

    /// <summary>The current log file's text ("" when missing/unreadable) — the one read every support surface shares (S10 #89/#90/#93).</summary>
    private string ReadLogText()
    {
        try { return File.Exists(AppPaths.LogPath) ? File.ReadAllText(AppPaths.LogPath) : ""; }
        catch (Exception ex)
        {
            _log.Warn($"Log read failed: {ex.Message}");
            return "";
        }
    }

    /// <summary>Open the log file itself in the default text editor (S10 #93) — the Diagnostics window's "Open today's log".</summary>
    private void OpenTodaysLog()
    {
        try
        {
            if (!File.Exists(AppPaths.LogPath))
            {
                SetStatus(Strings.Get("status.there_s_no_log_file_yet"));
                return;
            }
            Process.Start(new ProcessStartInfo(AppPaths.LogPath) { UseShellExecute = true });
        }
        catch (Exception ex) { _log.Warn($"Open today's log failed: {ex.Message}"); }
    }

    /// <summary>
    /// Diagnostics (S8): the lite readout surface — runtime health
    /// (#78), Windows proxy (#77), memory (#74 incl. the suspend
    /// pair), and startup timings (#73) — composed from the Core
    /// models each time it opens or refreshes, so S10's fuller
    /// diagnostics can reuse the same pieces.
    /// </summary>
    private void OnDiagnostics(object sender, RoutedEventArgs e)
    {
        var invoker = FocusReturn.Capture();
        // S9 #84: the rollback offer rides along when the updater has
        // a usable previous installer (kept, on-disk, this arch).
        // v2.6.0: never in a portable copy — a rollback launches that
        // same Setup installer the portable gate exists to keep out.
        var rollbackPath = PortableUpdatePolicy.SetupInstallerAllowed(AppPaths.IsPortable)
            ? RollbackOffer.UsableInstallerPath(
                _settings.PreviousInstaller, AppPaths.UpdatesDir, UpdateService.ArchToken, File.Exists)
            : null;
        var rollbackLabel = rollbackPath is not null && _settings.PreviousInstaller is not null
            ? RollbackOffer.Describe(_settings.PreviousInstaller)
            : null;
        DiagnosticsWindow window = null!;
        window = new DiagnosticsWindow(
            BuildDiagnosticsReportAsync,
            rollbackLabel,
            rollbackPath is not null
                ? () => ReinstallPreviousVersion(rollbackPath, _settings.PreviousInstaller!.Version)
                : null,
            // S10 #90/#93: the support actions.
            onExportBundle: () => StartSupportBundleExport(window),
            onOpenLog: OpenTodaysLog,
            lastErrorProvider: () => LogReading.LastError(ReadLogText()),
            pageHealthProvider: RunPageHealthCheckAsync,
            onOpenFieldPass: () => OpenFieldPass(window),
            approvalAutoAcceptProvider: () => ApprovalAutoAcceptController.RunDiagnosticsAsync(Browser))
        { Owner = this };
        ThemeManager.ApplyTitleBar(window);
        ShellTextScaling.Apply(window, _settings.ShellFontScale);
        window.ShowDialog();
        FocusReturn.Restore(invoker);
    }

    /// <summary>
    /// Roll back (S9 #84): run the kept previous installer after a
    /// plain confirm — it reinstalls that version in place (sign-in
    /// and settings carry over, as with any in-place install), then
    /// the app exits so setup can take over. The kept-installer
    /// records are NOT rotated by a rollback: the newer installer
    /// stays in the current slot.
    /// </summary>
    private void ReinstallPreviousVersion(string installerPath, string version)
    {
        var answer = System.Windows.MessageBox.Show(this,
            Strings.Format("msg.reinstall_body", version),
            Strings.Get("msg.reinstall_previous_version"), MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
            return;
        try
        {
            Process.Start(new ProcessStartInfo(installerPath) { UseShellExecute = true });
            _log.Info($"Rollback: previous-version installer launched ({version}) — exiting so setup can take over");
        }
        catch (Exception ex)
        {
            _log.Warn($"Rollback installer launch failed: {ex.Message}");
            System.Windows.MessageBox.Show(this,
                Strings.Format("msg.reinstall_failed_body", installerPath),
                Strings.Get("msg.reinstall_previous_version"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ExitApp();
    }

    /// <summary>
    /// The Diagnostics Page health check: probe the main window's
    /// page through the bridge (PageScripts.ProbePageHealth) and let
    /// Core's PageHealth judge the markers. The probe only observes —
    /// it reads no message, draft, or card text and changes nothing
    /// on the page. Returns null when no page is loaded yet (the
    /// Diagnostics window says so and offers a re-run); a page that
    /// loads but whose bridge never answers yields the bridge-missing
    /// findings, which is itself the diagnosis.
    /// </summary>
    private async Task<IReadOnlyList<PageHealthFinding>?> RunPageHealthCheckAsync()
    {
        if (!_webReady || Browser.CoreWebView2 is null)
            return null;
        string? probeJson = null;
        try
        {
            var raw = await Browser.CoreWebView2.ExecuteScriptAsync(PageScripts.ProbePageHealth);
            if (raw is not null && raw != "null")
                probeJson = JsonSerializer.Deserialize<string>(raw);
        }
        catch (Exception ex) { _log.Warn($"Page health probe failed: {ex.Message}"); }
        var findings = PageHealth.Evaluate(PageHealth.TryParseProbe(probeJson));
        // Statuses only in the log — never the page's content (the
        // probe carries none to begin with).
        _log.Info("Page health: " + string.Join("; ",
            findings.Select(f => $"{PageHealth.FeatureName(f.Feature)}={PageHealth.StatusWord(f.Status)}")));
        return findings;
    }

    private Task<string> BuildDiagnosticsReportAsync() => BuildDiagnosticsReportAsync(redactLocalPaths: false);

    private async Task<string> BuildDiagnosticsReportAsync(bool redactLocalPaths)
    {
        var profileDir = _profileDir;
        var appDataDir = AppPaths.RootDir;
        var sizes = await Task.Run(() => new (string Label, long? Bytes)[]
        {
            ("Active profile data", ProfileDataInfo.MeasureFolderBytes(profileDir)),
            ("Settings & app data", ProfileDataInfo.MeasureFolderBytes(appDataDir)),
        });
        return DiagnosticsReport.Compose(BuildDiagnosticsData(sizes, redactLocalPaths));
    }

    private DiagnosticsData BuildDiagnosticsData(
        IReadOnlyList<(string Label, long? Bytes)> dataSizes,
        bool redactLocalPaths = false)
    {
        MemorySnapshot? currentMemory = null;
        if (_webReady)
        {
            try { currentMemory = MemoryCollector.Collect(Browser.CoreWebView2.Environment); }
            catch (Exception ex) { _log.Warn($"Diagnostics memory collection failed: {ex.Message}"); }
        }
        List<StartupTimings> runs = new();
        try { runs = StartupTimingsStore.Load(AppPaths.StartupTimingsPath); }
        catch (Exception ex) { _log.Warn($"Diagnostics startup-timings read failed: {ex.Message}"); }
        var logText = ReadLogText();
        return new DiagnosticsData
        {
            AppVersion = $"{typeof(App).Assembly.GetName().Version}",
            SafeMode = _safeMode,
            SettingsPath = AppPaths.SettingsPath,
            LogPath = AppPaths.LogPath,
            ProfileDir = _profileDir,
            RedactLocalPaths = redactLocalPaths,
            RedactProfileName = redactLocalPaths,
            Runtime = _runtimeHealth ?? RuntimeHealthCheck.EvaluateCurrent(),
            Proxy = ProxyReader.Read(),
            Memory = currentMemory,
            MemoryBeforeSuspend = _memBeforeSuspend,
            MemoryAfterResume = _memAfterResume,
            StartupRuns = runs,
            LastLaunchMeasurement = _lastLaunchMeasurement,
            // S10 #89: the full-panel facts.
            Architecture = $"{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}",
            WindowsVersion = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            DotNetVersion = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            ActiveProfileName = _settings.Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId)?.Name
                                ?? _settings.ActiveProfileId,
            UpdateChannelLabel = UpdateChannelText.Label(_settings.UpdateChannel),
            AppLockOn = AppLock.IsLockActive(_settings),
            DataSizes = dataSizes,
            RecentErrors = redactLocalPaths
                ? LogReading.RecentErrors(logText, 5).Select(SupportBundle.RedactLocalPaths).ToList()
                : LogReading.RecentErrors(logText, 5),
            // R7 #164/#169: the language coverage report and the
            // announcement history, composed by Core from the merged
            // catalog and the recorded history.
            ActiveLanguageLine = $"{Strings.Current.Language} ({Strings.ActiveLanguageName})",
            LanguageCoverageLines = LocalizationCoverage.ReportLines(Strings.MergedTables()),
            RecentAnnouncements = _announcementHistory.Recent(10)
                .Select(AnnouncementHistory.DescribeLine).ToList(),
        };
    }

    // ───────────────────────── support bundle (S10 #90/#95) ─────────────────────────

    private void OnExportSupportBundle(object sender, RoutedEventArgs e) =>
        StartSupportBundleExport(this);

    /// <summary>
    /// Export the support bundle: preview first (exactly what's in
    /// it, plus the opt-in screenshot offer), then a save dialog,
    /// then the zip. The zip's contents are Core's
    /// <see cref="SupportBundle"/> set: manifest, diagnostics, the
    /// REDACTED log tail, bundle-sanitized settings (no lock record,
    /// no full URLs), and download history. Nothing is uploaded; the
    /// file lands where the user saves it.
    /// </summary>
    private async void StartSupportBundleExport(Window owner)
    {
        // The screenshot renders THIS window's own visual tree, so it
        // needs the window visible and unlocked — a locked window's
        // content never enters a bundle, by construction.
        var screenshotAvailable = IsVisible && !_isLocked && ActualWidth > 0 && ActualHeight > 0;
        var unavailableReason = _isLocked
            ? Strings.Get("main.shot_locked")
            : Strings.Get("main.shot_invisible");
        var preview = new SupportBundlePreviewWindow(
            screenshotAvailable,
            screenshotAvailable ? null : unavailableReason,
            CaptureMainWindowPng)
        { Owner = owner };
        ThemeManager.ApplyTitleBar(preview);
        ShellTextScaling.Apply(preview, _settings.ShellFontScale);
        if (preview.ShowDialog() != true || !preview.Confirmed)
            return;

        var save = new Microsoft.Win32.SaveFileDialog
        {
            Title = Strings.Get("ui.save_support_bundle"),
            FileName = SupportBundle.DefaultFileName(DateTimeOffset.Now),
            Filter = Strings.Get("dlg.filter_zip"),
            InitialDirectory = AppPaths.DownloadsHint,
        };
        if (save.ShowDialog(owner) != true)
            return;

        var includeScreenshot = preview.IncludeScreenshot;
        var screenshot = includeScreenshot ? preview.ScreenshotPng : null;
        var destinationPath = save.FileName;
        var temporaryBundlePath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            SetStatus("Preparing support bundle…");
            var version = $"{typeof(App).Assembly.GetName().Version}";
            var downloadsJson = DownloadHistoryStore.ExportJson(
                AppPaths.DownloadsHistoryPath, _settings.DownloadHistoryCap);
            var diagnosticsText = await BuildDiagnosticsReportAsync(redactLocalPaths: true);
            var logText = SupportBundle.LogExcerpt(ReadLogText());
            var settingsText = SupportBundle.SettingsJson(_settings);
            var manifestText = SupportBundle.ComposeManifest(version, DateTimeOffset.Now, includeScreenshot);

            await Task.Run(() =>
            {
                using (var stream = new FileStream(temporaryBundlePath, FileMode.CreateNew, FileAccess.Write))
                using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create))
                {
                    WriteBundleEntry(zip, SupportBundle.ManifestFile, manifestText);
                    WriteBundleEntry(zip, SupportBundle.DiagnosticsFile, diagnosticsText);
                    WriteBundleEntry(zip, SupportBundle.LogFile, logText);
                    WriteBundleEntry(zip, SupportBundle.SettingsFile, settingsText);
                    WriteBundleEntry(zip, SupportBundle.DownloadsFile, downloadsJson);
                    if (screenshot is { } png)
                    {
                        var entry = zip.CreateEntry(SupportBundle.ScreenshotFile);
                        using var entryStream = entry.Open();
                        entryStream.Write(png, 0, png.Length);
                    }
                }
                var archiveBytes = new FileInfo(temporaryBundlePath).Length;
                if (archiveBytes > SupportBundle.MaxArchiveBytes)
                    throw new InvalidDataException("The support bundle exceeds the 64 MB size limit.");
                File.Move(temporaryBundlePath, destinationPath, overwrite: true);
            });

            var fileCount = SupportBundle.Contents(includeScreenshot).Count;
            _log.Info($"Support bundle exported: {Path.GetFileName(destinationPath)} ({fileCount} files, screenshot {(includeScreenshot ? "included" : "not included")})");
            SetStatus(Strings.Get("status.support_bundle_saved"));
            Announcer.Polite(Strings.Get("ui.support_bundle_saved"));
        }
        catch (Exception ex)
        {
            _log.Error($"Support bundle export failed: {ex.Message}");
            System.Windows.MessageBox.Show(owner,
                Strings.Get("pr20.the_support_bundle_couldn_t_be_written_it_must_be_smaller_than_64"),
                Strings.Get("export_support_bundle_2"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryBundlePath))
                    File.Delete(temporaryBundlePath);
            }
            catch { /* best-effort cleanup; the target bundle is never a partial archive */ }
        }
    }

    private static void WriteBundleEntry(System.IO.Compression.ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(text);
    }

    /// <summary>
    /// Render THIS window's own visual tree to a PNG (S10 #95).
    /// RenderTargetBitmap draws the tree itself, not the screen, so
    /// other windows and the desktop cannot appear — and the caller
    /// shows the result for review before it enters any bundle.
    /// </summary>
    private byte[]? CaptureMainWindowPng()
    {
        try
        {
            var width = (int)Math.Ceiling(ActualWidth);
            var height = (int)Math.Ceiling(ActualHeight);
            if (width <= 0 || height <= 0)
                return null;
            if ((long)width * height > SupportBundle.MaxScreenshotPixels)
            {
                _log.Warn("Support screenshot declined because the window exceeds the 8-megapixel capture limit");
                return null;
            }
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(this);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            if (stream.Length > SupportBundle.MaxScreenshotBytes)
            {
                _log.Warn("Support screenshot declined because its PNG exceeds the 32 MB capture limit");
                return null;
            }
            return stream.ToArray();
        }
        catch (Exception ex)
        {
            _log.Warn($"Window screenshot capture failed: {ex.Message}");
            return null;
        }
    }

    private static void OpenExternal(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { /* no default browser configured etc. — nothing sensible to do */ }
    }
}
