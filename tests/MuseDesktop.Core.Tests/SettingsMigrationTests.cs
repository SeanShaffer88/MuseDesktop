using MuseDesktop.Core;
using Xunit;

namespace MuseDesktop.Core.Tests;

/// <summary>
/// The settings migration chain (SettingsMigrations): a schema 1
/// file (pre-v0.9.0) steps up to schema 2 and keeps every field both
/// schemas share; a schema 2 file loads as it stands; a schema above
/// 2 still refuses on import, in plain words; a migrated file saves
/// back at schema 2; a corrupt file still yields defaults with the
/// original preserved beside it.
/// </summary>
public class SettingsMigrationTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "musedesktop-migration-" + Guid.NewGuid().ToString("N"));

    public SettingsMigrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch { /* best effort */ }
    }

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    /// <summary>Write a settings file the way an old build wrote it: the app's own serializer, with the schema set by hand.</summary>
    private void WriteFile(AppSettings settings)
    {
        File.WriteAllText(SettingsPath, SettingsStore.Export(settings));
    }

    [Fact]
    public void Schema1File_MigratesTo2_AndKeepsSharedFields()
    {
        // Schema 1 is a pre-v0.9.0 file: it carries no FirstRunCompleted
        // flag, so the object that stands for it holds the default false.
        WriteFile(new AppSettings
        {
            SchemaVersion = 1,
            WindowWidth = 1440,
            ZoomFactor = 1.75,
            Theme = ThemeMode.Light,
            DownloadsFolder = "D:\\Downloads",
            FirstRunCompleted = false,
        });

        var loaded = SettingsStore.Load(SettingsPath);

        Assert.Equal(2, loaded.SchemaVersion);
        // The 1→2 step's one act: an upgrader is not a first run.
        Assert.True(loaded.FirstRunCompleted);
        // Every field both schemas share survives the step.
        Assert.Equal(1440, loaded.WindowWidth);
        Assert.Equal(1.75, loaded.ZoomFactor);
        Assert.Equal(ThemeMode.Light, loaded.Theme);
        Assert.Equal("D:\\Downloads", loaded.DownloadsFolder);
    }

    [Fact]
    public void Schema1File_SavesBackAtSchema2()
    {
        WriteFile(new AppSettings { SchemaVersion = 1, ZoomFactor = 1.5 });

        var loaded = SettingsStore.Load(SettingsPath);
        var outPath = Path.Combine(_dir, "saved.json");
        SettingsStore.Save(outPath, loaded);

        Assert.Contains("\"schemaVersion\": 2", File.ReadAllText(outPath));
        Assert.Equal(2, SettingsStore.Load(outPath).SchemaVersion);
    }

    [Fact]
    public void Schema2File_LoadsAsItStands()
    {
        // A schema 2 file with the wizard flag false is a genuine
        // first run (or a post-reset state): the chain must not
        // touch it.
        WriteFile(new AppSettings
        {
            SchemaVersion = 2,
            ZoomFactor = 1.25,
            FirstRunCompleted = false,
        });

        var loaded = SettingsStore.Load(SettingsPath);

        Assert.Equal(2, loaded.SchemaVersion);
        Assert.False(loaded.FirstRunCompleted);
        Assert.Equal(1.25, loaded.ZoomFactor);
    }

    [Fact]
    public void Chain_StepsSchema1_AndLeavesSchema2Alone()
    {
        var one = SettingsMigrations.Migrate(new AppSettings { SchemaVersion = 1 });
        Assert.Equal(2, one.SchemaVersion);
        Assert.True(one.FirstRunCompleted);

        var two = SettingsMigrations.Migrate(
            new AppSettings { SchemaVersion = 2, FirstRunCompleted = false });
        Assert.Equal(2, two.SchemaVersion);
        Assert.False(two.FirstRunCompleted);
    }

    [Fact]
    public void Schema1Import_Migrates_AndKeepsSharedFields()
    {
        var json = SettingsStore.Export(new AppSettings
        {
            SchemaVersion = 1,
            ZoomFactor = 1.75,
            Theme = ThemeMode.Light,
        });

        Assert.True(SettingsStore.TryImport(json, out var imported, out var error), error);
        Assert.NotNull(imported);
        Assert.Equal(2, imported!.SchemaVersion);
        Assert.True(imported.FirstRunCompleted);
        Assert.Equal(1.75, imported.ZoomFactor);
        Assert.Equal(ThemeMode.Light, imported.Theme);
    }

    [Fact]
    public void SchemaAbove2_ImportStillRefuses_InPlainWords()
    {
        var json = SettingsStore.Export(new AppSettings { SchemaVersion = 3 });

        Assert.False(SettingsStore.TryImport(json, out var imported, out var error));
        Assert.Null(imported);
        Assert.Contains("newer version", error);
    }

    [Fact]
    public void CorruptFile_StillYieldsDefaults_AndTheOriginalStands()
    {
        File.WriteAllText(SettingsPath, "{ this is not settings json");

        var loaded = SettingsStore.Load(SettingsPath);

        // Defaults, as the load path has always promised…
        Assert.Equal(1280, loaded.WindowWidth);
        // …and the damaged file is preserved beside the original,
        // never silently discarded.
        Assert.Single(Directory.GetFiles(_dir, "settings.json.corrupt-*"));
    }
}
