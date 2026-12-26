using Rovia.Config.Storage;
using Rovia.Core.Policies;
using System.Text.Json;

namespace Rovia.Config.Tests;

public sealed class V2RayNRuleTests
{
    [Fact]
    public void PreservesGeositeCategoryExclusionAndRejectsPathSegments()
    {
        var profile = RuleProfiles.Parse("""[{"domain":["geosite:category-ai-!cn"],"outboundTag":"proxy"}]""");
        Assert.Equal("geosite:category-ai-!cn", Assert.Single(profile.Rules[0].RuleSets));
        Assert.Throws<ArgumentException>(() =>
            RuleProfiles.Parse("""[{"domain":["geosite:../test-!cn"],"outboundTag":"proxy"}]"""));
    }

    private const string Rows = """
        [{"remarks":"UDP","port":"443","network":"udp","outboundTag":"block","enabled":true},
         {"Domain":["geosite:google","full:example.org","domain:example.com","keyword:test","regexp:^a{1,2}"],"OutboundTag":"proxy"},
         {"ip":["geoip:private","geoip:cn","223.5.5.5","2001:db8::1"],"outboundTag":"direct","enabled":false},
         {"process":["demo.exe"],"port":"80,443,500-510","outboundTag":"proxy","ruleType":1}]
        """;

    [Fact]
    public void ReadsClipboardRowsAndStoredRuleSetWithoutActivatingAnything()
    {
        var rows = RuleProfiles.Parse(Rows).Rules;
        Assert.Equal(RouteAction.Block, rows[0].Action);
        Assert.Equal("udp", rows[0].Networks.Single());
        Assert.Equal("geosite:google", rows[1].RuleSets.Single());
        Assert.Equal("^a{1,2}", rows[1].DomainRegex.Single());
        Assert.True(rows[2].PrivateIp);
        Assert.False(rows[2].Enabled);
        Assert.Equal(3, rows[3].Ports.Count);
        var wrapped = RuleProfiles.Parse(JsonSerializer.Serialize(new { Remarks = "Imported", RuleSet = Rows,
            Sort = 4, DomainStrategy4Singbox = "prefer_ipv6", FinalOutboundTag = "direct" }));
        Assert.Equal(4, wrapped.Order);
        Assert.Equal("Imported", wrapped.Name);
        Assert.Equal("prefer_ipv6", wrapped.DomainStrategy);
        Assert.Equal(RouteAction.Direct, RuleProfiles.Parse(RuleProfiles.Format(wrapped)).Rules.Last().Action);
    }

    [Theory]
    [InlineData("""[{"port":"53","outboundTag":"direct","ruleType":2}]""")]
    [InlineData("""[{"port":"443","outboundTag":"custom"}]""")]
    [InlineData("""[{"network":"tcp","sourcePort":123,"outboundTag":"direct"}]""")]
    public void RefusesUnsupportedSemantics(string json) => Assert.Throws<InvalidDataException>(() => RuleProfiles.Parse(json));
}
