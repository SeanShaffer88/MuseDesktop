namespace MuseDesktop.Core;

/// <summary>
/// The app's command-line surface (S3 #23; completed by S11 #100):
/// the flags the app itself launches with. Unknown arguments are
/// tolerated (collected, never fatal) so a stray argument from a
/// shortcut or a future flag can never stop the app from starting.
/// Two flags are process-level information, not actions:
/// <see cref="ShowHelp"/> and <see cref="ShowVersion"/> are answered
/// by the launching process itself, before single-instance — they
/// never wake or disturb a running instance. Everything actionable
/// becomes a <see cref="LaunchIntent"/> (see
/// <see cref="LaunchIntent.FromCommandLine"/>), the one model the
/// running instance applies, whether the launch was a shortcut, a
/// Jump List task, a <c>musedesktop://</c> link, or a script.
/// </summary>
public sealed class CommandLineOptions
{
    /// <summary>Launch quietly in the tray (the Start-with-Windows entry uses this).</summary>
    public bool Background { get; init; }

    /// <summary>CI mode: construct the real window, prove WebView2 initializes, exit.</summary>
    public bool SmokeTest { get; init; }

    /// <summary>CI mode: after the dispatcher crash handler registers, throw a deliberate unhandled exception so CI can prove the crash log path and the nonzero process exit. Never a launch intent.</summary>
    public bool CrashTest { get; init; }

    /// <summary>CI mode: run ONE update check headless — no window, no prompt — write the outcome to run.log, and exit. A portable copy's offer is decided by the same Core rule the launch prompt uses (<see cref="PortableUpdateOffer"/>); the log line names the offered package file so a CI proof can read the decision back. Never a launch intent.</summary>
    public bool UpdateCheckTest { get; init; }

    /// <summary>CI mode: run ONE update check headless, download the offered installer, and verify its SHA-256 against the release's SHA256SUMS.txt — then exit BEFORE any install. The installed path of <see cref="UpdateCheckTest"/>: a check alone stops at "available", but the download and the verify are steps that must hold on their own before a user's Install click can be trusted with them. The log lines name the installer file and the verify result so a CI proof can read each step back. Never a launch intent.</summary>
    public bool UpdateDownloadTest { get; init; }

    /// <summary>CI mode: run the first-run path headless — no window, no wizard. The wizard is a modal window a headless run can neither show nor click, so this mode runs the shell's own trigger decision and, on an open profile, the same completion code the wizard's exit runs (flag, autostart sync, save), with one run.log line per step so a CI proof can read the path back. Never a launch intent.</summary>
    public bool FirstRunTest { get; init; }

    /// <summary>Open the Settings window once the main window is up (S4 #33 — the taskbar Jump List's Settings task uses this).</summary>
    public bool OpenSettings { get; init; }

    /// <summary>Safe mode (S8 #72): start at the Muse home page (no last-page restore) and skip the update check. The app lock still applies. Holding Shift at launch is the other route in — the shell checks the keyboard state itself.</summary>
    public bool SafeMode { get; init; }

    /// <summary>The --profile value as given, or null when absent/valueless. Validated against the profile list by the caller (Profiles.ResolveLaunchProfile).</summary>
    public string? ProfileId { get; init; }

    /// <summary>Go to the Muse home page (S11 #100): on a cold start the launch opens at Home; on a running instance it navigates there.</summary>
    public bool OpenHome { get; init; }

    /// <summary>Open the Downloads window (S11 #100; the Jump List's Downloads-adjacent routes and scripts use this).</summary>
    public bool OpenDownloads { get; init; }

    /// <summary>Open the command palette using the normal app lock.</summary>
    public bool OpenCommandPalette { get; init; }

    /// <summary>Quick dictate (S11 #97): show the window and focus the Muse page, ready for Muse's own voice button. The tray item and the Jump List task ride this flag.</summary>
    public bool QuickDictate { get; init; }

    /// <summary>Show the command-line usage and exit (S11 #100). Answered in the launching process, before single-instance.</summary>
    public bool ShowHelp { get; init; }

