namespace Rovia.Cli.Tests;

public class StandbyOptionTests
{
    private const string LowTraffic = "--standby-low-traffic";

    [Fact]
    public async Task LowTrafficIsDiscoverableAndOnlyConsumedBeforeTheSeparator()
    {
        using CliFixture cli = new();
        WorkloadCliTests.Prepare(cli);
        cli.Write("nodes.json", """[{"Id":"a","Host":"a.invalid","Port":443},{"Id":"b","Host":"b.invalid","Port":443}]""");
        var capabilities = (await cli.JsonAsync(0, "capabilities")).GetProperty("result").GetProperty("taskTools");
        Assert.Contains(LowTraffic, capabilities.GetProperty("sessionOptions").EnumerateArray().Select(item => item.GetString()));
        var rapid = (await cli.JsonAsync(0, "run", "--profile", "a", "--standby", "b", "--dry-run", "--json",
            "--", "client")).GetProperty("result");
        Assert.True(rapid.GetProperty("fastFailover").GetBoolean());
        Assert.Equal(2000, rapid.GetProperty("heartbeatIntervalMs").GetInt32());
        foreach (string[] options in new string[][]
        {
            [LowTraffic, "--standby", "b"],
            ["--standby", "b", LowTraffic, "--workload", "code"]
        })
        {
            var result = await cli.RunAsync(["run", "--profile", "a", .. options, "--dry-run", "--json", "--", "client"]);
            Assert.Equal(0, result.ExitCode);
            using var preview = System.Text.Json.JsonDocument.Parse(result.Output);
            Assert.False(preview.RootElement.GetProperty("result").GetProperty("fastFailover").GetBoolean());
        }
        var child = await cli.RunAsync(["run", "--profile", "a", "--dry-run", "--json", "--", "client", LowTraffic]);
        Assert.Equal(0, child.ExitCode);
        Assert.False(Directory.Exists(Path.Combine(cli.DirectoryPath, "sessions")));
    }

    [Theory]
    [InlineData("--profile", "a")]
    [InlineData("--profile", "a", "--standby", "b", LowTraffic)]
    [InlineData("--profile", "auto", "--standby", "b")]
    [InlineData("--active", "--standby", "b")]
    public async Task LowTrafficRequiresOneExplicitStandbyAndNoDuplicates(params string[] options)
    {
        using CliFixture cli = new();
        var result = await cli.RunAsync(["run", .. options, LowTraffic, "--dry-run", "--json", "--", "client"]);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("invalid_arguments", result.Output);
        Assert.False(Directory.Exists(Path.Combine(cli.DirectoryPath, "sessions")));
    }

    [Fact]
    public async Task PreflightCannotEnableLowTrafficStandby()
    {
        using CliFixture cli = new();
        var result = await cli.JsonAsync(2, "preflight", "--profile", "a", "--workload", "code", LowTraffic, "--dry-run");
        Assert.Equal("invalid_arguments", result.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ExplicitDistinctRoutesRequired()
    {
        using CliFixture cli = new();
        cli.Write("nodes.json", """[{"Id":"a","Host":"a.invalid","Port":443},{"Id":"b","Host":"b.invalid","Port":443}]""");
        foreach ((string primary, string backup, int expected) in new[] { ("a","a",2), ("a","b",0), ("auto","b",2), ("b","auto",2) })
        {
            var result = await cli.RunAsync(["run","--profile",primary,"--standby",backup,"--dry-run","--json","--","client"]);
            Assert.Equal(expected, result.ExitCode);
        }
        Assert.False(Directory.Exists(Path.Combine(cli.DirectoryPath, "sessions")));
    }
}
