using Rovia.Core.Abstractions;
using Rovia.Core.Models;
using Rovia.Runtime.Runtime;

namespace Rovia.Runtime.Tests;

/// <summary>Exercises runtime snapshots without opening a proxy or changing platform settings.</summary>
public sealed class RuntimeSessionTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rovia-session-");
    private readonly RuntimeStateStore _store;
    private readonly RuntimeSession _session;
    private readonly ProxyNode _first = new() { Id = "a", Name = "First" };
    private readonly ProxyNode _second = new() { Id = "b", Name = "Second" };
    private readonly BackendStatus _backend = new(true, 123, "a", new Uri("socks5://127.0.0.1:1234"), BackendName: "test");

    public RuntimeSessionTests()
    {
        _store = new(Path.Combine(_directory.FullName, "state.json"));
        _session = new(_store, "tun", () => FailoverState.Healthy);
    }

    [Fact]
    public void BackendCreationEvidence_FollowsThePublishedChildAndClearsOnStop()
    {
        const long first = 639_000_000_000_000_000;
        _session.PublishRoute(_first, _backend with { BackendName = "Xray", ProcessStartedUtcTicks = first }, "Connected.");
        Assert.True(_store.Read()!.MatchesBackend(123, "xray", first));
        _session.PublishRoute(_second, _backend with { BackendName = "Xray", ProcessStartedUtcTicks = first + 1 }, "Replaced.");
        Assert.False(_store.Read()!.MatchesBackend(123, "xray", first));
        Assert.True(_session.Read().MatchesBackend(123, "xray", first + 1));
        _session.PublishRoute(_first, _backend, "No process evidence.");
        Assert.Null(_store.Read()!.BackendStartedUtcTicks);
        _session.PublishRoute(_first, _backend with { ProcessStartedUtcTicks = first }, "Reconnected.");
        _session.Stop("Stopped.");
        Assert.Null(_store.Read()!.BackendStartedUtcTicks);
    }

    [Fact]
    public void RouteSwitch_PublishesOnlyTheActiveBackendDnsPolicy()
    {
        _session.PublishRoute(_first, _backend with { ProxyRemoteDns = true }, "Connected.");
        Assert.True(_store.Read()!.ProxyRemoteDns);
        _session.PublishRoute(_second, _backend, "Switched.");
        Assert.Null(_session.Read().ProxyRemoteDns);
        Assert.Null(_store.Read()!.ProxyRemoteDns);
    }

    [Fact]
    public void UnavailableBackend_DoesNotPublishReadyState()
    {
        Assert.Throws<InvalidOperationException>(() =>
            _session.PublishRoute(_first, _backend with { IsRunning = false }, "Connected."));
        Assert.Null(_store.Read());
        Assert.False(_session.Read().IsRunning);
    }

    [Fact]
    public async Task SwitchingRoutes_PreservesSessionAndClearsPreviousPerformance()
    {
        Assert.Null(_store.Read());
        _session.PublishRoute(_first, _backend, "Connected.");
        ManualProbe probe = new();
        probe.Complete();
        await _session.MeasureAsync(probe, CancellationToken.None);
        RuntimeState initial = _store.Read()!;
        Assert.True(initial.IsRunning);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Assert.Equal(process.StartTime.ToUniversalTime().Ticks, initial.HostStartedUtcTicks);
        Assert.Equal("tun", initial.TrafficMode);
        Assert.Equal(12, initial.ProxyLatencyMs);
        Assert.Equal(7, initial.DownloadMbps);

        _session.PublishRoute(_second, _backend with { ProcessId = 456, NodeId = "b" }, "Switched.");
        RuntimeState switched = _store.Read()!;
        Assert.Equal(initial.StartedAt, switched.StartedAt);
        Assert.Equal(initial.HostStartedUtcTicks, switched.HostStartedUtcTicks);
        Assert.Equal("b", switched.NodeId);
        Assert.Equal(456, switched.BackendProcessId);
        Assert.Equal("Switched.", switched.LastMessage);
        Assert.Null(switched.ProxyLatencyMs);
        Assert.Null(switched.DownloadMbps);
        Assert.Null(switched.PerformanceAt);
    }

    [Fact]
    public async Task LateMeasurement_CannotOverwriteReconnectedRouteEvenWithSameNodeId()
    {
        _session.PublishRoute(_first, _backend, "Connected.");
        ManualProbe probe = new();
        Task pending = _session.MeasureAsync(probe, CancellationToken.None);
        _session.PublishRoute(_second, _backend with { NodeId = "b" }, "Switched.");
        _session.PublishRoute(_first, _backend, "Reconnected.");
        probe.Complete();
        await pending;
        Assert.Equal("Reconnected.", _store.Read()!.LastMessage);
        Assert.Null(_session.Read().PerformanceAt);
    }

    [Fact]
    public async Task CancelledMeasurement_CannotPublishPartialResultDuringShutdown()
    {
        using CancellationTokenSource shutdown = new();
        _session.PublishRoute(_first, _backend, "Connected.");
        ManualProbe probe = new();
        Task pending = _session.MeasureAsync(probe, shutdown.Token);
        shutdown.Cancel();
        probe.Complete();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal("Connected.", _store.Read()!.LastMessage);
        _session.Stop("Backend exited.");
        RuntimeState stopped = _store.Read()!;
        Assert.False(stopped.IsRunning);
        Assert.Equal("Backend exited.", stopped.LastMessage);
        Assert.Null(stopped.BackendProcessId);
        Assert.Null(stopped.LocalEndpoint);
    }

    public void Dispose() => _directory.Delete(true);

    /// <summary>Returns partial results even after cancellation, like the HTTP measurement probe.</summary>
    private sealed class ManualProbe : IProxyPerformanceProbe
    {
        private readonly TaskCompletionSource<ProxyPerformance> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ProxyPerformance> MeasureAsync(Uri proxyEndpoint, CancellationToken cancellationToken = default) => _pending.Task;
        public void Complete() => _pending.SetResult(new(12, 7, 256, DateTimeOffset.UtcNow, "Measured."));
    }
}
