using Rovia.Config.Storage;
using Rovia.Core.Policies;

namespace Rovia.Cli.Tests;

/// <summary>Workload probes can narrow permitted traffic without changing the shared policy.</summary>
public sealed class TaskPolicyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DenyDirectIsExplicitAndLeavesSavedProfileIntact(bool bypass)
    {
        using CliFixture cli = new();
        WorkloadCliTests.Prepare(cli);
        var preset = RuleProfiles.Preset(bypass);
        string path = cli.Write("routing.json", RuleProfiles.Format(preset));
        var before = File.ReadAllText(path);
        string[] args = ["preflight", "--profile", "auto", "--workload", "code", "--dry-run"];
        var denied = await cli.JsonAsync(2, args);
        Assert.Equal("unsupported_policy", denied.GetProperty("error").GetProperty("code").GetString());
        var plan = (await cli.JsonAsync(0, [.. args, "--deny-direct"])).GetProperty("result");
        Assert.False(plan.GetProperty("mayRouteDirect").GetBoolean());
        Assert.Equal(preset.Rules.Count, plan.GetProperty("routingRules").GetInt32());
        Assert.Equal(preset.Rules.Count(r => r.Action == RouteAction.Direct), plan.GetProperty("directRulesBlocked").GetInt32());
        Assert.Equal(before, File.ReadAllText(path));
        Assert.False(Directory.Exists(Path.Combine(cli.DirectoryPath, "sessions")));
    }

    [Fact]
    public async Task DenyDirectCannotChangeSharedTrafficOrBypassProcessBlocks()
    {
        using CliFixture cli = new();
        WorkloadCliTests.Prepare(cli);
        cli.Write("routing.json", """{"Rules":[{"ProcessNames":["git.exe"],"Action":"Block"}]}""");
        var response = await cli.JsonAsync(2, "preflight", "--profile", "auto", "--workload", "code", "--deny-direct", "--dry-run");
        Assert.Equal("unsupported_policy", response.GetProperty("error").GetProperty("code").GetString());
        foreach (string option in new[] { "--system", "--active" })
        {
            response = await cli.JsonAsync(2, "preflight", option, "--workload", "code", "--deny-direct", "--dry-run");
            Assert.Equal("invalid_arguments", response.GetProperty("error").GetProperty("code").GetString());
        }
        Assert.Equal(2, (await cli.RunAsync(["run", "--profile", "auto", "--deny-direct", "--dry-run", "--json", "--", "client"])).ExitCode);
    }
}
