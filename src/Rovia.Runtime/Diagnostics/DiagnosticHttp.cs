using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Rovia.Core.Health;

[assembly: InternalsVisibleTo("Rovia.Runtime.Tests")]

namespace Rovia.Runtime.Diagnostics;

/// <summary>Restricts diagnostic HTTP connections to the active numeric loopback proxy.</summary>
public static class DiagnosticHttp
{
    public static bool IsProxy(Uri? proxy) =>
        proxy is { IsAbsoluteUri: true, Scheme: "http" or "https" or "socks5", Port: > 0 } &&
        proxy.UserInfo.Length == 0 && proxy.PathAndQuery == "/" && proxy.Fragment.Length == 0 &&
        IPAddress.TryParse(proxy.IdnHost, out IPAddress? address) && IPAddress.IsLoopback(address);

    public static HttpEgressProbe ReachabilityProbe() =>
        new(TimeSpan.FromSeconds(10), proxy => ThroughProxy(proxy));

    internal static bool IsService(Uri? target) =>
        target is { IsAbsoluteUri: true, Scheme: "https", Port: 443, HostNameType: UriHostNameType.Dns } &&
        target.UserInfo.Length == 0 && target.Query.Length == 0 && target.Fragment.Length == 0 &&
        !target.IsLoopback && target.IdnHost.Contains('.') && !target.IdnHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase);

    internal static SocketsHttpHandler ThroughProxy(Uri proxy, Action<double>? onConnected = null,
        Func<int, bool>? verifyPeer = null)
    {
        if (!IsProxy(proxy))
            throw new ArgumentException("An active numeric loopback proxy is required.");
        IPEndPoint endpoint = new(IPAddress.Parse(proxy.IdnHost), proxy.Port);
        return new()
        {
            UseProxy = true,
            Proxy = new WebProxy(proxy),
            UseCookies = false,
            AllowAutoRedirect = false,
            MaxResponseDrainSize = 0,
            MaxResponseHeadersLength = 16,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = async (context, token) =>
            {
                // Even if a handler decides to bypass its proxy, never dial a target here.
                if (!IPAddress.TryParse(context.DnsEndPoint.Host, out IPAddress? host) ||
                    !host.Equals(endpoint.Address) || context.DnsEndPoint.Port != endpoint.Port)
                    throw new IOException("Direct diagnostic connection prevented.");
                Socket socket = new(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    long start = Stopwatch.GetTimestamp();
                    await socket.ConnectAsync(endpoint, token);
                    if (verifyPeer != null && (socket.LocalEndPoint is not IPEndPoint source || !verifyPeer(source.Port)))
                        throw new IOException("The proxy connection owner changed.");
                    onConnected?.Invoke(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }
}
