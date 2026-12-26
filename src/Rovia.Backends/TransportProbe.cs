using System.Collections.Concurrent;
using System.Diagnostics;
using Rovia.Backends.SingBox;
using Rovia.Core.Abstractions;
using Rovia.Core.Health;
using Rovia.Core.Models;

namespace Rovia.Backends;

public sealed class TransportProbe : INodeProbe
{
    // One automatic launch owns this probe. Never persist keys or use node IDs
    // as identity: an edited profile can retain its ID but point somewhere else.
    private ConcurrentDictionary<ProxyNode, (string Key, long At)>? Pins { get; init; }

    public static TransportProbe ForLaunch() => new() { Pins = new(ReferenceEqualityComparer.Instance) };

    internal string? TakePin(ProxyNode node) =>
        Pins != null && Pins.TryRemove(node, out var entry) &&
        Environment.TickCount64 - entry.At is >= 0 and < 8_000 ? entry.Key : null;

    private readonly TcpNodeProbe _tcp = new();

    public async Task<NodeHealth> ProbeAsync(ProxyNode node, CancellationToken cancellationToken = default)
    {
        if (node.Quic is null) return await _tcp.ProbeAsync(node, cancellationToken);
        if (Pins != null) Pins.TryRemove(node, out _);
        var clock = Stopwatch.StartNew();
        try
        {
            var key = await QuicCertificate.ResolveAsync(node, cancellationToken, probe: true);
            cancellationToken.ThrowIfCancellationRequested();
            if (Pins != null && node.Quic.CertificateHash != null && key != null)
                Pins[node] = (key, Environment.TickCount64);
            return new() { NodeId = node.Id, LatencyMs = clock.Elapsed.TotalMilliseconds,
                State = NodeHealthState.Healthy, SuccessRate = 1, LastCheckedAt = DateTimeOffset.UtcNow };
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or
            OperationCanceledException or System.Security.Authentication.AuthenticationException or NotSupportedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Platform QUIC support may differ from sing-box. Keep the real egress gate authoritative.
            return new() { NodeId = node.Id, State = NodeHealthState.Unknown, LastCheckedAt = DateTimeOffset.UtcNow };
        }
    }
}
