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

    public TaskSessionHost(TaskSessionStore store, string id, bool proxyDns, CancellationTokenSource lifetime)
    {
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
    }

    public async ValueTask DisposeAsync()
    {
        _control.Cancel();
        try { await _server; }
        finally
        {
            _control.Dispose();
            _store.Remove(_current.Id);
        }
    }
}
