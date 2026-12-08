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
    /// <summary>
    /// Fill the language section (#162/#165/#169/#170): the picker
    /// (System default, the built-in languages, then any imported
    /// pack that adds a language of its own — a pack replacing a
    /// built-in doesn't duplicate its row; picking the row picks the
    /// language, and the pack wins inside it), the four announcement
    /// switches from the working switches map, and the spacing combo.
    /// </summary>
    private void PopulateLanguageControls()
    {
        LanguageCombo.Items.Clear();
        _languageCodes.Clear();
        LanguageCombo.Items.Add(Strings.Get("ui.system_default"));
        _languageCodes.Add(null);
        foreach (var info in LanguageCatalog.BuiltIn)
        {
            LanguageCombo.Items.Add(info.NativeName == info.EnglishName
                ? info.NativeName
                : $"{info.NativeName} — {info.EnglishName}");
            _languageCodes.Add(info.Code);
        }
        foreach (var (code, pack) in Strings.Packs.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (_languageCodes.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
                continue;
            LanguageCombo.Items.Add(pack.DisplayName);
            _languageCodes.Add(code);
        }
        var selected = _working.UiLanguage is { } preference
            ? _languageCodes.FindIndex(c => string.Equals(c, preference, StringComparison.OrdinalIgnoreCase))
            : 0;
        LanguageCombo.SelectedIndex = selected >= 0 ? selected : 0;

        AnnouncementDownloadsCheck.IsChecked =
            AnnouncementSwitches.IsEnabled(_working.AnnouncementKindEnabled, AnnouncementKind.Downloads);
        AnnouncementUpdatesCheck.IsChecked =
            AnnouncementSwitches.IsEnabled(_working.AnnouncementKindEnabled, AnnouncementKind.Updates);
        AnnouncementTimersCheck.IsChecked =
            AnnouncementSwitches.IsEnabled(_working.AnnouncementKindEnabled, AnnouncementKind.Timers);
        AnnouncementFocusCheck.IsChecked =
            AnnouncementSwitches.IsEnabled(_working.AnnouncementKindEnabled, AnnouncementKind.Focus);

        var scale = ShellTextSpacing.Sanitize(_working.ShellTextSpacingScale);
        TextSpacingCombo.SelectedIndex = ShellTextSpacing.Options
            .Select((value, index) => (value, index))
            .First(t => t.value == scale).index;
        RefreshLanguagePackStatus();
    }
    /// <summary>The line under the pack buttons: what packs are installed, and a named warning for any file that failed validation at launch.</summary>
    private void RefreshLanguagePackStatus()
    {
        var parts = new List<string>();
        if (Strings.Packs.Count > 0)
            parts.Add(Strings.Format("settings.packs_installed",
                string.Join(", ", Strings.Packs.Values.Select(p => p.DisplayName))));
        if (Strings.SkippedPackFileNames.Count > 0)
            parts.Add(Strings.Format("settings.packs_skipped",
                string.Join(", ", Strings.SkippedPackFileNames)));
        LanguagePackStatus.Text = string.Join(" ", parts);
    }
    /// <summary>Export a blank pack (#165): the full English source as a template a translator can fill in.</summary>
    private void OnExportLanguagePack(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Strings.Get("dlg.export_pack_title"),
            Filter = Strings.Get("dlg.language_pack_filter"),
            FileName = LanguagePackFile.FileNameFor("xx-XX"),
            DefaultExt = ".json",
        };
        var invoker = FocusReturn.Capture();
        var chosen = dialog.ShowDialog(this) == true;
        FocusReturn.Restore(invoker);
        if (!chosen)
            return;
        try
        {
            File.WriteAllText(dialog.FileName, LanguagePackFile.ExportTemplate(StringCatalog.Source));
            LanguagePackStatus.Text = Strings.Get("settings.pack_exported");
        }
        catch (Exception ex)
        {
            _log.Warn($"Language pack export failed: {ex.Message}");
            LanguagePackStatus.Text = Strings.Get("settings.pack_export_failed");
        }
    }
    /// <summary>
    /// Import a pack (#165): the file is validated by Core before
    /// anything is written — a valid pack lands in the packs folder
    /// (a live, file-level action like the Privacy section's, so it
    /// stands even if the dialog is later cancelled) and the picker
    /// gains it at once; an invalid one changes nothing and the
    /// validator's plain-words reason is shown as-is.
    /// </summary>
    private void OnImportLanguagePack(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Strings.Get("dlg.import_pack_title"),
            Filter = Strings.Get("dlg.language_pack_filter"),
            DefaultExt = ".json",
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
            _log.Warn($"Language pack read failed: {ex.Message}");
            LanguagePackStatus.Text = Strings.Get("settings.pack_read_failed");
            return;
        }
        if (!LanguagePackFile.TryLoad(json, StringCatalog.Source, out var pack, out var error) || pack is null)
        {
            System.Windows.MessageBox.Show(this, error ?? Strings.Get("settings.pack_invalid"),
                Strings.Get("msg.language_pack"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            Directory.CreateDirectory(AppPaths.LanguagePacksDir);
            File.WriteAllText(
                Path.Combine(AppPaths.LanguagePacksDir, LanguagePackFile.FileNameFor(pack.Language)),
                LanguagePackFile.Serialize(pack));
        }
        catch (Exception ex)
        {
            _log.Warn($"Language pack install failed: {ex.Message}");
            LanguagePackStatus.Text = Strings.Get("settings.pack_install_failed");
            return;
        }
        // Rebuild the localizer so the picker (and Diagnostics) see
        // the pack now; the working language choice is preserved —
        // the rebuild reads the app's stored settings, and the
        // picker's own selection is restored from the clone after.
        if (System.Windows.Application.Current is App app)
            Strings.Initialize(app.Settings);
        var chosenLanguage = _working.UiLanguage;
        PopulateLanguageControls();
        _working.UiLanguage = chosenLanguage;
        if (chosenLanguage is not null)
        {
            var index = _languageCodes.FindIndex(c =>
                string.Equals(c, chosenLanguage, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
                LanguageCombo.SelectedIndex = index;
        }
        LanguagePackStatus.Text = Strings.Format("settings.pack_imported", pack.DisplayName);
    }
}
