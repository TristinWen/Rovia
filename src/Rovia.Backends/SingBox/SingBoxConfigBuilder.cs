using System.Text.Json;
using System.Text.Json.Nodes;
using Rovia.Core.Models;
using Rovia.Core.Policies;

namespace Rovia.Backends.SingBox;

/// <summary>Converts unified proxy nodes into deterministic sing-box configuration.</summary>
public sealed class SingBoxConfigBuilder
{
    public TransportProbe? LaunchProbe { get; init; }
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string Build(ProxyNode node, SingBoxOptions options) => Build(node, options, null);

    public async Task<string> BuildVerifiedAsync(ProxyNode node, SingBoxOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The transport still has to present this verified public key on its own connection.
        var key = LaunchProbe?.TakePin(node) ?? await QuicCertificate.ResolveAsync(node, cancellationToken);
        return Build(node, options, key);
    }

    internal string Build(ProxyNode node, SingBoxOptions options, string? key)
    {
        JsonObject outbound = node.Protocol switch
        {
            ProxyProtocol.Vless       => BuildUuidOutbound("vless", node),
            ProxyProtocol.Vmess       => BuildUuidOutbound("vmess", node),
            ProxyProtocol.Trojan      => BuildPasswordOutbound("trojan", node),
            ProxyProtocol.Hysteria2 or ProxyProtocol.Tuic => BuildQuic(node),
            ProxyProtocol.Shadowsocks => BuildShadowsocksOutbound(node),
            _ => throw new NotSupportedException($"The sing-box adapter does not yet support {node.Protocol}.")
        };
        Add(outbound, "flow", node.Flow);
        if (node.Tls is not null)
            outbound["tls"] = BuildTls(node);
        if (node.Quic is { } quic)
        {
            var tls = outbound["tls"]!.AsObject();
            AddArray(tls, "alpn", quic.Alpn);
            if (quic.CertificateHash != null)
                tls["certificate_public_key_sha256"] = new JsonArray(key ?? throw new InvalidOperationException("Certificate verification required."));
            else if (quic.Insecure) tls["insecure"] = true;
        }
        if (node.Transport is not null)
            outbound["transport"] = BuildTransport(node.Transport);

        JsonObject root = new()
        {
            ["log"] = new JsonObject { ["level"] = options.LogLevel, ["timestamp"] = true },
            ["inbounds"] = BuildInbounds(options),
            ["outbounds"] = new JsonArray { outbound, new JsonObject { ["type"] = "direct", ["tag"] = "direct" } },
            ["dns"] = BuildDns(options.DnsPolicy),
            ["route"] = BuildRoute(options.RoutingRules, options.Mode == SingBoxConnectionMode.Tun, options.DomainStrategy)
        };
        return root.ToJsonString(JsonOptions);
    }

    private static JsonObject BuildDns(DnsPolicy policy)
    {
        JsonObject remote = new()
        {
            ["type"]        = policy.RemoteResolver.Scheme == "https" ? "https" : policy.RemoteResolver.Scheme,
            ["tag"]         = "remote",
            ["server"]      = policy.RemoteResolver.Host
        };
        if (!policy.RemoteResolver.IsDefaultPort)
            remote["server_port"] = policy.RemoteResolver.Port;
        if (policy.RemoteResolver.Scheme == "https")
            remote["path"] = string.IsNullOrEmpty(policy.RemoteResolver.AbsolutePath) ? "/dns-query" : policy.RemoteResolver.AbsolutePath;
        if (policy.ProxyRemoteQueries)
            remote["detour"] = "proxy";
        JsonObject local = policy.LocalResolver == "local"
            ? new() { ["type"] = "local", ["tag"] = "local" }
            : new() { ["type"] = "udp", ["tag"] = "local", ["server"] = policy.LocalResolver };
        return new()
        {
            ["servers"]       = new JsonArray(remote, local),
            ["final"]         = "remote",
            ["strategy"]      = policy.PreferIpv6 ? "prefer_ipv6" : "prefer_ipv4",
            ["disable_cache"] = !policy.EnableCache
        };
    }

