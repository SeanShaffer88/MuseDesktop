using MuseDesktop.Core;
using Xunit;

namespace MuseDesktop.Core.Tests;

// The smoke deadline: one overall limit for the CI smoke run.
// The type tracks the current phase. The shell reads Expired from
// a timer. A finished run can no longer expire.
public class SmokeDeadlineTests
{
    [Fact]
    public void Limit_IsOneHundredSeconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(100), SmokeDeadline.Limit);
        Assert.Equal(100, SmokeDeadline.LimitSeconds);
    }

    [Fact]
    public void NewDeadline_StartsInWindowBuildAndIsNotExpired()
    {
        var deadline = new SmokeDeadline(() => 0);
        Assert.Equal(SmokePhases.WindowBuild, deadline.Phase);
        Assert.False(deadline.IsFinished);
        Assert.False(deadline.Expired);
    }

    [Fact]
    public void Expired_TurnsTrueAtTheLimit()
    {
        long now = 0;
        var deadline = new SmokeDeadline(() => now);
        now = 99_999;
        Assert.False(deadline.Expired);
        now = 100_000;
        Assert.True(deadline.Expired);
        now = 120_000;
        Assert.True(deadline.Expired);
    }

    [Fact]
    public void EnterPhase_SetsTheCurrentPhase()
    {
        var deadline = new SmokeDeadline(() => 0);
        deadline.EnterPhase(SmokePhases.WebViewWait);
        Assert.Equal(SmokePhases.WebViewWait, deadline.Phase);
        deadline.EnterPhase(SmokePhases.DualChecks);
        Assert.Equal(SmokePhases.DualChecks, deadline.Phase);
        deadline.EnterPhase(SmokePhases.PromptAndAttachmentDialogs);
        Assert.Equal(SmokePhases.PromptAndAttachmentDialogs, deadline.Phase);
    }

    [Fact]
    public void Finish_BlocksExpiry()
    {
        long now = 0;
        var deadline = new SmokeDeadline(() => now);
        deadline.Finish();
        now = 200_000;
        Assert.True(deadline.IsFinished);
        Assert.False(deadline.Expired);
    }

    [Fact]
    public void PhaseNames_AreDistinct()
    {
        var names = new[]
        {
            SmokePhases.WindowBuild,
            SmokePhases.WebViewWait,
            SmokePhases.DualChecks,
            SmokePhases.PromptAndAttachmentDialogs,
        };
        Assert.Equal(names.Length, names.Distinct().Count());
        Assert.All(names, name => Assert.False(string.IsNullOrWhiteSpace(name)));
    }
}
