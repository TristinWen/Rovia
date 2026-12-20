using Rovia.Core.Models;

namespace Rovia.Config.Parsing;

public sealed class QuicLinkParser : IProxyLinkParser
{
    public bool CanParse(string input) => input.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase)
        || input.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase)
        || input.StartsWith("tuic://", StringComparison.OrdinalIgnoreCase);

    public ProxyNode Parse(string input)
    {
        static ProxyLinkParseException Invalid() => new("Invalid HY2 or TUIC v5 endpoint, authentication or transport option.");
        bool tuic = input.StartsWith("tuic:", StringComparison.OrdinalIgnoreCase);
        int start = input.IndexOf("://", StringComparison.Ordinal) + 3;
        int end = input.IndexOfAny(['/', '?', '#'], start);
        if (end < 0) end = input.Length;
        string authority = input[start..end];
        int at = authority.LastIndexOf('@');
        if (at < 1) throw Invalid();
        string server = authority[(at+1)..];
        int colon = server.LastIndexOf(':');
        string? ports = null;
        if (colon > server.LastIndexOf(']') && colon >= 0)
        {
            ports = server[(colon+1)..];
            server = server[..colon];
        }
        if (!Uri.TryCreate("https://" + server + input[end..], UriKind.Absolute, out var uri) ||
            uri.AbsolutePath != "/" || uri.UserInfo.Length > 0) throw Invalid();
        var q = LinkQuery.Parse(uri.Query);
        string? Get(params string[] keys) => keys.Select(k => q.GetValueOrDefault(k)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        int Number(string s) => int.TryParse(s, out int n) && n > 0 ? n : throw Invalid();
        int? Rate(params string[] keys) => Get(keys) is string s ? Number(s.TrimEnd('s')) : null;
        var ranges = new List<string>();
        int port = 0;
        string spec = Get("mport","ports") ?? ports ?? "443";
        foreach (string item in spec.Split(','))
        {
            string[] pair = item.Split('-', ':');
            int first = Number(pair[0]), last = Number(pair[^1]);
            if (pair.Length > 2 || first > last || last > 65535 || ranges.Count >= 128) throw Invalid();
            if (port == 0) port = first;
            ranges.Add($"{first}:{last}");
        }
        bool hop = ranges.Count > 1 || spec.Contains('-') || spec.Contains(':');
        string username = "", password = Uri.UnescapeDataString(authority[..at]);
        string congestion = Get("congestion_control","congestion") ?? "cubic";
        string relay = Get("udp_relay_mode") ?? "native";
        if (tuic)
        {
            string[] parts = authority[..at].Split(':', 2);
            if (hop || parts.Length != 2 || !Guid.TryParse(parts[0], out var id) ||
                congestion is not ("cubic" or "bbr" or "new_reno") || relay is not ("native" or "quic")) throw Invalid();
            username = id.ToString();
            password = Uri.UnescapeDataString(parts[1]);
        }
        else if (Get("obfs") is string obfs)
        {
            if (obfs != "salamander") throw Invalid();
            // Both secrets travel through the repository's protected credential fields.
            username = Get("obfs-password","obfs_password","obfsPassword") ?? throw Invalid();
        }
        if (string.IsNullOrWhiteSpace(password)) throw Invalid();
        string? pin = Get("pinSHA256")?.Replace(":", "").Replace("-", "");
        if (pin != null && (pin.Length != 64 || !pin.All(Uri.IsHexDigit))) throw Invalid();
        return new()
        {
            Name = Uri.UnescapeDataString(uri.Fragment.TrimStart('#')), Host = uri.IdnHost, Port = port,
            Protocol = tuic ? ProxyProtocol.Tuic : ProxyProtocol.Hysteria2, Credentials = new(username, password),
            Tls = new(true, Get("sni","serverName") ?? uri.IdnHost),
            Quic = new()
            {
                Alpn = (Get("alpn") ?? "h3").Split(',', StringSplitOptions.RemoveEmptyEntries),
                CertificateHash = pin, Insecure = pin == null && Get("insecure","allowInsecure")?.ToLowerInvariant() is "1" or "true",
                Ports = hop ? ranges.ToArray() : [], HopSeconds = Rate("hopInterval","hop_interval"),
                UpMbps = Rate("upmbps","up_mbps","up"), DownMbps = Rate("downmbps","down_mbps","down"),
                Congestion = congestion, Relay = relay
            }
        };
    }
}
