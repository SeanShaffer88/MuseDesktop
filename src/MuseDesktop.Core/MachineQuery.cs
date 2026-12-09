using System.Text.Json;

namespace MuseDesktop.Core;

/// <summary>Read-only, process-local queries for scripts; never dispatch an action.</summary>
public static class MachineQuery
{
    public static int? Run(string[] args, string version, TextWriter output)
    {
        const string Help = "--help-json";
        const string Preview = "--preview-launch-json";
        if (args.Length == 0)
            return null;
        var help = args[0].Equals(Help, StringComparison.OrdinalIgnoreCase);
        var preview = args[0].Equals(Preview, StringComparison.OrdinalIgnoreCase);
        if (!help && !preview)
            return null;

        int Write(int code, object response)
        {
            output.WriteLine(JsonSerializer.Serialize(response));
            return code;
        }
        int Usage(string error) => Write(2, new { ok = false, error });

        if (help)
        {
            if (args.Length != 1)
                return Usage("Pass --help-json with no other arguments.");
            return Write(0, new
            {
                ok = true,
                app = "MuseDesktop",
                version,
                usage = CommandLineUsage.Text(version),
                intents = Enum.GetNames<LaunchIntentKind>(),
            });
        }

        var options = CommandLine.Parse(args.Skip(1));
        if (options.Unknown.Count > 0 || options.ProtocolUri is not null
            || options.SmokeTest || options.CrashTest || options.ShowHelp || options.ShowVersion)
            return Usage("Preview accepts supported launch options only, not links or help/test flags.");

        if (string.IsNullOrWhiteSpace(options.ProfileId) && args.Skip(1).Any(arg =>
                arg.Equals("--profile", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase)))
            return Usage("Pass a profile id after --profile.");

        var intent = LaunchIntent.FromCommandLine(options);
        return Write(0, new
        {
            ok = true,
            intent = intent.Kind.ToString(),
            backgroundRequested = options.Background,
            safeModeRequested = options.SafeMode,
        });
    }
}
