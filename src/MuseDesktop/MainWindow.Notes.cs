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
    /// <summary>Quick note capture (R5 #148) — one dialog for the menu, the palette, and the global hotkey, filed under the active profile.</summary>
    private void ShowQuickNote()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        var dialog = new QuickNoteWindow { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            var notes = ProfileNotesStore.Load(AppPaths.NotesPath);
            if (notes.Add(_settings.ActiveProfileId, dialog.Text, DateTimeOffset.UtcNow) is not null)
            {
                ProfileNotesStore.Save(AppPaths.NotesPath, notes);
                SetStatus(Strings.Get("status.note_saved"));
            }
        }
        catch (Exception ex) { _log.Warn($"Quick note save failed: {ex.Message}"); }
    }

    /// <summary>The notebook window (R5 #148): the active profile's notes, with capture and delete riding delegates.</summary>
    private void OpenNotes(string? selectedNoteId = null)
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        var profileId = _settings.ActiveProfileId;
        var dialog = new NotesWindow(
            refresh: () => ProfileNotesStore.Load(AppPaths.NotesPath).NotesFor(profileId),
            newNote: ShowQuickNote,
            delete: id =>
            {
                var notes = ProfileNotesStore.Load(AppPaths.NotesPath);
                if (notes.Delete(profileId, id))
                    ProfileNotesStore.Save(AppPaths.NotesPath, notes);
            },
            selectedNoteId: selectedNoteId)
            { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
    }

    private void OnActivityCenter(object sender, RoutedEventArgs e) => OpenActivityCenter();

    private void OpenActivityCenter()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        if (!IsVisible)
            return;
        var dialog = new ActivityWindow { Owner = this };
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
    }

    /// <summary>The digest + dashboard window (R5 #146/#150): both reports build fresh from the local stores on every open — the digest is on-demand by definition, never cached, never scheduled.</summary>
    private void OpenProductivity(bool showStats)
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        var digest = WeeklyDigest.Build(
            WeeklyStatsStore.Load(AppPaths.WeeklyStatsPath), _settings,
            ReadingListStore.Load(AppPaths.ReadingListPath),
            ProfileNotesStore.Load(AppPaths.NotesPath),
            DownloadHistoryStore.Load(AppPaths.DownloadsHistoryPath, _settings.DownloadHistoryCap),
            CurrentWindowDescriptors().Count, DateTimeOffset.UtcNow);
        var dialog = new ProductivityWindow(showStats, digest.RenderText(),
            statsSource: () => StatsReport.Build(
                WeeklyStatsStore.Load(AppPaths.WeeklyStatsPath), _settings, DateTimeOffset.UtcNow),
            clearStats: () =>
            {
                try { File.Delete(AppPaths.WeeklyStatsPath); }
                catch (Exception ex) { _log.Warn($"Clearing weekly stats failed: {ex.Message}"); }
            })
            { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        ShellTextScaling.Apply(dialog, _settings.ShellFontScale);
        FocusReturn.ShowDialog(dialog);
    }

    // ─────────────────────── R5: menu handlers ───────────────────────

    private void OnQuickNote(object sender, RoutedEventArgs e) => ShowQuickNote();
    private void OnNotes(object sender, RoutedEventArgs e) => OpenNotes();
}
