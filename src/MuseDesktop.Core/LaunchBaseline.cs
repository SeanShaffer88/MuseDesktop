using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MuseDesktop.Core;

/// <summary>
/// Reads launch measurement lines back out of run.log text.
/// The shell writes one line per launch through DiagnosticLog, so a
/// line in the file looks like:
///   2026-12-08 19:00:00 [INFO] Launch measurement: startup 1250 ms, ...
/// A bare ToLogLine line (no timestamp prefix) parses too.
/// Bad lines are skipped. Parsing never throws: a damaged log must
/// never break the baseline tool. This type does no I/O.
/// </summary>
public static class LaunchMeasurementLog
{
    private static readonly Regex MeasurementPattern = new(
        @"Launch measurement: startup (\d+) ms, working set (\d+(?:\.\d+)?) MB, "
        + @"private memory (\d+(?:\.\d+)?) MB, open tabs (\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TimestampPattern = new(
        @"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Every measurement in the text, in file order.</summary>
    public static IReadOnlyList<LaunchMeasurement> Parse(string? logText)
    {
        var found = new List<LaunchMeasurement>();
        if (string.IsNullOrEmpty(logText))
            return found;
        foreach (var rawLine in logText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;
            var match = MeasurementPattern.Match(line);
            if (!match.Success)
                continue;
            if (!long.TryParse(match.Groups[1].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var startupMs))
                continue;
            if (!double.TryParse(match.Groups[2].Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var workingSetMb))
                continue;
            if (!double.TryParse(match.Groups[3].Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var privateMemoryMb))
                continue;
            if (!int.TryParse(match.Groups[4].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var openTabs))
                continue;
            found.Add(new LaunchMeasurement(
                startupMs, workingSetMb, privateMemoryMb, openTabs,
                ParseTimestamp(line)));
        }
        return found;
    }

    // The log timestamp is local time with no offset. Read it as a
    // local DateTimeOffset. A line with no readable timestamp keeps
    // the default value; the numbers still count for the baseline.
    private static DateTimeOffset ParseTimestamp(string line)
    {
        var match = TimestampPattern.Match(line);
        if (match.Success
            && DateTime.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return new DateTimeOffset(local,
                TimeZoneInfo.Local.GetUtcOffset(local));
        return default;
    }
}

/// <summary>
/// Min, median, and max for one measured value across many launches.
/// </summary>
public sealed record LaunchMetricSummary(double Min, double Median, double Max)
{
    public static LaunchMetricSummary FromValues(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0)
            return new LaunchMetricSummary(0, 0, 0);
        var middle = sorted.Count / 2;
        var median = sorted.Count % 2 == 1
            ? sorted[middle]
            : (sorted[middle - 1] + sorted[middle]) / 2.0;
        return new LaunchMetricSummary(sorted[0], median, sorted[^1]);
    }
}

/// <summary>
/// The baseline summary over every launch in one log: how many
/// launches, plus min, median, and max for startup time, working
/// set, and private memory. Open tabs are parsed but not summed up:
/// the baseline doc tracks time and memory only.
/// </summary>
public sealed record LaunchBaselineSummary(
    int LaunchCount,
    LaunchMetricSummary StartupMs,
    LaunchMetricSummary WorkingSetMb,
    LaunchMetricSummary PrivateMemoryMb)
{
    /// <summary>Null when the log holds no measurement at all.</summary>
    public static LaunchBaselineSummary? FromMeasurements(
        IReadOnlyList<LaunchMeasurement> measurements)
    {
        if (measurements is null || measurements.Count == 0)
            return null;
        return new LaunchBaselineSummary(
            measurements.Count,
            LaunchMetricSummary.FromValues(
                measurements.Select(m => (double)m.StartupMs)),
            LaunchMetricSummary.FromValues(
                measurements.Select(m => m.WorkingSetMb)),
            LaunchMetricSummary.FromValues(
                measurements.Select(m => m.PrivateMemoryMb)));
    }
}

/// <summary>
/// Renders a baseline summary as the markdown block that lives in
/// docs/PERFORMANCE_BASELINE.md between the baseline-summary
/// markers. A null summary renders the honest "Not measured" block:
/// no real run, no numbers.
/// </summary>
public static class LaunchBaselineMarkdown
{
    public static string Render(LaunchBaselineSummary? summary)
    {
        if (summary is null)
        {
            return "Not measured. No launch measurement lines were found. "
                + "Run the app on a real Windows machine, then run the "
                + "baseline tool on that run.log.";
        }
        var sb = new StringBuilder();
        sb.Append(string.Create(CultureInfo.InvariantCulture,
            $"Launches counted: {summary.LaunchCount}"));
        sb.Append('\n');
        sb.Append('\n');
        sb.Append("| Metric | Min | Median | Max |\n");
        sb.Append("| --- | ---: | ---: | ---: |\n");
        AppendRow(sb, "Startup (ms)", summary.StartupMs, "0");
        AppendRow(sb, "Working set (MB)", summary.WorkingSetMb, "0.0");
        AppendRow(sb, "Private memory (MB)", summary.PrivateMemoryMb, "0.0");
        return sb.ToString().TrimEnd('\n');
    }

    private static void AppendRow(StringBuilder sb, string label,
        LaunchMetricSummary metric, string format)
    {
        sb.Append(string.Create(CultureInfo.InvariantCulture,
            $"| {label} | {metric.Min.ToString(format, CultureInfo.InvariantCulture)}"
            + $" | {metric.Median.ToString(format, CultureInfo.InvariantCulture)}"
            + $" | {metric.Max.ToString(format, CultureInfo.InvariantCulture)} |\n"));
    }
}
