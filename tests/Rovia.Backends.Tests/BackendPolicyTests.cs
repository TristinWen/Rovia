using Rovia.Backends.SingBox;
using Rovia.Backends.Xray;
using Rovia.Core.Models;
using Rovia.Core.Policies;

namespace Rovia.Backends.Tests;

/// <summary>Incompatible backends must fail before stopping the current session or provisioning tools.</summary>
public sealed class BackendPolicyTests
{
    [Fact]
    public async Task XrayCannotIgnoreApplicationOrDnsRules()
    {
        ProxyNode node = new() { Transport = new("xhttp") };
        foreach (SingBoxOptions options in new SingBoxOptions[]
        {
            new() { RoutingRules = [new RoutingRule { ProcessNames = ["sample.exe"], Action = RouteAction.Block }] },
            new() { DnsPolicy = new() { PreferIpv6 = true } },
            new() { Mode = SingBoxConnectionMode.Tun }
        })
        {
            await using ProxyBackendRouter backend = new("unused", options, new XrayOptions());
            await Assert.ThrowsAsync<InvalidOperationException>(() => backend.SwitchNodeAsync(node));
        }
    }
}
