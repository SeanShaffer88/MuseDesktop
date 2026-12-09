using MuseDesktop.Core;
using Xunit;

namespace MuseDesktop.Core.Tests;

// The baseline tooling: run.log lines parse back into measurements,
// the measurements sum up into min, median, and max, and the summary
// renders as the markdown block for the baseline doc. Bad lines are
// skipped. Parsing never throws.
public class LaunchBaselineTests
{
    private const string LogLine =
        "2026-12-08 19:00:00 [INFO] Launch measurement: startup 1250 ms, "
        + "working set 210.5 MB, private memory 180.2 MB, open tabs 3";

    [Fact]
    public void Parse_ReadsAFullLogLine()
    {
        var found = LaunchMeasurementLog.Parse(LogLine);
        var record = Assert.Single(found);
        Assert.Equal(1250, record.StartupMs);
        Assert.Equal(210.5, record.WorkingSetMb);
        Assert.Equal(180.2, record.PrivateMemoryMb);
        Assert.Equal(3, record.OpenTabs);
        Assert.Equal(2026, record.MeasuredAtUtc.Year);
        Assert.Equal(19, record.MeasuredAtUtc.Hour);
    }

    [Fact]
    public void Parse_ReadsABareLogLine()
    {
        var record = new LaunchMeasurement(900, 200.0, 100.0, 2,
            new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        var found = LaunchMeasurementLog.Parse(record.ToLogLine());
        var parsed = Assert.Single(found);
        Assert.Equal(900, parsed.StartupMs);
        Assert.Equal(200.0, parsed.WorkingSetMb);
        Assert.Equal(100.0, parsed.PrivateMemoryMb);
        Assert.Equal(2, parsed.OpenTabs);
    }

    [Fact]
    public void Parse_KeepsFileOrderAndSkipsOtherLines()
    {
        var text = string.Join('\n',
            "2026-12-08 18:59:00 [INFO] App start",
            LogLine,
            "2026-12-08 19:01:00 [WARN] Something else",
            "2026-12-08 19:02:00 [INFO] Launch measurement: startup 900 ms, "
                + "working set 200.0 MB, private memory 100.0 MB, open tabs 1");
        var found = LaunchMeasurementLog.Parse(text);
        Assert.Equal(2, found.Count);
        Assert.Equal(1250, found[0].StartupMs);
        Assert.Equal(900, found[1].StartupMs);
    }

    [Fact]
    public void Parse_SkipsMalformedLines()
    {
        var text = string.Join('\n',
            "Launch measurement: startup soon ms, working set 1.0 MB, "
                + "private memory 1.0 MB, open tabs 1",
            "Launch measurement: startup 5 ms, working set 1.0 MB",
            "Launch measurement:",
            LogLine);
        var found = LaunchMeasurementLog.Parse(text);
        Assert.Single(found);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no measurements here")]
    [InlineData("\n\n\n")]
    public void Parse_NeverThrowsOnBadInput(string? text)
    {
        Assert.Empty(LaunchMeasurementLog.Parse(text));
    }

    private static LaunchMeasurement M(long ms, double ws, double pm) =>
        new(ms, ws, pm, 1, DateTimeOffset.UnixEpoch);

    [Fact]
    public void Summary_OddCountPicksTheMiddleValue()
    {
        var summary = LaunchBaselineSummary.FromMeasurements(
            new[] { M(300, 30, 3), M(100, 10, 1), M(200, 20, 2) });
        Assert.NotNull(summary);
        Assert.Equal(3, summary.LaunchCount);
        Assert.Equal(100, summary.StartupMs.Min);
        Assert.Equal(200, summary.StartupMs.Median);
        Assert.Equal(300, summary.StartupMs.Max);
        Assert.Equal(20, summary.WorkingSetMb.Median);
        Assert.Equal(2, summary.PrivateMemoryMb.Median);
    }

    [Fact]
    public void Summary_EvenCountAveragesTheMiddlePair()
    {
        var summary = LaunchBaselineSummary.FromMeasurements(
            new[] { M(100, 10, 1), M(200, 20, 2), M(300, 30, 3), M(400, 40, 4) });
        Assert.NotNull(summary);
        Assert.Equal(4, summary.LaunchCount);
        Assert.Equal(250, summary.StartupMs.Median);
        Assert.Equal(25, summary.WorkingSetMb.Median);
    }

    [Fact]
    public void Summary_OneLaunch_MinMedianMaxAreThatLaunch()
    {
        var summary = LaunchBaselineSummary.FromMeasurements(
            new[] { M(1250, 210.5, 180.2) });
        Assert.NotNull(summary);
        Assert.Equal(1, summary.LaunchCount);
        Assert.Equal(1250, summary.StartupMs.Median);
        Assert.Equal(210.5, summary.WorkingSetMb.Median);
        Assert.Equal(180.2, summary.PrivateMemoryMb.Median);
    }

    [Fact]
    public void Summary_NoLaunches_IsNull()
    {
        Assert.Null(LaunchBaselineSummary.FromMeasurements(
            Array.Empty<LaunchMeasurement>()));
        Assert.Null(LaunchBaselineSummary.FromMeasurements(null!));
    }

    [Fact]
    public void Render_WithData_ShowsCountAndTable()
    {
        var summary = LaunchBaselineSummary.FromMeasurements(
            new[] { M(100, 10.5, 1.5), M(300, 30.5, 3.5) });
        var block = LaunchBaselineMarkdown.Render(summary);
        Assert.Contains("Launches counted: 2", block);
        Assert.Contains("| Startup (ms) | 100 | 200 | 300 |", block);
        Assert.Contains("| Working set (MB) | 10.5 | 20.5 | 30.5 |", block);
        Assert.Contains("| Private memory (MB) | 1.5 | 2.5 | 3.5 |", block);
    }

    [Fact]
    public void Render_WithoutData_SaysNotMeasured()
    {
        var block = LaunchBaselineMarkdown.Render(null);
        Assert.Contains("Not measured", block);
        Assert.DoesNotContain("| Metric |", block);
    }
}
