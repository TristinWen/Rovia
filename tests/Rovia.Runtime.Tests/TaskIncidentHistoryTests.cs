using System.Diagnostics;
using System.Text.Json;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>Archive only launched tasks with constrained, redacted data and distinct process outcomes.</summary>
public sealed class TaskIncidentHistoryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rovia-incidents-");
    private const string Secret = "opaque-private-argument";

    [Theory]
    [InlineData("exit-zero")]
    [InlineData("exit-error")]
    [InlineData("route-lost")]
    [InlineData("cancelled")]
    [InlineData("interrupted")]
    public async Task TerminalEventsAndRedaction(string outcome)
    {
        var store = new TaskSessionStore(_root.FullName);
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(store.SessionDirectory(id));
        using var lifetime = new CancellationTokenSource();
        using var process = Process.GetCurrentProcess();
        var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var host = new TaskSessionHost(store, id, false, lifetime,
            _ => { sampled.TrySetResult(); return new(true, false, false, 3, 2048, 700); }, recordHistory: true))
        {
            host.Ready(new(Secret, 45152, DateTimeOffset.UtcNow, 1, Child: TaskProcess.Capture(process)));
            await sampled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            switch (outcome)
            {
                case "exit-zero": Assert.Equal(0, await host.ObserveExitAsync(Task.FromResult(0))); break;
                case "exit-error": host.Finish(1); break;
                case "route-lost":
                    await Assert.ThrowsAsync<TaskRouteException>(() => host.ObserveExitAsync(
                        Task.FromException<int>(new TaskRouteException("route_changed"))));
                    break;
                case "cancelled": lifetime.Cancel(); break;
            }
        }
        var row = Assert.Single(new TaskIncidentHistory(_root.FullName).Read());
        Assert.Equal(id, row.SessionId);
        Assert.Equal(outcome, row.Outcome);
        Assert.Equal(outcome, row.Events[^1].Code);
        Assert.Equal("partial", row.Path.Status);
        Assert.Contains(row.Events, e => e.Code == "expected-peer");
        string report = File.ReadAllText(Path.Combine(_root.FullName, "task-incidents.json"));
        Assert.DoesNotContain(Secret, report);
        Assert.DoesNotContain("port", report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("processId", report);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task StopWhileAwaitingChildExitCannotBecomeANormalExit(int exitCode)
    {
        var store = new TaskSessionStore(_root.FullName);
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(store.SessionDirectory(id));
        using var lifetime = new CancellationTokenSource();
        using var process = Process.GetCurrentProcess();
        await using (var host = new TaskSessionHost(store, id, false, lifetime, recordHistory: true))
        {
            host.Ready(new("test", 45152, DateTimeOffset.UtcNow, 1, Child: TaskProcess.Capture(process)));
            var exit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var observed = host.ObserveExitAsync(exit.Task);
            lifetime.Cancel();
            exit.SetResult(exitCode);
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => observed);
            Assert.Equal(lifetime.Token, cancelled.CancellationToken);
        }
        var row = Assert.Single(new TaskIncidentHistory(_root.FullName).Read());
        Assert.Equal("cancelled", row.Outcome);
        Assert.Equal("cancelled", row.Events[^1].Code);
        Assert.Null(store.Find(id));
    }

    [Theory]
    [InlineData("cleanup_failed")]
    [InlineData("interrupted")]
    public async Task StopDoesNotMaskRunnerFailure(string code)
    {
        var store = new TaskSessionStore(_root.FullName);
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(store.SessionDirectory(id));
        using var lifetime = new CancellationTokenSource();
        await using var host = new TaskSessionHost(store, id, false, lifetime);
        var failure = new TaskRouteException(code);
        lifetime.Cancel();
        var error = await Assert.ThrowsAsync<TaskRouteException>(() =>
            host.ObserveExitAsync(Task.FromException<int>(failure)));
        Assert.Same(failure, error);
    }

    [Fact]
    public async Task LongToolRunsRetainStandbyMilestonesAndLatestFailures()
    {
        var store = new TaskSessionStore(_root.FullName);
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(store.SessionDirectory(id));
        using var lifetime = new CancellationTokenSource();
        await using (var host = new TaskSessionHost(store, id, false, lifetime, recordHistory: true))
        {
            host.StandbyEvent("standby-ready");
            host.Ready(new(Secret, 45152, DateTimeOffset.UtcNow, 1));
            host.AgentEvent("turn-started");
            host.AgentEvent("client-error");
            host.AgentEvent("tool-failed");
            host.StandbyEvent("primary-unhealthy");
            host.StandbyEvent("standby-promoted");
            host.AgentEvent("client-error");
            host.AgentEvent(Secret);
            host.StandbyEvent(Secret);
            for (int i = 0; i < 500; i++)
            {
                host.AgentEvent("tool-started");
                host.AgentEvent("tool-completed");
            }
            host.AgentEvent("turn-completed");
            host.Finish(0);
        }
        var row = Assert.Single(new TaskIncidentHistory(_root.FullName).Read());
        Assert.Equal(48, row.Events.Length);
        var milestones = row.Events.Select(e => e.Code)
            .Where(code => code is not ("tool-started" or "tool-completed" or "network-changed"));
        Assert.Equal(new[] { "route-ready", "standby-ready", "child-started", "turn-started", "tool-failed",
            "primary-unhealthy", "standby-promoted", "client-error", "turn-completed", "exit-zero" }, milestones);
        Assert.Contains(row.Events, e => e.Code == "tool-completed");
        Assert.DoesNotContain(Secret, File.ReadAllText(Path.Combine(_root.FullName, "task-incidents.json")));
    }

    [Fact]
    public async Task MissingSamplesRecordOneGapAndRecoverWithoutInventingPeers()
    {
        var store = new TaskSessionStore(_root.FullName);
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(store.SessionDirectory(id));
        using var lifetime = new CancellationTokenSource();
        using var process = Process.GetCurrentProcess();
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Stopwatch();
        TaskPathSample? Sample(TaskRoute route)
        {
            if (!window.IsRunning)
            {
                window.Start();
                return new(true, false, false, 0, 1024, 50);
            }
            if (window.Elapsed < TimeSpan.FromSeconds(6) || recovered.Task.IsCompleted) return null;
            recovered.SetResult();
            return new(false, true, false, 0, 512, 75);
        }

        await using (var host = new TaskSessionHost(store, id, false, lifetime, Sample, recordHistory: true))
        {
            host.Ready(new("test", 45152, DateTimeOffset.UtcNow, 1, Child: TaskProcess.Capture(process)));
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            host.Finish(0);
        }
        var row = Assert.Single(new TaskIncidentHistory(_root.FullName).Read());
        Assert.Single(row.Events, e => e.Code == "sampling-gap");
        Assert.Equal(2, row.Path.Samples);
        Assert.Equal(1, row.Path.Expected);
        Assert.Equal(1, row.Path.OtherLoopback);
        Assert.Equal(0, row.Path.OffLoopback);
        Assert.Equal("exit-zero", row.Outcome);
    }

    [Fact]
    public async Task DoesNotStoreOptedOutOrUnlaunchedSessions()
    {
        var store = new TaskSessionStore(_root.FullName);
        using var lifetime = new CancellationTokenSource();
        foreach (var record in new[] { true, false })
        {
            var id = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(store.SessionDirectory(id));
            await using var host = new TaskSessionHost(store, id, false, lifetime, recordHistory: record);
            if (!record) host.Ready(new(Secret, 2080, DateTimeOffset.UtcNow, 0));
        }
        Assert.Empty(Directory.GetFiles(_root.FullName));
    }

    [Fact]
    public void RetentionAndUntrustedInput()
    {
        var now = DateTimeOffset.UtcNow;
        var store = new TaskIncidentHistory(_root.FullName);
        TaskIncident item = new(Guid.NewGuid().ToString("N"), now, now, "task", "interrupted", new(),
            [new(now, "route-ready"), new(now, "interrupted")]);
        for (int i = 0; i <= TaskIncidentHistory.Limit; i++)
            store.Record(item with { SessionId = Guid.NewGuid().ToString("N") });
        Assert.Equal(TaskIncidentHistory.Limit, store.Read().Length);
        Assert.Throws<InvalidDataException>(() => store.Record(item with { Mode = Secret }));
        File.WriteAllText(Path.Combine(_root.FullName, "task-incidents.json"),
            JsonSerializer.Serialize(new[] { item with { Events = [new(now, "route-ready"), new(now, Secret), new(now, "interrupted")] } },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Throws<InvalidDataException>(() => store.Read());
        store.Clear();
        Assert.Empty(store.Read());
    }

    public void Dispose() => _root.Delete(true);
}
