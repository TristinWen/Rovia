using System.Diagnostics;
using System.Net.NetworkInformation;
using Rovia.Runtime.Runtime;

namespace Rovia.Runtime.Tasks;

/// <summary>Publishes the foreground task and accepts current-user stop requests during startup and execution.</summary>
public sealed class TaskSessionHost : IAsyncDisposable
{
    private readonly TaskSessionStore _store;
    private readonly CancellationTokenSource _control = new();
    private readonly Task _server;
    private readonly object _gate = new();
    private TaskSessionInfo _current;
    private readonly Func<TaskRoute, TaskPathSample?>? _samplePath;
    private Task _collector = Task.CompletedTask;
    private readonly List<TaskEvent> _events = [];
    private HashSet<string>? _seenCodes;
    private readonly bool _recordHistory;
    private readonly CancellationToken _lifetime;
    private bool _watchNetwork;
    private string? _outcome;

    public TaskSessionHost(TaskSessionStore store, string id, bool proxyDns, CancellationTokenSource lifetime,
        Func<TaskRoute, TaskPathSample?>? samplePath = null, bool recordHistory = false)
    {
        _samplePath = samplePath;
        _lifetime = lifetime.Token;
        _recordHistory = recordHistory && Environment.GetEnvironmentVariable("ROVIA_NO_RECORD") != "1";
        _store = store;
        using Process owner = Process.GetCurrentProcess();
        _current = new(id, TaskProcess.Capture(owner), DateTimeOffset.UtcNow, proxyDns);
        _store.Save(_current);
        RuntimeControlServer control = new(TaskSessionStore.PipeName(id),
            () => new() { IsRunning = !lifetime.IsCancellationRequested, ProcessId = Environment.ProcessId, TrafficMode = "task" },
            () =>
            {
                try
                {
                    lock (_gate)
                        _store.Save(_current = _current with { Stopping = true });
                }
                finally { lifetime.Cancel(); }
            });
        _server = SuperviseControlAsync(control, lifetime);
    }

    private async Task SuperviseControlAsync(RuntimeControlServer control, CancellationTokenSource lifetime)
    {
        try
        {
            await control.RunAsync(_control.Token);
            if (_control.IsCancellationRequested || lifetime.IsCancellationRequested)
                return;
        }
        catch (OperationCanceledException) when (_control.IsCancellationRequested) { return; }
        catch (Exception)
        {
            // Do not forward pipe errors, which can include local account and endpoint details.
        }

        // A task without a working local stop channel must not start or continue executing.
        lifetime.Cancel();
        throw new TaskRouteException("session_unavailable");
    }

    public void ClearBackendConfigs() => _store.ClearBackendConfigs(_current.Id);

    public void Ready(TaskRoute route)
    {
        lock (_gate)
            _store.Save(_current = _current with { Route = route });
        if (_recordHistory)
        {
            _events.Add(new(route.VerifiedAt, "route-ready"));
            if (_current.Standby == "standby-ready") Note("standby-ready");
            Note("child-started");
            try
            {
                NetworkChange.NetworkAddressChanged += OnNetworkChange;
                _watchNetwork = true;
            }
            catch (Exception) { /* The event feed is optional. */ }
        }
        if (_samplePath != null && route.Child != null)
            _collector = Task.Run(() => CollectAsync(route, _control.Token));
    }

    public async Task<int> ObserveExitAsync(Task<int> completion)
    {
        try
        {
            int result = await completion;
            // A child can exit on Ctrl+C before the runner sees the cancelled poll.
            // Wait for runner cleanup and propagate its failures before classifying the exit.
            _lifetime.ThrowIfCancellationRequested();
            Finish(result);
            return result;
        }
        catch (TaskRouteException ex) when (ex.Code is "route_changed" or "interrupted")
        {
            RouteLost();
            throw;
        }
    }

    public void Finish(int exitCode) => _outcome = exitCode == 0 ? "exit-zero" : "exit-error";
    public void RouteLost() => _outcome = "route-lost";

    private void OnNetworkChange(object? sender, EventArgs e) => Note("network-changed");

    public void AgentEvent(string code)
    {
        if (TaskIncident.AgentCode(code)) Note(code);
    }

