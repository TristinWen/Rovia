using System.Text.Json;
using System.Diagnostics;
using Rovia.Backends.SingBox;
using Rovia.Core.Models;
using Rovia.Core.Policies;

namespace Rovia.Backends.Tests;

/// <summary>Validates deterministic sing-box configuration generation.</summary>
public sealed class SingBoxConfigBuilderTests
{
    [Fact]
    public void Build_MapsVlessRealityAndWebSocket()
    {
        ProxyNode node = new()
        {
            Id = "node", Protocol = ProxyProtocol.Vless, Host = "example.com", Port = 443,
            Credentials = new("11111111-1111-1111-1111-111111111111"),
            Tls = new(true, "cdn.example.com", "chrome", "public-key", "ab"),
            Transport = new("ws", "/proxy", "edge.example.com")
        };

        string first  = new SingBoxConfigBuilder().Build(node, new SingBoxOptions());
        string second = new SingBoxConfigBuilder().Build(node, new SingBoxOptions());
        using JsonDocument document = JsonDocument.Parse(first);

        Assert.Equal(first, second);
        Assert.Equal("vless", document.RootElement.GetProperty("outbounds")[0].GetProperty("type").GetString());
        Assert.Equal("public-key", document.RootElement.GetProperty("outbounds")[0].GetProperty("tls").GetProperty("reality").GetProperty("public_key").GetString());
    }

    [Fact]
    public void Build_MapsHttpTransportWithHeaders()
    {
        ProxyNode node = new()
        {
            Id = "node", Protocol = ProxyProtocol.Vless, Host = "example.com", Port = 443,
            Credentials = new("11111111-1111-1111-1111-111111111111"),
            Tls = new(true, "example.com"),
            Transport = new("http", "/api/v1/data", "example.com", null, "POST", "30s", "10s",
                new Dictionary<string, string> { ["User-Agent"] = "Mozilla/5.0" })
        };

        string json = new SingBoxConfigBuilder().Build(node, new SingBoxOptions());
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement transport = document.RootElement.GetProperty("outbounds")[0].GetProperty("transport");

        Assert.Equal("http", transport.GetProperty("type").GetString());
        Assert.Equal("/api/v1/data", transport.GetProperty("path").GetString());
        Assert.Equal("example.com", transport.GetProperty("host")[0].GetString());
        Assert.Equal("POST", transport.GetProperty("method").GetString());
        Assert.Equal("30s", transport.GetProperty("idle_timeout").GetString());
        Assert.Equal("10s", transport.GetProperty("ping_timeout").GetString());
        Assert.Equal("Mozilla/5.0", transport.GetProperty("headers").GetProperty("User-Agent").GetString());
    }

    [Fact]
    public void Build_MapsH2Transport()
    {
        ProxyNode node = new()
        {
            Id = "node", Protocol = ProxyProtocol.Vless, Host = "example.com", Port = 443,
            Credentials = new("11111111-1111-1111-1111-111111111111"),
            Tls = new(true, "example.com"),
            Transport = new("h2", "/stream", "example.com")
        };

        string json = new SingBoxConfigBuilder().Build(node, new SingBoxOptions());
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement transport = document.RootElement.GetProperty("outbounds")[0].GetProperty("transport");

        Assert.Equal("h2", transport.GetProperty("type").GetString());
        Assert.Equal("/stream", transport.GetProperty("path").GetString());
        Assert.Equal("example.com", transport.GetProperty("host")[0].GetString());
    }

