using System.Globalization;

namespace MuseDesktop.Core;

/// <summary>
/// One launch measurement: startup time, memory use, and open tabs.
/// The shell takes one measurement at launch, after the main window
/// is up. The shell writes the record to run.log as one line.
/// The Diagnostics report shows the same line next to the log path.
/// The record is pure data. It holds no state beyond its own values.
/// It does no I/O. Real runs fill the performance baseline over time.
/// </summary>
public sealed record LaunchMeasurement(
    long StartupMs,
    double WorkingSetMb,
    double PrivateMemoryMb,
    int OpenTabs,
    DateTimeOffset MeasuredAtUtc)
{
    private const double BytesPerMb = 1024.0 * 1024.0;

    /// <summary>Build a record from raw byte counts. Bad values clamp to zero.</summary>
    public static LaunchMeasurement FromBytes(
        long startupMs, long workingSetBytes, long privateMemoryBytes,
        int openTabs, DateTimeOffset measuredAtUtc) =>
        new(Math.Max(0, startupMs),
            Math.Max(0, workingSetBytes) / BytesPerMb,
            Math.Max(0, privateMemoryBytes) / BytesPerMb,
            Math.Max(0, openTabs),
            measuredAtUtc);

    /// <summary>The one line for run.log and for the Diagnostics report.</summary>
    public string ToLogLine() => string.Create(CultureInfo.InvariantCulture,
        $"Launch measurement: startup {StartupMs} ms, working set {WorkingSetMb:0.0} MB, "
        + $"private memory {PrivateMemoryMb:0.0} MB, open tabs {OpenTabs}");
}
