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
    public async Task GuardPreviewRespectsTargetAndRemovalRules()
    {
        using CliFixture cli = new();
        string target = cli.Write("editor.exe", "");
        string reserved = cli.Write("sing-box.exe", "");
        var enable = await cli.JsonAsync(0, "guard", "enable", target, "--dry-run");
        Assert.True(enable.GetProperty("result").GetProperty("targetEligible").GetBoolean());
        var forbidden = await cli.JsonAsync(0, "guard", "enable", reserved, "--dry-run");
        Assert.False(forbidden.GetProperty("result").GetProperty("targetEligible").GetBoolean());
        string absent = Path.Combine(cli.DirectoryPath, "absent.exe");
        var remove = await cli.JsonAsync(0, "guard", "disable", absent, "--dry-run");
        Assert.True(remove.GetProperty("result").GetProperty("targetEligible").GetBoolean());
        var status = await cli.JsonAsync(0, "guard", "status", absent, "--dry-run");
        Assert.False(status.GetProperty("result").GetProperty("requiresAdministrator").GetBoolean());
        Assert.Equal(2, Directory.GetFiles(cli.DirectoryPath).Length);
    }

    [Fact]
    public async Task GuardCannotWriteWithoutConfirmation()
    {
        using CliFixture cli = new();
        string path = Path.Combine(cli.DirectoryPath, "example.exe");
        var preview = await cli.JsonAsync(0, "guard", "enable", path, "--dry-run");
        Assert.Equal("planned", preview.GetProperty("state").GetString());
        Assert.DoesNotContain(path, preview.GetRawText());
        var plan = preview.GetProperty("result");
        Assert.False(plan.GetProperty("targetExists").GetBoolean());
        Assert.False(plan.GetProperty("targetEligible").GetBoolean());
        Assert.False(plan.GetProperty("trafficVerified").GetBoolean());
        Assert.True(plan.GetProperty("requiresAdministrator").GetBoolean());
        Assert.Equal(Rovia.Platform.Windows.Security.WindowsPrivileges.IsAdministrator,
            plan.GetProperty("isAdministrator").GetBoolean());
        await cli.JsonAsync(2, "guard", "enable", path);
        await cli.JsonAsync(2, "guard", "disable", path);
        Assert.Empty(Directory.GetFiles(cli.DirectoryPath));
    }
}