    /// <summary>Show the app version and exit (S11 #100). Answered in the launching process, before single-instance.</summary>
    public bool ShowVersion { get; init; }

    /// <summary>Exit for update (R7D): the installer, mid-update, asks the running instance to close cleanly so the install can replace the program files; the installer reopens the app afterwards. On a running instance this becomes the exit intent (see <see cref="LaunchIntentKind.ExitForUpdate"/>) — the one intent that applies immediately, even behind the app lock. With no instance running there is nothing to close, and the launching process simply exits.</summary>
    public bool ExitForUpdate { get; init; }

    /// <summary>A <c>musedesktop://</c> link handed to this launch (S11 #99), raw as received. Parsed and validated by <see cref="LaunchIntent.ParseProtocolUri"/> against the profile list — never opened as a web address.</summary>
    public string? ProtocolUri { get; init; }

    /// <summary>Everything that wasn't a recognized flag — ignored by the app, kept for logging/tests.</summary>
    public IReadOnlyList<string> Unknown { get; init; } = Array.Empty<string>();
}

public static class CommandLine
{
    public static CommandLineOptions Parse(IEnumerable<string> args)
    {
        var background = false;
        var smokeTest = false;
        var crashTest = false;
        var updateCheckTest = false;
        var updateDownloadTest = false;
        var firstRunTest = false;
        var openSettings = false;
        var safeMode = false;
        var openHome = false;
        var openDownloads = false;
        var openCommandPalette = false;
        var quickDictate = false;
        var showHelp = false;
        var showVersion = false;
        var exitForUpdate = false;
        string? profileId = null;
        string? protocolUri = null;
        var unknown = new List<string>();

        var list = args as IList<string> ?? args.ToList();
        for (var i = 0; i < list.Count; i++)
        {
            var arg = list[i];
            if (arg.Equals("--background", StringComparison.OrdinalIgnoreCase))
            {
                background = true;
            }
            else if (arg.Equals("--smoke-test", StringComparison.OrdinalIgnoreCase))
            {
                smokeTest = true;
            }
            else if (arg.Equals("--crash-test", StringComparison.OrdinalIgnoreCase))
            {
                crashTest = true;
            }
            else if (arg.Equals("--update-check-test", StringComparison.OrdinalIgnoreCase))
            {
                updateCheckTest = true;
            }
            else if (arg.Equals("--update-download-test", StringComparison.OrdinalIgnoreCase))
            {
                updateDownloadTest = true;
            }
            else if (arg.Equals("--first-run-test", StringComparison.OrdinalIgnoreCase))
            {
                firstRunTest = true;
            }
            else if (arg.Equals("--settings", StringComparison.OrdinalIgnoreCase))
            {
                openSettings = true;
            }
            else if (arg.Equals("--safe-mode", StringComparison.OrdinalIgnoreCase))
            {
                safeMode = true;
            }
            else if (arg.Equals("--home", StringComparison.OrdinalIgnoreCase))
            {
                openHome = true;
            }
            else if (arg.Equals("--downloads", StringComparison.OrdinalIgnoreCase))
            {
                openDownloads = true;
            }
            else if (arg.Equals("--palette", StringComparison.OrdinalIgnoreCase))
            {
                openCommandPalette = true;
            }
            else if (arg.Equals("--dictate", StringComparison.OrdinalIgnoreCase))
            {
                quickDictate = true;
            }
            else if (arg.Equals("--help", StringComparison.OrdinalIgnoreCase))
            {
                showHelp = true;
            }
            else if (arg.Equals("--version", StringComparison.OrdinalIgnoreCase))
            {
                showVersion = true;
            }
            else if (arg.Equals("--exit-for-update", StringComparison.OrdinalIgnoreCase))
            {
                exitForUpdate = true;
            }
            else if (arg.StartsWith(ProtocolLinks.Scheme + ":", StringComparison.OrdinalIgnoreCase))
            {
                // A musedesktop:// link (S11 #99). The first one wins;
                // a second link in the same launch is ignored, not an
                // error. Validation happens in ParseProtocolUri.
                protocolUri ??= arg.Trim();
            }
            else if (arg.Equals("--profile", StringComparison.OrdinalIgnoreCase))
            {
                // The value is the next argument — unless it's another
                // flag or there is none, in which case the launch just
                // uses the saved active profile.
                if (i + 1 < list.Count && !list[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    profileId = list[++i].Trim();
                }
            }
            else if (arg.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase))
            {
                var value = arg["--profile=".Length..].Trim();
                profileId = value.Length > 0 ? value : null;
            }
            else
            {
                unknown.Add(arg);
            }
        }

        return new CommandLineOptions
        {
            Background = background,
            SmokeTest = smokeTest,
            CrashTest = crashTest,
            UpdateCheckTest = updateCheckTest,
            UpdateDownloadTest = updateDownloadTest,
            FirstRunTest = firstRunTest,
            OpenSettings = openSettings,
            SafeMode = safeMode,
            ProfileId = profileId,
            OpenHome = openHome,
            OpenDownloads = openDownloads,
            OpenCommandPalette = openCommandPalette,
            QuickDictate = quickDictate,
            ShowHelp = showHelp,
            ShowVersion = showVersion,
            ExitForUpdate = exitForUpdate,
            ProtocolUri = protocolUri,
            Unknown = unknown,
        };
    }
}

