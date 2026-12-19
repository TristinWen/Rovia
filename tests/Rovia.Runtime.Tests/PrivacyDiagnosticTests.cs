using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Rovia.Runtime.Diagnostics;

namespace Rovia.Runtime.Tests;

/// <summary>Checks transport gates and evidence classification without sending remote traffic.</summary>
public sealed class PrivacyDiagnosticTests
{
    private static readonly Uri Proxy = new("socks5://127.0.0.1:2080");
    private static PrivacyCheckSettings Settings => new()
    {
        Dns = new("https://reports.example.org/dns"),
        DnsZone = "check.example.org",
        Ipv4 = new("https://v4.example.org/path"),
        Ipv6 = new("https://v6.example.org/path"),
        Udp = new("udp://192.0.2.12:4433"),
        Quic = new("https://192.0.2.13/quic"),
        AllowSystemTests = ["dns", "udp", "quic"],
        ProxyEgress = ["192.0.2.1", "2001:db8::1"],
        DirectEgress = ["192.0.2.2", "2001:db8::2"],
        ProxyResolvers = ["192.0.2.3"],
        DirectResolvers = ["192.0.2.4"]
    };

    [Fact]
    public async Task NoConnectionOrNoExplicitRequestReportsReadinessWithoutSendingAnything()
    {
        PrivacyDiagnostic diagnostic = new(Settings);
        PrivacyReport offline = await diagnostic.EvaluateAsync(null, null, true, Unexpected);
        Assert.Equal("disconnected", offline.Mode);
        Assert.False(offline.Tested);
        Assert.All(offline.Checks, item => Assert.Equal("not-connected", item.Reason));
        PrivacyReport dry = await diagnostic.EvaluateAsync(Proxy, "tun", false, Unexpected);
        Assert.Equal("tun", dry.Mode);
        Assert.False(dry.Tested);
        Assert.Equal(5, dry.Checks.Count);
        Assert.All(dry.Checks, item => Assert.Equal("ready", item.Reason));
        PrivacyReport empty = await new PrivacyDiagnostic(new()).EvaluateAsync(Proxy, "tun", true, Unexpected);
        Assert.False(empty.Tested);
        Assert.All(empty.Checks, item => Assert.Equal("not-configured", item.Reason));
    }

    [Fact]
    public async Task SystemPathsRequireSeparateConsentAndProxyDefaultsNeverFallBack()
    {
        PrivacyDiagnostic diagnostic = new(Settings with { AllowSystemTests = [] });
        List<string> attempted = [];
        PrivacyReport report = await diagnostic.EvaluateAsync(Proxy, "system-proxy", true, (probe, _) =>
        {
            attempted.Add(probe.Path);
            Assert.Equal(Proxy, probe.Proxy);
            Assert.False(probe.System);
            throw new IOException("Private address 192.0.2.99");
        });

        Assert.Equal(new[] { "ipv4", "ipv6" }, attempted);
        Assert.Equal(3, report.Checks.Count(item => item.Reason == "system-consent-required"));
        Assert.Equal(2, report.Checks.Count(item => item.Reason == "probe-failed"));
        Assert.All(report.Checks, item => Assert.False(item.Verified));
        Assert.DoesNotContain("192.0.2.", JsonSerializer.Serialize(report));
    }

    [Fact]
    public async Task RequiresNonOverlappingReferencesAndControlledEndpoints()
    {
        PrivacyDiagnostic diagnostic = new(Settings with
        {
            ProxyResolvers = [],
            DirectResolvers = [],
            DirectEgress = ["192.0.2.1"],
            Ipv6 = new("https://v6.example.org/?token=secret"),
            Udp = new("udp://example.org:123"),
            Quic = new("https://example.org/h3")
        });
        PrivacyReport report = await diagnostic.EvaluateAsync(Proxy, "tun", true, Unexpected);
        Assert.False(report.Tested);
        Assert.Equal(new[] { "missing-references", "invalid-references", "invalid-endpoint", "invalid-endpoint", "invalid-endpoint" },
            report.Checks.Select(item => item.Reason));
    }

