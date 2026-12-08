namespace MuseDesktop.Core.Tests;

/// <summary>
/// Locates the repo root for the source-contract tests: the nearest
/// folder upward that holds MuseDesktop.sln and src\MuseDesktop.
///
/// The first anchor tried is the test assembly's own folder — NOT
/// AppContext.BaseDirectory. Under the xUnit console runner the base
/// directory is the runner's folder (e.g. its NuGet package folder),
/// not the test bin folder, so walking up from it never reaches the
/// repo and every source-contract test fails. The base directory and
/// the current directory are still tried as fallbacks, for runners
/// that do set them to the test folder.
/// </summary>
internal static class RepoPaths
{
    /// <summary>The repo root, or a clear failure when no anchor finds it.</summary>
    public static string Root => Find()
        ?? throw new InvalidOperationException(
            "Could not locate the repo root (MuseDesktop.sln) from the test assembly, "
            + "the app base directory, or the current directory.");

    /// <summary>The repo root, or null when no anchor finds it.</summary>
    public static string? Find()
    {
        foreach (var start in new[]
                 {
                     Path.GetDirectoryName(typeof(RepoPaths).Assembly.Location),
                     AppContext.BaseDirectory,
                     Environment.CurrentDirectory,
                 })
        {
            for (var dir = start is null ? null : new DirectoryInfo(start);
                 dir is not null;
                 dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "MuseDesktop.sln"))
                    && Directory.Exists(Path.Combine(dir.FullName, "src", "MuseDesktop")))
                    return dir.FullName;
            }
        }
        return null;
    }
}
