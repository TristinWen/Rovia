namespace Rovia.Cli.Tests;
public class AgentEventOptionsTests
{
    [Theory]
    [InlineData("-a never exec --json", 0)]
    [InlineData("--ask-for-approval never exec --json", 0)]
    [InlineData("--ask-for-approval=on-request exec --json", 0)]
    [InlineData("-a never login --json", 2)]
    [InlineData("-a never exec -- --json", 2)]
    [InlineData("-a never exec --help", 2)]
    [InlineData("login exec --json", 2)]
    public async Task ApprovalPolicyBeforeExecPreservesEventContract(string arguments, int exit)
    {
        using CliFixture cli = new();
        cli.SeedNode();
        var result = await cli.RunAsync(["run", "--profile", "auto", "--codex-events", "--dry-run", "--json",
            "--", "codex", .. arguments.Split(' ')]);
        Assert.Equal(exit, result.ExitCode);
    }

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
