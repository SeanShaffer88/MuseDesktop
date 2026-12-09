using MuseDesktop.Core;
using Xunit;

namespace MuseDesktop.Core.Tests;

// ───────────────────── approval alert sounds (2026-12-08) ─────────────────────

/// <summary>
/// The approval sound list (SEAN, 2026-12-08): four included sounds,
/// one default, and total repair of a stored name — an unknown name
/// resolves to the default instead of pointing the beep at a file
/// the app did not ship. The dedupe the feature rides on is the
/// approval policy's own: an appearance is judged once per card
/// (see ApprovalAttentionPolicyTests), so the sound can only ever
/// play once per new card, never once per poll.
/// </summary>
public class ApprovalSoundListTests
{
    [Fact]
    public void List_HoldsTheFourIncludedSounds()
    {
        Assert.Equal(4, ApprovalSounds.All.Count);
        Assert.Equal(
            new[] { "Bell", "Chime", "Ding", "TwoTone" },
            ApprovalSounds.All.Select(s => s.Name).ToArray());
    }

    [Fact]
    public void List_NamesFilesAndLabelsUniquely()
    {
        Assert.Equal(ApprovalSounds.All.Count, ApprovalSounds.All.Select(s => s.Name).Distinct().Count());
        Assert.Equal(ApprovalSounds.All.Count, ApprovalSounds.All.Select(s => s.FileName).Distinct().Count());
        Assert.All(ApprovalSounds.All, s => Assert.EndsWith(".wav", s.FileName));
        Assert.All(ApprovalSounds.All, s => Assert.StartsWith("approval.sound_", s.LabelKey));
    }

    [Fact]
    public void Default_IsBell_AndIsOnTheList()
    {
        Assert.Equal("Bell", ApprovalSounds.DefaultName);
        Assert.Contains(ApprovalSounds.All, s => s.Name == ApprovalSounds.DefaultName);
    }

    [Fact]
    public void Resolve_KnownNameReturnsThatSound()
    {
        Assert.Equal("chime.wav", ApprovalSounds.Resolve("Chime").FileName);
        Assert.Equal("twotone.wav", ApprovalSounds.Resolve("TwoTone").FileName);
    }