    [Fact]
    public async Task ComparesEveryPathAgainstTheCorrectReferenceAndReportsUnknownsHonestly()
    {
        PrivacyReport report = await new PrivacyDiagnostic(Settings).EvaluateAsync(Proxy, "tun", true, (probe, _) =>
            Task.FromResult(probe.Path switch
            {
                "dns" => IPAddress.Parse("192.0.2.3"),
                "ipv4" => IPAddress.Parse("192.0.2.2"),
                "ipv6" => IPAddress.Parse("192.0.2.1"),
                "udp" => IPAddress.Parse("192.0.2.20"),
                _ => throw new PlatformNotSupportedException()
            }));
        Assert.True(report.Tested);
        Assert.Equal(new[] { "proxy", "direct", "unknown", "unknown", "unsupported" }, report.Checks.Select(item => item.Outcome));
        Assert.Equal(new[] { "system-dns", "loopback-proxy", "loopback-proxy", "system", "system" }, report.Checks.Select(item => item.Via));
        Assert.Equal(2, report.Checks.Count(item => item.Verified));
        Assert.Equal("wrong-address-family", report.Checks[2].Reason);
        Assert.Equal("unrecognized-egress", report.Checks[3].Reason);
        string json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("192.0.2.", json);
        Assert.DoesNotContain("example.org", json);
        Assert.DoesNotContain("2001:db8", json);
    }

    [Fact]
    public async Task SystemFamilyChecksUseNumericAddressesOnlyAndRespectCallerCancellation()
    {
        PrivacyDiagnostic diagnostic = new(Settings with
        {
            Ipv4 = new("https://192.0.2.40/echo"),
            Ipv6 = new("https://[2001:db8::40]/echo"),
            AllowSystemTests = ["ipv4", "ipv6"]
        });
        PrivacyReport report = await diagnostic.EvaluateAsync(Proxy, "tun", true, (probe, _) =>
        {
            Assert.True(probe.System);
            return Task.FromResult(IPAddress.Parse(probe.Path == "ipv4" ? "192.0.2.1" : "2001:db8::1"));
        });
        Assert.Equal(2, report.Checks.Count(item => item.Outcome == "proxy" && item.Via == "system"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            diagnostic.EvaluateAsync(Proxy, "tun", true, Unexpected, new(true)));
    }

    [Fact]
    public async Task UdpBindsObservationToTheSelectedEndpointAndFreshChallenge()
    {
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(4));
        using UdpClient receiver = new(new IPEndPoint(IPAddress.Loopback, 0));
        Task<IPAddress> observation = PrivacyTransport.ObserveUdpAsync(
            (IPEndPoint)receiver.Client.LocalEndPoint!, "fresh", stop.Token);
        UdpReceiveResult query = await receiver.ReceiveAsync(stop.Token);
        Assert.Equal("ROVIA1 fresh", Encoding.ASCII.GetString(query.Buffer));
        await receiver.SendAsync("ROVIA1 fresh 192.0.2.1"u8.ToArray(), query.RemoteEndPoint, stop.Token);
        Assert.Equal(IPAddress.Parse("192.0.2.1"), await observation);
    }

    [Fact]
    public async Task QuicRequiresHttp3AndChecksCorrelatedBoundedResponse()
    {
        Task<IPAddress> Check(Version version, string body) => PrivacyTransport.ObserveHttpAsync(
            new Echo(version, body), Settings.Quic!, "test", true, default);
        Assert.Equal(IPAddress.Parse("2001:db8::1"), await Check(HttpVersion.Version30, "ROVIA1 test 2001:db8::1\n"));
        await Assert.ThrowsAsync<NotSupportedException>(() => Check(HttpVersion.Version20, "ROVIA1 test 192.0.2.1"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Check(HttpVersion.Version30, "ROVIA1 stale 192.0.2.1"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Check(HttpVersion.Version30, new string('x', 129)));
    }

    private static Task<IPAddress> Unexpected(PrivacyProbe _, CancellationToken token) =>
        throw new InvalidOperationException("No network calls expected.");

    /// <summary>Checks the HTTP/3 contract in memory on systems without a QUIC provider.</summary>
    private sealed class Echo(Version version, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpVersion.Version30, request.Version);
            Assert.Equal(HttpVersionPolicy.RequestVersionExact, request.VersionPolicy);
            Assert.Equal("/quic/test", request.RequestUri!.AbsolutePath);
            Assert.Null(request.Content);
            return Task.FromResult(new HttpResponseMessage { Version = version, Content = new StringContent(body) });
        }
    }
}
