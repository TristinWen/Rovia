using System.Net;
using Rovia.Core.Models;
using Rovia.Runtime.Diagnostics;

namespace Rovia.Runtime.Tests;

/// <summary>Validates ordered fallback addresses and deferred resolution for startup.</summary>
public sealed class ResolvedEndpointCandidateFactoryTests
{
    [Fact]
    public async Task ExpandOnDemandAsync_ResolvesOnlyWhenWebSocketFallbackIsRequested()
    {
        ProxyNode first = new() { Id = "primary", Host = "a.example", Tls = new(true), Transport = new("ws") };
        ProxyNode second = first with { Id = "second", Host = "b.example" };
        List<string> lookups = [];
        Task<IPAddress[]> Resolve(string host, CancellationToken token)
        {
            lookups.Add(host);
            return Task.FromResult(new[] { IPAddress.Loopback, IPAddress.Loopback });
        }

        await using var candidates = ResolvedEndpointCandidateFactory.ExpandOnDemandAsync([first, second], Resolve).GetAsyncEnumerator();
        Assert.True(await candidates.MoveNextAsync());
        Assert.Same(first, candidates.Current);
        Assert.Empty(lookups);
        Assert.True(await candidates.MoveNextAsync());
        Assert.Equal("127.0.0.1", candidates.Current.Host);
        Assert.Equal(first.Host, candidates.Current.Tls?.ServerName);
        Assert.True(await candidates.MoveNextAsync());
        Assert.Same(second, candidates.Current);
        Assert.Equal(first.Host, Assert.Single(lookups));
    }

    [Fact]
    public async Task ExpandOnDemandAsync_SkipsNonWebSocketLookupsAndContinuesAfterDnsFailure()
    {
        ProxyNode first = new() { Id = "primary", Host = "a.example", Tls = new(true), Transport = new("ws") };
        ProxyNode second = first with { Id = "second", Host = "b.example", Transport = new("grpc") };
        List<ProxyNode> visited = [];
        int lookups = 0;
        Task<IPAddress[]> Resolve(string host, CancellationToken token)
        {
            lookups++;
            throw new System.Net.Sockets.SocketException();
        }

        await foreach (ProxyNode node in ResolvedEndpointCandidateFactory.ExpandOnDemandAsync([first, second], Resolve))
            visited.Add(node);
        Assert.Equal([first, second], visited);
        Assert.Equal(1, lookups);
    }

    [Fact]
    public void Expand_PreservesDomainIdentityForResolvedWebSocketAddresses()
    {
        ProxyNode node = new()
        {
            Id        = "edge",
            Name      = "primary",
            Host      = "proxy.example.com",
            Port      = 443,
            Tls       = new(true),
            Transport = new("ws", "/proxy")
        };

        IReadOnlyList<ProxyNode> result = ResolvedEndpointCandidateFactory.Expand(
            node,
            [IPAddress.Parse("203.0.113.10"), IPAddress.Parse("2001:db8::10")]);

        Assert.Equal(3, result.Count);
        Assert.Equal("proxy.example.com", result[0].Host);
        Assert.Equal("203.0.113.10", result[1].Host);
        Assert.Equal("proxy.example.com", result[1].Tls?.ServerName);
        Assert.Equal("proxy.example.com", result[1].Transport?.Host);
        Assert.Equal("2001:db8::10", result[2].Host);
    }

    [Fact]
    public void Expand_DoesNotRewriteNonWebSocketTransport()
    {
        ProxyNode node = new() { Id = "grpc", Host = "proxy.example.com", Port = 443, Tls = new(true), Transport = new("grpc") };

        IReadOnlyList<ProxyNode> result = ResolvedEndpointCandidateFactory.Expand(node, [IPAddress.Loopback]);

        Assert.Same(node, Assert.Single(result));
    }
}
