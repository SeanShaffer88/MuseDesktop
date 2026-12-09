using MuseDesktop.Core;
using Xunit;

namespace MuseDesktop.Core.Tests;

// The in-app updater starts the downloaded Setup installer with
// Core's argument string. The installer is CrimsonInstall, whose
// command line is "--"-style: an unknown argument (the NSIS /S this
// replaced) makes it exit at once without installing, and a bare
// --silent with no --install opens its window instead of installing.
public class UpdateInstallerLaunchTests
{
    [Fact]
    public void SilentInstallArguments_AreTheCrimsonInstallSilentInstall() =>
        Assert.Equal("--install --silent --launch", UpdateInstallerLaunch.SilentInstallArguments);

    [Fact]
    public void SilentInstallArguments_CarryNoNsisFlags()
    {
        var tokens = UpdateInstallerLaunch.SilentInstallArguments.Split(' ');
        Assert.All(tokens, token => Assert.StartsWith("--", token));
    }
}
