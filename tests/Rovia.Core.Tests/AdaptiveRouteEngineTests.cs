using Rovia.Core.Abstractions;
using Rovia.Core.Engine;
using Rovia.Core.Failover;
using Rovia.Core.Health;
using Rovia.Core.Models;
using Rovia.Core.Policies;
using Rovia.Core.Repositories;
using Rovia.Core.Routing;

namespace Rovia.Core.Tests;

/// <summary>Validates high-level engine orchestration without a real backend process.</summary>
public sealed class AdaptiveRouteEngineTests
{
    [Fact]
    public async Task RankNodesAsync_BoundsConcurrencyAndRanksOneSnapshotDuringRefresh()
    {
        MemoryNodeRepository repository = new();
        string[] ids = Enumerable.Range(1, 1000).Select(i => i.ToString("D4")).Reverse().ToArray();
        foreach (string id in ids)
            repository.Add(new() { Id = id });

        const int limit = 3;
        int started = 0, active = 0;
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DelegateProbe probe = new(async (node, token) =>
        {
            Assert.InRange(Interlocked.Increment(ref active), 1, limit);
            if (Interlocked.Increment(ref started) == limit)
                ready.SetResult();
            await release.Task.WaitAsync(token);
            Interlocked.Decrement(ref active);
            return Sample(node);
        });
        await using AdaptiveRouteEngine engine = CreateEngine(repository, probe, limit);

        var pending = engine.RankNodesAsync();
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(limit, Volatile.Read(ref started));
            repository.Remove(ids[0]);
            repository.Add(new() { Id = "new" });
        }
        finally
        {
            release.SetResult();
        }

