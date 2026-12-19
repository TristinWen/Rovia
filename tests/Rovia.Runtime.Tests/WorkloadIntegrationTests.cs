using Rovia.Core.Abstractions;
using Rovia.Core.Health;
using Rovia.Core.Models;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>Runs the whole workload decision and replay path with synthetic replies and a real, offline child.</summary>
public sealed class WorkloadIntegrationTests : IDisposable, IEgressProbe
{
    private static readonly ProxyNode[] Candidates = [new() { Id = "first" }, new() { Id = "second" }];
    private static readonly WorkloadPlan Plan = new(1, [new("chat", 200, 80), new("tools", 160)]);
    private static readonly ServiceTargets Targets = new()
    {
        Targets = { ["chat"] = new("https://chat.example.org/sse"), ["tools"] = new("https://tools.example.org/health") }
    };

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rovia-workload-integration-");
    private readonly List<TaskRoute> _launches = [];
    private string Output => Path.Combine(_root.FullName, "observed.txt");
    private string? _candidate;
    private Uri? _verified;
    private int _egressChecks;
    private int _serviceChecks;

    [Fact]
    public async Task SecondCandidateMeetsBothBudgets_ChildRunsOnceAndTighterReplayStaysOffline()
    {
        WorkloadGate gate = CreateGate(incomplete: false);
        Assert.Equal(0, await RunAsync(gate));
        Assert.Equal(new[] { "pass", "first-byte" }, gate.Trials[0].Checks.Select(row => row.Verdict));
        Assert.Equal(new[] { false, true }, gate.Trials.Select(trial => trial.Passed));
        TaskRoute launched = Assert.Single(_launches);
        Assert.Equal("second", launched.Backend);
        Assert.Equal(_verified!.Port, launched.Port);
        string expected = _verified.GetLeftPart(UriPartial.Authority);
        Assert.Equal(expected, File.ReadAllText(Output));

        WorkloadReceipt receipt = RecordAndReload(gate, "completed");
        WorkloadPlan tighter = new(1, [new("chat", 200, 30), new("tools", 160)]);
        WorkloadTrial[] replay = receipt.Replay(tighter, WorkloadGate.Identity(tighter, Targets));
        Assert.Equal(new[] { false, false }, replay.Select(trial => trial.Passed));
        Assert.Equal("stream-gap", replay[1].Checks[0].Verdict);
        Assert.True(receipt.Trials[1].Passed);
        Assert.Equal((2, 4, 1), (_egressChecks, _serviceChecks, _launches.Count));
        Assert.Equal(expected, File.ReadAllText(Output));
    }

    [Fact]
    public async Task ComplementaryIncompleteSamples_NeverCombineToAuthorizeAChild()
    {
        WorkloadGate gate = CreateGate(incomplete: true);
        TaskRouteException failure = await Assert.ThrowsAsync<TaskRouteException>(() => RunAsync(gate));
        Assert.Equal("workload_rejected", failure.Code);
        Assert.Equal(new[] { "insufficient", "pass" }, gate.Trials[0].Checks.Select(row => row.Verdict));
        Assert.Equal(new[] { "pass", "insufficient" }, gate.Trials[1].Checks.Select(row => row.Verdict));

        WorkloadReceipt receipt = RecordAndReload(gate, "rejected");
        WorkloadPlan relaxed = new(1, [new("chat", 30000, 5000), new("tools", 30000)]);
        WorkloadTrial[] replay = receipt.Replay(relaxed, WorkloadGate.Identity(relaxed, Targets));
        Assert.Equal(new[] { false, false }, replay.Select(trial => trial.Passed));
        Assert.Equal((2, 4, 0), (_egressChecks, _serviceChecks, _launches.Count));
        Assert.False(File.Exists(Output));
    }

