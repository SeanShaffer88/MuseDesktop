namespace MuseDesktop.Core;

/// <summary>
/// What a portable copy may do to the host's shell integration
/// (v2.6.5). A portable copy leaves no trace on the host. Each rule
/// here names one shell surface and says if a portable copy may
/// write to it. The rules live here so the tests can pin them
/// without the shell.
/// </summary>
public static class PortableShellPolicy
{
    /// <summary>
    /// True when this copy may set and apply a taskbar Jump List:
    /// installed copies only. Windows stores the applied list in
    /// the host's %APPDATA%\Microsoft\Windows\Recent\
    /// AutomaticDestinations folder, keyed by the app identity.
    /// The PortableApps.com Launcher cannot redirect or clean that
    /// file, so a portable copy never applies a Jump List at all.
    /// </summary>
    public static bool JumpListAllowed(bool isPortable) => !isPortable;
}
