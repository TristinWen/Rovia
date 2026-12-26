using System.Diagnostics;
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

    public TaskSessionHost(TaskSessionStore store, string id, bool proxyDns, CancellationTokenSource lifetime,
        Func<TaskRoute, TaskPathSample?>? samplePath = null)
    {
        _samplePath = samplePath;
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
        if (_samplePath != null && route.Child != null)
            _collector = Task.Run(() => CollectAsync(route, _control.Token));
    }

    private async Task CollectAsync(TaskRoute route, CancellationToken token)
    {
        DateTimeOffset published = default;
        try
        {
            for (int i = 0; !token.IsCancellationRequested; i++)
            {
                var sample = _samplePath!(route);
                if (sample != null)
                {
                    lock (_gate)
                    {
                        DateTimeOffset now = DateTimeOffset.UtcNow;
                        var before = _current.Path ?? new TaskPathEvidence();
                        var path = before.Add(sample, now);
                        _current = _current with { Path = path };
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
            _store.Remove(_current.Id);
        }
    }
}
