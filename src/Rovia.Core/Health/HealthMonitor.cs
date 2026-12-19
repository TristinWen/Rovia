using Rovia.Core.Abstractions;
using Rovia.Core.Models;

namespace Rovia.Core.Health;

/// <summary>Tracks recent probe outcomes and derives stable health metrics.</summary>
public sealed class HealthMonitor(INodeProbe probe, int historySize = 10)
{
    private readonly Dictionary<string, Queue<NodeHealth>> _history = new(StringComparer.Ordinal);
    private readonly int _historySize = historySize > 0 ? historySize : throw new ArgumentOutOfRangeException(nameof(historySize));

    public async Task<NodeHealth> CheckAsync(ProxyNode node, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NodeHealth sample = await probe.ProbeAsync(node, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_history)
            return Record(node.Id, sample);
    }

    /// <summary>Probes a complete repository snapshot, committing history only once all workers finish.</summary>
    internal async Task<NodeHealth[]> CheckSnapshotAsync(IReadOnlyList<ProxyNode> nodes, int concurrency,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(concurrency);
        NodeHealth[] samples = new NodeHealth[nodes.Count];
        ParallelOptions options = new() { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(Enumerable.Range(0, nodes.Count), options, async (index, token) =>
        {
            samples[index] = await probe.ProbeAsync(nodes[index], token);
        });

        cancellationToken.ThrowIfCancellationRequested();
        lock (_history)
        {
            for (int index = 0; index < nodes.Count; index++)
                samples[index] = Record(nodes[index].Id, samples[index]);

            if (_history.Count > nodes.Count)
            {
                HashSet<string> active = new(nodes.Select(node => node.Id), StringComparer.Ordinal);
                foreach (string id in _history.Keys)
                    if (!active.Contains(id))
                        _history.Remove(id);
            }
        }
        return samples;
    }

    private NodeHealth Record(string nodeId, NodeHealth sample)
    {
        if (!_history.TryGetValue(nodeId, out Queue<NodeHealth>? history))
            _history[nodeId] = history = new Queue<NodeHealth>();
        if (history.Count == _historySize)
            history.Dequeue();
        history.Enqueue(sample);

        // Welford's algorithm keeps population variance stable without copying each window.
        int failures = 0, successes = 0, latencies = 0;
        double mean = 0, squaredDeviations = 0;
        foreach (NodeHealth item in history)
        {
            failures = item.State is NodeHealthState.Offline or NodeHealthState.Unhealthy ? failures + 1 : 0;
            if (item.State is NodeHealthState.Healthy or NodeHealthState.Degraded)
                successes++;
            if (item.LatencyMs is not double latency)
                continue;
            double delta = latency - mean;
            mean += delta / ++latencies;
            squaredDeviations += delta * (latency - mean);
        }
        return sample with
        {
            ConsecutiveFailures = failures,
            SuccessRate         = successes / (double)history.Count,
            JitterMs            = latencies < 2 ? null : Math.Sqrt(squaredDeviations / latencies)
        };
    }
}
