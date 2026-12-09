using System.IO;
using System.Media;
using MuseDesktop.Core;

namespace MuseDesktop;

/// <summary>
/// Plays the included approval sounds (SEAN, 2026-12-08). One
/// shared <see cref="SoundPlayer"/> serves the approval alert and
/// the Settings preview, so the two can never disagree about how a
/// sound plays. The file is loaded synchronously on purpose: a
/// missing or corrupt file then fails HERE, where the caller hears
/// about it through <paramref name="warn"/> — one log line, no
/// sound, and never a crash. Playback itself adds no channel that
/// could answer a card; it only makes noise.
/// </summary>
internal static class ApprovalSoundPlayer
{
    private static readonly SoundPlayer Player = new();

    /// <summary>Play the sound a stored setting name means (an unknown name plays the default). Failures go to <paramref name="warn"/> as one line and end in silence.</summary>
    public static void Play(string? soundName, Action<string> warn)
    {
        var sound = ApprovalSounds.Resolve(soundName);
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Sounds", sound.FileName);
            if (!File.Exists(path))
            {
                warn($"Approval sound file is missing ({sound.FileName}); no sound played.");
                return;
            }
            Player.SoundLocation = path;
            Player.Load();
            Player.Play();
        }
        catch (Exception ex)
        {
            warn($"Approval sound failed: {ex.Message}");
        }
    }
}
