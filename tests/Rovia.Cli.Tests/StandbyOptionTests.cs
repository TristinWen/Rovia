namespace Rovia.Cli.Tests;

public class StandbyOptionTests
{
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