    [Fact]
    public void Resolve_IgnoresCasing()
    {
        Assert.Equal("Ding", ApprovalSounds.Resolve("ding").Name);
        Assert.Equal("Ding", ApprovalSounds.Resolve("DING").Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Kazoo")]
    [InlineData("../../evil.wav")]
    public void Resolve_UnknownNameReturnsTheDefault(string? name)
    {
        Assert.Equal(ApprovalSounds.DefaultName, ApprovalSounds.Resolve(name).Name);
    }

    [Fact]
    public void Sanitize_ReturnsTheCanonicalName()
    {
        Assert.Equal("Chime", ApprovalSounds.Sanitize("chime"));
        Assert.Equal("Bell", ApprovalSounds.Sanitize("nope"));
        Assert.Equal("Bell", ApprovalSounds.Sanitize(null));
    }

    [Fact]
    public void IndexOfName_FollowsTheList()
    {
        for (var i = 0; i < ApprovalSounds.All.Count; i++)
            Assert.Equal(i, ApprovalSounds.IndexOfName(ApprovalSounds.All[i].Name));
        Assert.Equal(
            ApprovalSounds.IndexOfName(ApprovalSounds.DefaultName),
            ApprovalSounds.IndexOfName("unknown"));
    }
}

/// <summary>
/// The approval sound setting: Bell by default on a fresh install,
/// survives the JSON clone the Settings window edits, a settings
/// reset returns it to the default, and Sanitized repairs a stored
/// name that is not on the list.
/// </summary>
public class ApprovalSoundSettingsTests
{
    [Fact]
    public void Default_IsBell_AndTheBeepStaysOn()
    {
        var settings = new AppSettings();
        Assert.Equal("Bell", settings.ApprovalSoundName);
        Assert.True(settings.ApprovalBeepEnabled);
    }

    [Fact]
    public void Clone_RoundTripsTheChoice()
    {
        var settings = new AppSettings { ApprovalSoundName = "TwoTone" };
        Assert.Equal("TwoTone", settings.Clone().ApprovalSoundName);
    }

    [Fact]
    public void Reset_ReturnsTheSoundToTheDefault()
    {
        var settings = new AppSettings { ApprovalSoundName = "Ding" };
        SettingsReset.ApplyDefaults(settings);
        Assert.Equal(ApprovalSounds.DefaultName, settings.ApprovalSoundName);
    }

    [Fact]
    public void Sanitized_KeepsAListedName_AndRepairsAnUnknownOne()
    {
        Assert.Equal("Chime", new AppSettings { ApprovalSoundName = "Chime" }.Sanitized().ApprovalSoundName);
        Assert.Equal("Bell", new AppSettings { ApprovalSoundName = "Kazoo" }.Sanitized().ApprovalSoundName);
    }
}

/// <summary>
/// The shipped files and the wiring (source guards): every listed
/// sound is a real WAV in the shell project, the generator script
/// that makes them is in the repo, the csproj ships the folder, and
/// the alert, the picker, and the preview all route through the one
/// player and the one Core list.
/// </summary>
public class ApprovalSoundWiringTests
{
    private static string ShellFile(string name) =>
        File.ReadAllText(Path.Combine(RepoPaths.Root, "src", "MuseDesktop", name));

    private static string ShellSettingsWindow()
    {
        var shell = Path.Combine(RepoPaths.Root, "src", "MuseDesktop");
        var parts = Directory.GetFiles(shell, "SettingsWindow.*.cs")
            .Where(f => !f.EndsWith("SettingsWindow.xaml.cs", StringComparison.Ordinal))
            .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal);
        return ShellFile("SettingsWindow.xaml.cs") + string.Concat(parts.Select(File.ReadAllText));
    }

    [Fact]
    public void EveryListedSound_IsARealWavFileInTheShellProject()
    {
        foreach (var sound in ApprovalSounds.All)
        {
            var path = Path.Combine(RepoPaths.Root, "src", "MuseDesktop", "Sounds", sound.FileName);
            Assert.True(File.Exists(path), $"Missing sound file: {sound.FileName}");
            var bytes = File.ReadAllBytes(path);
            Assert.True(bytes.Length > 10_000, $"{sound.FileName} is too small to be a sound");
            Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(bytes, 8, 4));
        }
    }

    [Fact]
    public void GeneratorScript_IsInTheRepo()
    {
        var path = Path.Combine(RepoPaths.Root, "tools", "generate-approval-sounds.py");
        Assert.True(File.Exists(path), "The sound generator script is missing.");
    }

    [Fact]
    public void Project_ShipsTheSoundsFolder()
    {
        var csproj = ShellFile("MuseDesktop.csproj");
        Assert.Contains("Sounds\\*.wav", csproj);
        Assert.Contains("CopyToOutputDirectory", csproj);
    }

    [Fact]
    public void Alert_PlaysThePickedSoundThroughThePlayer()
    {
        var approvals = ShellFile("MainWindow.Approvals.cs");
        Assert.Contains("ApprovalSoundPlayer.Play(_settings.ApprovalSoundName", approvals);
        var player = ShellFile("ApprovalSoundPlayer.cs");
        Assert.Contains("ApprovalSounds.Resolve", player);
        Assert.Contains("Sounds", player);
    }

    [Fact]
    public void Settings_PickerExistsAndIsLoadedAndHarvested()
    {
        var xaml = ShellFile("SettingsWindow.xaml");
        Assert.Contains("ApprovalSoundCombo", xaml);
        Assert.Contains("ApprovalSoundPreviewButton", xaml);
        Assert.Contains("approval.sound_label", xaml);
        var code = ShellSettingsWindow();
        Assert.Contains("ApprovalSoundCombo.SelectedIndex = ApprovalSounds.IndexOfName(_working.ApprovalSoundName)", code);
        Assert.Contains("_working.ApprovalSoundName = ApprovalSounds.All[ApprovalSoundCombo.SelectedIndex].Name", code);
        Assert.Contains("target.ApprovalSoundName = source.ApprovalSoundName", code);
        Assert.Contains("OnApprovalSoundPreviewClick", code);
    }

    [Fact]
    public void Settings_ApplyCopiesTheSoundName()
    {
        var settings = ShellFile("MainWindow.Settings.cs");
        Assert.Contains("_settings.ApprovalSoundName = clone.ApprovalSoundName", settings);
    }
}
