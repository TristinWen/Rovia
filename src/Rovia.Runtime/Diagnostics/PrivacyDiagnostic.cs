using System.Net;
using System.Net.Sockets;

namespace Rovia.Runtime.Diagnostics;

/// <summary>Operator-controlled endpoints and independent reference addresses. No endpoints are enabled by default.</summary>
public sealed record PrivacyCheckSettings
{
    public Uri? Dns { get; init; }
    public string? DnsZone { get; init; }
    public Uri? Ipv4 { get; init; }
    public Uri? Ipv6 { get; init; }
    public Uri? Udp { get; init; }
    public Uri? Quic { get; init; }
    public string[] AllowSystemTests { get; init; } = [];
    public string[] ProxyEgress { get; init; } = [];
    public string[] DirectEgress { get; init; } = [];
    public string[] ProxyResolvers { get; init; } = [];
    public string[] DirectResolvers { get; init; } = [];
}

/// <summary>One path compared with the configured reference sets. No raw addresses are exported.</summary>
public sealed record PrivacyCheck(string Path, string Via, string Outcome, string Reason, bool Verified);

/// <summary>Describes only the five specific observations, without claiming whole-device protection.</summary>
public sealed record PrivacyReport(string Mode, bool Tested, IReadOnlyList<PrivacyCheck> Checks);

/// <summary>Runs user-approved checks against controlled endpoints. A dry run never initiates network traffic.</summary>
public sealed class PrivacyDiagnostic(PrivacyCheckSettings settings)
{
    public Task<PrivacyReport> RunAsync(Uri? proxy, string? mode, bool test = false, CancellationToken cancellationToken = default) =>
        EvaluateAsync(proxy, mode, test, PrivacyTransport.ObserveAsync, cancellationToken);

    internal async Task<PrivacyReport> EvaluateAsync(Uri? proxy, string? mode, bool test,
        Func<PrivacyProbe, CancellationToken, Task<IPAddress>> observe, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool connected = DiagnosticHttp.IsProxy(proxy);
        string trafficMode = !connected ? "disconnected" : mode is "tun" or "tun-proxy" or "system-proxy" ? mode : "unknown";
        (string Path, Uri? Target)[] paths =
            [("dns", settings.Dns), ("ipv4", settings.Ipv4), ("ipv6", settings.Ipv6), ("udp", settings.Udp), ("quic", settings.Quic)];
        var results = await Task.WhenAll(paths.Select(item => CheckAsync(item.Path, item.Target)));
        return new(trafficMode, results.Any(x => x.Attempted), results.Select(x => x.Check).ToArray());

        async Task<(PrivacyCheck Check, bool Attempted)> CheckAsync(string path, Uri? target)
        {
            bool allowed = settings.AllowSystemTests?.Contains(path, StringComparer.Ordinal) == true;
            bool system = path is "dns" or "udp" or "quic" || allowed;
            string via = path == "dns" ? "system-dns" : system ? "system" : "loopback-proxy";
            (PrivacyCheck, bool) Skip(string reason) => (new(path, via, "unknown", reason, false), false);
            (PrivacyCheck, bool) Result(string outcome, string reason) =>
                (new(path, via, outcome, reason, outcome is "direct" or "proxy"), true);

            if (target is null)
                return Skip("not-configured");
            if (!PrivacyTransport.ValidTarget(path, target, system, settings.DnsZone))
                return Skip("invalid-endpoint");
            if (system && !allowed)
                return Skip("system-consent-required");
            AddressFamily? family = path switch
            {
                "ipv4" => AddressFamily.InterNetwork,
                "ipv6" => AddressFamily.InterNetworkV6,
                _ => null
            };
            HashSet<IPAddress>? routed = References(path == "dns" ? settings.ProxyResolvers : settings.ProxyEgress, family);
            HashSet<IPAddress>? direct = References(path == "dns" ? settings.DirectResolvers : settings.DirectEgress, family);
            if (routed is null || direct is null || routed.Overlaps(direct))
                return Skip("invalid-references");
            if (routed.Count + direct.Count == 0)
                return Skip("missing-references");
            if (!connected)
                return Skip("not-connected");
            if (!test)
                return Skip("ready");

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            try
            {
                PrivacyProbe probe = new(path, target, proxy!, system, settings.DnsZone);
                IPAddress address = await observe(probe, timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                if (family.HasValue && address.AddressFamily != family)
                    return Result("unknown", "wrong-address-family");
                if (routed.Contains(address))
                    return Result("proxy", "proxy-reference-match");
                if (direct.Contains(address))
                    return Result("direct", "direct-reference-match");
                return Result("unknown", "unrecognized-egress");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Result("unknown", "timeout");
            }
            catch (Exception error) when (error is NotSupportedException or
                HttpRequestException { HttpRequestError: HttpRequestError.VersionNegotiationError } or
                SocketException { SocketErrorCode: SocketError.AddressFamilyNotSupported or SocketError.ProtocolNotSupported })
            {
                return Result("unsupported", "transport-unavailable");
            }
            catch (InvalidDataException)
            {
                return Result("unknown", "invalid-observation");
            }
            catch (Exception error) when (error is HttpRequestException or IOException or SocketException)
            {
                return Result("unknown", "probe-failed");
            }
        }
    }

    private static HashSet<IPAddress>? References(string[]? entries, AddressFamily? family)
    {
        HashSet<IPAddress> addresses = [];
        foreach (string value in entries ?? [])
        {
            if (!IPAddress.TryParse(value, out IPAddress? address))
                return null;
            if (!family.HasValue || address.AddressFamily == family)
                addresses.Add(address);
        }
        return addresses;
    }
}

/// <summary>An authorized probe plan, kept internal to avoid exposing endpoint details in reports.</summary>
internal sealed record PrivacyProbe(string Path, Uri Target, Uri Proxy, bool System, string? DnsZone);
