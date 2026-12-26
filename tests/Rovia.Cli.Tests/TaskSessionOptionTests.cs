using Rovia.Config.Storage;

namespace Rovia.Cli.Tests;

public sealed class TaskSessionOptionTests
{
    [Fact]
    public async Task NamedPolicyAndDeadlineAreLocalAndPreviewable()
    {
        using CliFixture cli = new();
        WorkloadCliTests.Prepare(cli);
        var profile = RuleProfiles.Preset(false);
        new RuleProfiles(cli.DirectoryPath).Save(profile, false);
        var result = await cli.RunAsync(["run", "--profile", "auto", "--policy", profile.Name, "--duration-ms", "3000",
            "--no-receipt", "--dry-run", "--json", "--", "client"]);
        Assert.Equal(0, result.ExitCode);
        Assert.False(File.Exists(Path.Combine(cli.DirectoryPath, "routing.json")));
        foreach (var flag in new[] { "--duration-ms", "--policy" })
            Assert.Equal(2, (await cli.RunAsync(["run", "--profile", "auto", "--dry-run", "--json", flag, "--", "client"])).ExitCode);
    }
}
