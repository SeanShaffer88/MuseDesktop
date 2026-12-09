namespace MuseDesktop.Core;

/// <summary>
/// Settings export / import at the file level (the transfer contract
/// behind the Settings window's Export and Import buttons). The file
/// shape is the app's own settings shape — <see cref="SettingsStore"/>
/// writes and reads it, so an export made by any build loads in any
/// other build that knows its schema.
///
/// The guarantees this class adds over a bare parse:
/// - A file from a NEWER settings schema is refused in plain words
///   (the check itself lives in <see cref="SettingsStore.TryImport"/>,
///   so every import path — this one, backup restore, full-data
///   restore — gets it). An older schema loads through the normal
///   load path (the migration chain steps it up to the current
///   schema, then <see cref="AppSettings.Sanitized"/> repairs it,
///   the same repair every startup load gets).
/// - An import never overwrites the current settings file blind: a
///   backup copy of the file as it stands is written FIRST, beside
///   it, and a backup that cannot be written stops the import —
///   nothing is written at all.
/// - A refused import leaves the current settings file byte-for-byte
///   whole.
///
/// Secrets: the settings file holds no passwords, tokens, or keys in
/// plain text. The only credential material in it is the app lock's
/// salted PBKDF2 record (salt + hash + iteration count — the same
/// record a plain settings load reads) and the per-profile PIN
/// records, which are salted hashes too. Those ride an export by
/// design — an import onto the user's own new PC keeps their lock —
/// and the Settings window offers the password-encrypted export for
/// files that leave the PC. No field is held back from export.
/// </summary>
public static class SettingsTransfer
{
    /// <summary>The backup file name for an import made at <paramref name="now"/> (local time), kept beside the settings file.</summary>
    public static string BackupFileName(DateTimeOffset now) =>
        $"settings-before-import-{now:yyyyMMdd-HHmmss-fff}.json";

    /// <summary>
    /// True when applying <paramref name="imported"/> in place of
    /// <paramref name="current"/> changes something the running app
    /// only reads at launch: the active profile (a profile switch
    /// restarts the app), the profile set itself, or the shell
    /// language (resolved at launch). The import result names this so
    /// the user learns a restart applies every change.
    /// </summary>
    public static bool RestartRecommended(AppSettings current, AppSettings imported) =>
        current.ActiveProfileId != imported.ActiveProfileId
        || current.UiLanguage != imported.UiLanguage
        || !current.Profiles.Select(p => p.Id).ToHashSet()
            .SetEquals(imported.Profiles.Select(p => p.Id));

    /// <summary>
    /// Write a backup copy of the settings file at
    /// <paramref name="settingsPath"/> beside it, named by
    /// <see cref="BackupFileName"/>. Returns false (with
    /// <paramref name="error"/>) when the file exists but the copy
    /// cannot be written — the caller must not import in that case.
    /// A missing settings file is a success with a null
    /// <paramref name="backupPath"/>: there is nothing to back up.
    /// </summary>
    public static bool WritePreImportBackup(
        string settingsPath, DateTimeOffset now,
        out string? backupPath, out string? error)
    {
        backupPath = null;
        error = null;
        if (!File.Exists(settingsPath))
            return true;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(settingsPath))!;
            Directory.CreateDirectory(dir);
            backupPath = Path.Combine(dir, BackupFileName(now));
            File.Copy(settingsPath, backupPath, overwrite: false);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            backupPath = null;
            return false;
        }
    }

    /// <summary>
    /// The full file-level import: read and validate the import file,
    /// back up the current settings file, then write the imported
    /// settings through the normal atomic save. On any refusal the
    /// current settings file is untouched and no backup is written.
    /// </summary>
    public static bool TryImportFile(
        string importPath, string settingsPath, DateTimeOffset now,
        out AppSettings? imported, out string? backupPath,
        out bool restartRecommended, out string? error)
    {
        imported = null;
        backupPath = null;
        restartRecommended = false;
        error = null;

        string json;
        try
        {
            json = File.ReadAllText(importPath);
        }
        catch (Exception ex)
        {
            error = $"That file couldn't be read: {ex.Message}";
            return false;
        }
        if (!SettingsStore.TryImport(json, out imported, out error) || imported is null)
            return false;

        var current = SettingsStore.Load(settingsPath);
        restartRecommended = RestartRecommended(current, imported);

        if (!WritePreImportBackup(settingsPath, now, out backupPath, out var backupError))
        {
            error = $"The current settings couldn't be backed up, so nothing was imported: {backupError}";
            imported = null;
            backupPath = null;
            restartRecommended = false;
            return false;
        }
        SettingsStore.Save(settingsPath, imported);
        return true;
    }
}
