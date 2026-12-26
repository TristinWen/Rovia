namespace Rovia.Cli.Tests;

public sealed class CombinedModeTests
{
    [Theory]
    [InlineData("system-proxy", false, true)]
    [InlineData("tun", true, false)]
    [InlineData("tun-proxy", true, true)]
    public async Task PreviewReportsBothIndependentPlatformChanges(string mode, bool tun, bool proxy)
    {
        using CliFixture cli = new() { TrafficMode = mode };
        cli.SeedNode();
        var response = await cli.JsonAsync(0, "connect-auto", "--stable", "--dry-run");
        var plan = response.GetProperty("result");
        Assert.Equal(mode, plan.GetProperty("trafficMode").GetString());
        Assert.Equal(tun, plan.GetProperty("changesRoutes").GetBoolean());
        Assert.Equal(proxy && OperatingSystem.IsWindows(), plan.GetProperty("changesSystemProxy").GetBoolean());
        Assert.Equal(tun && OperatingSystem.IsWindows(), plan.GetProperty("requiresAdministrator").GetBoolean());
        Assert.False(File.Exists(Path.Combine(cli.DirectoryPath, "system-proxy.json")));
    }
}
