using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MuseDesktop.Core;

namespace MuseDesktop;

public partial class SettingsWindow
{
    // ── #50 re-run the setup wizard against the working clone ──

    private void OnRunSetupWizard(object sender, RoutedEventArgs e)
    {
        HarvestControls();
        var wizard = new SetupWizardWindow(_working, markCompletedOnSkip: false) { Owner = this };
        if (FocusReturn.ShowDialog(wizard) == true)
            LoadControls(); // the wizard's four choices refresh this window
    }
    // ── #42 reset all settings (backup first, always) ──

    private void OnResetSettings(object sender, RoutedEventArgs e)
    {
        HarvestControls();
        var backupName = SettingsReset.BackupFileName(DateTimeOffset.Now);
        var backupPath = Path.Combine(AppPaths.RootDir, backupName);
        var invoker = FocusReturn.Capture();
        var confirm = System.Windows.MessageBox.Show(this,
            Strings.Format("set.reset_body", backupPath),
            Strings.Get("set.reset_caption"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            FocusReturn.Restore(invoker);
            return;
        }
        FocusReturn.Restore(invoker);
        try
        {
            Directory.CreateDirectory(AppPaths.RootDir);
            File.WriteAllText(backupPath, SettingsStore.Export(_working));
        }
        catch (Exception ex)
        {
            // No backup, no reset — forgiving means never destructive.
            ResetNote.Text = Strings.Format("set.reset_backup_write_failed", ex.Message);
            _log.Warn($"Settings reset aborted — backup failed: {ex.Message}");
            return;
        }
        SettingsReset.ApplyDefaults(_working);
        LoadControls();
        ResetNote.Text = Strings.Format("set.reset_done", backupName);
        _log.Info("Settings reset to defaults from Settings window (backup written first)");
    }
    // ── #72 guided reset ──

    private void OnOpenResetWizard(object sender, RoutedEventArgs e)
    {
        HarvestControls();
        var wizard = new ResetWizardWindow(_working, _privacy, _log) { Owner = this };
        ThemeManager.ApplyTitleBar(wizard);
        FocusReturn.ShowDialog(wizard);
        if (wizard.SettingsWereReset)
            LoadControls();
        // Site data may have been cleared from the wizard — refresh
        // the live rows either way.
        _ = RefreshSiteDataAsync();
    }
    // ── #79 rotating backups ──

    /// <summary>Rebuild the backup list: one row per kept backup (newest first), each with its own Restore.</summary>
    private void RefreshBackupRows()
    {
        BackupRows.Children.Clear();
        var catalog = BackupRotation.Catalog(BackupService.ExistingNames());
        if (catalog.Count == 0)
        {
            BackupRows.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = Strings.Get("ui.no_backups_yet_the_first_automatic_one"),
                Style = (Style)FindResource("Note"),
            });
            return;
        }
        foreach (var backup in catalog)
        {
            var label = new System.Windows.Controls.TextBlock
            {
                Text = Strings.Format("set.backup_row", Strings.Get(backup.Kind == "settings" ? "set.backup_kind_settings" : "set.backup_kind_downloads"), backup.Stamp.LocalDateTime),
                Width = 300,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var restore = new System.Windows.Controls.Button
            {
                Content = Strings.Get("ui.restore"),
                Width = 76,
                Margin = new Thickness(4, 0, 0, 0),
                Tag = backup,
                ToolTip = backup.Kind == "settings"
                    ? Strings.Get("set.backup_tip_settings")
                    : Strings.Get("set.backup_tip_downloads"),
            };
            restore.Click += OnRestoreBackup;
            var line = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                Margin = new Thickness(0, 2, 0, 2),
            };
            line.Children.Add(label);
            line.Children.Add(restore);
            BackupRows.Children.Add(line);
        }
    }
    private void OnBackupNow(object sender, RoutedEventArgs e)
    {
        HarvestControls();
        if (BackupService.CreateBackup(_log, automatic: false) is { } written)
        {
            BackupNote.Text = Strings.Format("set.backup_done", string.Join(", ", written));
            RefreshBackupRows();
        }
        else
        {
            BackupNote.Text = Strings.Get("ui.the_backup_couldn_t_be_written_the_log");
        }
    }
    private void OnRestoreBackup(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: BackupFileInfo backup })
            return;
        var path = Path.Combine(AppPaths.BackupsDir, backup.FileName);
        var invoker = FocusReturn.Capture();
        if (backup.Kind == "settings")
        {
            var confirm = System.Windows.MessageBox.Show(this,
                Strings.Format("set.restore_settings_body", backup.Stamp.LocalDateTime),
                Strings.Get("set.restore_settings_caption"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            FocusReturn.Restore(invoker);
            if (confirm != MessageBoxResult.Yes)
                return;
            string json;
            try { json = File.ReadAllText(path); }
            catch (Exception ex)
            {
                BackupNote.Text = Strings.Format("set.backup_read_failed", ex.Message);
                return;
            }
            if (!SettingsStore.TryImport(json, out var imported, out var error) || imported is null)
            {
                BackupNote.Text = Strings.Format("set.backup_not_settings", error);
                return;
            }
            CopySettingsInto(imported, _working);
            LoadControls();
            BackupNote.Text = Strings.Format("set.settings_restored", backup.Stamp.LocalDateTime);
            _log.Info($"Settings restored from rotating backup {backup.FileName}");
            return;
        }
        var confirmDownloads = System.Windows.MessageBox.Show(this,
            Strings.Format("set.restore_downloads_body", backup.Stamp.LocalDateTime),
            Strings.Get("set.restore_downloads_caption"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        FocusReturn.Restore(invoker);
        if (confirmDownloads != MessageBoxResult.Yes)
            return;
        try
        {
            Directory.CreateDirectory(AppPaths.RootDir);
            File.Copy(path, AppPaths.DownloadsHistoryPath, overwrite: true);
            BackupNote.Text = Strings.Format("set.downloads_restored", backup.Stamp.LocalDateTime);
            _log.Info($"Downloads history restored from rotating backup {backup.FileName}");
        }
        catch (Exception ex)
        {
            BackupNote.Text = Strings.Format("set.history_restore_failed", ex.Message);
        }
    }
    // ───────────────────────── full local-data backup / restore ─────────────────────────

    private void OnExportLocalData(object sender, RoutedEventArgs e)
    {
        HarvestControls();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "musedesktop-backup.musedata",
            Filter = "MuseDesktop data backup (*.musedata)|*.musedata|All files (*.*)|*.*",
            Title = "Export MuseDesktop full backup",
        };
        var invoker = FocusReturn.Capture();
        var chosen = dialog.ShowDialog(this) == true;
        FocusReturn.Restore(invoker);
        if (!chosen)
            return;

        invoker = FocusReturn.Capture();
        var encrypt = System.Windows.MessageBox.Show(this,
            Strings.Get("pr20.this_backup_contains_profile_settings_the_app_lock_password_hash") +
            Strings.Get("pr20.download_names_and_local_paths_notes_bookmarks_drafts_and_other_l") +
            Strings.Get("pr20.encrypt_it_with_a_password_yes_is_recommended_if_the_file_will_le") +
            Strings.Get("pr20.no_writes_a_readable_unencrypted_backup"),
            Strings.Get("pr20.export_full_backup_2"), MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
        FocusReturn.Restore(invoker);
        if (encrypt == MessageBoxResult.Cancel)
            return;

        string contents;
        try
        {
            contents = LocalDataBackup.Export(_working, DateTimeOffset.UtcNow);
            if (encrypt == MessageBoxResult.Yes)
            {
                var prompt = new PasswordPromptWindow(
                    "Choose a password for this encrypted backup. You'll need it to import the file — it can't be recovered.",
                    confirm: true) { Owner = this };
                if (FocusReturn.ShowDialog(prompt) != true)
                    return;
                contents = EncryptedExport.Encrypt(contents, prompt.Password);
            }
            File.WriteAllText(dialog.FileName, contents);
            LocalDataBackupNote.Text = encrypt == MessageBoxResult.Yes
                ? $"Encrypted full backup exported to {dialog.FileName}."
                : $"Full backup exported to {dialog.FileName} — unencrypted and readable by anyone who opens it.";
            _log.Info(encrypt == MessageBoxResult.Yes
                ? "Full local-data backup exported (encrypted)"
                : "Full local-data backup exported (unencrypted)");
        }
        catch (Exception ex)
        {
            _log.Warn("Full local-data backup export failed; private file paths and content were not logged.");
            LocalDataBackupNote.Text = Strings.Format("pr20.couldn_t_export_the_full_backup_0", ex.Message);
        }
    }
    private void OnImportLocalData(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "MuseDesktop data backup (*.musedata)|*.musedata|JSON files (*.json)|*.json|All files (*.*)|*.*",
            Title = "Import MuseDesktop full backup",
        };
        var invoker = FocusReturn.Capture();
        var chosen = dialog.ShowDialog(this) == true;
        FocusReturn.Restore(invoker);
        if (!chosen)
            return;
        try
        {
            if (new FileInfo(dialog.FileName).Length > LocalDataBackup.MaxCharacters * 2L)
            {
                LocalDataBackupNote.Text = Strings.Get("pr20.that_backup_is_too_large_to_import");
                return;
            }
            var json = File.ReadAllText(dialog.FileName);
            if (EncryptedExport.IsEncrypted(json))
            {
                var prompt = new PasswordPromptWindow(
                    "This backup is encrypted. Type its password to preview and import it:",
                    confirm: false) { Owner = this };
                if (FocusReturn.ShowDialog(prompt) != true)
                    return;
                if (!EncryptedExport.TryDecrypt(json, prompt.Password, out var plain, out _, out var decryptMessage)
                    || plain is null)
                {
                    LocalDataBackupNote.Text = decryptMessage ?? "That backup couldn't be decrypted.";
                    return;
                }
                json = plain;
            }

            if (!LocalDataBackup.TryImport(json, out var backup, out var error) || backup is null)
            {
                LocalDataBackupNote.Text = error ?? "That file isn't a usable MuseDesktop backup.";
                return;
            }
            if ((_activeDownloadCount?.Invoke() ?? 0) > 0)
            {
                LocalDataBackupNote.Text = Strings.Get("pr20.finish_or_cancel_all_downloads_before_staging_a_full_data_import");
                return;
            }

            var preview = LocalDataBackup.Preview(backup);
            invoker = FocusReturn.Capture();
            var confirm = System.Windows.MessageBox.Show(this,
                preview + Strings.Get("pr20.import_replaces_the_current_settings_and_local_records_it_is_stag") +
                Strings.Get("pr20.choose_ok_in_settings_to_apply_it_or_cancel_to_leave_the_current"),
                Strings.Get("pr20.preview_full_backup_import"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
            FocusReturn.Restore(invoker);
            if (confirm != MessageBoxResult.Yes)
                return;

            CopySettingsInto(backup.Settings, _working);
            LoadControls();
            PendingLocalDataRestore = backup;
            LocalDataBackupNote.Text = Strings.Get("pr20.backup_preview_accepted_nothing_is_written_yet_choose_ok_to_apply");
        }
        catch (Exception ex)
        {
            _log.Warn("Full local-data backup import failed; the selected file path and data were not logged.");
            LocalDataBackupNote.Text = Strings.Format("pr20.couldn_t_read_the_full_backup_0", ex.Message);
        }
    }
    // ───────────────────────── settings export / import (v0.4.0) ─────────────────────────

    private void OnExportSettings(object sender, RoutedEventArgs e)
    {
        HarvestControls();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "musedesktop-settings.json",
            Filter = Strings.Get("dlg.filter_json"),
            Title = Strings.Get("ui.export_musedesktop_settings"),
        };
        var invoker = FocusReturn.Capture();
        var chosen = dialog.ShowDialog(this) == true;
        FocusReturn.Restore(invoker);
        if (!chosen)
            return;
        // S7 #65: offer the encrypted form first (it's the safer
        // default for a file that may leave this PC). The unencrypted
        // warning is stated before the file is written, not after.
        invoker = FocusReturn.Capture();
        var encrypt = System.Windows.MessageBox.Show(this,
            Strings.Get("set.export_body") +
            (AppLock.HasValidRecord(_working) ? Strings.Get("set.export_body_hash") : "") + ".",
            Strings.Get("set.export_caption"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        FocusReturn.Restore(invoker);
        if (encrypt == MessageBoxResult.Cancel)
            return;
        string contents;
        if (encrypt == MessageBoxResult.Yes)
        {
            var prompt = new PasswordPromptWindow(
                Strings.Get("set.export_password_choose"),
                confirm: true) { Owner = this };
            if (FocusReturn.ShowDialog(prompt) != true)
                return;
            contents = EncryptedExport.Encrypt(SettingsStore.Export(_working), prompt.Password);
        }
        else
        {
            contents = SettingsStore.Export(_working);
        }
        try
        {
            File.WriteAllText(dialog.FileName, contents);
            ImportNote.Text = encrypt == MessageBoxResult.Yes
                ? Strings.Format("set.export_encrypted_done", dialog.FileName)
                : Strings.Format("set.export_plain_done", dialog.FileName);
            _log.Info(encrypt == MessageBoxResult.Yes
                ? "Settings exported (encrypted) from Settings window"
                : "Settings exported from Settings window");
        }
        catch (Exception ex)
        {
            _log.Warn($"Settings export failed: {ex.Message}");
            ImportNote.Text = Strings.Format("set.file_write_failed", ex.Message);
        }
    }
    private void OnImportSettings(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = Strings.Get("dlg.filter_json"),
            Title = Strings.Get("ui.import_musedesktop_settings"),
        };
        var invoker = FocusReturn.Capture();
        var chosen = dialog.ShowDialog(this) == true;
        FocusReturn.Restore(invoker);
        if (!chosen)
            return;
        string json;
        try
        {
            json = File.ReadAllText(dialog.FileName);
        }
        catch (Exception ex)
        {
            ImportNote.Text = Strings.Format("set.file_read_failed", ex.Message);
            return;
        }
        // S7 #65: an encrypted export is detected by its envelope and
        // asks for its password; wrong password and damaged file are
        // different messages, from Core's format code.
        if (EncryptedExport.IsEncrypted(json))
        {
            var prompt = new PasswordPromptWindow(
                Strings.Get("set.import_password_prompt"),
                confirm: false) { Owner = this };
            if (FocusReturn.ShowDialog(prompt) != true)
                return;
            if (!EncryptedExport.TryDecrypt(json, prompt.Password, out var plain, out _, out var decryptMessage)
                || plain is null)
            {
                ImportNote.Text = decryptMessage ?? Strings.Get("set.import_decrypt_failed");
                return;
            }
            json = plain;
        }
        if (!SettingsStore.TryImport(json, out var imported, out var error) || imported is null)
        {
            ImportNote.Text = error ?? Strings.Get("set.bundle_import_failed");
            return;
        }
        // The import replaces the saved settings when OK applies the
        // working clone, so the current saved file is backed up FIRST
        // (Core's transfer contract) — no backup, no import.
        if (!SettingsTransfer.WritePreImportBackup(AppPaths.SettingsPath, DateTimeOffset.Now, out var backupPath, out var backupError))
        {
            ImportNote.Text = Strings.Format("set.import_backup_failed", backupError);
            _log.Warn($"Settings import aborted — pre-import backup failed: {backupError}");
            return;
        }
        var restartRecommended = SettingsTransfer.RestartRecommended(_working, imported);
        CopySettingsInto(imported, _working);
        LoadControls();
        ImportNote.Text = restartRecommended
            ? Strings.Get("set.import_done_restart")
            : Strings.Get("ui.settings_imported_choose_ok_to_apply");
        _log.Info(backupPath is null
            ? "Settings imported from Settings window (no prior settings file to back up)"
            : $"Settings imported from Settings window (pre-import backup: {Path.GetFileName(backupPath)})");
    }
    /// <summary>Overwrite every field of <paramref name="target"/> with <paramref name="source"/>'s (the window keeps editing the same clone).</summary>
    private static void CopySettingsInto(AppSettings source, AppSettings target)
    {
        target.SchemaVersion = source.SchemaVersion;
        target.WindowLeft = source.WindowLeft;
        target.WindowTop = source.WindowTop;
        target.WindowWidth = source.WindowWidth;
        target.WindowHeight = source.WindowHeight;
        target.WindowMaximized = source.WindowMaximized;
        target.ZoomFactor = source.ZoomFactor;
        target.CloseToTray = source.CloseToTray;
        target.StartWithWindows = source.StartWithWindows;
        target.DownloadsFolder = source.DownloadsFolder;
        target.AskWhereToSave = source.AskWhereToSave;
        target.NotifyWhenDownloadCompletes = source.NotifyWhenDownloadCompletes;
        target.DownloadHistoryCap = source.DownloadHistoryCap;
        target.CollisionPolicy = source.CollisionPolicy;
        target.AlwaysOnTop = source.AlwaysOnTop;
        target.WindowPlacementByProfile = source.WindowPlacementByProfile;
        target.CheckForUpdates = source.CheckForUpdates;
        target.SuspendWhenInTray = source.SuspendWhenInTray;
        target.StartMinimizedToTray = source.StartMinimizedToTray;
        target.TraySuspendTimeout = source.TraySuspendTimeout;
        target.TraySingleClickRestore = source.TraySingleClickRestore;
        target.FlashTaskbarOnAttention = source.FlashTaskbarOnAttention;
        target.ApprovalBeepEnabled = source.ApprovalBeepEnabled;
        target.ApprovalSoundName = source.ApprovalSoundName;
        target.ApprovalToastEnabled = source.ApprovalToastEnabled;
        target.QuietHoursEnabled = source.QuietHoursEnabled;
        target.QuietHoursStartMinutes = source.QuietHoursStartMinutes;
        target.QuietHoursEndMinutes = source.QuietHoursEndMinutes;
        target.Profiles = source.Profiles;
        target.ActiveProfileId = source.ActiveProfileId;
        target.PendingProfileFolderDeletions = source.PendingProfileFolderDeletions;
        target.LastUrl = source.LastUrl;
        target.LastUrlByProfile = source.LastUrlByProfile;
        // S5 fields (appearance, Settings-window memory, first-run flag).
        target.Theme = source.Theme;
        target.AccentColor = source.AccentColor;
        // R6 fields: mode + accent + backdrop are the theme bundle
        // (#160) — they travel inside the settings export/import with
        // the rest of the round-2 face.
        target.CustomAccent = source.CustomAccent;
        target.Backdrop = source.Backdrop;
        target.TitleBarProfileTint = source.TitleBarProfileTint;
        target.Density = source.Density;
        target.ShellLayout = source.ShellLayout;
        target.TrayIconStyle = source.TrayIconStyle;
        target.TrayCountOverlay = source.TrayCountOverlay;
        target.ThemeLightStartMinutes = source.ThemeLightStartMinutes;
        target.ThemeDarkStartMinutes = source.ThemeDarkStartMinutes;
        target.ShellFontScale = source.ShellFontScale;
        target.ToolbarOrder = source.ToolbarOrder;
        target.ToolbarHidden = source.ToolbarHidden;
        target.SettingsLastSection = source.SettingsLastSection;
        target.SettingsWindowWidth = source.SettingsWindowWidth;
        target.SettingsWindowHeight = source.SettingsWindowHeight;
        target.FirstRunCompleted = source.FirstRunCompleted;
        // S6 fields (shortcut remaps, reduce motion, extended zoom).
        target.ShortcutOverrides = source.ShortcutOverrides;
        target.ReduceMotion = source.ReduceMotion;
        target.ExtendedZoomRange = source.ExtendedZoomRange;
        // S7 fields (the autofill toggle #68 — the password value
        // rides too, inert since R7F: always false after Sanitized —
        // and the app lock #64: the record travels with
        // exports/imports like everything else; a plain export
        // exposes the salted hash, never a password, and the
        // fail-open sanitize means a bad record can never lock
        // anyone out).
        target.PasswordAutosaveEnabled = source.PasswordAutosaveEnabled;
        target.GeneralAutofillEnabled = source.GeneralAutofillEnabled;
        target.AppLockEnabled = source.AppLockEnabled;
        target.AppLockSalt = source.AppLockSalt;
        target.AppLockHash = source.AppLockHash;
        target.AppLockIterations = source.AppLockIterations;
        target.AppLockOnTrayHide = source.AppLockOnTrayHide;
        // S9 fields (update channel/frequency/snooze, What's New
        // seen-state + opt-out, kept/previous installer records) —
        // state records travel with exports too: importing settings
        // onto the same PC keeps the rollback offer intact.
        target.UpdateChannel = source.UpdateChannel;
        target.UpdateCheckFrequency = source.UpdateCheckFrequency;
        target.LastUpdateCheckUtc = source.LastUpdateCheckUtc;
        target.UpdateSnoozedUntilUtc = source.UpdateSnoozedUntilUtc;
        target.LastSeenVersion = source.LastSeenVersion;
        target.ShowWhatsNew = source.ShowWhatsNew;
        target.KeptInstaller = source.KeptInstaller;
        target.PreviousInstaller = source.PreviousInstaller;
        // S11 fields (the global hotkey + the links toggle).
        target.GlobalHotkeyEnabled = source.GlobalHotkeyEnabled;
        target.GlobalHotkeyGesture = source.GlobalHotkeyGesture;
        target.RegisterProtocolLinks = source.RegisterProtocolLinks;
    }
}