    [Theory]
    [InlineData("first", "restart")]
    [InlineData("second", "restart")]
    [InlineData("first", "cancel")]
    [InlineData("second", "cancel")]
    [InlineData("first", "fault")]
    [InlineData("second", "fault")]
    public async Task UnconfirmedPassOrRejection_NeverEntersAReceipt(string candidate, string interruption)
    {
        using CancellationTokenSource startup = new();
        WorkloadGate gate = CreateGate(incomplete: false);
        int confirmations = 0;
        BackendStatus Interrupt(BackendStatus status)
        {
            confirmations++;
            Assert.Empty(gate.Trials);
            if (interruption == "fault")
                throw new IOException("synthetic control failure");
            if (interruption == "restart")
                return status with { ProcessStartedUtcTicks = 123 };
            startup.Cancel();
            return status;
        }
        TaskRouteRunner runner = new(port => new Backend(this, port, Interrupt),
            new MultiTargetEgressVerifier(this, [new Uri("https://egress.example.org/")], 1));
        Task<int> execution = runner.RunAsync(new("auto", "never", [], TimeSpan.FromSeconds(5), false),
            [new() { Id = candidate }], startup.Token, default, _launches.Add, checkOnly: true, workload: gate);
        if (interruption == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        else if (interruption == "fault")
            await Assert.ThrowsAsync<IOException>(() => execution);
        else
            Assert.Equal("backend_failed", (await Assert.ThrowsAsync<TaskRouteException>(() => execution)).Code);
        Assert.Equal(1, confirmations);
        Assert.Equal(2, _serviceChecks);
        Assert.Empty(_launches);
        Assert.Empty(gate.Trials);
        Assert.Empty(RecordAndReload(gate, "unavailable").Trials);
    }

    [Fact]
    public async Task BackendRestartOnSecondTrial_RetainsOnlyFirstVerifiedRejection()
    {
        WorkloadGate gate = CreateGate(incomplete: false);
        BackendStatus Confirm(BackendStatus status) =>
            status.NodeId == "first" ? status : status with { IsRunning = false };
        TaskRouteRunner runner = new(port => new Backend(this, port, Confirm),
            new MultiTargetEgressVerifier(this, [new Uri("https://egress.example.org/")], 1));
        TaskRouteException error = await Assert.ThrowsAsync<TaskRouteException>(() => runner.RunAsync(
            new("auto", "never", [], TimeSpan.FromSeconds(5), false), Candidates, default, default,
            _launches.Add, gate.AcceptAsync, checkOnly: true));
        Assert.Equal("workload_rejected", error.Code);
        Assert.Equal(4, _serviceChecks);
        Assert.Empty(_launches);
        Assert.False(Assert.Single(RecordAndReload(gate, "rejected").Trials).Passed);
    }

    private WorkloadReceipt RecordAndReload(WorkloadGate gate, string outcome)
    {
        WorkloadReceipt recorded = new WorkloadHistory(_root.FullName).Record(Plan, gate, outcome);
        WorkloadReceipt persisted = Assert.Single(new WorkloadHistory(_root.FullName).Read());
        Assert.Equal(recorded.Id, persisted.Id);
        Assert.Equal(outcome, persisted.Outcome);
        return persisted;
    }

    private WorkloadGate CreateGate(bool incomplete) => new(Plan, Targets, (endpoint, alias, stream, token) =>
    {
        token.ThrowIfCancellationRequested();
        Assert.Same(_verified, endpoint);
        Assert.Equal(alias == "chat", stream);
        Interlocked.Increment(ref _serviceChecks);
        bool first = _candidate == "first";
        if (incomplete && first == stream)
            return Task.FromResult(new ServiceDiagnosticResult(alias, stream, stream ? "single-read" : "no-content",
                200, 1, 5, stream ? 50 : null, null, 60, stream ? 1 : 0, stream ? 1 : 0, false));

        int latency = !incomplete && first && !stream ? 161 : 50;
        return Task.FromResult(new ServiceDiagnosticResult(alias, stream, "ok", 200, 1, 5, latency,
            stream ? 40 : null, latency + 40, 5, stream ? 2 : 1, true));
    });

    private async Task<int> RunAsync(WorkloadGate gate)
    {
        // Appending lets the test detect duplicate launches, even if a second child gets the same port.
        TaskLaunch child = OperatingSystem.IsWindows()
            ? new("auto", Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                ["-NoProfile", "-NonInteractive", "-Command", $"[IO.File]::AppendAllText('{Output.Replace("'", "''")}', $env:http_proxy)"],
                TimeSpan.FromSeconds(10), false)
            : new("auto", "/bin/sh", ["-c", "printf '%s' \"$http_proxy\" >> \"$1\"", "client", Output],
                TimeSpan.FromSeconds(10), false);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        TaskRouteRunner runner = new(port => new Backend(this, port),
            new MultiTargetEgressVerifier(this, [new Uri("https://egress.example.org/")], 1));
        return await runner.RunAsync(child, Candidates, timeout.Token, timeout.Token, _launches.Add, workload: gate);
    }

    Task<EgressProbeResult> IEgressProbe.ProbeAsync(Uri proxyEndpoint, Uri target, CancellationToken cancellationToken)
    {
        _verified = proxyEndpoint;
        _egressChecks++;
        return Task.FromResult(new EgressProbeResult(true, target, TimeSpan.FromMilliseconds(2), 204,
            EgressFailureKind.None, "fixture"));
    }

    public void Dispose() => _root.Delete(true);

    /// <summary>Identifies the active candidate while leaving all traffic simulated.</summary>
    private sealed class Backend(WorkloadIntegrationTests owner, int port,
        Func<BackendStatus, BackendStatus>? confirm = null) : IProxyBackend
    {
        private int _reads;
        public BackendCapabilities Capabilities => throw new NotSupportedException();
        public Task StartAsync(ProxyNode node, CancellationToken cancellationToken = default)
        {
            owner._candidate = node.Id;
            owner._verified = null;
            return Task.CompletedTask;
        }
        public Task<BackendStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            BackendStatus status = new(true, null, owner._candidate, new Uri($"socks5://127.0.0.1:{port}"),
                BackendName: owner._candidate);
            return Task.FromResult(++_reads == 2 && confirm is not null ? confirm(status) : status);
        }
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SwitchNodeAsync(ProxyNode node, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
