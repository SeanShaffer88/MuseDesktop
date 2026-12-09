using MuseDesktop.Core;

// BaselineTool: read one run.log, sum up its launch measurement
// lines, and print the markdown block for docs/PERFORMANCE_BASELINE.md.
//
//   BaselineTool <run.log>
//       Print the block. Nothing is written.
//
//   BaselineTool <run.log> --doc <path to PERFORMANCE_BASELINE.md>
//       Also replace the block between the baseline-summary markers
//       in that doc. This is the only mode that writes a file, and
//       it is opt-in on purpose: the tool reports first.
//
// The log rolls over to run.log.old at 1 MB. Run the tool on each
// file if both hold launches that count.

const string StartMarker = "<!-- baseline-summary:start -->";
const string EndMarker = "<!-- baseline-summary:end -->";

if (args.Length is < 1 or > 3 || (args.Length == 3 && args[1] != "--doc")
    || args.Length == 2)
{
    Console.Error.WriteLine(
        "Usage: BaselineTool <run.log> [--doc <PERFORMANCE_BASELINE.md>]");
    return 2;
}

var logPath = args[0];
if (!File.Exists(logPath))
{
    Console.Error.WriteLine($"No such file: {logPath}");
    return 1;
}

var measurements = LaunchMeasurementLog.Parse(File.ReadAllText(logPath));
var summary = LaunchBaselineSummary.FromMeasurements(measurements);
var block = LaunchBaselineMarkdown.Render(summary);
Console.WriteLine(block);

if (args.Length == 3)
{
    var docPath = args[2];
    if (!File.Exists(docPath))
    {
        Console.Error.WriteLine($"No such file: {docPath}");
        return 1;
    }
    var doc = File.ReadAllText(docPath);
    var start = doc.IndexOf(StartMarker, StringComparison.Ordinal);
    var end = doc.IndexOf(EndMarker, StringComparison.Ordinal);
    if (start < 0 || end < 0 || end < start)
    {
        Console.Error.WriteLine(
            "The doc has no baseline-summary markers. Nothing was written.");
        return 1;
    }
    var head = doc[..(start + StartMarker.Length)];
    var tail = doc[end..];
    File.WriteAllText(docPath, $"{head}\n\n{block}\n\n{tail}");
    Console.WriteLine($"Wrote the summary into {docPath}.");
}
return 0;
