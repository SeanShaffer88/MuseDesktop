namespace MuseDesktop.Core;

// ─────────────────────── approval alert sounds ───────────────────────

/// <summary>
/// One approval alert sound that ships with the app: the stored
/// setting name, the file name inside the app's Sounds folder, and
/// the catalog key of the display name the Settings picker shows.
/// </summary>
public sealed record ApprovalSound(string Name, string FileName, string LabelKey);

/// <summary>
/// The fixed list of sounds the approval alert can play (SEAN,
/// 2026-12-08): the beep setting (<see cref="AppSettings.ApprovalBeepEnabled"/>)
/// stays the on/off switch, and this list is what it plays. The
/// files are synthesized by tools/generate-approval-sounds.py and
/// ship beside the exe; nothing is downloaded. A stored name that
/// is not on the list — a hand-edited or corrupt settings file —
/// resolves to the default, so a bad value can never silence the
/// alert or point playback at a file the app did not ship.
/// </summary>
public static class ApprovalSounds
{
    /// <summary>The sound a fresh install plays, and the fallback for an unknown stored name.</summary>
    public const string DefaultName = "Bell";

    /// <summary>The included sounds, in the order the Settings picker shows them.</summary>
    public static IReadOnlyList<ApprovalSound> All { get; } = new[]
    {
        new ApprovalSound("Bell", "bell.wav", "approval.sound_bell"),
        new ApprovalSound("Chime", "chime.wav", "approval.sound_chime"),
        new ApprovalSound("Ding", "ding.wav", "approval.sound_ding"),
        new ApprovalSound("TwoTone", "twotone.wav", "approval.sound_twotone"),
    };

    /// <summary>The sound a stored name means: the list entry with that name (any casing), or the default when the name is null, empty, or unknown.</summary>
    public static ApprovalSound Resolve(string? name) =>
        All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? All.First(s => s.Name == DefaultName);

    /// <summary>The canonical stored name for a value: the resolved sound's name, so repairs land on a name the list actually holds.</summary>
    public static string Sanitize(string? name) => Resolve(name).Name;

    /// <summary>The picker index of the sound a stored name means (the default's index for an unknown name).</summary>
    public static int IndexOfName(string? name)
    {
        var sound = Resolve(name);
        for (var i = 0; i < All.Count; i++)
            if (All[i].Name == sound.Name)
                return i;
        return 0; // unreachable: Resolve always returns a list entry
    }
}
