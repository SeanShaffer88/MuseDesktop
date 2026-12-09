using MuseDesktop.Core;
using Xunit;

namespace MuseDesktop.Core.Tests;

// The text prompt's length rules: the limit clamps into range,
// and a text fits when its length does not pass the limit. The
// prompt window's OK handler decides with these rules, and the
// smoke test calls the same decision.
public class PromptTextRulesTests
{
    [Fact]
    public void ClampLimit_KeepsInRangeValues()
    {
        Assert.Equal(1, PromptTextRules.ClampLimit(1));
        Assert.Equal(5, PromptTextRules.ClampLimit(5));
        Assert.Equal(1_000_000, PromptTextRules.ClampLimit(1_000_000));
    }

    [Fact]
    public void ClampLimit_RaisesTooSmallValues()
    {
        Assert.Equal(1, PromptTextRules.ClampLimit(0));
        Assert.Equal(1, PromptTextRules.ClampLimit(-7));
    }

    [Fact]
    public void ClampLimit_LowersTooLargeValues()
    {
        Assert.Equal(1_000_000, PromptTextRules.ClampLimit(1_000_001));
        Assert.Equal(1_000_000, PromptTextRules.ClampLimit(int.MaxValue));
    }

    [Fact]
    public void IsWithinLimit_AllowsTextAtOrUnderTheLimit()
    {
        Assert.True(PromptTextRules.IsWithinLimit(0, 5));
        Assert.True(PromptTextRules.IsWithinLimit(4, 5));
        Assert.True(PromptTextRules.IsWithinLimit(5, 5));
    }

    [Fact]
    public void IsWithinLimit_RejectsTextOverTheLimit()
    {
        Assert.False(PromptTextRules.IsWithinLimit(6, 5));
        Assert.False(PromptTextRules.IsWithinLimit(2, 1));
    }
}
