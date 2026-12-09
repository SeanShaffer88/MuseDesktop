namespace MuseDesktop.Core;

/// <summary>
/// The smoke test phase names. The shell sets the current phase at
/// each phase entry. The deadline log line uses the name. A stall
/// then names the phase that stalled.
/// </summary>
public static class SmokePhases
{
    public const string WindowBuild = "window build";
    public const string WebViewWait = "WebView2 wait";
    public const string DualChecks = "Dual checks";
    public const string PromptAndAttachmentDialogs = "prompt and attachment dialogs";
}

/// <summary>
/// One overall deadline for the CI smoke test. The per-phase caps
/// can add up past the workflow step cap. One phase has no cap at
/// all. This deadline ends the run at 100 seconds. The step cap is
/// 120 seconds, so the app exits on its own first. The deadline
/// tracks the current phase. The elapsed-ms source is injectable,
/// like StartupClock, so tests drive it with a fake clock.
/// </summary>
public sealed class SmokeDeadline
{
    /// <summary>The overall limit for one smoke run.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(100);

    /// <summary>The limit in whole seconds, for log lines.</summary>
    public const int LimitSeconds = 100;

    private readonly Func<long> _elapsedMs;
    private volatile string _phase = SmokePhases.WindowBuild;
    private volatile bool _finished;

    public SmokeDeadline()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _elapsedMs = () => watch.ElapsedMilliseconds;
    }

    public SmokeDeadline(Func<long> elapsedMs) => _elapsedMs = elapsedMs;

    /// <summary>The phase the run is in now.</summary>
    public string Phase => _phase;

    /// <summary>True after the run ends on any path. A finished run can no longer expire.</summary>
    public bool IsFinished => _finished;

    /// <summary>True when the elapsed time reaches the limit and the run has not finished.</summary>
    public bool Expired => !_finished && _elapsedMs() >= (long)Limit.TotalMilliseconds;

    /// <summary>Sets the current phase. The shell calls this at each phase entry.</summary>
    public void EnterPhase(string phase) => _phase = phase;

    /// <summary>Marks the run ended. The shell calls this before each Shutdown.</summary>
    public void Finish() => _finished = true;
}
