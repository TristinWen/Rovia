using Rovia.Core.Models;
using Rovia.Core.Policies;

namespace Rovia.Core.Routing;

/// <summary>Selects routes while applying configurable hysteresis and emergency failover.</summary>
public sealed class RouteSelector
{
    private string? _currentNodeId;
    private DateTimeOffset _selectedAt;
    private DateTimeOffset _lastSwitchAt;

    public RouteScore? Select(IReadOnlyList<RouteScore> scores, IReadOnlyDictionary<string, NodeHealth> health,
        RoutingPolicy policy, DateTimeOffset now) => Decide(scores, health, policy, now).Selected;

    public RouteSelectionDecision Decide(IReadOnlyList<RouteScore> scores, IReadOnlyDictionary<string, NodeHealth> health,
        RoutingPolicy policy, DateTimeOffset now)
    {
        if (scores.Count == 0)
            return new(null, false, "No route candidates are available.");

        string? currentId = _currentNodeId;
        RouteScore? current = null, best = null;
        foreach (RouteScore score in scores)
        {
            if (score.NodeId == currentId)
                current = score;
            if (!health.TryGetValue(score.NodeId, out NodeHealth? sample) || sample.State == NodeHealthState.Offline ||
                sample.ConsecutiveFailures >= policy.FailureThreshold)
                continue;
            if (best is null || score.Value > best.Value ||
                score.Value == best.Value && string.CompareOrdinal(score.NodeId, best.NodeId) < 0)
                best = score;
        }

        if (best is null)
            return new(null, false, "No route has usable health evidence.");
        if (currentId is null)
            return new(Set(best, now), true, $"Initial selection: {best.NodeId} scored {best.Value:0.0}. {best.Reason}");

        if (current is null || !health.TryGetValue(currentId, out NodeHealth? currentHealth))
            return new(Set(best, now), true, $"Emergency switch: current route {currentId} has no health evidence; selected {best.NodeId} ({best.Value:0.0}).");
        if (currentHealth.State == NodeHealthState.Offline || currentHealth.ConsecutiveFailures >= policy.FailureThreshold)
            return new(Set(best, now), true, $"Emergency switch: {currentId} is {currentHealth.State} with {currentHealth.ConsecutiveFailures} consecutive failures; selected {best.NodeId} ({best.Value:0.0}).");
        if (best.NodeId == current.NodeId)
            return new(current, false, $"Kept {current.NodeId}: it remains highest-ranked at {current.Value:0.0}.");
        if (policy.PreserveHealthyRoute)
            return new(current, false, "A stable session defers score-only route changes.");
        if (now - _selectedAt < policy.MinimumRouteLifetime)
            return new(current, false, $"Kept {current.NodeId}: minimum route lifetime of {policy.MinimumRouteLifetime.TotalSeconds:0}s has not elapsed.");
        if (now - _lastSwitchAt < policy.SwitchCooldown)
            return new(current, false, $"Kept {current.NodeId}: switch cooldown of {policy.SwitchCooldown.TotalSeconds:0}s has not elapsed.");
        double improvement = best.Value - current.Value;
        return improvement >= policy.MinimumImprovement
            ? new(Set(best, now), true, $"Optimization switch: {best.NodeId} improves score by {improvement:0.0} (required {policy.MinimumImprovement:0.0}). {best.Reason}")
            : new(current, false, $"Kept {current.NodeId}: {best.NodeId} improves score by only {improvement:0.0} (required {policy.MinimumImprovement:0.0}).");
    }

    private RouteScore Set(RouteScore score, DateTimeOffset now)
    {
        RecordConnection(score.NodeId, now);
        return score;
    }

    /// <summary>Synchronizes hysteresis with a backend selected outside the normal ranking path.</summary>
    internal void RecordConnection(string? nodeId, DateTimeOffset now)
    {
        if (nodeId is null)
            _lastSwitchAt = default;
        else if (_currentNodeId is not null && _currentNodeId != nodeId)
            _lastSwitchAt = now;
        _currentNodeId = nodeId;
        _selectedAt    = now;
    }
}
