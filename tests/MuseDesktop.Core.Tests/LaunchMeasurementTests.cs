using MuseDesktop.Core;
using Xunit;

namespace MuseDesktop.Core.Tests;

// The launch measurement: one record per launch. The record holds
// the values. The format is one line. The Diagnostics report shows
// the same line next to the log path.
public class LaunchMeasurementTests
{
    private static readonly DateTimeOffset T0 =
        new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Record_HoldsEveryValue()
    {
        var record = new LaunchMeasurement(1250, 210.5, 180.25, 3, T0);
        Assert.Equal(1250, record.StartupMs);
        Assert.Equal(210.5, record.WorkingSetMb);
        Assert.Equal(180.25, record.PrivateMemoryMb);
        Assert.Equal(3, record.OpenTabs);
        Assert.Equal(T0, record.MeasuredAtUtc);
    }

    [Fact]
    public void FromBytes_ConvertsBytesToMegabytes()
    {
        var record = LaunchMeasurement.FromBytes(
            900, 200L * 1024 * 1024, 100L * 1024 * 1024, 2, T0);
        Assert.Equal(900, record.StartupMs);
        Assert.Equal(200.0, record.WorkingSetMb);
        Assert.Equal(100.0, record.PrivateMemoryMb);
        Assert.Equal(2, record.OpenTabs);
        Assert.Equal(T0, record.MeasuredAtUtc);
    }

    [Fact]
    public void FromBytes_ClampsBadValuesToZero()
    {
        var record = LaunchMeasurement.FromBytes(-5, -1, -1, -2, T0);
        Assert.Equal(0, record.StartupMs);
        Assert.Equal(0.0, record.WorkingSetMb);
        Assert.Equal(0.0, record.PrivateMemoryMb);
        Assert.Equal(0, record.OpenTabs);
    }

    [Fact]
    public void ToLogLine_FormatsOneLine()
    {
        var record = new LaunchMeasurement(1250, 210.5, 180.2, 3, T0);
        var line = record.ToLogLine();
        Assert.Equal(
            "Launch measurement: startup 1250 ms, working set 210.5 MB, "
            + "private memory 180.2 MB, open tabs 3",
            line);
        Assert.DoesNotContain("\n", line);
    }

    [Fact]
    public void DiagnosticsReport_ShowsTheMeasurementNextToTheLogPath()
    {
        var text = DiagnosticsReport.Compose(new DiagnosticsData
        {
            AppVersion = "2.6.1",
            SettingsPath = @"C:\cfg\settings.json",
            LogPath = @"C:\cfg\logs\run.log",
            ProfileDir = @"C:\cfg\WebView2",
            LastLaunchMeasurement = new LaunchMeasurement(1250, 210.5, 180.25, 3, T0),
        });
        var logIndex = text.IndexOf(@"  Log: C:\cfg\logs\run.log", StringComparison.Ordinal);
        var launchIndex = text.IndexOf("  Last launch: Launch measurement:", StringComparison.Ordinal);
        Assert.True(logIndex >= 0);
        Assert.True(launchIndex > logIndex);
    }

    [Fact]
    public void DiagnosticsReport_WithoutAMeasurement_ShowsNoLaunchLine()
    {
        var text = DiagnosticsReport.Compose(new DiagnosticsData
        {
            AppVersion = "2.6.1",
            SettingsPath = @"C:\cfg\settings.json",
            LogPath = @"C:\cfg\logs\run.log",
            ProfileDir = @"C:\cfg\WebView2",
        });
        Assert.DoesNotContain("Last launch:", text);
    }
}
