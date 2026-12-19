namespace Rovia.Cli.Tests;

/// <summary>Tests safety previews with no writes to Windows or the real data directory.</summary>
public sealed class PolicyCommandTests
{
    [Fact]
    public async Task RejectAmbiguousSessionCommandsAndPreviewStablePolicy()
    {
        using CliFixture cli = new();
        foreach (string op in new[] { "disconnect", "status" })
        {
            var result = await cli.RunAsync([op, "--session=bad"]);
            Assert.Equal(2, result.ExitCode);
            Assert.Contains("invalid_arguments", result.Output);
            await cli.JsonAsync(2, op, "--stable");
        }
        cli.SeedNode();
        var preview = await cli.JsonAsync(0, "connect-auto", "--stable", "--dry-run");
        Assert.Equal("stable", preview.GetProperty("result").GetProperty("routePolicy").GetString());
    }

    [Fact]
    public async Task PreviewThenPersistAndRemoveOneApp()
    {
        using CliFixture cli = new();
        await cli.JsonAsync(0, "apps", "set", "editor.exe", "proxy", "--dry-run");
        Assert.Empty(Directory.GetFiles(cli.DirectoryPath));
        await cli.JsonAsync(0, "apps", "set", "editor.exe", "block");
        var result = await cli.JsonAsync(0, "apps", "list");
        Assert.Equal("block", result.GetProperty("result").GetProperty("applications")[0].GetProperty("action").GetString());
        await cli.JsonAsync(0, "apps", "remove", "EDITOR.exe");
        await cli.JsonAsync(2, "apps", "set", "*.exe", "direct");
        await cli.JsonAsync(2, "apps", "set", "editor.exe", "direct", "--dr-run");
    }

    [Fact]
    public async Task GuardCannotWriteWithoutConfirmation()
    {
        using CliFixture cli = new();
        string path = Path.Combine(cli.DirectoryPath, "example.exe");
        var preview = await cli.JsonAsync(0, "guard", "enable", path, "--dry-run");
        Assert.Equal("planned", preview.GetProperty("state").GetString());
        Assert.DoesNotContain(path, preview.GetRawText());
        await cli.JsonAsync(2, "guard", "enable", path);
        await cli.JsonAsync(2, "guard", "disable", path);
        Assert.Empty(Directory.GetFiles(cli.DirectoryPath));
    }
}