/// <summary>
/// The documented command-line surface (S11 #100), shown by
/// <c>--help</c> and mirrored in the README's "Command line &amp;
/// links" section. Kept in Core so a test pins that every supported
/// flag and link route is actually documented here.
/// </summary>
public static class CommandLineUsage
{
    public static string Text(string version) =>
        $"MuseDesktop {version} — command line\n" +
        "\n" +
        "  MuseDesktop.exe [options] [musedesktop:// link]\n" +
        "\n" +
        "Options:\n" +
        "  --profile <id>   Start in (or switch to) the named profile.\n" +
        "                   On a running instance the switch asks first, like the menu.\n" +
        "  --background     Start quietly in the tray (used by Start with Windows).\n" +
        "  --home           Open at the Muse home page.\n" +
        "  --settings       Open the Settings window.\n" +
        "  --downloads      Open the Downloads window.\n" +
        "  --palette        Open the command palette.\n" +
        "  --dictate        Open MuseDesktop ready for voice input (Quick dictate).\n" +
        "  --safe-mode      Start at the home page and skip the update check.\n" +
        "                   The app lock still applies. Launch-time only: it has\n" +
        "                   no effect on an instance that is already running.\n" +
        "  --help           Show this text and exit.\n" +
        "  --help-json       Print command-line usage as JSON without opening the app.\n" +
        "  --preview-launch-json [options]\n" +
        "                   Preview the selected app action without running it.\n" +
        "  --version        Show the MuseDesktop version and exit.\n" +
        "  --exit-for-update\n" +
        "                   Ask the running instance to close (the installer\n" +
        "                   uses this during an update, then reopens the app).\n" +
        "                   Applies at once, even while locked; with nothing\n" +
        "                   running, it just exits.\n" +
        "\n" +
        "Links (registered for the current Windows user):\n" +
        "  musedesktop://open            Show the window\n" +
        "  musedesktop://home            Go to the Muse home page\n" +
        "  musedesktop://settings        Open Settings\n" +
        "  musedesktop://downloads       Open Downloads\n" +
        "  musedesktop://help            Open Help & troubleshooting\n" +
        "  musedesktop://profile/<id>    Start in (or switch to) a profile\n" +
        "\n" +
        "Links can only name these actions — a musedesktop:// link can never\n" +
        "carry a web address or open an arbitrary page. When MuseDesktop is\n" +
        "already running, options and links are handed to the running instance;\n" +
        "while it is locked, they wait and apply after you unlock — all except\n" +
        "--exit-for-update, which applies at once (closing shows nothing, and\n" +
        "the lock returns at the next launch).";
}