    private static JsonObject BuildRoute(IReadOnlyList<RoutingRule> rules, bool tun, string strategy)
    {
        JsonArray mapped = [];
        // Preserve first-match blocks on port 53. A matching allow still uses the tunnel resolver.
        Dictionary<string, string> tags = new();
        JsonArray sets = [];
        bool orderedDns = tun && rules.Any(rule => rule.Enabled && rule.Action == RouteAction.Block);
        if (rules.Any(r => r.Enabled && r.Protocols.Count != 0))
            mapped.Add(new JsonObject { ["action"] = "sniff", ["timeout"] = "300ms" });
        List<JsonObject> ordinary = [];
        foreach (RoutingRule rule in rules)
        {
            if (!rule.Enabled) continue;
            try { RulePolicy.Validate(rule); }
            catch (ArgumentException e) { throw new InvalidOperationException(e.Message, e); }
            JsonObject result = new();
            AddArray(result, "network", rule.Networks);
            AddArray(result, "protocol", rule.Protocols);
            AddArray(result, "inbound", rule.Inbounds);
            if (rule.PrivateIp) result["ip_is_private"] = true;
            var ranges = rule.Ports.Select(RulePolicy.Range).ToArray();
            var exact = ranges.Where(p => p.Start == p.End).Select(p => (JsonNode?)JsonValue.Create(p.Start)).ToArray();
            if (exact.Length > 0) result["port"] = new JsonArray(exact);
            AddArray(result, "port_range", ranges.Where(p => p.Start != p.End).Select(p => $"{p.Start}:{p.End}").ToArray());
            foreach (string source in rule.RuleSets)
            {
                if (tags.ContainsKey(source)) continue;
                string tag = $"policy-{tags.Count}";
                tags.Add(source, tag);
                if (source.StartsWith("geoip:") || source.StartsWith("geosite:"))
                {
                    var parts = source.Split(':');
                    string file = $"{parts[0]}-{parts[1]}";
                    // SagerNet has country IP sets, but these service IP sets and GFW are published elsewhere.
                    string sourcePath = file is "geoip-facebook" or "geoip-fastly" or "geoip-google" or "geoip-netflix"
                        or "geoip-telegram" or "geoip-twitter" or "geosite-gfw"
                        ? $"MetaCubeX/meta-rules-dat/sing/geo/{parts[0]}/{parts[1]}.srs"
                        : $"SagerNet/sing-{parts[0]}/rule-set/{file}.srs";
                    sets.Add(new JsonObject { ["tag"] = tag, ["type"] = "remote", ["format"] = "binary",
                        ["url"] = $"https://raw.githubusercontent.com/{sourcePath}",
                        ["http_client"] = new JsonObject { ["detour"] = "proxy" } });
                }
                else sets.Add(new JsonObject { ["tag"] = tag, ["type"] = "local", ["path"] = source,
                    ["format"] = source.EndsWith(".srs") ? "binary" : "source" });
            }
            AddArray(result, "rule_set", rule.RuleSets.Select(s => tags[s]).ToArray());
            AddArray(result, "domain", rule.Domains);
            AddArray(result, "domain_keyword", rule.DomainKeywords);
            AddArray(result, "domain_regex", rule.DomainRegex);
            AddArray(result, "domain_suffix", rule.DomainSuffixes);
            AddArray(result, "ip_cidr", rule.IpCidrs);
            AddArray(result, "process_name", rule.ProcessNames);
            if (orderedDns && (rule.Inbounds.Count == 0 || rule.Inbounds.Contains("tun-in")) &&
                (ranges.Length == 0 || ranges.Any(p => p.Start <= 53 && p.End >= 53)))
            {
                var dns = result.DeepClone().AsObject();
                dns["inbound"] = "tun-in";
                dns.Remove("port_range");
                dns["port"] = 53;
                dns["action"] = rule.Action == RouteAction.Block ? "reject" : "hijack-dns";
                mapped.Add(dns);
            }
            if (rule.Action == RouteAction.Block)
                result["action"] = "reject";
            else
            {
                result["action"]   = "route";
                result["outbound"] = rule.Action == RouteAction.Direct ? "direct" : "proxy";
            }
            ordinary.Add(result);
        }
        if (tun)
        {
            mapped.Add(new JsonObject { ["inbound"] = "tun-in", ["port"] = 53, ["action"] = "hijack-dns" });
        }
        if (strategy != "as_is")
        {
            if (strategy is not ("prefer_ipv4" or "prefer_ipv6" or "ipv4_only" or "ipv6_only"))
                throw new InvalidOperationException("Unknown route resolution strategy.");
            mapped.Add(new JsonObject { ["action"] = "resolve", ["strategy"] = strategy });
        }
        foreach (JsonObject rule in ordinary) mapped.Add(rule);
        JsonObject route = new() { ["rules"] = mapped, ["final"] = "proxy", ["default_domain_resolver"] = "local" };
        if (sets.Count > 0) route["rule_set"] = sets;
        // Keep the backend's own outbound connections off its virtual default route.
        if (tun) route["auto_detect_interface"] = true;
        return route;
    }

    private static void AddArray(JsonObject target, string name, IReadOnlyList<string> values)
    {
        if (values.Count > 0)
            target[name] = new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
    }

    private static JsonArray BuildInbounds(SingBoxOptions options)
    {
        JsonArray inbounds = new()
        {
            new JsonObject
            {
                ["type"] = "mixed", ["tag"] = "mixed-in", ["listen"] = options.ListenAddress,
                ["listen_port"] = options.ListenPort
            }
        };
        if (options.Mode == SingBoxConnectionMode.Tun)
            inbounds.Add(new JsonObject
            {
                ["type"] = "tun", ["tag"] = "tun-in", ["interface_name"] = "Rovia",
                ["address"] = new JsonArray("172.19.0.1/30", "fd26:524f:5649::1/126"), ["mtu"] = 1500, ["auto_route"] = true,
                ["strict_route"] = true, ["stack"] = options.TunStack
            });
        return inbounds;
    }

