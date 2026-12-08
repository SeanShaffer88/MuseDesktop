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
    // ───────────────────────── update check (v0.2.0) ─────────────────────────

    private void OnCheckForUpdates(object sender, RoutedEventArgs e)
    {
        // S9 #81: once an update is known, the ⋯ item opens the in-app
        // update window (download + verify + install, or snooze). The
        // release page remains a button inside that window.
        if (_updateRelease is not null)
        {
            var invoker = FocusReturn.Capture();
            var window = new UpdateWindow(_updateRelease, _settings, _log, SaveSettings)
            { Owner = this };
            ShellTextScaling.Apply(window, _settings.ShellFontScale);
            window.ShowDialog();
            FocusReturn.Restore(invoker);
            return;
        }
        _ = CheckForUpdatesAsync(manual: true);
    }

    /// <summary>
    /// The automatic check's gate (v0.13.0, S9 #83): safe mode and the
    /// master switch first (unchanged), then Core's schedule — the
    /// frequency since the last check plus any active snooze. Manual
    /// checks never pass through here: the user asked, so they run.
    /// </summary>
    private void MaybeAutoCheckForUpdates()
    {
        if (!SafeModePolicy.ShouldCheckForUpdates(_safeMode, _settings.CheckForUpdates))
            return;
        if (!UpdateSchedule.ShouldAutoCheck(
                DateTimeOffset.UtcNow, updatesEnabled: true, _settings.UpdateCheckFrequency,
                _settings.LastUpdateCheckUtc, _settings.UpdateSnoozedUntilUtc))
            return;
        _ = CheckForUpdatesAsync(manual: false);
    }

    /// <summary>
    /// Runs the update check (UpdateService) and applies the outcome to
    /// the menu and status bar. Manual checks report every outcome;
    /// the automatic launch check only speaks up when an update exists.
    /// Every run stamps LastUpdateCheckUtc (the frequency gate's input).
    /// </summary>
    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_checkingUpdate)
            return;
        _checkingUpdate = true;
        try
        {
            if (manual)
                SetStatus(Strings.Get("status.checking_for_updates"));
            _settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
            var version = typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0);
            var outcome = await UpdateService.CheckAsync(version, _settings.UpdateChannel, _log);
            switch (outcome.Kind)
            {
                case UpdateOutcomeKind.Available when AppPaths.IsPortable:
                    // v2.6.0: a portable copy is notify-only — it never
                    // reaches the update window (which downloads and
                    // runs the Setup installer). The prompt offers the
                    // release's portable package download instead.
                    OfferPortableUpdate(outcome);
                    break;
                case UpdateOutcomeKind.Available:
                    _updateTag = outcome.Tag;
                    _updateUrl = outcome.Url;
                    _updateRelease = outcome.Release;
                    UpdateItem.Header = Strings.Format("ui.update_available", outcome.Tag);
                    UpdateItem.ToolTip = Strings.Get("ui.download_and_install_the_update_inside");
                    SetStatus(Strings.Format("announce.update.available", outcome.Tag));
                    // S6 #54: screen readers hear the update notice too.
                    Announcer.Kind(AnnouncementKind.Updates,
                        Strings.Format("announce.update.available", outcome.Tag ?? Strings.Get("announce.new_version")));
                    break;
                case UpdateOutcomeKind.UpToDate:
                    if (manual) SetStatus(Strings.Format("status.youre_up_to_date", version.ToString(3)));
                    break;
                case UpdateOutcomeKind.Unreachable:
                    if (manual) SetStatus(Strings.Get("status.couldn_t_check_for_updates_github_didn"));
                    break;
                case UpdateOutcomeKind.BadData:
                    if (manual) SetStatus(Strings.Get("status.couldn_t_read_the_update_information"));
                    break;
                default:
                    if (manual) SetStatus(Strings.Get("status.couldn_t_check_for_updates_are_you"));
                    break;
            }
            // Persist the check stamp (and anything the update window
            // changed) — SaveSettings is the window's ordinary path.
            SaveSettings();
        }
        finally
        {
            _checkingUpdate = false;
        }
    }

    /// <summary>
    /// The portable copy's update prompt (v2.6.0): a newer release
    /// exists, and the offer is the release's portable package
    /// download in the browser (Core's PortableUpdateOffer picks the
    /// .paf.exe asset, or the release page for releases that predate
    /// the package). Running that installer over this copy is the
    /// update — the package keeps the Data folder. Nothing is ever
    /// downloaded or run by the app itself in portable mode. Yes opens
    /// the download; No snoozes the reminder until tomorrow through
    /// the ordinary snooze setting, so the launch prompt never nags.
    /// The URL is never logged (version + kind only).
    /// </summary>
    private void OfferPortableUpdate(UpdateOutcome outcome)
    {
        var offer = outcome.Release is null ? null : PortableUpdateOffer.Create(outcome.Release);
        if (offer is null)
        {
            SetStatus(Strings.Get("status.couldn_t_read_the_update_information"));
            return;
        }
        SetStatus(Strings.Format("announce.update.available", outcome.Tag));
        Announcer.Kind(AnnouncementKind.Updates,
            Strings.Format("announce.update.available", outcome.Tag ?? Strings.Get("announce.new_version")));
        _log.Info($"Portable update offered: v{offer.Version} ({(offer.IsPackageDownload ? "package download" : "release page")})");
        var answer = System.Windows.MessageBox.Show(this,
            Strings.Format(PortableUpdatePolicy.PromptBodyKey, "v" + offer.Version),
            Strings.Get(PortableUpdatePolicy.PromptTitleKey),
            MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (answer == MessageBoxResult.Yes)
        {
            OpenExternal(offer.DownloadUrl);
        }
        else
        {
            _settings.UpdateSnoozedUntilUtc =
                UpdateSchedule.SnoozeUntil(DateTimeOffset.UtcNow, UpdateSnooze.Tomorrow);
            SaveSettings();
        }
    }
}
