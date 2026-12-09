using MuseDesktop.Core;
using Xunit;

namespace MuseDesktop.Core.Tests;

/// <summary>
/// Settings export / import transfer contract: the export/import
/// pair itself is old (v0.4.0); these tests pin the guarantees the
/// transfer layer adds — an export→import round-trip at the file
/// level, a refused file (damaged, or from a newer settings schema)
/// leaves the current settings byte-for-byte whole, an older schema
/// loads through the normal repair path, a backup copy of the
/// current settings exists BEFORE an import writes (and holds the
/// pre-import values), and the restart flag names the launch-only
/// changes (active profile, profile set, shell language).
/// </summary>
public class SettingsTransferTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "musedesktop-transfer-" + Guid.NewGuid().ToString("N"));

    public SettingsTransferTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch { /* best effort */ }
    }

    private string SettingsPath => Path.Combine(_dir, "settings.json");
    private string ImportPath => Path.Combine(_dir, "import.json");

    private static readonly DateTimeOffset Now =
        new(2026, 12, 9, 10, 30, 0, TimeSpan.FromHours(-6));

    [Fact]
    public void ExportThenImport_RoundTripsValues_AndBackupHoldsTheOldOnes()
    {
        var current = new AppSettings { ZoomFactor = 1.25, Theme = ThemeMode.Light };
        SettingsStore.Save(SettingsPath, current);
        var beforeBytes = File.ReadAllText(SettingsPath);

        var exported = new AppSettings { ZoomFactor = 1.75, Theme = ThemeMode.Dark };
        File.WriteAllText(ImportPath, SettingsStore.Export(exported));

        Assert.True(SettingsTransfer.TryImportFile(
            ImportPath, SettingsPath, Now,
            out var imported, out var backupPath, out var restart, out var error), error);
        Assert.NotNull(imported);
        Assert.Equal(1.75, imported!.ZoomFactor);
        Assert.False(restart);

        // The settings file now holds the imported values…
        var after = SettingsStore.Load(SettingsPath);
        Assert.Equal(1.75, after.ZoomFactor);
        Assert.Equal(ThemeMode.Dark, after.Theme);

        // …and the backup copy — written before the import wrote —
        // holds the settings exactly as they stood.
        Assert.NotNull(backupPath);
        Assert.True(File.Exists(backupPath));
        Assert.Equal(beforeBytes, File.ReadAllText(backupPath!));
        Assert.Equal(1.25, SettingsStore.Load(backupPath!).ZoomFactor);
    }

    [Fact]
    public void BadFile_IsRefused_AndCurrentSettingsStayWhole()
    {
        var current = new AppSettings { ZoomFactor = 1.25 };
        SettingsStore.Save(SettingsPath, current);
        var beforeBytes = File.ReadAllText(SettingsPath);
        File.WriteAllText(ImportPath, "{ this is not settings json");

        Assert.False(SettingsTransfer.TryImportFile(
            ImportPath, SettingsPath, Now,
            out var imported, out var backupPath, out _, out var error));
        Assert.Null(imported);
        Assert.Null(backupPath);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal(beforeBytes, File.ReadAllText(SettingsPath));
        Assert.Empty(Directory.GetFiles(_dir, SettingsTransfer.BackupFileName(Now)));
    }

    [Fact]
    public void NewerSchema_IsRefused_AndCurrentSettingsStayWhole()
    {
        var current = new AppSettings { ZoomFactor = 1.25 };
        SettingsStore.Save(SettingsPath, current);
        var beforeBytes = File.ReadAllText(SettingsPath);
        File.WriteAllText(ImportPath,
            "{\"schemaVersion\":99,\"zoomFactor\":1.75}");

        Assert.False(SettingsTransfer.TryImportFile(
            ImportPath, SettingsPath, Now,
            out _, out var backupPath, out _, out var error));
        Assert.Contains("newer version", error);
        Assert.Null(backupPath);
        Assert.Equal(beforeBytes, File.ReadAllText(SettingsPath));

        // The refusal lives in the shared parse, so every import
        // path gets it.
        Assert.False(SettingsStore.TryImport(
            "{\"schemaVersion\":3}", out _, out var parseError));
        Assert.Contains("newer version", parseError);
    }

    [Fact]
    public void OlderSchema_LoadsThroughTheRepairPath()
    {
        SettingsStore.Save(SettingsPath, new AppSettings());
        File.WriteAllText(ImportPath,
            "{\"schemaVersion\":1,\"zoomFactor\":1.5,\"windowWidth\":50}");

        Assert.True(SettingsTransfer.TryImportFile(
            ImportPath, SettingsPath, Now,
            out var imported, out _, out _, out var error), error);
        Assert.Equal(1.5, imported!.ZoomFactor);
        // Sanitized repaired the impossible width, like any load.
        Assert.Equal(1280, imported.WindowWidth);
    }

    [Fact]
    public void CurrentSchema_Loads()
    {
        SettingsStore.Save(SettingsPath, new AppSettings());
        File.WriteAllText(ImportPath,
            "{\"schemaVersion\":2,\"zoomFactor\":1.5}");

        Assert.True(SettingsTransfer.TryImportFile(
            ImportPath, SettingsPath, Now,
            out var imported, out _, out _, out var error), error);
        Assert.Equal(1.5, imported!.ZoomFactor);
    }

    [Fact]
    public void ImportWithNoCurrentFile_SucceedsWithNoBackup()
    {
        File.WriteAllText(ImportPath,
            SettingsStore.Export(new AppSettings { ZoomFactor = 1.5 }));

        Assert.True(SettingsTransfer.TryImportFile(
            ImportPath, SettingsPath, Now,
            out var imported, out var backupPath, out _, out var error), error);
        Assert.Equal(1.5, imported!.ZoomFactor);
        Assert.Null(backupPath);
        Assert.True(File.Exists(SettingsPath));
    }

    [Fact]
    public void RestartRecommended_NamesLaunchOnlyChanges()
    {
        var current = new AppSettings();
        Assert.False(SettingsTransfer.RestartRecommended(
            current, new AppSettings { ZoomFactor = 1.5 }));

        // A different active profile: a profile switch restarts.
        var otherProfile = new AppSettings();
        otherProfile.Profiles.Add(new AccountProfile { Id = "work", Name = "Work" });
        otherProfile.ActiveProfileId = "work";
        Assert.True(SettingsTransfer.RestartRecommended(current, otherProfile));

        // A different shell language: resolved at launch.
        Assert.True(SettingsTransfer.RestartRecommended(
            current, new AppSettings { UiLanguage = "es-ES" }));
    }

    [Fact]
    public void ExportCarriesTheAppLockRecord_AsSaltAndHashOnly()
    {
        var s = new AppSettings();
        var record = AppLock.CreateRecord("correct horse 7");
        s.AppLockEnabled = true;
        s.AppLockSalt = record.SaltBase64;
        s.AppLockHash = record.HashBase64;
        s.AppLockIterations = record.Iterations;

        var json = SettingsStore.Export(s);
        Assert.DoesNotContain("correct horse", json);
        Assert.True(SettingsStore.TryImport(json, out var back, out var error), error);
        Assert.True(AppLock.HasValidRecord(back!));
    }
}
