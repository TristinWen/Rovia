using Rovia.Config.Storage;
using Rovia.Core.Policies;

namespace Rovia.Config.Tests;

/// <summary>Offline previews must never guess how a dynamic rule matches.</summary>
public sealed class RouteLabTests
{
    [Fact]
    public void FirstMatchRespectsDestinationAlternativesAndCase()
    {
        RoutingConfiguration profile = new() { Rules = [
            new() { Enabled = false, Ports = ["0-65535"] },
            new() { Name = "Local", Action = RouteAction.Direct, DomainSuffixes = ["example.org"], IpCidrs = ["fd00::/8"],
                Networks = ["tcp"], Ports = ["440-450"], ProcessNames = ["Git.exe"] },
            new() { Action = RouteAction.Block, Ports = ["443"] }
        ] };
        var q = new RouteQuery("A.example.org", null, 443, "tcp", "git.exe");
        Assert.Equal(new RouteDecision("direct", 2, "matched"), RouteLab.Explain(profile, q));
        Assert.Equal("unknown", RouteLab.Explain(profile, q with { Process = null }).Action);
        Assert.Equal("direct", RouteLab.Explain(profile, q with { Domain = null, Ip = "fd00::1" }).Action);
        Assert.Equal("block", RouteLab.Explain(profile, q with { Domain = "badexample.org", Ip = "192.0.2.1" }).Action);
        Assert.Equal("block", RouteLab.Explain(profile, q with { Network = "udp" }).Action);
        Assert.Equal("proxy", RouteLab.Explain(profile, q with { Port = 8443 }).Action);
    }

    [Fact]
    public void UnknownStopsBeforeLaterFallback()
    {
        var profile = RuleProfiles.Preset(true);
        var q = new RouteQuery("localhost", "127.0.0.1", 443, "tcp");
        Assert.Equal("rule-set", RouteLab.Explain(profile, q).Reason);
        Assert.Equal("direct", RouteLab.Explain(RuleProfiles.Preset(false), q).Action);
        Assert.Equal("ip-required", RouteLab.Explain(RuleProfiles.Preset(false), q with { Ip = null }).Reason);
        Assert.Equal("block", RouteLab.Explain(profile, q with { Network = "udp" }).Action);
        Assert.Equal("unknown", RouteLab.Explain(profile, q with { Port = 53, Inbound = "tun-in" }).Action);
    }

    [Fact]
    public void LintAndComparisonExplainShadowingAndFailedExpectations()
    {
        var deny = new RoutingRule { Ports = ["443"], Action = RouteAction.Block };
        RoutingConfiguration profile = new() { Rules = [deny, deny with { Name = "duplicate" }, deny with { Action = RouteAction.Direct },
            new() { Ports = ["0-65535"], Action = RouteAction.Direct }, new() { Ports = ["80"] }] };
        var findings = RouteLab.Lint(profile);
        Assert.Contains(new RouteFinding(2, "duplicate", 1), findings);
        Assert.Contains(new RouteFinding(3, "shadowed", 1), findings);
        Assert.Contains(new RouteFinding(5, "shadowed", 4), findings);
        Assert.Contains(new RouteFinding(4, "all-direct"), findings);
        var tests = RouteLab.ParseTests("""{"tests":[{"port":443,"expect":"proxy"},{"port":80,"expect":"direct"}]}""");
        var diff = RouteLab.Compare(new(), profile, tests);
        Assert.Equal(5, diff.ChangedRows.Length);
        Assert.False(diff.Tests[0].Passed);
        Assert.True(diff.Tests[1].Passed);
        Assert.Equal("proxy", diff.Tests[0].Current.Action);
        Assert.Equal("block", diff.Tests[0].Proposed.Action);
    }

    [Theory]
    [InlineData("""{"tests":[]}""")]
    [InlineData("""{"tests":[{"domain":"example.org"}]}""")]
    [InlineData("""{"tests":[{"port":-1,"expect":"proxy"}]}""")]
    [InlineData("""{"tests":[{"domain":"https://example.org/?q=x","expect":"proxy"}]}""")]
    [InlineData("""{"tests":[{"ip":"no address","expect":"direct"}]}""")]
    public void InvalidQueriesCannotPass(string json) => Assert.Throws<InvalidDataException>(() => RouteLab.ParseTests(json));
}
