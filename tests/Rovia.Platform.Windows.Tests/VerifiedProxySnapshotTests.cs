using Rovia.Platform.Windows.Proxy;
using Rovia.Runtime.Runtime;

namespace Rovia.Platform.Windows.Tests;

public sealed class VerifiedProxySnapshotTests
{
    [Fact]
    public void SnapshotIsReadOnlyAndCannotClaimWorkloadReadiness()
    {
        var saved = new RuntimeState
        {
            IsRunning = true, TrafficMode = "tun-proxy", NodeId = "a",
            BackendName = "sing-box", BackendProcessId = 20, BackendStartedUtcTicks = 42,
            LocalEndpoint = "socks5://127.0.0.1:10808/", WorkloadCompatible = true, RoutePolicy = "stable"
        };
        var proxy = new SystemProxySnapshot(true, "127.0.0.1:10808", "<local>", null);
        var result = VerifiedProxySnapshot.Match(saved, saved, proxy, (20, 42));
        Assert.NotNull(result);
        Assert.False(result.WorkloadCompatible);
        Assert.Null(result.RoutePolicy);
        Assert.Null(VerifiedProxySnapshot.Match(saved, saved, proxy, null));
        Assert.Null(VerifiedProxySnapshot.Match(saved, saved, proxy, (20, 41)));
        Assert.Null(VerifiedProxySnapshot.Match(saved, saved, proxy with { Enabled = false }, (20, 42)));
        Assert.Null(VerifiedProxySnapshot.Match(saved, saved, proxy with { Override = "*" }, (20, 42)));
        Assert.Null(VerifiedProxySnapshot.Match(saved, saved, proxy with { Server = "127.0.0.1:2080" }, (20, 42)));
        Assert.Null(VerifiedProxySnapshot.Match(saved, saved with { Switching = true }, proxy, (20, 42)));
        Assert.Null(VerifiedProxySnapshot.Match(saved, saved with { NodeId = "b" }, proxy, (20, 42)));
    }
}
