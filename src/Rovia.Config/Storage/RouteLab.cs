using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rovia.Core.Policies;

namespace Rovia.Config.Storage;

/// <summary>A hypothetical connection. Missing metadata is not a wildcard.</summary>
public sealed record RouteQuery(string? Domain = null, string? Ip = null, int? Port = null, string? Network = null,
    string? Process = null, string? Protocol = null, string? Inbound = null, string? Expect = null, string? Name = null);

/// <summary>One-based row numbers preserve the editor order. Row zero is the implicit final policy.</summary>
public sealed record RouteDecision(string Action, int Row, string Reason);
public sealed record RouteFinding(int Row, string Code, int? Earlier = null);
public sealed record RouteComparison(int Test, RouteDecision Current, RouteDecision Proposed, string? Expected, bool? Passed);
public sealed record RouteChanges(int[] ChangedRows, bool DnsChanged, bool StrategyChanged, RouteComparison[] Tests);

/// <summary>Conservative, offline analysis. Never resolve names, evaluate untrusted regexes or download rule sets.</summary>
public static class RouteLab
{
    private sealed record Suite(RouteQuery[] Tests);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict
    };

    public static RouteQuery[] ParseTests(string json, bool requireExpected = true)
    {
        if (json.Length > 1024 * 1024) throw new InvalidDataException();
        var tests = JsonSerializer.Deserialize<Suite>(json.TrimStart('\uFEFF'), Json)?.Tests;
        if (tests is not { Length: > 0 and <= 64 }) throw new InvalidDataException();
        foreach (var row in tests)
        {
            Check(row);
            if (requireExpected && row.Expect == null) throw new InvalidDataException();
        }
        return tests;
    }

    private static void Check(RouteQuery query)
    {
        if (query == null || query is { Domain: null, Ip: null, Port: null, Network: null, Process: null, Protocol: null, Inbound: null } ||
            query.Domain is { } host && Uri.CheckHostName(host) != UriHostNameType.Dns ||
            query.Ip is { } address && !IPAddress.TryParse(address, out _) ||
            query.Port is < 1 or > 65535 || query.Network is not (null or "tcp" or "udp") ||
            query.Protocol is not (null or "tls" or "http" or "dns" or "bittorrent" or "quic" or "ssh" or "stun") ||
            query.Inbound is not (null or "mixed-in" or "tun-in") || query.Expect is not (null or "proxy" or "direct" or "block"))
            throw new InvalidDataException();
        if (query.Process is { } process) ApplicationRouteStore.Validate(process);
    }

    public static RouteDecision Explain(RoutingConfiguration policy, RouteQuery query)
    {
        Check(query);
        if (query.Port == 53 && query.Inbound is not "mixed-in") return new("unknown", 0, "tun-dns");
        for (int i = 0; i < policy.Rules.Count; i++)
        {
            var rule = policy.Rules[i];
            if (!rule.Enabled) continue;
            var match = Match(rule, query);
            if (match == "miss") continue;
            return match == "hit" ? new(rule.Action.ToString().ToLowerInvariant(), i + 1, "matched")
                : new("unknown", i + 1, match);
        }
        return new("proxy", 0, "fallback");
    }

    private static string Match(RoutingRule rule, RouteQuery q)
    {
        bool incomplete = false;
        bool Reject(IReadOnlyList<string> field, string? input)
        {
            if (field.Count == 0) return false;
            if (input == null) { incomplete = true; return false; }
            return !field.Contains(input, StringComparer.OrdinalIgnoreCase);
        }
        if (Reject(rule.Networks, q.Network) || Reject(rule.ProcessNames, q.Process) ||
            Reject(rule.Inbounds, q.Inbound) || Reject(rule.Protocols, q.Protocol)) return "miss";
        if (rule.Ports.Count > 0)
        {
            if (!q.Port.HasValue) incomplete = true;
            else if (!rule.Ports.Select(RulePolicy.Range).Any(range => q.Port >= range.Start && q.Port <= range.End))
                return "miss";
        }
        if (rule.RuleSets.Count > 0) return "rule-set";
        bool domain = rule.Domains.Count + rule.DomainSuffixes.Count + rule.DomainKeywords.Count + rule.DomainRegex.Count > 0;
        bool ip = rule.PrivateIp || rule.IpCidrs.Count > 0;
        // Destination fields in the backend's default rule are alternatives.
        if (domain || ip)
        {
            bool matches = domain && q.Domain is { } host && DomainMatches(rule, host.TrimEnd('.')) ||
                ip && q.Ip != null && AddressMatches(rule, IPAddress.Parse(q.Ip));
            if (!matches)
            {
                if (domain && q.Domain == null) return "domain-required";
                if (ip && q.Ip == null) return "ip-required";
                if (rule.DomainRegex.Count > 0) return "regex";
                return "miss";
            }
        }
        return incomplete ? "metadata-required" : "hit";
    }

    private static bool DomainMatches(RoutingRule r, string host) =>
        r.Domains.Contains(host, StringComparer.OrdinalIgnoreCase) ||
        r.DomainKeywords.Any(s => host.Contains(s, StringComparison.OrdinalIgnoreCase)) ||
        r.DomainSuffixes.Any(s => host.Equals(s, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + s.TrimStart('.'), StringComparison.OrdinalIgnoreCase));

    private static bool AddressMatches(RoutingRule r, IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (r.IpCidrs.Any(s => IPAddress.TryParse(s, out var exact) ? exact.Equals(address)
            : IPNetwork.Parse(s).Contains(address))) return true;
        if (!r.PrivateIp) return false;
        var b = address.GetAddressBytes();
        return IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || (b.Length == 4
                ? b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
                  b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254 || b[0] >= 224
                : address.IsIPv6LinkLocal || address.IsIPv6Multicast || (b[0] & 0xfe) == 0xfc);
    }

    public static RouteFinding[] Lint(RoutingConfiguration policy)
    {
        List<RouteFinding> findings = [];
        Dictionary<string, int> seen = new();
        int? terminal = null;
        for (int i = 0; i < policy.Rules.Count; i++)
        {
            var rule = policy.Rules[i];
            if (!rule.Enabled) continue;
            var key = JsonSerializer.Serialize(rule with { Name = "", Action = RouteAction.Proxy });
            if (terminal != null) findings.Add(new(i + 1, "shadowed", terminal));
            else if (seen.TryGetValue(key, out var prior))
                findings.Add(new(i + 1, policy.Rules[prior - 1].Action == rule.Action ? "duplicate" : "shadowed", prior));
            else seen.Add(key, i + 1);

            if (rule.RuleSets.Count > 0) findings.Add(new(i + 1, "rule-set-unchecked"));
            if (rule.DomainRegex.Count > 0) findings.Add(new(i + 1, "regex-unchecked"));
            if (rule.ProcessNames.Count > 0) findings.Add(new(i + 1, "workload-process"));
            if (rule.Action == RouteAction.Direct) findings.Add(new(i + 1, "workload-direct"));
            if (rule.Ports.Select(RulePolicy.Range).Any(p => p.Start <= 1 && p.End == 65535) &&
                JsonSerializer.Serialize(rule with { Name = "", Action = RouteAction.Proxy, Ports = [] }) ==
                JsonSerializer.Serialize(new RoutingRule()))
            {
                terminal ??= i + 1;
                if (rule.Action == RouteAction.Direct) findings.Add(new(i + 1, "all-direct"));
            }
        }
        return findings.ToArray();
    }

    public static RouteChanges Compare(RoutingConfiguration current, RoutingConfiguration draft, RouteQuery[] tests)
    {
        var changed = Enumerable.Range(0, Math.Max(current.Rules.Count, draft.Rules.Count))
            .Where(i => i >= current.Rules.Count || i >= draft.Rules.Count ||
                JsonSerializer.Serialize(current.Rules[i]) != JsonSerializer.Serialize(draft.Rules[i]))
            .Select(i => i + 1).ToArray();
        return new(changed, current.Dns != draft.Dns, current.DomainStrategy != draft.DomainStrategy,
            tests.Select((q, i) =>
            {
                var result = Explain(draft, q);
                return new RouteComparison(i + 1, Explain(current, q), result, q.Expect,
                    q.Expect == null ? null : q.Expect == result.Action);
            }).ToArray());
    }
}