    [Fact]
    public void Build_RejectsXhttpTransport()
    {
        ProxyNode node = new()
        {
            Id = "node", Protocol = ProxyProtocol.Vless, Host = "example.com", Port = 443,
            Credentials = new("11111111-1111-1111-1111-111111111111"),
            Tls = new(true, "example.com"),
            Transport = new("xhttp", "/api/v1/stream", "example.com", null, null, null, null, null,
                "auto", new ByteRange(100, 1000), new ByteRange(1_000_000, 1_000_000))
        };

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() => new SingBoxConfigBuilder().Build(node, new SingBoxOptions()));
        Assert.Contains("Xray", exception.Message);
    }

    [Fact]
    public void Build_AddsTunInboundOnlyWhenRequested()
    {
        ProxyNode node = new() { Protocol = ProxyProtocol.Vless, Host = "example.com", Port = 443, Credentials = new("11111111-1111-1111-1111-111111111111") };
        string json = new SingBoxConfigBuilder().Build(node, new SingBoxOptions { Mode = SingBoxConnectionMode.Tun });
        using JsonDocument document = JsonDocument.Parse(json);
        var tun = document.RootElement.GetProperty("inbounds")[1];
        Assert.Equal("tun", tun.GetProperty("type").GetString());
        Assert.Equal(2, tun.GetProperty("address").GetArrayLength());
        Assert.Contains(":", tun.GetProperty("address")[1].GetString());
        Assert.True(tun.GetProperty("strict_route").GetBoolean());
        var route = document.RootElement.GetProperty("route");
        Assert.True(route.GetProperty("auto_detect_interface").GetBoolean());
        var dns = route.GetProperty("rules")[0];
        Assert.Equal("tun-in", dns.GetProperty("inbound").GetString());
        Assert.Equal(53, dns.GetProperty("port").GetInt32());
        Assert.Equal("hijack-dns", dns.GetProperty("action").GetString());
        using var mixed = JsonDocument.Parse(new SingBoxConfigBuilder().Build(node, new()));
        var mixedRoute = mixed.RootElement.GetProperty("route");
        Assert.False(mixedRoute.TryGetProperty("auto_detect_interface", out _));
        Assert.Empty(mixedRoute.GetProperty("rules").EnumerateArray());
    }

    [Fact]
    public void Build_PreservesOrderedBlocksBeforeHandlingTunnelDns()
    {
        ProxyNode node = new() { Protocol = ProxyProtocol.Trojan, Host = "node.invalid", Port = 443, Credentials = new("", "test") };
        SingBoxOptions options = new()
        {
            Mode = SingBoxConnectionMode.Tun,
            RoutingRules =
            [
                new() { ProcessNames = ["allowed.exe"], Action = RouteAction.Direct },
                new() { IpCidrs = ["192.0.2.0/24"], Action = RouteAction.Block }
            ]
        };
        using var document = JsonDocument.Parse(new SingBoxConfigBuilder().Build(node, options));
        var rules = document.RootElement.GetProperty("route").GetProperty("rules");
        Assert.Equal(5, rules.GetArrayLength());
        foreach (var rule in rules.EnumerateArray().Take(3))
        {
            Assert.Equal("tun-in", rule.GetProperty("inbound").GetString());
            Assert.Equal(53, rule.GetProperty("port").GetInt32());
            Assert.False(rule.TryGetProperty("outbound", out _));
        }
        Assert.Equal("allowed.exe", rules[0].GetProperty("process_name")[0].GetString());
        Assert.Equal("hijack-dns", rules[0].GetProperty("action").GetString());
        Assert.Equal("reject", rules[1].GetProperty("action").GetString());
        Assert.Equal("192.0.2.0/24", rules[1].GetProperty("ip_cidr")[0].GetString());
        Assert.Equal("hijack-dns", rules[2].GetProperty("action").GetString());
        Assert.Equal("direct", rules[3].GetProperty("outbound").GetString());
        Assert.Equal("reject", rules[4].GetProperty("action").GetString());
    }

    [Fact]
    public void Build_MapsRoutingActionsAndLeakResistantDns()
    {
        ProxyNode node = new() { Protocol = ProxyProtocol.Vless, Host = "example.com", Port = 443, Credentials = new("11111111-1111-1111-1111-111111111111") };
        SingBoxOptions options = new()
        {
            RoutingRules =
            [
                new() { DomainSuffixes = ["internal.example"], Action = RouteAction.Direct },
                new() { Domains = ["tracker.example"], Action = RouteAction.Block },
                new() { ProcessNames = ["browser.exe"], Action = RouteAction.Proxy }
            ],
            DnsPolicy = new() { RemoteResolver = new("https://1.1.1.1/dns-query"), ProxyRemoteQueries = true }
        };

        using JsonDocument document = JsonDocument.Parse(new SingBoxConfigBuilder().Build(node, options));
        JsonElement root             = document.RootElement;
        JsonElement rules            = root.GetProperty("route").GetProperty("rules");

        Assert.Equal("direct", rules[0].GetProperty("outbound").GetString());
        Assert.Equal("reject", rules[1].GetProperty("action").GetString());
        Assert.Equal("proxy", rules[2].GetProperty("outbound").GetString());
        Assert.Equal("local", root.GetProperty("route").GetProperty("default_domain_resolver").GetString());
        Assert.Equal("proxy", root.GetProperty("dns").GetProperty("servers")[0].GetProperty("detour").GetString());
        Assert.False(root.GetProperty("dns").GetProperty("disable_cache").GetBoolean());
    }

    [Fact]
    public void Build_RejectsMatcherlessRoutingRule()
    {
        ProxyNode node = new() { Protocol = ProxyProtocol.Vless, Host = "example.com", Port = 443, Credentials = new("11111111-1111-1111-1111-111111111111") };
        SingBoxOptions options = new() { RoutingRules = [new()] };

        Assert.Throws<InvalidOperationException>(() => new SingBoxConfigBuilder().Build(node, options));
    }

    [Fact]
    public async Task Build_PassesInstalledSingBoxValidationWhenEnabled()
    {
        string? executable = Environment.GetEnvironmentVariable("ROVIA_SING_BOX_TEST_PATH");
        if (string.IsNullOrWhiteSpace(executable))
            return;
        string directory = Path.Combine(Path.GetTempPath(), $"rovia-config-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            ProxyNode node = new()
            {
                Protocol = ProxyProtocol.Vless, Host = "example.com", Port = 443,
                Credentials = new("11111111-1111-1111-1111-111111111111"), Tls = new(true, "example.com")
            };
            SingBoxOptions options = new()
            {
                RoutingRules =
                [
                    new() { DomainSuffixes = ["internal.example"], Action = RouteAction.Direct },
                    new() { Domains = ["tracker.example"], Action = RouteAction.Block }
                ]
            };
            string configPath = Path.Combine(directory, "sing-box.json");
            await File.WriteAllTextAsync(configPath, new SingBoxConfigBuilder().Build(node, options));
            ProcessStartInfo startInfo = new(executable) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
            startInfo.ArgumentList.Add("check");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(configPath);
            using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("Unable to start sing-box validation.");
            string error          = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            Assert.True(process.ExitCode == 0, error);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
