using MuseDesktop.Core;
using Xunit;

namespace MuseDesktop.Core.Tests;

/// <summary>The row-level Settings search filter: the shell hands it the rows' visible text; it decides what stays.</summary>
public class SettingsRowFilterTests
{
    private static readonly SettingsRowEntry[] Rows =
    {
        new(SettingsSearch.BehaviorId, "behavior#1", "Behavior", "Start with Windows"),
        new(SettingsSearch.BehaviorId, "behavior#2", "Behavior", "Close window to tray instead of quitting"),
        new(SettingsSearch.TrayId, "tray#1", "Tray & notifications", "Quiet hours keep balloons and sounds off"),
        new(SettingsSearch.TrayId, "tray#2", "Tray & notifications", "Flash the taskbar button when Muse needs you"),
    };

    [Fact]
    public void EmptyQuery_ShowsAllRowsAndSections()
    {
        foreach (var query in new string?[] { null, "", "   " })
        {
            var result = SettingsRowFilter.Filter(query, Rows);
            Assert.Equal(Rows.Select(r => r.RowKey).ToHashSet(), result.VisibleRowKeys);
            Assert.Equal(
                new HashSet<string> { SettingsSearch.BehaviorId, SettingsSearch.TrayId },
                result.VisibleSectionIds);
        }
    }

    [Fact]
    public void Query_MatchesRowTextCaseInsensitively()
    {
        var result = SettingsRowFilter.Filter("QUIET", Rows);
        Assert.Equal(new HashSet<string> { "tray#1" }, result.VisibleRowKeys);
        Assert.Equal(new HashSet<string> { SettingsSearch.TrayId }, result.VisibleSectionIds);
    }

    [Fact]
    public void Query_WithNoMatch_ShowsNoRowsAndNoSections()
    {
        var result = SettingsRowFilter.Filter("zzzznothing", Rows);
        Assert.Empty(result.VisibleRowKeys);
        Assert.Empty(result.VisibleSectionIds);
    }

    [Fact]
    public void Section_StaysVisibleWhenAnyOfItsRowsMatch()
    {
        var result = SettingsRowFilter.Filter("tray", Rows);
        // "tray" is in the section title, so the whole section stays;
        // it is also in one Behavior row's own text, so that row —
        // and only that row — keeps the Behavior section visible.
        Assert.Contains(SettingsSearch.TrayId, result.VisibleSectionIds);
        Assert.Contains(SettingsSearch.BehaviorId, result.VisibleSectionIds);
        Assert.Contains("tray#1", result.VisibleRowKeys);
        Assert.Contains("tray#2", result.VisibleRowKeys);
        Assert.Contains("behavior#2", result.VisibleRowKeys);
        Assert.DoesNotContain("behavior#1", result.VisibleRowKeys);
    }

    [Fact]
    public void SectionTitleMatch_KeepsEveryRowOfThatSection()
    {
        var result = SettingsRowFilter.Filter("behavior", Rows);
        Assert.Contains("behavior#1", result.VisibleRowKeys);
        Assert.Contains("behavior#2", result.VisibleRowKeys);
        Assert.Equal(new HashSet<string> { SettingsSearch.BehaviorId }, result.VisibleSectionIds);
    }
}
