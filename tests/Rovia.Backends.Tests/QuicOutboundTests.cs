using System.Text.Json;
using Rovia.Backends.SingBox;
using Rovia.Core.Models;

namespace Rovia.Backends.Tests;

public class QuicOutboundTests
{
    [Theory]
    [InlineData(ProxyProtocol.Hysteria2)]
    [InlineData(ProxyProtocol.Tuic)]
    public void BuildsTlsOutboundAndRejectsUnverifiedPins(ProxyProtocol protocol)
    {
        var n = new ProxyNode { Protocol = protocol, Host = "example.org", Port = 443,
            Credentials = new(Guid.NewGuid().ToString(), "secret"), Tls = new(true, "example.org"),
            Quic = new() { Ports = ["400:500"], HopSeconds = 30, UpMbps = 15, Congestion = "bbr", Alpn = ["h3"] } };
        var builder = new SingBoxConfigBuilder();
        using var config = JsonDocument.Parse(builder.Build(n, new() { Mode = SingBoxConnectionMode.Tun }));
        var outbound = config.RootElement.GetProperty("outbounds")[0];
        Assert.Equal("h3", outbound.GetProperty("tls").GetProperty("alpn")[0].GetString());
        if (protocol == ProxyProtocol.Tuic)
            Assert.Equal("bbr", outbound.GetProperty("congestion_control").GetString());
        else
        {
            Assert.Equal("400:500", outbound.GetProperty("server_ports")[0].GetString());
            Assert.Equal("salamander", outbound.GetProperty("obfs").GetProperty("type").GetString());
            Assert.False(outbound.TryGetProperty("server_port", out _));
        }
        Assert.Throws<InvalidOperationException>(() => builder.Build(n with { Quic = new() { CertificateHash = "bad" } }, new()));
    }
}
