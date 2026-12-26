using System.Text.Json;
using Rovia.Config.Storage;
using Rovia.Core.Policies;

namespace Rovia.Cli.Tests;

/// <summary>CLI route previews include app rules and never echo private test destinations.</summary>
public sealed class RouteLabCliTests
{
    [Fact]
    public async Task TestsAndDiffAreOfflineAndFailClosedOnUnknown()
    {
        using CliFixture cli = new();
        var store = new RuleProfiles(cli.DirectoryPath);
        new ApplicationRouteStore(cli.DirectoryPath).Set("git.exe", RouteAction.Direct);
        store.Save(RuleProfiles.Preset(true), false);
        var current = await cli.JsonAsync(0, "rules", "explain", "--domain", "github.com", "--process", "git.exe");
        Assert.Equal("direct", current.GetProperty("result").GetProperty("action").GetString());
        var lint = await cli.JsonAsync(0, "rules", "lint", "--profile", "Bypass CN");
        Assert.Contains("workload-direct", lint.GetRawText());
        string query = """{"tests":[{"domain":"private-node.invalid","process":"git.exe","expect":"direct","network":"tcp","port":443}]}""";
        var (exit, output) = await cli.RunAsync(["rules", "diff", "--profile", "Bypass CN", "--stdin", "--json"], query);
        Assert.Equal(0, exit);
        using var data = JsonDocument.Parse(output);
        var row = data.RootElement.GetProperty("result").GetProperty("tests")[0];
        Assert.Equal("unknown", row.GetProperty("proposed").GetProperty("action").GetString());
        Assert.Equal("direct", row.GetProperty("current").GetProperty("action").GetString());
        var failed = await cli.RunAsync(["rules", "test", "--profile", "Bypass CN", "--stdin", "--json"], query);
        Assert.Equal(2, failed.ExitCode);
        Assert.Contains("rule_test_failed", failed.Output);
        Assert.Equal(0, (await cli.RunAsync(["rules", "test", "--stdin", "--json"], query)).ExitCode);
        Assert.False(File.Exists(Path.Combine(cli.DirectoryPath, "routing.json")));
    }
}
