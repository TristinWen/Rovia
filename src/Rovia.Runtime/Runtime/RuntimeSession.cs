using Rovia.Core.Abstractions;
using Rovia.Core.Models;

namespace Rovia.Runtime.Runtime;

/// <summary>Publishes consistent route snapshots and discards measurements from a previous connection.</summary>
public sealed class RuntimeSession(RuntimeStateStore store, string trafficMode, Func<FailoverState> failoverState)
{
    private static readonly long HostCreationTicks = GetHostStartTime();
    private readonly object _gate = new();
    private RuntimeState _current = new();

    private static long GetHostStartTime()
    {
        using var host = System.Diagnostics.Process.GetCurrentProcess();
        return host.StartTime.ToUniversalTime().Ticks;
    }

    public RuntimeState Read() => Volatile.Read(ref _current) with
    {
        FailoverState = failoverState(),
        UpdatedAt = DateTimeOffset.UtcNow
    };

    public void PublishRoute(ProxyNode node, BackendStatus backend, string message)
    {
        if (!backend.IsRunning || backend.LocalEndpoint is null)
            throw new InvalidOperationException("Cannot publish a route without a running proxy endpoint.");
        lock (_gate)
        {
            // A fresh snapshot invalidates speed samples, including when switching back to the same node.
            Publish(new RuntimeState
            {
                IsRunning        = true,
                ProcessId        = Environment.ProcessId,
                HostStartedUtcTicks = HostCreationTicks,
                BackendProcessId = backend.ProcessId,
                BackendStartedUtcTicks = backend.ProcessStartedUtcTicks,
                BackendName      = backend.BackendName,
                TrafficMode      = trafficMode,
                ProxyRemoteDns   = backend.ProxyRemoteDns,
                NodeId           = node.Id,
                NodeName         = string.IsNullOrWhiteSpace(node.Name) ? node.Host : node.Name,
                LocalEndpoint    = backend.LocalEndpoint?.ToString(),
                StartedAt        = _current.IsRunning ? _current.StartedAt : DateTimeOffset.UtcNow,
                LastMessage      = message
            });
        }
    }

    public async Task MeasureAsync(IProxyPerformanceProbe probe, CancellationToken cancellationToken)
    {
        RuntimeState route = Volatile.Read(ref _current);
        if (!route.IsRunning || !Uri.TryCreate(route.LocalEndpoint, UriKind.Absolute, out Uri? endpoint))
            return;

        ProxyPerformance result = await probe.MeasureAsync(endpoint, cancellationToken);
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(route, _current))
                return;
            Publish(route with
            {
                ProxyLatencyMs = result.LatencyMs,
                DownloadMbps   = result.DownloadMbps,
                PerformanceAt  = result.MeasuredAt,
                LastMessage    = result.Message
            });
        }
    }

    public void Stop(string message)
    {
        lock (_gate)
        {
            if (_current.IsRunning)
                Publish(new RuntimeState { ProcessId = Environment.ProcessId, StartedAt = _current.StartedAt, LastMessage = message });
        }
    }

    private void Publish(RuntimeState state)
    {
        RuntimeState next = state with { FailoverState = failoverState(), UpdatedAt = DateTimeOffset.UtcNow };
        store.Write(next);
        Volatile.Write(ref _current, next);
    }
}