    public void StandbyEvent(string code)
    {
        if (!TaskSessionInfo.ValidStandby(code)) return;
        lock (_gate)
        {
            _current = _current with { Standby = code };
            if (_current.Route == null) return;
            Note(code);
            try { _store.Save(_current); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private void Note(string code)
    {
        if (!_recordHistory) return;
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_events.LastOrDefault() is { } prior && prior.Code == code && now - prior.At < TimeSpan.FromSeconds(2))
                return;
            // Reserve the 48th slot for the terminal outcome.
            if (_events.Count >= 47) _events.RemoveAt(OldestRepeat(code));
            _events.Add(new(now, code));
        }
    }

    // Called under _gate. Retain the latest occurrence of every code, including
    // one-off standby transitions that a long sequence of tool calls could evict.
    private int OldestRepeat(string incoming)
    {
        _seenCodes ??= new(StringComparer.Ordinal);
        _seenCodes.Clear();
        _seenCodes.Add(incoming);
        // The closed vocabulary is smaller than the limit. Still bound the list
        // and keep route-ready first if future codes ever exhaust every slot.
        int remove = 1;
        for (int i = _events.Count - 1; i > 0; i--)
            if (!_seenCodes.Add(_events[i].Code)) remove = i;
        return remove;
    }

    private void Archive()
    {
        if (!_recordHistory || _current.Route is not { } route) return;
        try
        {
            TaskIncident incident;
            lock (_gate)
            {
                string mode = route.Backend == "external" ? "system" : route.Shared ? "shared" : "task";
                string outcome = _outcome ?? (_lifetime.IsCancellationRequested ? "cancelled" : "interrupted");
                var now = DateTimeOffset.UtcNow;
                incident = new(_current.Id, _current.CreatedAt, now, mode, outcome, _current.Path ?? new(),
                    [.. _events, new TaskEvent(now, outcome)]);
            }
            new TaskIncidentHistory(_store.DataDirectory).Record(incident);
        }
        catch (Exception)
        {
            // History is optional. Never change the client's exit code or hinder cleanup on disk errors.
        }
    }

    private async Task CollectAsync(TaskRoute route, CancellationToken token)
    {
        DateTimeOffset published = default;
        DateTimeOffset lastObservation = DateTimeOffset.UtcNow;
        bool gapReported = false;
        try
        {
            for (int i = 0; !token.IsCancellationRequested; i++)
            {
                var sample = _samplePath!(route);
                var now = DateTimeOffset.UtcNow;
                // A null read (e.g. unavailable TCP tables) is not an empty snapshot.
                // Count a prolonged loss of observations once, including a stall inside the sampler.
                if (!gapReported && now - lastObservation > TimeSpan.FromSeconds(5))
                {
                    Note("sampling-gap");
                    gapReported = true;
                }
                if (sample != null)
                {
                    lastObservation = now;
                    gapReported = false;
                    lock (_gate)
                    {
                        var before = _current.Path ?? new TaskPathEvidence();
                        var path = before.Add(sample, now);
                        _current = _current with { Path = path };
                        if (sample.Expected && before.Expected == 0) Note("expected-peer");
                        if (sample.OtherLoopback && before.OtherLoopback == 0) Note("other-loopback");
                        if (sample.OffLoopback && before.OffLoopback == 0) Note("off-loopback");
                        // Do not rewrite the session file on every poll.
                        if (before.Status != path.Status || before.OtherLoopback == 0 && path.OtherLoopback > 0 ||
                            now - published >= TimeSpan.FromSeconds(5))
                        {
                            try
                            {
                                _store.Save(_current);
                                published = now;
                            }
                            // Readers and AV software can briefly hold the old file open on Windows.
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                published = default;
                            }
                        }
                    }
                }
                await Task.Delay(i < 40 ? 250 : 1000, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            Note("sampling-stopped");
            // Sampling is best effort. A failure must not interrupt the client or its stop channel.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _control.Cancel();
        try { await Task.WhenAll(_server, _collector); }
        finally
        {
            _control.Dispose();
            if (_watchNetwork)
            {
                try { NetworkChange.NetworkAddressChanged -= OnNetworkChange; }
                catch (Exception) { }
            }
            try { _store.Remove(_current.Id); }
            finally { Archive(); }
        }
    }
}
