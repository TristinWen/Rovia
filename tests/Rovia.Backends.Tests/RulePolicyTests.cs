using System.Text.Json;
using Rovia.Backends.SingBox;
using Rovia.Core.Models;
using Rovia.Core.Policies;

namespace Rovia.Backends.Tests;

public class RulePolicyTests
{
    [Fact]
    public void OrderedTunRulesRespectPortsAndSkipDisabledRows()
    {
        var json = new SingBoxConfigBuilder().Build(new ProxyNode { Protocol = ProxyProtocol.Trojan },
            new() { Mode = SingBoxConnectionMode.Tun, DomainStrategy = "prefer_ipv4", RoutingRules = [
                new() { Enabled = false, Domains = ["ignored.example"] },
                new() { Networks = ["udp"], Ports = ["443"], Action = RouteAction.Block },
                new() { RuleSets = ["geosite:google"] },
                new() { PrivateIp = true, Action = RouteAction.Direct },
                new() { Ports = ["0-65535"] }] });
        using var doc = JsonDocument.Parse(json);
        var route = doc.RootElement.GetProperty("route");
        var rows = route.GetProperty("rules").EnumerateArray().ToArray();
        Assert.Contains(rows, r => r.GetProperty("action").GetString() == "resolve" &&
            r.GetProperty("strategy").GetString() == "prefer_ipv4");
        var reject = Assert.Single(rows.Where(r => r.GetProperty("action").GetString() == "reject"));
        Assert.Equal(443, reject.GetProperty("port")[0].GetInt32());
        Assert.DoesNotContain("ignored.example", json);
        Assert.Equal("0:65535", rows[^1].GetProperty("port_range")[0].GetString());
        Assert.Single(route.GetProperty("rule_set").EnumerateArray());
    }

    [Theory]
    [InlineData("geoip:google", "MetaCubeX/meta-rules-dat/sing/geo/geoip/google.srs")]
    [InlineData("geosite:gfw", "MetaCubeX/meta-rules-dat/sing/geo/geosite/gfw.srs")]
    [InlineData("geoip:cn", "SagerNet/sing-geoip/rule-set/geoip-cn.srs")]
    public void UsesAvailableGeographicSources(string name, string path)
    {
        var json = new SingBoxConfigBuilder().Build(new ProxyNode { Protocol = ProxyProtocol.Trojan },
            new() { RoutingRules = [new() { RuleSets = [name] }] });
        Assert.Contains(path, json);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("443-1")]
    [InlineData("65536")]
    public void RejectsBadPorts(string value) => Assert.Throws<ArgumentException>(() => RulePolicy.Range(value));
}
