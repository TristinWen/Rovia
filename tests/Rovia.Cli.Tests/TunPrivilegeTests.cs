using System.Diagnostics;
using Rovia.Platform.Windows.Security;

namespace Rovia.Cli.Tests;

/// <summary>Uses offline previews and an empty, unelevated fixture. No backend is required.</summary>
public sealed class TunPrivilegeTests
{
    [Theory]
    [InlineData("system-proxy")]
    [InlineData("tun")]
    public async Task PreviewReportsRequiredAndCurrentPrivileges(string mode)
    {
        using CliFixture cli = new() { TrafficMode = mode };
        cli.SeedNode();
        var response = await cli.JsonAsync(0, "connect-auto", "--dry-run");
        var plan = response.GetProperty("result");
        bool required = OperatingSystem.IsWindows() && mode == "tun";
        Assert.Equal(required, plan.GetProperty("requiresAdministrator").GetBoolean());
        Assert.Equal(WindowsPrivileges.IsAdministrator, plan.GetProperty("isAdministrator").GetBoolean());
        Assert.Equal(!required || WindowsPrivileges.IsAdministrator, plan.GetProperty("privilegesReady").GetBoolean());
        Assert.False(plan.GetProperty("egressChecked").GetBoolean());
        Assert.Single(Directory.GetFileSystemEntries(cli.DirectoryPath));
    }

    [Fact]
    public async Task UnelevatedTunRejectsBeforeOpeningStoresOrRecoveringPlatformSettings()
    {
        if (!OperatingSystem.IsWindows() || WindowsPrivileges.IsAdministrator) return;
        using CliFixture cli = new() { TrafficMode = "tun" };
        var error = (await cli.JsonAsync(2, "connect-auto")).GetProperty("error");
        Assert.Equal("access_denied", error.GetProperty("code").GetString());
        Assert.Contains("system-proxy", error.GetProperty("message").GetString());
        using Process host = cli.Start(["host-auto"]);
        host.StandardInput.Close();
        await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, host.ExitCode);
        Assert.Contains("administrator", await host.StandardError.ReadToEndAsync());
        Assert.Empty(Directory.GetFileSystemEntries(cli.DirectoryPath));
    }
}
