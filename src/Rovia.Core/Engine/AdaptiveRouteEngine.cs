using System.Collections.Concurrent;
using Rovia.Core.Abstractions;
using Rovia.Core.Failover;
using Rovia.Core.Health;
using Rovia.Core.Models;
using Rovia.Core.Policies;
using Rovia.Core.Routing;

namespace Rovia.Core.Engine;

/// <summary>Coordinates node health, scoring, selection, failover, and backend switching.</summary>
public sealed class AdaptiveRouteEngine(
    INodeRepository repository,
    HealthMonitor healthMonitor,
    IRouteScorer scorer,
    RouteSelector selector,
    FailoverEngine failover,
    IProxyBackend backend,
    RoutingPolicy policy) : IAsyncDisposable
{
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private volatile ConcurrentDictionary<string, NodeHealth> _health = new(StringComparer.Ordinal);

    public ProxyNode? CurrentNode { get; private set; }
    public FailoverState FailoverState => failover.State;
    public RouteSelectionDecision? LastSelectionDecision { get; private set; }
    public event EventHandler<RouteChangedEventArgs>? RouteChanged;

    public void AddNode(ProxyNode node) => repository.Add(node);
    public bool RemoveNode(string id) => repository.Remove(id);
    public IReadOnlyList<ProxyNode> GetNodes() => repository.GetAll();
    public IReadOnlyDictionary<string, NodeHealth> GetHealth() => _health;

    public async Task<NodeHealth> ProbeAsync(ProxyNode node, CancellationToken cancellationToken = default)
    {
        await _probeGate.WaitAsync(cancellationToken);
        try
        {
            NodeHealth health = await healthMonitor.CheckAsync(node, cancellationToken);
            _health[node.Id] = health;
            if (CurrentNode?.Id == node.Id)
                failover.Update(health, policy);
            return health;
        }
        finally
        {
            _probeGate.Release();
        }
    }

    /// <summary>Measures all nodes with bounded parallelism, preserving repository order.</summary>
    public async Task<IReadOnlyList<NodeHealth>> ProbeAllAsync(CancellationToken cancellationToken = default) =>
        (await ProbeSnapshotAsync(cancellationToken)).Samples;

    private async Task<(IReadOnlyList<ProxyNode> Nodes, NodeHealth[] Samples, IReadOnlyDictionary<string, NodeHealth> Health)>
        ProbeSnapshotAsync(CancellationToken cancellationToken)
    {
        await _probeGate.WaitAsync(cancellationToken);
        try
        {
            IReadOnlyList<ProxyNode> nodes = repository.GetAll();
            NodeHealth[] samples = await healthMonitor.CheckSnapshotAsync(nodes, policy.MaxConcurrentProbes, cancellationToken);
            ConcurrentDictionary<string, NodeHealth> snapshot = new(StringComparer.Ordinal);
            for (int index = 0; index < nodes.Count; index++)
                snapshot[nodes[index].Id] = samples[index];
            _health = snapshot;
            if (CurrentNode is { } current && snapshot.TryGetValue(current.Id, out NodeHealth? health))
                failover.Update(health, policy);
            return (nodes, samples, snapshot);
        }
        finally
        {
            _probeGate.Release();
        }
    }

    /// <summary>Returns nodes, health and deterministic scores from one repository read.</summary>
    public async Task<IReadOnlyList<(ProxyNode Node, NodeHealth Health, RouteScore Score)>> RankNodesAsync(
        CancellationToken cancellationToken = default)
    {
        var (nodes, samples, _) = await ProbeSnapshotAsync(cancellationToken);
        return nodes.Select((node, index) => (Node: node, Health: samples[index], Score: scorer.Score(node, samples[index], policy)))
            .OrderByDescending(route => route.Score.Value)
            .ThenBy(route => route.Node.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task<IReadOnlyList<RouteScore>> RankAsync(CancellationToken cancellationToken = default) =>
        (await RankNodesAsync(cancellationToken)).Select(route => route.Score).ToArray();

    public async Task<ProxyNode?> SelectBestRouteAsync(CancellationToken cancellationToken = default,
        Func<ProxyNode, bool>? compatible = null)
    {
        // The selector is linear. A monitoring tick needs neither a full sort nor a second repository read.
        var (nodes, samples, health) = await ProbeSnapshotAsync(cancellationToken);
        RouteScore[] scores = new RouteScore[nodes.Count];
        for (int index = 0; index < nodes.Count; index++)
            scores[index] = scorer.Score(nodes[index], samples[index], policy);
        if (compatible is not null)
            scores = scores.Where((_, i) => compatible(nodes[i])).ToArray();
        LastSelectionDecision = selector.Decide(scores, health, policy, DateTimeOffset.UtcNow);
        RouteScore? selected = LastSelectionDecision.Selected;
        if (selected is null) return null;
        return CurrentNode?.Id.StartsWith(selected.NodeId + "@", StringComparison.Ordinal) == true
            ? CurrentNode : nodes.FirstOrDefault(node => node.Id == selected.NodeId);
    }

    public async Task ConnectAsync(ProxyNode node, CancellationToken cancellationToken = default)
    {
        ProxyNode? previous = CurrentNode;
        BackendStatus status = await backend.GetStatusAsync(cancellationToken);
        if (status.IsRunning)
            await backend.SwitchNodeAsync(node, cancellationToken);
        else
            await backend.StartAsync(node, cancellationToken);
        CurrentNode = node;
        selector.RecordConnection(node.Id.Split('@', 2)[0], DateTimeOffset.UtcNow);
        RouteChanged?.Invoke(this, new(previous, node));
    }

    public async Task<ProxyNode> ConnectBestAsync(CancellationToken cancellationToken = default)
    {
        ProxyNode node = await SelectBestRouteAsync(cancellationToken)
            ?? throw new InvalidOperationException("No usable proxy node is available.");
        await ConnectAsync(node, cancellationToken);
        return node;
    }

    public Task<BackendStatus> GetStatusAsync(CancellationToken cancellationToken = default) => backend.GetStatusAsync(cancellationToken);

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await backend.StopAsync(cancellationToken);
        CurrentNode = null;
        selector.RecordConnection(null, DateTimeOffset.UtcNow);
    }

    public async ValueTask DisposeAsync() => await backend.DisposeAsync();
}
