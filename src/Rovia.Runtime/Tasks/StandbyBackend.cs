using System.Net;
using System.Net.Sockets;
using Rovia.Core.Abstractions;
using Rovia.Core.Models;

namespace Rovia.Runtime.Tasks;

/// <summary>
/// A single-use foreground task backend. Health checks run only after Arm, when the child has started.
/// The runner polls status, owns the startup budget and never replays an interrupted child.
/// </summary>
public sealed class StandbyBackend(int listenPort, Func<int, IProxyBackend> create, ProxyNode backup,
    Func<Uri, CancellationToken, Task<bool>> verify, Action clearConfigs, Action<string> report) : IProxyBackend
{
    private static readonly BackendStatus Stopped = new(false, null, null, null);
    // A failed check may already have consumed its entire timeout. Confirm it
    // promptly, without increasing background traffic on healthy routes.
    private const int ConfirmMissMs = 2_000;
    private const int VerificationBudgetMs = 12_000;
    // The runner polls every 250 ms. A gap longer than the probe budget may be a
    // suspended process or machine, but does not prove a system resume.
    private const long PollGapMs = 15_000;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1);
    private IProxyBackend? _primary;
    private IProxyBackend? _secondary;
    private BackendStatus? _first;
    private BackendStatus? _second;
    private DrainingRelay? _relay;
    private StandbyWatch? _watch;
    private StandbyHeartbeat? _heartbeat;
    public Func<Uri, CancellationToken, Task<bool>>? CheckWorkload { get; init; }
    public const int HeartbeatIntervalMs = StandbyWatch.IntervalMs;
    public bool FastFailover { get; init; }
    internal Func<bool, CancellationToken, Task<bool>>? Reachability { get; init; }
    private bool _armed, _promoted, _unavailable, _failed, _disposed;
    private int _misses;
    private long _next;
    private long _lastPoll;
    private Task<bool>? _health;
    private CancellationTokenSource? _probe;
    public Func<BackendStatus, int, bool>? VerifyPeer { get; init; }
    internal Func<long> TickCount { get; init; } = static () => Environment.TickCount64;
    internal TimeSpan ProbeInterval { get; init; } = TimeSpan.FromSeconds(30);
    public BackendCapabilities Capabilities => _primary?.Capabilities ?? new(false, false, false, false,
        new HashSet<ProxyProtocol>(Enum.GetValues<ProxyProtocol>()));

    public async Task StartAsync(ProxyNode node, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        DrainingRelay? pending = null;
        try
        {
            if (_disposed || _primary != null || _failed || node.Id == backup.Id || listenPort is < 0 or > 65535)
                throw new InvalidOperationException("A standby task requires two distinct routes and one fresh listener.");
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
            // Own the client-facing port throughout both handshakes. Until verification
            // finishes the paused relay rejects connections without forwarding any bytes.
            int primaryPort = 0, backupPort = 0;
            pending = new DrainingRelay(0, 128, listenPort, VerifyPeer == null ? null : VerifyConnection, reserveOnly: true);
            primaryPort = LocalPort(pending.Port);
            _primary = create(primaryPort);
            _first = await StartOneAsync(_primary, node, primaryPort, startup.Token);
            backupPort = LocalPort(pending.Port, primaryPort);
            _secondary = create(backupPort);
            _second = await StartOneAsync(_secondary, backup, backupPort, startup.Token);
            if (!await VerifiedAsync(_secondary, _second, startup.Token) ||
                !await CurrentAsync(_primary, _first, startup.Token))
                throw new InvalidOperationException("Unable to verify both task backends.");
            startup.Token.ThrowIfCancellationRequested();
            bool VerifyConnection(int port, int sourcePort)
            {
                var identity = port == primaryPort ? _first : port == backupPort ? _second : null;
                return identity != null && VerifyPeer!(identity, sourcePort);
            }
            pending.SwitchTo(primaryPort);
            _relay = pending;
            pending = null;
            report("standby-ready");
        }
        catch
        {
            if (pending != null) await pending.DisposeAsync();
            _failed = true;
            report("standby-unavailable");
            await ShutdownAsync();
            _disposed = true;
            throw;
        }
        finally { _gate.Release(); }
    }

    private async Task<BackendStatus> StartOneAsync(IProxyBackend transport, ProxyNode node, int port, CancellationToken token)
    {
        // The two cores can share one private configuration directory only while starts remain serial.
        try { await transport.StartAsync(node, token); }
        finally { clearConfigs(); }
        var status = await transport.GetStatusAsync(token);
        if (!status.IsRunning || status.NodeId != node.Id || status.LocalEndpoint?.Host != "127.0.0.1" ||
            status.LocalEndpoint.Port != port || status.ProcessId is not > 0 || status.ProcessStartedUtcTicks is not > 0 ||
            string.IsNullOrWhiteSpace(status.BackendName))
            throw new InvalidOperationException("Incomplete backend identity.");
        return status with { Error = null };
    }

    private static int LocalPort(int reserved, int other = -1)
    {
        for (int attempt = 0; attempt < 16; attempt++)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (port != reserved && port != other) return port;
        }
        throw new IOException("No task port available.");
    }

    public void Arm()
    {
        if (_relay == null || _armed || _disposed || _failed)
            throw new InvalidOperationException("Standby can only be armed once, after startup.");
        _lastPoll = TickCount();
        _next = _lastPoll + (long)ProbeInterval.TotalMilliseconds;
        if (FastFailover)
        {
            var check = Reachability;
            if (check == null)
            {
                _heartbeat = new(Endpoint(_first!.LocalEndpoint!.Port),
                    VerifyPeer == null ? null : port => VerifyPeer(_first, port));
                check = _heartbeat.ReachableAsync;
            }
            _watch = new(check, token => VerifiedAsync(_secondary!, _second!, token), TickCount);
        }
        _armed = true;
    }

    private static async Task<bool> CurrentAsync(IProxyBackend backend, BackendStatus expected, CancellationToken token)
    {
        try
        {
            var status = await backend.GetStatusAsync(token);
            token.ThrowIfCancellationRequested();
            return status.IsRunning && status.ProcessId == expected.ProcessId &&
                status.ProcessStartedUtcTicks == expected.ProcessStartedUtcTicks && status.NodeId == expected.NodeId &&
                status.LocalEndpoint == expected.LocalEndpoint && status.BackendName == expected.BackendName;
        }
        catch (Exception) when (!token.IsCancellationRequested) { return false; }
    }

    private async Task<bool> VerifiedAsync(IProxyBackend backend, BackendStatus expected, CancellationToken token)
    {
        long started = TickCount();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(VerificationBudgetMs);
        try
        {
            var endpoint = Endpoint(expected.LocalEndpoint!.Port);
            if (!await CurrentAsync(backend, expected, timeout.Token) ||
                !await AcceptAsync(endpoint, timeout.Token).WaitAsync(timeout.Token)) return false;
            // After a stall a queued success can run before the timeout callback.
            return await CurrentAsync(backend, expected, timeout.Token) && TickCount() - started < VerificationBudgetMs;
        }
        catch (Exception) when (!token.IsCancellationRequested) { return false; }
    }

    private async Task<bool> AcceptAsync(Uri endpoint, CancellationToken token)
    {
        var egress = verify(endpoint, token);
        if (CheckWorkload == null) return await egress;
        // At startup, establish reachability before contacting workload targets.
        // After both routes have passed startup, recheck both gates concurrently.
        if (!_armed) return await egress && await CheckWorkload(endpoint, token);
        var results = await Task.WhenAll(egress, CheckWorkload(endpoint, token));
        return results[0] && results[1];
    }

    private static Uri Endpoint(int port) => new($"http://127.0.0.1:{port}");

    public async Task<BackendStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_failed || _disposed || _relay is null || _relay.Completion.IsCompleted) return Stopped;
            using var poll = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            var token = poll.Token;
            var active = _promoted ? _secondary! : _primary!;
            var identity = _promoted ? _second! : _first!;
            bool alive = await CurrentAsync(active, identity, token);
            if (!alive) _relay.Pause();
            if (!_promoted && !_unavailable && !await CurrentAsync(_secondary!, _second!, token))
            {
                _unavailable = true;
                await StopWatchAsync();
                report("standby-unavailable");
            }

            // During the initial launch, changing the measured route invalidates the preflight.
            if (!_armed)
                return alive && !_unavailable ? Visible(identity) : Fail();

            bool verifiedLoss = alive && _watch != null && await _watch.PollAsync();
            token.ThrowIfCancellationRequested();
            if (alive && !verifiedLoss && !await UnhealthyAsync(active, identity, token)) return Visible(identity);
            if (_promoted)
            {
                report("standby-lost");
                return Fail();
            }

            await StopWatchAsync();
            await StopProbeAsync();
            report("primary-unhealthy");
            // The fast path already ran full acceptance in parallel with confirmation.
            // Recheck identity at the cutover, including after pending probes drain.
            if (_unavailable || !(verifiedLoss
                ? await CurrentAsync(_secondary!, _second!, token)
                : await VerifiedAsync(_secondary!, _second!, token)))
            {
                if (!_unavailable) report("standby-unavailable");
                return Fail();
            }
            token.ThrowIfCancellationRequested();
            int nextPort = _second!.LocalEndpoint!.Port;
            if (!alive || verifiedLoss) _relay.SwitchAndRetire(nextPort);
            else _relay.SwitchTo(nextPort); // A service-only failure need not break an existing stream.
            _promoted = true;
            _misses = 0;
            _lastPoll = TickCount();
            _next = _lastPoll + (long)ProbeInterval.TotalMilliseconds;
            report("standby-promoted");
            return Visible(_second);
        }
        finally { _gate.Release(); }
    }

    private BackendStatus Visible(BackendStatus identity) => identity with { LocalEndpoint = Endpoint(_relay!.Port) };

    private BackendStatus Fail()
    {
        _failed = true;
        _relay?.Pause();
        return Stopped;
    }

    private async Task<bool> UnhealthyAsync(IProxyBackend active, BackendStatus identity, CancellationToken token)
    {
        long now = TickCount();
        if (now - _lastPoll >= PollGapMs)
        {
            // Never combine pre-gap health evidence with a transient outage on return.
            await StopProbeAsync();
            _misses = 0;
            _next = now;
        }
        _lastPoll = now;
        // Poll the completed result rather than blocking status and cancellation for a full request timeout.
        if (_health == null && now >= _next)
        {
            _probe = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            _health = VerifiedAsync(active, identity, _probe.Token);
        }
        if (_health is not { IsCompleted: true }) return false;
        bool healthy = await _health;
        token.ThrowIfCancellationRequested();
        _health = null;
        _probe!.Dispose();
        _probe = null;
        long completed = TickCount();
        if (completed - now >= PollGapMs)
        {
            // A stall inside this poll can turn a queued response into a timeout.
            // Discard both sides of the gap and recheck on the next poll.
            _misses = 0;
            _lastPoll = _next = completed;
            return false;
        }
        long interval = (long)ProbeInterval.TotalMilliseconds;
        _next = completed + (healthy ? interval : Math.Min(ConfirmMissMs, interval));
        _misses = healthy ? 0 : _misses + 1;
        return _misses >= 2;
    }

    public Task SwitchNodeAsync(ProxyNode node, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Only the preselected standby can take over this session.");

    private async Task StopProbeAsync()
    {
        if (_probe == null || _health == null) return;
        _probe.Cancel();
        try { await _health; }
        catch (OperationCanceledException) when (_probe.IsCancellationRequested) { }
        finally
        {
            _probe.Dispose();
            _probe = null;
            _health = null;
        }
    }

    private async Task StopWatchAsync()
    {
        if (_watch == null) return;
        try { await _watch.DisposeAsync(); }
        finally
        {
            _heartbeat?.Dispose();
            _heartbeat = null;
            _watch = null;
        }
    }

    private async Task ShutdownAsync()
    {
        _stop.Cancel();
        try
        {
            try { await StopWatchAsync(); }
            finally { await StopProbeAsync(); }
        }
        finally
        {
            try { if (_relay != null) await _relay.DisposeAsync(); }
            finally
            {
                try { if (_secondary != null) await _secondary.DisposeAsync(); }
                finally
                {
                    if (_primary != null) await _primary.DisposeAsync();
                }
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _stop.CancelAsync();
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            await ShutdownAsync();
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
