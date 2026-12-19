using Rovia.Runtime.Tasks;

namespace Rovia.Cli.Tests;

/// <summary>Exercises offline previews without exposing the workload or contacting services.</summary>
public sealed class WorkloadCliTests
{
    internal static void Prepare(CliFixture cli)
    {
        cli.SeedNode();
        cli.Write("service-targets.json", """{"targets":{"model":"https://model.example.org/check","git":"https://git.example.org/"}}""");
        new WorkloadPlan(1, [new("model", 1000, 200), new("git", 300)]).Save(cli.DirectoryPath, "code");
    }

    [Fact]
    public async Task ActiveRequiresAnOwnedSharedHostAndCannotAlsoChooseAProfile()
    {
        using CliFixture cli = new();
        Prepare(cli);
        var response = await cli.JsonAsync(2, "preflight", "--active", "--workload", "code", "--dry-run");
        Assert.Equal(OperatingSystem.IsWindows() ? "not_connected" : "unsupported_policy",
            response.GetProperty("error").GetProperty("code").GetString());
        var conflict = await cli.JsonAsync(2, "preflight", "--active", "--profile", "auto", "--workload", "code");
        Assert.Equal("invalid_arguments", conflict.GetProperty("error").GetProperty("code").GetString());
        Assert.False(Directory.Exists(Path.Combine(cli.DirectoryPath, "sessions")));
    }

    [Theory]
    [InlineData("--active")]
    [InlineData("--system")]
    [InlineData("--profile", "auto")]
    public async Task ExternalSystemProxyCannotBeCombinedWithOtherRoutes(params string[] options)
    {
        using CliFixture cli = new();
        Prepare(cli);
        var result = await cli.JsonAsync(2, ["preflight", "--system", .. options, "--workload", "code", "--dry-run"]);
        Assert.Equal("invalid_arguments", result.GetProperty("error").GetProperty("code").GetString());
        Assert.False(Directory.Exists(Path.Combine(cli.DirectoryPath, "sessions")));
    }

    [Fact]
    public async Task ExplicitDiscoveryMapsSlotsWithoutDisclosingAddresses()
    {
        using CliFixture cli = new();
        Prepare(cli);
        var list = await cli.JsonAsync(0, "workloads");
        Assert.Equal("code", list.GetProperty("result").GetProperty("names")[0].GetString());
        Assert.DoesNotContain("model", list.GetRawText());
        var describe = await cli.JsonAsync(0, "workloads", "show", "code");
        Assert.True(describe.GetProperty("result").GetProperty("targetsConfigured").GetBoolean());
        Assert.Equal("git", describe.GetProperty("result").GetProperty("needs")[1].GetProperty("target").GetString());
        Assert.DoesNotContain("example.org", describe.GetRawText());
        await cli.JsonAsync(2, "workloads", "show", "../secret");
    }

    [Fact]
    public async Task BothPreviewsAreReadOnlyAndHideEndpointsAndChildArguments()
    {
        using CliFixture cli = new();
        Prepare(cli);
        string[] files = Directory.GetFiles(cli.DirectoryPath, "*", SearchOption.AllDirectories);
        var response = await cli.JsonAsync(0, "preflight", "--profile", "auto", "--workload", "code", "--dry-run");
        Assert.Equal("planned", response.GetProperty("state").GetString());
        Assert.False(response.GetProperty("result").GetProperty("launchesChild").GetBoolean());
        Assert.DoesNotContain("model", response.GetRawText());
        var (exit, output) = await cli.RunAsync(["run", "--profile", "auto", "--workload", "code", "--dry-run", "--json",
            "--", "client", "--workload", CliFixture.Secret]);
        Assert.Equal(0, exit);
        Assert.Contains("\"launchesChild\":true", output);
        Assert.DoesNotContain("model", output);
        Assert.Equal(files, Directory.GetFiles(cli.DirectoryPath, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task InvalidPreflightNeverOpensARoute()
    {
        using CliFixture cli = new();
        Prepare(cli);
        await cli.JsonAsync(2, "preflight", "--profile", "auto");
        await cli.JsonAsync(2, "preflight", "--profile", "auto", "--workload", "code", "--", "client");
        await cli.JsonAsync(2, "preflight", "--profile", "auto", "--workload", "../bad", "--dry-run");
        cli.Write("service-targets.json", "{}");
        var result = await cli.JsonAsync(2, "preflight", "--profile", "auto", "--workload", "code", "--dry-run");
        Assert.Equal("target_not_configured", result.GetProperty("error").GetProperty("code").GetString());
    }
}
