using Rovia.Runtime.Tasks;

namespace Rovia.Cli.Tests;

public class ProjectNetworkTests
{
    [Fact]
    public async Task ExplicitWorkspaceUsesOnlyLocalAliases()
    {
        using CliFixture cli = new();
        WorkloadCliTests.Prepare(cli);
        File.WriteAllText(Path.Combine(cli.DirectoryPath, ".rovia.yaml"), ProjectNetwork.Template.Replace("github", "git"));
        var check = await cli.JsonAsync(0, "check", "--workspace", cli.DirectoryPath);
        Assert.False(check.GetProperty("result").GetProperty("sendsProbes").GetBoolean());
        await cli.JsonAsync(0, "preflight", "--workspace", cli.DirectoryPath, "--profile", "auto", "--dry-run");
        await cli.JsonAsync(2, "preflight", "--workspace", cli.DirectoryPath, "--workload", "code", "--profile", "auto", "--dry-run");
    }

    [Theory]
    [InlineData("command: start")]
    [InlineData("version: 1")]
    [InlineData("  recordPayload: true")]
    [InlineData("  - service: https://evil.invalid")]
    public void RejectsPayloadAndDuplicateOrUnknownKeys(string input) =>
        Assert.Throws<InvalidDataException>(() => ProjectNetwork.Parse(ProjectNetwork.Template + "\n" + input));
}
