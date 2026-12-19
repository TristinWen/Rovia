using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Rovia.Core.Models;

namespace Rovia.Runtime.Diagnostics;

/// <summary>Builds temporary TLS transport candidates for each resolved edge address.</summary>
public static class ResolvedEndpointCandidateFactory
{
    /// <summary>Only resolves alternate addresses when the caller continues past the original endpoint.</summary>
    public static async IAsyncEnumerable<ProxyNode> ExpandOnDemandAsync(IEnumerable<ProxyNode> nodes,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        resolve ??= Dns.GetHostAddressesAsync;
        foreach (ProxyNode node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return node;
            cancellationToken.ThrowIfCancellationRequested();
            if (!CanExpand(node))
                continue;

            IPAddress[] addresses;
            try
            {
                addresses = await resolve(node.Host, cancellationToken);
            }
            catch (Exception exception) when (exception is SocketException or ArgumentException)
            {
                continue;
            }

            foreach (ProxyNode alternate in ResolvedAlternates(node, addresses))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return alternate;
            }
        }
    }

    public static IReadOnlyList<ProxyNode> Expand(ProxyNode node, IReadOnlyList<IPAddress> addresses)
    {
        if (!CanExpand(node))
            return [node];
        return [node, .. ResolvedAlternates(node, addresses)];
    }

    private static bool CanExpand(ProxyNode node) => !IPAddress.TryParse(node.Host, out _) && node.Tls?.Enabled == true &&
        node.Transport?.Type.Equals("ws", StringComparison.OrdinalIgnoreCase) == true;

    private static IEnumerable<ProxyNode> ResolvedAlternates(ProxyNode node, IReadOnlyList<IPAddress> addresses) =>
        addresses
            .Distinct()
            .Select(address => node with
            {
                Id        = $"{node.Id}@{address}",
                Name      = $"{DisplayName(node)} via {address}",
                Host      = address.ToString(),
                Tls       = node.Tls! with { ServerName = node.Tls.ServerName ?? node.Host },
                Transport = node.Transport! with { Host = node.Transport.Host ?? node.Host }
            });

    private static string DisplayName(ProxyNode node) => string.IsNullOrWhiteSpace(node.Name) ? node.Host : node.Name;
}
