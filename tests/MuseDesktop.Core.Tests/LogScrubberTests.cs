using MuseDesktop.Core;
using Xunit;

namespace MuseDesktop.Core.Tests;

// The diagnostic log's secret scrubber (v2.6.1): one test per secret
// shape, one test that normal text passes through unchanged, and one
// test that a full log line comes out clean. All secrets here are fake.
public class LogScrubberTests
{
    [Fact]
    public void Scrub_BearerTokenInAuthorizationHeader_IsRedacted()
    {
        var clean = LogScrubber.Scrub("Authorization: Bearer fakeBearerToken1234567890");
        Assert.DoesNotContain("fakeBearerToken1234567890", clean);
        Assert.Equal("Authorization: Bearer [redacted]", clean);
    }

    [Fact]
    public void Scrub_BearerTokenInPlainText_IsRedacted()
    {
        var clean = LogScrubber.Scrub("The request carried Bearer abcDEF123456ghiJKL7890mnop and failed");
        Assert.DoesNotContain("abcDEF123456ghiJKL7890mnop", clean);
        Assert.Contains("Bearer [redacted]", clean);
    }

    [Fact]
    public void Scrub_BasicAuthorizationHeader_IsRedacted()
    {
        var clean = LogScrubber.Scrub("Authorization: Basic Zm9vOmJhcnF1dXg=");
        Assert.DoesNotContain("Zm9vOmJhcnF1dXg=", clean);
        Assert.Contains("[redacted]", clean);
    }

    [Theory]
    [InlineData("api_key=FAKEKEYVALUE123", "FAKEKEYVALUE123")]
    [InlineData("apikey: FAKEKEYVALUE123", "FAKEKEYVALUE123")]
    [InlineData("token=FAKETOKENVALUE123", "FAKETOKENVALUE123")]
    [InlineData("password=hunter2fake", "hunter2fake")]
    [InlineData("client_secret: fake-secret-value", "fake-secret-value")]
    [InlineData("session_token=abc123fakevalue", "abc123fakevalue")]
    [InlineData("{\"access_token\": \"fakejsonvalue123\"}", "fakejsonvalue123")]
    public void Scrub_SecretKeyValuePair_IsRedacted(string input, string secret)
    {
        var clean = LogScrubber.Scrub(input);
        Assert.DoesNotContain(secret, clean);
        Assert.Contains("[redacted]", clean);
    }

    [Theory]
    [InlineData("Cookie: session=fakecookievalue; theme=dark", "fakecookievalue")]
    [InlineData("Set-Cookie: id=fakecookievalue2; Path=/", "fakecookievalue2")]
    public void Scrub_CookieValue_IsRedacted(string input, string secret)
    {
        var clean = LogScrubber.Scrub(input);
        Assert.DoesNotContain(secret, clean);
        Assert.Contains("[redacted]", clean);
    }

    [Fact]
    public void Scrub_LongOpaqueToken_IsRedacted()
    {
        const string token = "Qw8Er2Ty5Ui7Op1As4Df6Gh9Jk3Lz5Xc7Vb2Nm4Qw6Er8Ty0";
        var clean = LogScrubber.Scrub($"The server sent {token} back");
        Assert.DoesNotContain(token, clean);
        Assert.Contains("[redacted]", clean);
    }

    [Fact]
    public void Scrub_JsonWebToken_IsRedacted()
    {
        const string jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.fakeSignaturePart123";
        var clean = LogScrubber.Scrub($"Got {jwt} from the page");
        Assert.DoesNotContain("fakeSignaturePart123", clean);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", clean);
    }

    [Theory]
    [InlineData("key is AKIAFAKEACCESSKEY123 here", "AKIAFAKEACCESSKEY123")]
    [InlineData("key is ghp_fakeGitHubTokenValue1234567890abcdef here", "ghp_fakeGitHubTokenValue1234567890abcdef")]
    public void Scrub_KnownTokenPrefix_IsRedacted(string input, string secret)
    {
        var clean = LogScrubber.Scrub(input);
        Assert.DoesNotContain(secret, clean);
        Assert.Contains("[redacted]", clean);
    }

    [Theory]
    [InlineData("GET /chat?token=fakequerytoken&next=home failed", "fakequerytoken")]
    [InlineData("GET /chat?sig=fakesigvalue&x=1 failed", "fakesigvalue")]
    [InlineData("GET /chat?code=fakeauthcode&state=ok failed", "fakeauthcode")]
    [InlineData("GET /chat?key=fakegooglekey&v=2 failed", "fakegooglekey")]
    public void Scrub_QueryStringSecret_IsRedacted(string input, string secret)
    {
        var clean = LogScrubber.Scrub(input);
        Assert.DoesNotContain(secret, clean);
        Assert.Contains("[redacted]", clean);
    }

    [Fact]
    public void Scrub_QueryStringKeepsPlainParameters()
    {
        const string input = "GET /chat?next=home&lang=en failed";
        Assert.Equal(input, LogScrubber.Scrub(input));
    }

    [Theory]
    [InlineData("Startup finished in 812 ms")]
    [InlineData(@"C:\Users\Riley\AppData\Local\MuseDesktop\logs\run.log")]
    [InlineData("The file could not be found (error 2).")]
    [InlineData("Downloaded and verified MuseDesktop-Setup-v2.6.1-x64.exe")]
    [InlineData("The package is MuseDesktopPortable_2.6.1.paf.exe")]
    [InlineData("sha256 c0115d9fc0115d9fc0115d9fc0115d9fc0115d9fc0115d9fc0115d9fc0115d9f")]
    [InlineData("Session 3f2504e0-4f89-41d3-9a0c-0305e82c3301 started")]
    [InlineData("The token count is 5 and the status code=200")]
    public void Scrub_NormalText_PassesThroughUnchanged(string input)
    {
        Assert.Equal(input, LogScrubber.Scrub(input));
    }

    [Fact]
    public void Sanitize_FullLineWithUrlAndToken_ComesOutClean()
    {
        var clean = DiagnosticLog.Sanitize(
            "Update check failed for https://updates.example.com/app?token=fakeurltoken " +
            "with Authorization: Bearer fakebearertoken999");
        Assert.DoesNotContain("fakeurltoken", clean);
        Assert.DoesNotContain("fakebearertoken999", clean);
        Assert.Contains("https://updates.example.com/app", clean);
        Assert.Contains("Bearer [redacted]", clean);
    }

    [Fact]
    public void Log_Write_ScrubsSecretsBeforeTheFile()
    {
        var dir = Directory.CreateTempSubdirectory("musedesktop-tests");
        try
        {
            var log = new DiagnosticLog(Path.Combine(dir.FullName, "logs", "run.log"));
            log.Info("Login used api_key=FAKEWRITTENKEY123 and it worked");
            var text = File.ReadAllText(log.Path);
            Assert.DoesNotContain("FAKEWRITTENKEY123", text);
            Assert.Contains("[INFO]", text);
            Assert.Contains("[redacted]", text);
        }
        finally { dir.Delete(recursive: true); }
    }
}
