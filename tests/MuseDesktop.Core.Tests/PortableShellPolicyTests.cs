using MuseDesktop.Core;
using Xunit;

namespace MuseDesktop.Core.Tests;

// The portable shell rules: a portable copy leaves no trace on the
// host. Windows stores an applied Jump List in the host's
// %APPDATA%\Microsoft\Windows\Recent\AutomaticDestinations folder,
// and the PortableApps.com Launcher cannot clean that file up, so
// a portable copy never applies one.
public class PortableShellPolicyTests
{
    [Fact]
    public void JumpList_InstalledCopiesMayApply() =>
        Assert.True(PortableShellPolicy.JumpListAllowed(isPortable: false));

    [Fact]
    public void JumpList_PortableCopiesNeverApply() =>
        Assert.False(PortableShellPolicy.JumpListAllowed(isPortable: true));
}
