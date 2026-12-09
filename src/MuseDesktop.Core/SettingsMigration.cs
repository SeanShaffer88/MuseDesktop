namespace MuseDesktop.Core;

/// <summary>
/// The settings migration chain: an ordered set of steps, one per
/// schema lift, keyed by the schema a file carries. The load path
/// (<see cref="SettingsStore.Load"/>) and the import path
/// (<see cref="SettingsStore.TryImport"/>) run the chain after the
/// parse and before <see cref="AppSettings.Sanitized"/>: a file steps
/// up one schema at a time until it reaches
/// <see cref="SettingsStore.CurrentSchemaVersion"/>, and the next
/// save writes the current schema. A file already at the current
/// schema passes through untouched. A file ABOVE the current schema
/// never reaches the chain — the import gate refuses it first, and
/// the chain leaves it as it stands rather than guessing at fields
/// this build cannot know. Migration is not repair: a file that
/// fails to parse still follows the load path's preserve-and-defaults
/// route, and <see cref="AppSettings.Sanitized"/> still repairs bad
/// values after the chain has run.
/// </summary>
public static class SettingsMigrations
{
    /// <summary>One migration step: lifts a settings object from <see cref="FromVersion"/> to <c>FromVersion + 1</c>.</summary>
    private sealed record Step(int FromVersion, Action<AppSettings> Apply);

    // The chain, in order. Add the next step at the end when the
    // schema next rises; never edit a shipped step — a file in the
    // wild may still carry the schema it lifts from.
    private static readonly Step[] Steps =
    {
        new(1, Migrate1To2),
    };

    /// <summary>
    /// Step <paramref name="settings"/> up to the current schema, in
    /// order, and return it. A missing or zero schema reads as
    /// schema 1: the oldest files predate the marker's discipline.
    /// </summary>
    public static AppSettings Migrate(AppSettings settings)
    {
        if (settings.SchemaVersion < 1)
            settings.SchemaVersion = 1;
        foreach (var step in Steps)
        {
            if (settings.SchemaVersion == step.FromVersion)
                step.Apply(settings);
        }
        return settings;
    }

    // Schema 1 → 2 (v0.9.0): schema 2 is the v0.9.0 marker, and the
    // field it guards is FirstRunCompleted — the first-run wizard
    // flag the v0.9.0 build added. A schema 1 file is a pre-v0.9.0
    // file: it has no such flag, and its owner is an upgrader, not a
    // first run, so the step marks the wizard done (the same act the
    // shell performs at startup) and stamps schema 2. Every other
    // field both schemas share already carried by name through the
    // JSON parse; a field the old file lacks holds its default.
    private static void Migrate1To2(AppSettings settings)
    {
        settings.FirstRunCompleted = true;
        settings.SchemaVersion = 2;
    }
}
