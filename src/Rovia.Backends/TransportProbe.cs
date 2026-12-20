using System.Diagnostics;
using Rovia.Backends.SingBox;
using Rovia.Core.Abstractions;
using Rovia.Core.Health;
using Rovia.Core.Models;

namespace Rovia.Backends;

public sealed class TransportProbe : INodeProbe
{
    private readonly TcpNodeProbe _tcp = new();

    public async Task<NodeHealth> ProbeAsync(ProxyNode node, CancellationToken cancellationToken = default)
    {
        if (node.Quic is null) return await _tcp.ProbeAsync(node, cancellationToken);
        var clock = Stopwatch.StartNew();
        try
        {
            await QuicCertificate.ResolveAsync(node, cancellationToken, probe: true);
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
