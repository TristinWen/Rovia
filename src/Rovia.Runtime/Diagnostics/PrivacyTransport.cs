using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Rovia.Runtime.Diagnostics;

/// <summary>Uses one fresh correlation token per observation and never follows redirects or retries a failed path directly.</summary>
internal static class PrivacyTransport
{
    private const int MaxReplyBytes = 128;

    internal static bool ValidTarget(string path, Uri target, bool system, string? zone)
    {
        if (path == "dns")
            return DiagnosticHttp.IsService(target) && zone is { Length: > 2 and <= 216 } &&
                   Uri.CheckHostName(zone) == UriHostNameType.Dns && zone.Contains('.') &&
                   !zone.EndsWith('.') && !zone.EndsWith(".local", StringComparison.OrdinalIgnoreCase) &&
                   zone.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
        if (!system)
            return DiagnosticHttp.IsService(target);
        // Direct probes use configured numeric addresses only, never an incidental hostname lookup.
        if (!target.IsAbsoluteUri || !IPAddress.TryParse(target.IdnHost, out IPAddress? ip) || !IsUnicast(ip) ||
            target.UserInfo.Length > 0 || target.Query.Length > 0 || target.Fragment.Length > 0)
            return false;
        return path switch
        {
            "udp" => target.Scheme == "udp" && target.Port >= 1024 && target.AbsolutePath == "/",
            "ipv4" => target.Scheme == "https" && target.Port == 443 && ip.AddressFamily == AddressFamily.InterNetwork,
            "ipv6" => target.Scheme == "https" && target.Port == 443 && ip.AddressFamily == AddressFamily.InterNetworkV6,
            "quic" => target.Scheme == "https" && target.Port == 443,
            _ => false
        };
    }

    private static bool IsUnicast(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip) || ip.IsIPv4MappedToIPv6 || ip.IsIPv6LinkLocal || ip.IsIPv6Multicast)
            return false;
        byte[] octets = ip.GetAddressBytes();
        return octets.Length == 16
            ? !ip.Equals(IPAddress.IPv6Any) && ip.ScopeId == 0
            : octets[0] is > 0 and < 224 && !(octets[0] == 169 && octets[1] == 254);
    }

    internal static async Task<IPAddress> ObserveAsync(PrivacyProbe probe, CancellationToken token)
    {
        string nonce = Guid.NewGuid().ToString("N");
        if (probe.Path == "udp")
            return await ObserveUdpAsync(new(IPAddress.Parse(probe.Target.IdnHost), probe.Target.Port), nonce, token);

        if (probe.Path == "dns")
        {
            // The controlled zone records the final recursive resolver for this single-use label.
            try { await Dns.GetHostAddressesAsync($"{nonce}.{probe.DnsZone}.", token); }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
            {
                // A diagnostic zone may return NXDOMAIN after recording the query.
            }
        }

        SocketsHttpHandler handler = !probe.System || probe.Path == "dns"
            ? DiagnosticHttp.ThroughProxy(probe.Proxy)
            : new()
            {
                UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
                MaxResponseDrainSize = 0, MaxResponseHeadersLength = 16, ConnectTimeout = TimeSpan.FromSeconds(4)
            };
        return await ObserveHttpAsync(handler, probe.Target, nonce, probe.Path == "quic", token);
    }

    internal static async Task<IPAddress> ObserveHttpAsync(HttpMessageHandler handler, Uri endpoint, string nonce,
        bool requireHttp3, CancellationToken token)
    {
        using HttpClient client = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using HttpRequestMessage request = new(HttpMethod.Get, $"{endpoint.AbsoluteUri.TrimEnd('/')}/{nonce}")
        {
            Version = requireHttp3 ? HttpVersion.Version30 : HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (requireHttp3 && response.Version.Major != 3)
            throw new NotSupportedException("HTTP/3 was unavailable.");
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxReplyBytes)
            throw new InvalidDataException();
        await using Stream body = await response.Content.ReadAsStreamAsync(token);
        byte[] buffer = new byte[MaxReplyBytes + 1];
        int bytes = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: token);
        return ParseObservation(buffer, bytes, nonce);
    }

    internal static async Task<IPAddress> ObserveUdpAsync(IPEndPoint endpoint, string nonce, CancellationToken token)
    {
        using Socket client = new(endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        await client.ConnectAsync(endpoint, token);
        await client.SendAsync(Encoding.ASCII.GetBytes($"ROVIA1 {nonce}"), SocketFlags.None, token);
        byte[] buffer = new byte[MaxReplyBytes + 1];
        int bytes = await client.ReceiveAsync(buffer, SocketFlags.None, token);
        return ParseObservation(buffer, bytes, nonce);
    }

    private static IPAddress ParseObservation(byte[] buffer, int length, string nonce)
    {
        if (length > MaxReplyBytes)
            throw new InvalidDataException();
        string value = Encoding.ASCII.GetString(buffer, 0, length).TrimEnd('\r', '\n');
        string prefix = $"ROVIA1 {nonce} ";
        if (!value.StartsWith(prefix, StringComparison.Ordinal) ||
            !IPAddress.TryParse(value.AsSpan(prefix.Length), out IPAddress? address))
            throw new InvalidDataException();
        return address;
    }
}
