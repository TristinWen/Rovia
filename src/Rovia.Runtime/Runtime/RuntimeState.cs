using Rovia.Core.Models;

namespace Rovia.Runtime.Runtime;

/// <summary>Provides a serializable snapshot of the long-running routing host.</summary>
public sealed record RuntimeState
{
    public bool              IsRunning       { get; init; }
    public bool              Switching       { get; init; }
    public bool?             WorkloadCompatible { get; init; }
    public string?           RoutePolicy     { get; init; }
    public int               ProcessId       { get; init; }
    public long?             HostStartedUtcTicks { get; init; }
    public int?              BackendProcessId { get; init; }
    public long?             BackendStartedUtcTicks { get; init; }
    public string?           BackendName      { get; init; }
    public string?           TrafficMode      { get; init; }
    public bool?             ProxyRemoteDns   { get; init; }
    public string?           NodeId          { get; init; }
    public string?           NodeName        { get; init; }
    public string?           LocalEndpoint   { get; init; }
    public FailoverState     FailoverState   { get; init; }
    public DateTimeOffset    StartedAt       { get; init; }
    public DateTimeOffset    UpdatedAt       { get; init; }
    public string?           LastMessage     { get; init; }
    public double?           ProxyLatencyMs  { get; init; }
    public double?           DownloadMbps    { get; init; }
    public DateTimeOffset?   PerformanceAt   { get; init; }

    /// <summary>Reject samples spanning an in-progress switch or a restarted backend on the same endpoint.</summary>
    public bool SameMeasurementRoute(RuntimeState? current) =>
        IsRunning && !Switching && current is { IsRunning: true, Switching: false } &&
        ProcessId == current.ProcessId && HostStartedUtcTicks == current.HostStartedUtcTicks &&
        StartedAt == current.StartedAt && NodeId == current.NodeId &&
        BackendProcessId == current.BackendProcessId && BackendStartedUtcTicks == current.BackendStartedUtcTicks &&
        LocalEndpoint == current.LocalEndpoint;

    /// <summary>Rejects missing creation evidence and recycled IDs, including a new copy of the same backend.</summary>
    public bool MatchesBackend(int processId, string processName, long startedUtcTicks) =>
        processId > 0 && BackendProcessId == processId && startedUtcTicks > 0 && BackendStartedUtcTicks == startedUtcTicks &&
        string.Equals(BackendName, processName, StringComparison.OrdinalIgnoreCase) &&
        (string.Equals(processName, "sing-box", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(processName, "xray", StringComparison.OrdinalIgnoreCase));
}
