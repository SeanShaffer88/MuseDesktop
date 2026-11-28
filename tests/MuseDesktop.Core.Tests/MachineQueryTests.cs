using System.Text.Json;
using MuseDesktop.Core;
using Xunit;

namespace MuseDesktop.Core.Tests;

public class MachineQueryTests
{
    [Fact]
    public void HelpAndPreviewReportOnlyAppMetadataAndIntent()
    {
        Assert.Equal("1.2.3", Parse("--help-json").GetProperty("version").GetString());
        Assert.Equal("OpenDownloads", Parse("--preview-launch-json", "--downloads", "--home").GetProperty("intent").GetString());
        var profile = Parse("--preview-launch-json", "--profile", "fixture-private");
        Assert.Equal("SwitchProfile", profile.GetProperty("intent").GetString());
        Assert.DoesNotContain("fixture-private", profile.GetRawText());

        Assert.Equal("OpenCommandPalette", Parse("--preview-launch-json", "--palette").GetProperty("intent").GetString());
    }

    [Fact]
    public void BadQueriesFailWithoutEchoingUntrustedInput()
    {
        using var output = new StringWriter();
        Assert.Equal(2, MachineQuery.Run(new[] { "--preview-launch-json", "https://example.invalid/private?token=synthetic" }, "1.2.3", output));
        Assert.DoesNotContain("synthetic", output.ToString());
        Assert.Null(MachineQuery.Run(new[] { "--settings" }, "1.2.3", output));
    }

    private static JsonElement Parse(params string[] args)
    {
        using var output = new StringWriter();
        Assert.Equal(0, MachineQuery.Run(args, "1.2.3", output));
        using var json = JsonDocument.Parse(output.ToString());
        return json.RootElement.Clone();
    }
}
