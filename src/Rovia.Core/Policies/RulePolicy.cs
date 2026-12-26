using System.Net;

namespace Rovia.Core.Policies;

public static class RulePolicy
{
    public static (int Start, int End) Range(string value)
    {
        var parts = value.Split('-', ':');
        if (parts.Length > 2 || !int.TryParse(parts[0], out int start) ||
            !int.TryParse(parts[^1], out int end) || start < 0 || end > 65535 || start > end)
            throw new ArgumentException("Invalid destination port.");
        return (start, end);
    }

    public static void Validate(RoutingRule r)
    {
        if (r is null || r.Name is null || r.Name.Length > 100 || r.Name.Any(char.IsControl) || !Enum.IsDefined(r.Action))
            throw new ArgumentException("Invalid rule.");
        IReadOnlyList<string>[] fields = [r.Domains, r.DomainSuffixes, r.DomainRegex, r.DomainKeywords, r.IpCidrs, r.ProcessNames, r.Ports,
            r.Networks, r.Protocols, r.Inbounds, r.RuleSets];
        if (fields.Any(f => f is null || f.Count > 1024 || f.Any(x => string.IsNullOrWhiteSpace(x) ||
            x.Length > 512 || x.Any(char.IsControl))) || (!r.PrivateIp && fields.All(f => f.Count == 0)))
            throw new ArgumentException("Missing or invalid match.");
        foreach (var value in r.Ports) Range(value);
        if (r.Networks.Any(x => x is not ("tcp" or "udp")) ||
            r.Inbounds.Any(x => x is not ("tun-in" or "mixed-in")) ||
            r.Protocols.Any(x => x is not ("dns" or "http" or "tls" or "quic" or "stun" or "bittorrent" or "ssh")) ||
            r.IpCidrs.Any(x => !IPAddress.TryParse(x, out _) && !IPNetwork.TryParse(x, out _)))
            throw new ArgumentException("Invalid network match.");
        foreach (var value in r.RuleSets)
        {
            if (value.StartsWith("geoip:") || value.StartsWith("geosite:"))
            {
                string key = value.Split(':', 2)[1];
                // Some geosite categories end with a literal exclusion suffix, e.g. category-ai-!cn.
                if (value.StartsWith("geosite:") && key.EndsWith("-!cn", StringComparison.Ordinal)) key = key[..^4];
                if (key.Length > 0 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) continue;
            }
            else if (Path.IsPathFullyQualified(value) && !value.StartsWith(@"\\") &&
                Path.GetExtension(value) is ".srs" or ".json") continue;
            throw new ArgumentException("Invalid rule set.");
        }
    }
}
