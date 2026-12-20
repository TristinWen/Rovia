using Rovia.Config.Parsing;
using Rovia.Core.Models;

namespace Rovia.Config.Tests;

public class QuicLinkTests
{
    [Theory]
    [InlineData("hy2")]
    [InlineData("hysteria2")]
    public void ParsesHoppingAndKeepsBothSecretsOutOfMetadata(string scheme)
    {
        var n = ProxyLinkParsers.Parse($"{scheme}://a%40b@[::1]:443,500-550/?sni=test.invalid&obfs=salamander&obfs-password=secret&upmbps=9#demo");
        Assert.Equal(ProxyProtocol.Hysteria2, n.Protocol);
        Assert.Equal("a@b", n.Credentials.Password);
        Assert.Equal("secret", n.Credentials.Username);
        Assert.Empty(n.Metadata);
        Assert.Equal("500:550", n.Quic!.Ports[1]);
        Assert.Equal(9, n.Quic.UpMbps);
    }

    [Fact]
    public void ParsesV5()
    {
        var n = ProxyLinkParsers.Parse($"tuic://{Guid.NewGuid()}:a%3Ab@host:443?congestion_control=bbr");
        Assert.Equal("a:b", n.Credentials.Password);
        Assert.Equal("bbr", n.Quic!.Congestion);
    }

    [Theory]
    [InlineData("tuic://bad:p@host")]
    [InlineData("hy2://password@host:500-10")]
    [InlineData("hy2://password@host?pinSHA256=bad")]
    public void InvalidOptionsFailClosed(string s) =>
        Assert.Throws<ProxyLinkParseException>(() => ProxyLinkParsers.Parse(s));
}