        var ranked = await pending;
        Assert.Equal(ids.Length, started);
        Assert.Equal(ids.Reverse(), ranked.Select(route => route.Node.Id));
        Assert.Equal(repository.GetAll().Select(node => node.Id), (await engine.ProbeAllAsync()).Select(sample => sample.NodeId));
        Assert.DoesNotContain(ids[0], engine.GetHealth().Keys);
    }

    [Fact]
    public async Task ProbeAllAsync_CancellationDiscardsTheEntireRound()
    {
        MemoryNodeRepository repository = new();
        repository.Add(new() { Id = "a" });
        repository.Add(new() { Id = "b" });
        using CancellationTokenSource stop = new();
        bool interrupt = false;
        DelegateProbe probe = new((node, _) =>
        {
            if (interrupt && node.Id == "b")
                stop.Cancel();
            return Task.FromResult(Sample(node, interrupt ? NodeHealthState.Offline : NodeHealthState.Healthy));
        });
        await using AdaptiveRouteEngine engine = CreateEngine(repository, probe, 1);
        await engine.ProbeAllAsync();

        interrupt = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.ProbeAllAsync(stop.Token));
        Assert.All(engine.GetHealth().Values, health => Assert.Equal(NodeHealthState.Healthy, health.State));

        interrupt = false;
        Assert.All(await engine.ProbeAllAsync(), health => Assert.Equal(1d, health.SuccessRate));
    }

    [Fact]
    public async Task ProbeAllAsync_RemovingAndReimportingDoesNotReuseStaleHistory()
    {
        MemoryNodeRepository repository = new();
        ProxyNode node = new() { Id = "node" };
        repository.Add(node);
        NodeHealthState state = NodeHealthState.Offline;
        DelegateProbe probe = new((candidate, _) => Task.FromResult(Sample(candidate, state)));
        await using AdaptiveRouteEngine engine = CreateEngine(repository, probe, 1);
        await engine.ProbeAllAsync();
        repository.Remove(node.Id);
        Assert.Empty(await engine.ProbeAllAsync());
        Assert.Empty(engine.GetHealth());

        state = NodeHealthState.Healthy;
        repository.Add(node);
        Assert.Equal(1d, Assert.Single(await engine.ProbeAllAsync()).SuccessRate);
    }

    [Fact]
    public async Task SelectBestRouteAsync_RespectsLifetimeOfAnExplicitlyConnectedFallback()
    {
        MemoryNodeRepository repository = new();
        ProxyNode fallback = new() { Id = "fallback" };
        repository.Add(new() { Id = "fast" });
        repository.Add(fallback);
        DelegateProbe probe = new((node, _) => Task.FromResult(Sample(node) with { LatencyMs = node == fallback ? 500 : 10 }));
        await using AdaptiveRouteEngine engine = CreateEngine(repository, probe, 1);
        await engine.ConnectAsync(fallback);

        Assert.Same(fallback, await engine.SelectBestRouteAsync());
        Assert.Contains("minimum route lifetime", engine.LastSelectionDecision?.Reason);
        await engine.DisconnectAsync();
        Assert.Equal("fast", (await engine.SelectBestRouteAsync())?.Id);
    }

    [Fact]
    public async Task ProbeAllAsync_RejectsUnboundedConcurrency()
    {
        await using AdaptiveRouteEngine engine = CreateEngine(new(), new StubProbe(), -1);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => engine.ProbeAllAsync());
    }

    [Fact]
    public async Task ConnectBestAsync_ProbesRanksAndStartsBestNode()
    {
        MemoryNodeRepository repository = new();
        ProxyNode slower = new() { Id = "stable", Host = "stable", Port = 443 };
        ProxyNode failed = new() { Id = "failed", Host = "failed", Port = 443 };
        repository.Add(slower);
        repository.Add(failed);
        StubBackend backend = new();
        AdaptiveRouteEngine engine = new(repository, new HealthMonitor(new StubProbe()), new RouteScorer(),
            new RouteSelector(), new FailoverEngine(), backend, new RoutingPolicy());

        ProxyNode selected = await engine.ConnectBestAsync();

        Assert.Equal("stable", selected.Id);
        Assert.Equal("stable", backend.StartedNode?.Id);
    }

    private static AdaptiveRouteEngine CreateEngine(MemoryNodeRepository repository, INodeProbe probe, int concurrency) =>
        new(repository, new HealthMonitor(probe), new RouteScorer(), new RouteSelector(), new FailoverEngine(),
            new StubBackend(), new RoutingPolicy { MaxConcurrentProbes = concurrency });

    private static NodeHealth Sample(ProxyNode node, NodeHealthState state = NodeHealthState.Healthy) =>
        new() { NodeId = node.Id, State = state };

    /// <summary>Provides test-controlled completion without network activity.</summary>
    private sealed class DelegateProbe(Func<ProxyNode, CancellationToken, Task<NodeHealth>> check) : INodeProbe
    {
        public Task<NodeHealth> ProbeAsync(ProxyNode node, CancellationToken cancellationToken = default) =>
            check(node, cancellationToken);
    }

    private sealed class StubProbe : INodeProbe
    {
        public Task<NodeHealth> ProbeAsync(ProxyNode node, CancellationToken cancellationToken = default) => Task.FromResult(
            new NodeHealth { NodeId = node.Id, LatencyMs = 50, TcpHandshakeMs = 50, SuccessRate = node.Id == "stable" ? 1 : 0,
                State = node.Id == "stable" ? NodeHealthState.Healthy : NodeHealthState.Offline });
    }

    private sealed class StubBackend : IProxyBackend
    {
        public BackendCapabilities Capabilities { get; } = new(false, false, false, true, new HashSet<ProxyProtocol>());
        public ProxyNode? StartedNode { get; private set; }
        public Task StartAsync(ProxyNode node, CancellationToken cancellationToken = default) { StartedNode = node; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken = default) { StartedNode = null; return Task.CompletedTask; }
        public Task SwitchNodeAsync(ProxyNode node, CancellationToken cancellationToken = default) { StartedNode = node; return Task.CompletedTask; }
        public Task<BackendStatus> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BackendStatus(StartedNode is not null, null, StartedNode?.Id, null));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
