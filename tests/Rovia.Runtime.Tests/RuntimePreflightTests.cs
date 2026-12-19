using System.Net;
using System.Net.Sockets;
using Rovia.Runtime.Runtime;

namespace Rovia.Runtime.Tests;

/// <summary>Validates proxy runtime preflight checks.</summary>
public sealed class RuntimePreflightTests
{
    [Theory]
    [InlineData("sing-box", "sing-box", true)]
    [InlineData("Xray", "xray", true)]
    [InlineData("Xray", "sing-box", false)]
    [InlineData("other", "other", false)]
    [InlineData(null, "sing-box", false)]
    public void BackendIdentity_RequiresKnownNamePidAndExactCreationTicks(string? saved, string observed, bool match)
    {
        const long started = 639_000_000_000_000_000;
        RuntimeState state = new() { BackendProcessId = 123, BackendName = saved, BackendStartedUtcTicks = started };
        Assert.Equal(match, state.MatchesBackend(123, observed, started));
        Assert.False(state.MatchesBackend(123, observed, started + 1));
        Assert.False(state.MatchesBackend(124, observed, started));
        Assert.False((state with { BackendStartedUtcTicks = null }).MatchesBackend(123, observed, started));
        Assert.False((state with { BackendStartedUtcTicks = 0 }).MatchesBackend(123, observed, 0));
    }

    [Fact]
    public void StopOrphanedBackend_SkipsLegacyStatesLiveHostsAndMissingProcesses()
    {
        RuntimeState legacy = System.Text.Json.JsonSerializer.Deserialize<RuntimeState>(
            """{"IsRunning":false,"BackendProcessId":123,"BackendName":"Xray"}""")!;
        Assert.Null(legacy.BackendStartedUtcTicks);
        Assert.False(RuntimePreflight.StopOrphanedBackend(legacy));
        RuntimeState identified = legacy with { BackendStartedUtcTicks = 1 };
        Assert.False(RuntimePreflight.StopOrphanedBackend(identified with { IsRunning = true }));
        Assert.False(RuntimePreflight.StopOrphanedBackend(identified with { BackendProcessId = int.MaxValue }));
        Assert.False(RuntimePreflight.StopOrphanedBackend(identified with { BackendProcessId = Environment.ProcessId }));
    }

    [Fact]
    public void EnsurePortAvailable_RejectsOccupiedPort()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => RuntimePreflight.EnsurePortAvailable(port));
            Assert.Contains("already in use", exception.Message);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void EnsurePortAvailable_AcceptsFreePort()
    {
        TcpListener reservation = new(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        RuntimePreflight.EnsurePortAvailable(port);
    }

    [Fact]
    public void DeleteGeneratedConfigs_RemovesOnlyRuntimeCredentials()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"rovia-preflight-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "sing-box.json"), "secret");
            File.WriteAllText(Path.Combine(directory, "xray.json"), "secret");
            File.WriteAllText(Path.Combine(directory, "keep.txt"), "safe");

            int deleted = RuntimePreflight.DeleteGeneratedConfigs(directory);

            Assert.Equal(2, deleted);
            Assert.False(File.Exists(Path.Combine(directory, "sing-box.json")));
            Assert.False(File.Exists(Path.Combine(directory, "xray.json")));
            Assert.True(File.Exists(Path.Combine(directory, "keep.txt")));
        }
        finally { Directory.Delete(directory, true); }
    }
}
