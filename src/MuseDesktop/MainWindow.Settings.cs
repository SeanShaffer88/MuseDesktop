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
    // ───────────────────────── settings (v0.2.0) ─────────────────────────

    /// <summary>
    /// The Settings window's test-notification button (S10 #92): the
    /// tray shows the balloon (sent even under quiet hours/DND because
    /// the user asked) and the Core line reports the outcome — naming
    /// the suppression automatic notifications are under, if any.
    /// </summary>
    private string RunTestNotification()
    {
        var (suppression, shown) = _tray.ShowTestNotification();
        return SelfTestLines.Notification(suppression, shown);
    }

    private void OnSettings(object sender, RoutedEventArgs e) => OpenSettings();

    /// <summary>
    /// Open Settings, optionally landing on a section (S10 #91: the
    /// Help pages point at the section their fix lives in — the clone
    /// carries the section id into the window's own restore-scroll, and
    /// Cancel discards it like every other clone edit).
    /// </summary>
    private void OpenSettings(string? sectionId = null)
    {
        var clone = _settings.Clone();
        if (sectionId is not null && SettingsSearch.IsKnownSection(sectionId))
            clone.SettingsLastSection = sectionId;
        var dialog = new SettingsWindow(clone, _log, _privacyGateway,
            (workingClone, id) => SwitchToProfile(workingClone, id, activeDownloadsConfirmed: true),
            notificationTest: RunTestNotification,
            globalHotkeyStatus: () => _hotkeyManager?.StatusText ?? "",
            applyWorkspace: ApplyWorkspaceFromSettings,
            quickNoteHotkeyStatus: () => _noteHotkeyManager?.StatusText ?? "",
            quickAskHotkeyStatus: () => _quickAskHotkeyManager?.StatusText ?? "",
            openWeeklyDigest: () => OpenProductivity(showStats: false),
            openStatsDashboard: () => OpenProductivity(showStats: true),
            activeDownloadCount: () => _downloads.Snapshot().Count) { Owner = this };
        // S6 #56: closing Settings returns focus to whatever invoked it
        // (usually the page itself).
        var settingsAccepted = FocusReturn.ShowDialog(dialog) == true;
        // R5B #206: snippet edits inside the dialog are live (their
        // own store, like the Privacy section's actions), so the ⋯
        // list follows them even when the dialog itself is cancelled.
        RebuildSnippetsMenu();
        if (!settingsAccepted)
            return;

        var removedProfileIds = _settings.Profiles
            .Select(p => p.Id)
            .Where(id => clone.Profiles.All(p => p.Id != id))
            .ToList();

        _settings.CloseToTray = clone.CloseToTray;
        _settings.StartWithWindows = clone.StartWithWindows;
        _settings.StartMinimizedToTray = clone.StartMinimizedToTray;
        _settings.SuspendWhenInTray = clone.SuspendWhenInTray;
        _settings.TraySuspendTimeout = clone.TraySuspendTimeout;
        _settings.TraySingleClickRestore = clone.TraySingleClickRestore;
        _settings.FlashTaskbarOnAttention = clone.FlashTaskbarOnAttention;
        _settings.ApprovalBeepEnabled = clone.ApprovalBeepEnabled;
        _settings.ApprovalSoundName = clone.ApprovalSoundName;
        _settings.ApprovalToastEnabled = clone.ApprovalToastEnabled;
        _settings.QuietHoursEnabled = clone.QuietHoursEnabled;
        _settings.QuietHoursStartMinutes = clone.QuietHoursStartMinutes;
        _settings.QuietHoursEndMinutes = clone.QuietHoursEndMinutes;
        _settings.CheckForUpdates = clone.CheckForUpdates;
        // S9: update channel/frequency/snooze + What's New opt-out.
        // (State records — last check, last seen, kept installers —
        // are NOT adopted: they live outside the Settings dialog.)
        _settings.UpdateChannel = clone.UpdateChannel;
        _settings.UpdateCheckFrequency = clone.UpdateCheckFrequency;
        _settings.UpdateSnoozedUntilUtc = clone.UpdateSnoozedUntilUtc;
        _settings.ShowWhatsNew = clone.ShowWhatsNew;
        _settings.AskWhereToSave = clone.AskWhereToSave;
        _settings.NotifyWhenDownloadCompletes = clone.NotifyWhenDownloadCompletes;
        _settings.DownloadHistoryCap = clone.DownloadHistoryCap;
        _settings.CollisionPolicy = clone.CollisionPolicy;
        _settings.DownloadsFolder = clone.DownloadsFolder;
        _settings.ZoomFactor = clone.ZoomFactor;
        _settings.Profiles = clone.Profiles;
        _settings.ActiveProfileId = clone.ActiveProfileId;
        _settings.LastUrlByProfile = clone.LastUrlByProfile;
        _settings.PendingProfileFolderDeletions = clone.PendingProfileFolderDeletions;
        // R2: workspaces + their two choices ride the same adoption.
        // ActiveWorkspaceId / PendingWorkspaceApplyId are session
        // state (like the S9 records) and are NOT adopted.
        _settings.Workspaces = clone.Workspaces;
        _settings.StartupWorkspaceId = clone.StartupWorkspaceId;
        _settings.AutoSaveSession = clone.AutoSaveSession;
        // R3: profile groups, schedule rules, and the ask-vs-auto
        // choice ride the same adoption. The schedule HOLD is state
        // (like the S9 records) and is NOT adopted.
        _settings.ProfileGroups = clone.ProfileGroups;
        _settings.ProfileSwitchRules = clone.ProfileSwitchRules;
        _settings.ProfileScheduleAutoSwitch = clone.ProfileScheduleAutoSwitch;
        // R5B: the drafts switch (the per-profile conversation-view
        // fields ride the Profiles adoption above, like the zoom).
        _settings.DraftsAutosaveEnabled = clone.DraftsAutosaveEnabled;
        // v2.1.0: the draft meter switch rides the same adoption,
        // and turning it off retires the meter + offer immediately.
        _settings.DraftMeterEnabled = clone.DraftMeterEnabled;
        ApplyDraftMeterSetting();
        // v2.1.0: the follow-up chips switch rides along too; the
        // page is re-configured either way (off retires any bar).
        _settings.FollowUpChipsEnabled = clone.FollowUpChipsEnabled;
        ApplyFollowUpChipsSetting();
        // v2.1.0: the quick-attach strip switch rides along too;
        // the strip re-resolves (and re-reads) immediately.
        _settings.QuickAttachStripEnabled = clone.QuickAttachStripEnabled;
        _settings.QuickAttachIncludeScreenshots = clone.QuickAttachIncludeScreenshots;
        _settings.QuickAttachMaxFiles = clone.QuickAttachMaxFiles;
        RefreshQuickAttachStrip();
        // Quick ask: the feature switch rides along too — off
        // retires the hotkey registration on the Apply pass below
        // and hides the menu items; an open popup is left alone
        // (it is a live conversation, not chrome).
        _settings.QuickAskEnabled = clone.QuickAskEnabled;
        _settings.AlwaysOnTop = clone.AlwaysOnTop;
        // S5: appearance + Settings-window memory ride the same adoption.
        _settings.ShellLayout = clone.ShellLayout;
        _settings.Theme = clone.Theme;
        _settings.AccentColor = clone.AccentColor;
        _settings.ShellFontScale = clone.ShellFontScale;
        _settings.ToolbarOrder = clone.ToolbarOrder;
        _settings.ToolbarHidden = clone.ToolbarHidden;
        _settings.SettingsLastSection = clone.SettingsLastSection;
        _settings.SettingsWindowWidth = clone.SettingsWindowWidth;
        _settings.SettingsWindowHeight = clone.SettingsWindowHeight;
        _settings.FirstRunCompleted = clone.FirstRunCompleted;
        // S6: shortcut remaps, reduce motion, extended zoom range.
        _settings.ShortcutOverrides = clone.ShortcutOverrides;
        _settings.ReduceMotion = clone.ReduceMotion;
        _settings.ExtendedZoomRange = clone.ExtendedZoomRange;
        // S7: the autofill toggle (#68, applied live just below) and
        // the app-lock record + switches (#64 — write-through from the
        // Privacy section's own dialogs, adopted here like everything
        // else so Cancel in Settings discards a removal too). The
        // password-autosave value rides along only so the settings
        // file keeps its shape — since R7F it is always false after
        // Sanitized and is never applied to the web view.
        _settings.PasswordAutosaveEnabled = clone.PasswordAutosaveEnabled;
        _settings.GeneralAutofillEnabled = clone.GeneralAutofillEnabled;
        _settings.AppLockEnabled = clone.AppLockEnabled;
        _settings.AppLockSalt = clone.AppLockSalt;
        _settings.AppLockHash = clone.AppLockHash;
        _settings.AppLockIterations = clone.AppLockIterations;
        _settings.AppLockOnTrayHide = clone.AppLockOnTrayHide;
        // S11: the global hotkey (#96) and the musedesktop:// links
        // toggle (#99) — both take effect on OK below, not at the
        // next launch: the hotkey re-registers (freeing the old
        // combination) and the registration syncs to the toggle.
        _settings.GlobalHotkeyEnabled = clone.GlobalHotkeyEnabled;
        _settings.GlobalHotkeyGesture = clone.GlobalHotkeyGesture;
        _settings.RegisterProtocolLinks = clone.RegisterProtocolLinks;
        // R7: the language preference, the announcement switches, and
        // the text-spacing scale ride the same adoption. (Language
        // PACKS are files, written by the section's own Import button
        // like the Privacy section's actions — they are not clone
        // state, so they survive a Cancel, also like Privacy's.)
        _settings.UiLanguage = clone.UiLanguage;
        _settings.AnnouncementKindEnabled = clone.AnnouncementKindEnabled;
        _settings.ShellTextSpacingScale = clone.ShellTextSpacingScale;
        // R7B: the token ring's estimated limit — adopted here, and
        // the ring re-reads at once so the new limit shows immediately.
        _settings.Sanitized();
        if (_webReady)
        {
            // #68 live apply: the value is shared per WebView2
            // profile, so setting it on the running view covers the
            // profile (see DECISIONS). Password autosave is applied
            // as OFF unconditionally (R7F) — never from the setting.
            Browser.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            Browser.CoreWebView2.Settings.IsGeneralAutofillEnabled = _settings.GeneralAutofillEnabled;
        }
        Topmost = _settings.AlwaysOnTop;
        PinItem.IsChecked = _settings.AlwaysOnTop;
        Autostart.Sync(_settings.StartWithWindows);
        // S5 #43/#44/#45/#46 take effect immediately on OK.
        ThemeManager.Apply(_settings);
        _tray.RefreshAppearance();
        ApplyToolbarLayout();
        // R7 live apply: the localizer rebuilds from the adopted
        // settings — windows opened from now on speak the new
        // language, and the text-spacing half of ShellTextScaling's
        // pass below picks up the new scale for THIS window at once.
        // (This window's own strings were resolved when it was built;
        // they follow at the next launch — the Settings note and
        // DECISIONS say exactly that.)
        Strings.Initialize(_settings);
        ShellTextScaling.Apply(this, _settings.ShellFontScale);
        if (_webReady)
            Browser.ZoomFactor = EffectiveZoom();
        if (!_settings.SuspendWhenInTray)
            _tray.CancelPendingSuspend();
        SaveSettings();
        WakeHeldDownloads();
        ScheduleBandwidthGovernor();
        ReevaluateSchedules();
        RefreshProfileIndicator();
        // R2 #115: the workspace accent override re-applies over the
        // (possibly new) settings accent, and the ⋯ menu's list
        // follows the adopted workspaces.
        _workspaceAccentKey = null;
        ApplyWorkspaceAccent();
        RebuildWorkspacesMenu();
        RebuildSnippetsMenu();
        // R5B #201/#205 live apply: the page takes the (possibly
        // changed) profile's CSS right away.
        _ = ApplyPageStyleAsync();
        // S11 #96/#99 live apply (see the adoption above).
        _hotkeyManager?.Apply(_settings);
        // R5 #148: the quick-note hotkey re-registers on the same pass.
        _noteHotkeyManager?.Apply(_settings);
        // Quick ask: its registration follows the feature switch on
        // the same pass (off unregisters; on re-registers).
        _quickAskHotkeyManager?.Apply(_settings);
        ProtocolRegistration.Sync(_settings, _log);

        // Delete the data folders of profiles removed in the dialog. When
        // a folder can't be deleted now — it's the one this process is
        // running (WebView2 holds it open), or the delete fails — the id
        // is queued and the NEXT launch deletes it before any WebView2
        // environment exists (S3 #28).
        var queuedAny = false;
        foreach (var id in removedProfileIds)
        {
            if (AppPaths.ProfileDir(id) == _profileDir)
            {
                _log.Info($"Profile {id} removed while running; folder deletion deferred to next launch");
                Profiles.QueuePendingDeletion(_settings, id);
                queuedAny = true;
                continue;
            }
            try
            {
                var dir = AppPaths.ProfileDir(id);
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
                _log.Info($"Removed profile {id}; deleted its data folder");
            }
            catch (Exception ex)
            {
                _log.Warn($"Removing profile {id} folder failed (deferred to next launch): {ex.Message}");
                Profiles.QueuePendingDeletion(_settings, id);
                queuedAny = true;
            }
        }
        if (queuedAny)
        {
            try { SettingsStore.Save(AppPaths.SettingsPath, _settings); }
            catch (Exception ex) { _log.Warn($"Saving deferred-deletion queue failed: {ex.Message}"); }
        }
        _log.Info("Settings updated");
    }

    /// <summary>
    /// Settings' "Apply now" for a workspace (R2 #120): the same
    /// adoption shape as the profile switch — take the dialog's
    /// workspace state into the live settings, persist, then apply.
    /// The dialog closes itself afterwards, like the switch does.
    /// </summary>
    private void ApplyWorkspaceFromSettings(AppSettings workingClone, string workspaceId)
    {
        _settings.Workspaces = workingClone.Workspaces;
        _settings.StartupWorkspaceId = workingClone.StartupWorkspaceId;
        _settings.AutoSaveSession = workingClone.AutoSaveSession;
        _settings.Sanitized();
        SaveSettings();
        if (Workspaces.Find(_settings, workspaceId) is { } ws)
            ApplyWorkspace(ws, activate: true);
    }

    /// <summary>
    /// Profile switching restarts the app: a WebView2 environment is bound to
    /// its data folder for the process lifetime. Persists the dialog's
    /// profile state, relaunches detached after a short delay (the single-
    /// instance mutex frees as this process exits), and exits.
    /// </summary>
    private void SwitchToProfile(
        AppSettings workingClone, string targetProfileId, bool fromSchedule = false,
        bool activeDownloadsConfirmed = false)
    {
        if (!fromSchedule && !activeDownloadsConfirmed && _downloads.IsActive)
        {
            var activeDownloadCount = _downloads.Snapshot().Count;
            var answer = System.Windows.MessageBox.Show(this,
                Strings.Format("pr20.switch_profiles_and_restart_musedesktop_0_active_download_s_will", activeDownloadCount),
                Strings.Get("active_downloads"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
                return;
        }
        _settings.Profiles = workingClone.Profiles;
        // R3 #123/#127: a switch launched from the Settings dialog
        // also adopts its group + schedule edits (for menu/tray/palette
        // switches the "clone" IS the live settings — a no-op there).
        _settings.ProfileGroups = workingClone.ProfileGroups;
        _settings.ProfileSwitchRules = workingClone.ProfileSwitchRules;
        _settings.ProfileScheduleAutoSwitch = workingClone.ProfileScheduleAutoSwitch;
        _settings.ActiveProfileId = targetProfileId;
        if (!fromSchedule)
        {
            // R3 #123: a switch the user chose by hand holds the
            // schedule off the chosen profile until the current
            // window ends (or the next one begins) — manual wins.
            ProfileSchedule.RecordManualSwitch(_settings, targetProfileId, DateTimeOffset.Now);
        }
        _settings.Sanitized();
        SaveSettings();
        _log.Info($"Switching to profile {targetProfileId}; restarting");
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                Process.Start(new ProcessStartInfo(
                    "cmd.exe",
                    $"/c timeout /t 2 /nobreak > NUL & start \"\" \"{exe}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden,
                });
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Profile-switch relaunch failed (start the app manually): {ex.Message}");
        }
        ExitApp();
    }

    /// <summary>
    /// The ⋯ menu / tray "Switch profile" action (S3 #25): confirms, then
    /// runs the exact same persist-and-restart flow as the Settings
    /// switch. The clone argument SwitchToProfile expects is the live
    /// settings here — it only reads the profile list from it.
    /// </summary>
    private void SwitchToProfileFromMenu(string targetProfileId, bool fromSchedule = false)
    {
        var target = _settings.Profiles.FirstOrDefault(p => p.Id == targetProfileId);
        if (target is null || targetProfileId == _settings.ActiveProfileId)
            return;
        if (fromSchedule)
        {
            // The schedule already asked (or auto mode is on): no
            // second confirmation, and no manual hold is recorded.
            SwitchToProfile(_settings, targetProfileId, fromSchedule: true);
            return;
        }
        var invoker = FocusReturn.Capture();
        var activeDownloadCount = _downloads.Snapshot().Count;
        var downloadWarning = activeDownloadCount == 0
            ? ""
            : $"\n\n{activeDownloadCount} active download(s) will stop during restart; check Downloads before retrying any partial file.";
        var confirm = System.Windows.MessageBox.Show(this,
            Strings.Format("pr20.switch_to_profile_0", target.Name) +
            Strings.Get("pr20.musedesktop_restarts_now_with_that_profile_s_sign_in") + downloadWarning,
            Strings.Get("msg.switch_profile"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            FocusReturn.Restore(invoker);
            return;
        }
        SwitchToProfile(_settings, targetProfileId, activeDownloadsConfirmed: activeDownloadCount > 0);
    }

    /// <summary>Rebuild the ⋯ menu's Switch-profile submenu (S3 #25): active checked + disabled, accent dot as a real colored ellipse. R3: archived profiles are hidden (#130), profiles with avatars lead with their glyph (#121), and groups gather their members under a heading (#127) when any exist.</summary>
    private void RebuildSwitchProfileMenu()
    {
        SwitchProfileItem.Items.Clear();
        var visible = Profiles.VisibleProfiles(_settings);
        SwitchProfileItem.IsEnabled = visible.Count > 1;
        var placed = new HashSet<string>();
        foreach (var group in _settings.ProfileGroups)
        {
            var members = ProfileGroups.VisibleMembers(_settings, group.Id);
            if (members.Count == 0)
                continue;
            var header = new MenuItem { Header = group.Name };
            foreach (var member in members)
            {
                header.Items.Add(BuildSwitchProfileMenuItem(member));
                placed.Add(member.Id);
            }
            SwitchProfileItem.Items.Add(header);
        }
        foreach (var p in visible)
        {
            if (placed.Contains(p.Id))
                continue;
            SwitchProfileItem.Items.Add(BuildSwitchProfileMenuItem(p));
        }
    }

    /// <summary>One switchable profile row (S3 #25 shape, R3 label): glyph-or-dot label, accent ellipse, click switches with the usual confirm.</summary>
    private MenuItem BuildSwitchProfileMenuItem(AccountProfile p)
    {
        var id = p.Id;
        var item = new MenuItem
        {
            Header = Profiles.DisplayLabel(p),
            IsChecked = id == _settings.ActiveProfileId,
            IsEnabled = id != _settings.ActiveProfileId,
        };
        if (ProfileColors.HexFor(p.DisplayColor) is { } hex)
        {
            item.Icon = new System.Windows.Shapes.Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = new System.Windows.Media.SolidColorBrush(
                    (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex)),
            };
        }
        item.Click += (_, _) => SwitchToProfileFromMenu(id);
        return item;
    }

    /// <summary>Shows the active profile name in the ⋯ menu and tray tooltip when more than one switchable profile exists.</summary>
    private void RefreshProfileIndicator()
    {
        var active = _settings.Profiles.FirstOrDefault(p => p.Id == _settings.ActiveProfileId);
        var multi = Profiles.VisibleProfiles(_settings).Count > 1;
        ProfileItem.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        ProfileSeparator.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        if (multi && active is not null)
            ProfileItem.Header = Strings.Format("ui.profile_prefix", Profiles.DisplayLabel(active));
        _tray.SetText(multi && active is not null ? $"MuseDesktop — {Profiles.DisplayLabel(active)}" : "MuseDesktop");
        // S4 #37: the tray icon carries the active profile's tint.
        _tray.SetProfileColor(active?.DisplayColor);
        RebuildSwitchProfileMenu();
        ApplyWindowTitle();
        // S4 #33: the Jump List mirrors the profile list.
        JumpListBuilder.Apply(_settings, _log);
    }
}
