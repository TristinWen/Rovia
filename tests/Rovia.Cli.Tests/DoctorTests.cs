using System.Text.Json;
using Rovia.Runtime.Diagnostics;

namespace Rovia.Cli.Tests;

/// <summary>Exercises only synthetic application settings and fixed, redacted response fields.</summary>
public sealed class DoctorTests
{
    [Theory]
    [InlineData("codex", "export HTTP_PROXY='http://127.0.0.1:7080'", "different-port")]
    [InlineData("git", "[http \"https://example.invalid\"]\nproxy = http://127.0.0.1:2080", "same-port")]
    [InlineData("npm", "https-proxy=http://secret@example.invalid", "custom-proxy")]
    [InlineData("pip", "[global]\nproxy: http://127.0.0.1:7080", "different-port")]
    [InlineData("nuget", "<configuration><config><add key=\"http_proxy\" value=\"http://127.0.0.1:2080\"/></config></configuration>", "same-port")]
    [InlineData("nuget", "<!DOCTYPE config [<!ENTITY secret SYSTEM 'file:///never'>]><config/>", "unreadable")]
    [InlineData("environment", "NO_PROXY=localhost,::1", "no-key")]
    [InlineData("environment", "NO_PROXY=*", "bypass")]
    [InlineData("npm", "proxy=$PRIVATE_SETTING", "custom-proxy")]
    [InlineData("git", "[include]\npath=secret\n[other]\nproxy=https://secret", "no-key")]
    public void AnalyzeCommonSettingsWithoutReturningTheirValues(string app, string input, string reason)
    {
        var finding = DoctorSettings.Inspect(app, input, 2080);
        Assert.Equal(reason, finding.Reason);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(finding));
    }

    [Fact]
    public async Task DoctorUsesFixedCodesAndMakesNoChanges()
    {
        using CliFixture cli = new();
        string config = $"HTTP_PROXY=https://{CliFixture.Secret}@private-provider.invalid\n";
        string path = cli.Write(".env", config);
        var result = (await cli.JsonAsync(0, "doctor", "--app", "codex", "--explain")).GetProperty("result");
        Assert.False(result.GetProperty("networkProbed").GetBoolean());
        Assert.Contains(result.GetProperty("checks").EnumerateArray(), item =>
            item.GetProperty("source").GetString() == "codex" && item.GetProperty("reason").GetString() == "custom-proxy");
        Assert.DoesNotContain("nuget", result.GetRawText());
        Assert.Contains("review-app-proxy-precedence", result.GetProperty("advice").GetRawText());
        Assert.Equal(config, File.ReadAllText(path));
        Assert.Single(Directory.EnumerateFiles(cli.DirectoryPath));
        await cli.JsonAsync(2, "doctor", "--app", CliFixture.Secret);
        await cli.JsonAsync(2, "doctor", "--apply");
    }
}
