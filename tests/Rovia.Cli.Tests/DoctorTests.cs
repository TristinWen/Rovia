using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Runtime;

namespace Rovia.Cli.Tests;

/// <summary>Exercises only synthetic application settings and fixed, redacted response fields.</summary>
public sealed class DoctorTests
{
    [Theory]
    [InlineData("codex", "export HTTP_PROXY='http://127.0.0.1:7080'", "different-port")]
    [InlineData("git", "[http \"https://example.invalid\"]\nproxy = http://127.0.0.1:2080", "same-port")]
    [InlineData("npm", "https-proxy=http://secret@example.invalid", "custom-proxy")]
    [InlineData("pip", "[global]\nproxy: http://127.0.0.1:7080", "different-port")]
    [InlineData("nuget", "<configuration><config><add key=\"http_proxy\" value=\"http://127.0.0.1:2080\"/></config></configuration>", "same-port")]
    [InlineData("nuget", "<!DOCTYPE config [<!ENTITY secret SYSTEM 'file:///never'>]><config/>", "unreadable")]
    [InlineData("environment", "NO_PROXY=localhost,::1", "no-key")]
    [InlineData("environment", "NO_PROXY=*", "bypass")]
    [InlineData("npm", "proxy=$PRIVATE_SETTING", "custom-proxy")]
    [InlineData("git", "[include]\npath=secret\n[other]\nproxy=https://secret", "no-key")]
    public void AnalyzeCommonSettingsWithoutReturningTheirValues(string app, string input, string reason)
    {
        var finding = DoctorSettings.Inspect(app, input, 2080);
        Assert.Equal(reason, finding.Reason);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(finding));
    }

    [Fact]
    public async Task InactiveHostChecksTheConfiguredPortWithoutConnecting()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using CliFixture cli = new() { ListenPort = ((IPEndPoint)listener.LocalEndpoint).Port };
        Assert.Equal("port-occupied", await ListenerReasonAsync(cli));
        Assert.False(listener.Pending());
        listener.Stop();
        Assert.Equal("off", await ListenerReasonAsync(cli));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public async Task InvalidListenerPortsAreNotReportedAsFree(int port)
    {
        using CliFixture cli = new() { ListenPort = port };
        Assert.Equal("unreadable", await ListenerReasonAsync(cli));
    }

    [Fact]
    public async Task CombinedModeValidatesItsLiveListenerInsteadOfReportingAConflict()
    {
        if (!OperatingSystem.IsWindows()) return;
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using CliFixture cli = new() { ListenPort = ((IPEndPoint)listener.LocalEndpoint).Port };
        using Process backend = Process.GetCurrentProcess();
        // A separate, idle CLI process stands in for the host without changing any system settings.
        using Process host = cli.Start(["mcp", "--stdio"]);
        try
        {
            RuntimeState state = new()
            {
                IsRunning = true, TrafficMode = "tun-proxy", LocalEndpoint = $"socks5://127.0.0.1:{cli.ListenPort}",
                ProcessId = host.Id, HostStartedUtcTicks = host.StartTime.ToUniversalTime().Ticks,
                BackendProcessId = backend.Id, BackendStartedUtcTicks = backend.StartTime.ToUniversalTime().Ticks
            };
            cli.Write("runtime-state.json", JsonSerializer.Serialize(state));
            Assert.Contains(await ListenerReasonAsync(cli), new[] { "different-port", "local-listener" });
            listener.Stop();
            Assert.Equal("owner-mismatch", await ListenerReasonAsync(cli));
        }
        finally
        {
            host.StandardInput.Close();
            if (!host.WaitForExit(5000)) host.Kill(entireProcessTree: true);
        }
    }

    private static async Task<string?> ListenerReasonAsync(CliFixture cli)
    {
        var result = (await cli.JsonAsync(0, "doctor", "--app", "codex")).GetProperty("result");
        return result.GetProperty("checks").EnumerateArray()
            .Single(item => item.GetProperty("source").GetString() == "rovia").GetProperty("reason").GetString();
    }

    [Fact]
    public async Task DoctorUsesFixedCodesAndMakesNoChanges()
    {
        using CliFixture cli = new();
        string config = $"HTTP_PROXY=https://{CliFixture.Secret}@private-provider.invalid\n";
        string path = cli.Write(".env", config);
        var result = (await cli.JsonAsync(0, "doctor", "--app", "codex", "--explain")).GetProperty("result");
        Assert.False(result.GetProperty("networkProbed").GetBoolean());
        Assert.Contains(result.GetProperty("checks").EnumerateArray(), item =>
            item.GetProperty("source").GetString() == "codex" && item.GetProperty("reason").GetString() == "custom-proxy");
        Assert.DoesNotContain("nuget", result.GetRawText());
        Assert.Contains("review-app-proxy-precedence", result.GetProperty("advice").GetRawText());
        Assert.Equal(config, File.ReadAllText(path));
        Assert.Single(Directory.EnumerateFiles(cli.DirectoryPath));
        await cli.JsonAsync(2, "doctor", "--app", CliFixture.Secret);
        await cli.JsonAsync(2, "doctor", "--apply");
    }
}