    private static JsonObject BuildUuidOutbound(string type, ProxyNode node) => new()
    {
        ["type"] = type, ["tag"] = "proxy", ["server"] = node.Host, ["server_port"] = node.Port, ["uuid"] = node.Credentials.Username
    };

    private static JsonObject BuildPasswordOutbound(string type, ProxyNode node) => new()
    {
        ["type"] = type, ["tag"] = "proxy", ["server"] = node.Host, ["server_port"] = node.Port, ["password"] = node.Credentials.Password
    };

    private static JsonObject BuildQuic(ProxyNode node)
    {
        var q = node.Quic ?? throw new InvalidOperationException("Missing QUIC settings.");
        if (node.Tls?.Enabled != true) throw new InvalidOperationException("QUIC requires TLS.");
        bool hy = node.Protocol == ProxyProtocol.Hysteria2;
        var result = BuildPasswordOutbound(hy ? "hysteria2" : "tuic", node);
        if (!hy)
        {
            result["uuid"] = node.Credentials.Username;
            result["congestion_control"] = q.Congestion;
            result["udp_relay_mode"] = q.Relay;
            return result;
        }
        if (node.Credentials.Username.Length > 0)
            result["obfs"] = new JsonObject { ["type"] = "salamander", ["password"] = node.Credentials.Username };
        if (q.Ports.Length > 0)
        {
            result.Remove("server_port");
            AddArray(result, "server_ports", q.Ports);
            if (q.HopSeconds is int seconds) result["hop_interval"] = $"{seconds}s";
        }
        if (q.UpMbps is int up) result["up_mbps"] = up;
        if (q.DownMbps is int down) result["down_mbps"] = down;
        return result;
    }

    private static JsonObject BuildShadowsocksOutbound(ProxyNode node) => new()
    {
        ["type"] = "shadowsocks", ["tag"] = "proxy", ["server"] = node.Host, ["server_port"] = node.Port,
        ["method"] = node.Metadata.GetValueOrDefault("method") ?? node.Credentials.Username, ["password"] = node.Credentials.Password
    };

    private static JsonObject BuildTls(ProxyNode node)
    {
        TlsOptions tls = node.Tls!;
        JsonObject result = new() { ["enabled"] = tls.Enabled };
        Add(result, "server_name", tls.ServerName);
        if (!string.IsNullOrWhiteSpace(tls.Fingerprint))
            result["utls"] = new JsonObject { ["enabled"] = true, ["fingerprint"] = tls.Fingerprint };
        if (!string.IsNullOrWhiteSpace(tls.RealityPublicKey))
            result["reality"] = new JsonObject { ["enabled"] = true, ["public_key"] = tls.RealityPublicKey, ["short_id"] = tls.RealityShortId ?? string.Empty };
        return result;
    }

    private static JsonObject BuildTransport(TransportOptions transport)
    {
        string type = transport.Type.ToLowerInvariant();
        JsonObject result = new() { ["type"] = type };
        switch (type)
        {
            case "http":
                Add(result, "path", transport.Path);
                if (!string.IsNullOrWhiteSpace(transport.Host))
                    result["host"] = new JsonArray(transport.Host);
                Add(result, "method", transport.Method);
                Add(result, "idle_timeout", transport.IdleTimeout);
                Add(result, "ping_timeout", transport.PingTimeout);
                if (transport.Headers is { Count: > 0 })
                {
                    JsonObject headers = new();
                    foreach (var pair in transport.Headers)
                        headers[pair.Key] = pair.Value;
                    result["headers"] = headers;
                }
                break;
            case "ws":
                Add(result, "path", transport.Path);
                if (!string.IsNullOrWhiteSpace(transport.Host))
                    result["headers"] = new JsonObject { ["Host"] = transport.Host };
                break;
            case "grpc":
                Add(result, "service_name", transport.ServiceName);
                Add(result, "idle_timeout", transport.IdleTimeout);
                Add(result, "ping_timeout", transport.PingTimeout);
                break;
            case "h2":
            case "httpupgrade":
                if (!string.IsNullOrWhiteSpace(transport.Host))
                    result["host"] = type == "h2" ? new JsonArray(transport.Host) : transport.Host;
                Add(result, "path", transport.Path);
                break;
            case "quic":
                break;
            case "xhttp":
                throw new NotSupportedException("sing-box does not support XHTTP transport. Rovia must route this node through Xray.");
            default:
                throw new InvalidOperationException($"Unsupported transport type '{transport.Type}'.");
        }
        return result;
    }

    private static void Add(JsonObject target, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            target[name] = value;
    }
}
