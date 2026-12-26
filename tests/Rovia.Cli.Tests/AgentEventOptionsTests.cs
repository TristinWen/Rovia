namespace Rovia.Cli.Tests;
public class AgentEventOptionsTests
{
    [Theory]
    [InlineData("codex","exec","--json",0)]
    [InlineData("client","exec","--json",2)]
    [InlineData("codex","exec","--help",2)]
    [InlineData("codex","login","--json",2)]
    public async Task OnlyExplicitCodexExecJson(string exe, string verb, string flag, int exit)
    {
        using CliFixture cli = new();
        cli.SeedNode();
        string[] options = ["--codex-events","--dry-run","--json","--",exe,verb,flag];
        Assert.Equal(exit, (await cli.RunAsync(["run","--profile","auto",.. options])).ExitCode);
        Assert.Equal(2, (await cli.RunAsync(["run","--profile","auto","--no-receipt",.. options])).ExitCode);
    }
}
