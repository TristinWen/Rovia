using System.Text.Json;
using Rovia.Core.Policies;

namespace Rovia.Config.Storage;

/// <summary>Translate the routing subset of v2rayN exports without silently dropping matchers.</summary>
internal static class V2RayNRules
{
    private static InvalidDataException Unsupported() => new("Unsupported v2rayN rule or outbound.");

    private static Dictionary<string, JsonElement> Fields(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) throw Unsupported();
        return item.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static string? Text(this Dictionary<string, JsonElement> map, string key)
    {
        if (!map.TryGetValue(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind is not (JsonValueKind.Number or JsonValueKind.String)) throw Unsupported();
        return value.ToString().Trim();
    }

    private static string[] List(this Dictionary<string, JsonElement> map, string key)
    {
        if (!map.TryGetValue(key, out var value) || value.ValueKind == JsonValueKind.Null) return [];
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()!.Trim() : throw Unsupported()).ToArray();
        return map.Text(key)!.Split([',','\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    public static RoutingConfiguration? Convert(JsonElement root)
    {
        var meta = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        JsonElement rows = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            meta = Fields(root);
            if (meta.TryGetValue("routing", out var nested)) meta = Fields(nested);
            if (meta.ContainsKey("outboundTag")) return new() { Name = "v2rayN", Rules = [Row(root)] };
            if (meta.TryGetValue("ruleSet", out rows))
            {
                if (rows.ValueKind == JsonValueKind.String)
                    rows = JsonSerializer.Deserialize<JsonElement>(rows.GetString()!);
            }
            else if (!meta.TryGetValue("rules", out rows) || rows.ValueKind != JsonValueKind.Array ||
                !rows.EnumerateArray().Any(x => Fields(x).ContainsKey("outboundTag")) && !meta.ContainsKey("finalOutboundTag"))
                return null;
            if (!string.IsNullOrEmpty(meta.Text("customRulesetPath4Singbox"))) throw Unsupported();
        }
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 512) throw Unsupported();
        List<RoutingRule> rules = rows.EnumerateArray().Select(Row).ToList();
        if (meta.Text("finalOutboundTag") is { Length: > 0 } final)
            rules.Add(new() { Name = "Final", Ports = ["0-65535"], Action = Action(final) });
        if (rules.Count == 0) throw Unsupported();
        string strategy = meta.Text("domainStrategy4Singbox")?.ToLowerInvariant() switch
        {
            null or "" or "asis" or "as_is" => "as_is",
            "prefer_ipv4" or "prefer_ipv6" or "ipv4_only" or "ipv6_only" => meta.Text("domainStrategy4Singbox")!.ToLowerInvariant(),
            _ => throw Unsupported()
        };
        return new()
        {
            Name = meta.Text("remarks") is { Length: > 0 } name ? name : "v2rayN",
            Order = int.TryParse(meta.Text("sort"), out int order) ? order : 0,
            Rules = rules, DomainStrategy = strategy
        };
    }

    private static RouteAction Action(string? tag) => tag?.ToLowerInvariant() switch
    {
        "proxy" => RouteAction.Proxy, "direct" => RouteAction.Direct, "block" => RouteAction.Block, _ => throw Unsupported()
    };

    private static RoutingRule Row(JsonElement item)
    {
        var fields = Fields(item);
        foreach (string key in fields.Keys)
            if (key.ToLowerInvariant() is not ("id" or "type" or "ruletype" or "remarks" or "enabled" or "port" or
                "network" or "inboundtag" or "outboundtag" or "ip" or "domain" or "protocol" or "process"))
                throw Unsupported();
        if (fields.Text("ruleType")?.ToLowerInvariant() is not (null or "" or "0" or "1" or "routing" or "all") ||
            fields.Text("type") is not (null or "field")) throw Unsupported();

        List<string> exact = [], suffixes = [], ips = [], sets = [], keywords = [], patterns = [];
        bool local = false;
        foreach (var entry in fields.List("domain"))
        {
            var pair = entry.Split(':', 2);
            if (pair.Length == 1) { keywords.Add(entry); continue; }
            switch (pair[0].ToLowerInvariant())
            {
                case "full": exact.Add(pair[1]); break;
                case "domain": suffixes.Add(pair[1]); break;
                case "keyword": keywords.Add(pair[1]); break;
                case "regexp": patterns.Add(pair[1]); break;
                case "geosite": sets.Add("geosite:" + pair[1]); break;
                default: throw Unsupported();
            }
        }
        foreach (string ip in fields.List("ip"))
        {
            if (ip.Equals("geoip:private", StringComparison.OrdinalIgnoreCase)) local = true;
            else if (ip.StartsWith("geoip:", StringComparison.OrdinalIgnoreCase)) sets.Add("geoip:" + ip[6..]);
            else ips.Add(ip);
        }
        string[] inbound = fields.List("inboundTag").Select(s => s.ToLowerInvariant() switch
        {
            "tun" or "tun-in" => "tun-in", "mixed" or "mixed-in" => "mixed-in", _ => throw Unsupported()
        }).ToArray();
        string[] ports = fields.List("port");
        var networks = fields.List("network").SelectMany(s => s.ToLowerInvariant().Split(',', StringSplitOptions.TrimEntries)).ToArray();
        if (ports.Length == 0 && networks.Length == 0 && inbound.Length == 0 && !local &&
            exact.Count + suffixes.Count + ips.Count + sets.Count + keywords.Count + patterns.Count == 0 &&
            fields.List("process").Length == 0 && fields.List("protocol").Length == 0)
            throw Unsupported();
        return new()
        {
            Name = fields.Text("remarks") ?? "", Enabled = !fields.TryGetValue("enabled", out var enabled) || enabled.GetBoolean(),
            Action = Action(fields.Text("outboundTag")), Ports = ports, Networks = networks,
            ProcessNames = fields.List("process"), Protocols = fields.List("protocol"), Inbounds = inbound,
            Domains = exact, DomainSuffixes = suffixes, DomainKeywords = keywords, DomainRegex = patterns,
            IpCidrs = ips, RuleSets = sets, PrivateIp = local
        };
    }
}
