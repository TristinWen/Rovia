using Rovia.Core.Abstractions;
using Rovia.Core.Health;
using Rovia.Core.Models;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>Verifies the workload gate against simulated routes without contacting external services.</summary>
public sealed class TaskRouteAcceptanceTests
{
    private static readonly ProxyNode[] Routes = [new() { Id = "one" }, new() { Id = "two" }, new() { Id = "three" }];
    private static readonly TaskLaunch NoChild = new("auto", "must-never-start", [], TimeSpan.FromSeconds(5), false);

    [Fact]
    public async Task RetryBeforeLaunch_UsesVerifiedEndpointExactlyOnceAndPreservesExitCode()
    {
        DirectoryInfo output = Directory.CreateTempSubdirectory("rovia-task-accept-");
        try
        {
            string file = Path.Combine(output.FullName, "observed");
            TaskLaunch launch = OperatingSystem.IsWindows()
                ? new("auto", Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                    ["-NoProfile", "-NonInteractive", "-Command",
                     $"[IO.File]::AppendAllText('{file.Replace("'", "''")}', $env:http_proxy); exit 37"], TimeSpan.FromSeconds(10), false)
                : new("auto", "/bin/sh", ["-c", "printf '%s' \"$http_proxy\" >> \"$1\"; exit 37", "client", file],
                    TimeSpan.FromSeconds(10), false);
            Fixture fixture = new();
            Uri? accepted = null;
            int launches = 0;
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
            int exit = await fixture.Runner.RunAsync(launch, Routes, timeout.Token, timeout.Token, route =>
            {
                Assert.Equal(accepted!.Port, route.Port);
                launches++;
            }, (endpoint, token) =>
            {
                Assert.True(token.CanBeCanceled);
                Assert.True(fixture.Cleaned);
                Assert.Same(fixture.Probed, endpoint);
                Assert.Equal(1, fixture.StatusReads);
                if (fixture.Started.Count == 1)
                    return Task.FromResult(false);
                accepted = endpoint;
                return Task.FromResult(true);
            });
            Assert.Equal(37, exit);
            Assert.Equal(1, launches);
            Assert.Equal(new[] { "one", "two" }, fixture.Started);
            Assert.Equal(accepted!.GetLeftPart(UriPartial.Authority), File.ReadAllText(file));
            Assert.Equal(2, fixture.Disposed);
        }
        finally { output.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PostStartFailure_MarksExecutionBeforeCancellationOrReadinessFailure(bool cancelImmediately)
    {
        Fixture fixture = new();
        int starts = 0, publications = 0;
        TaskLaunch launch = OperatingSystem.IsWindows()
            ? new("auto", Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", "exit", "0"], TimeSpan.FromSeconds(5), false)
            : new("auto", "/bin/true", [], TimeSpan.FromSeconds(5), false);
        using CancellationTokenSource lifetime = new();
        Task<int> execution = fixture.Runner.RunAsync(launch, Routes, default, lifetime.Token,
            ready: _ =>
            {
                Assert.Equal(1, starts);
                publications++;
                throw new IOException("synthetic publication failure");
            },
            onLaunched: () =>
            {
                starts++;
                if (cancelImmediately)
                    lifetime.Cancel();
            });
        if (cancelImmediately)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        else
            await Assert.ThrowsAsync<IOException>(() => execution);
        Assert.Equal(1, starts);
        Assert.Equal(cancelImmediately ? 0 : 1, publications);
        Assert.Single(fixture.Started);
        Assert.Equal(1, fixture.Disposed);
    }

    [Fact]
    public async Task LaunchFailure_DoesNotMarkExecution()
    {
        Fixture fixture = new();
        bool launched = false;
        TaskLaunch missing = NoChild with { Executable = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")) };
        TaskRouteException error = await Assert.ThrowsAsync<TaskRouteException>(() => fixture.Runner.RunAsync(
            missing, Routes, default, default, onLaunched: () => launched = true));
        Assert.Equal("launch_failed", error.Code);
        Assert.False(launched);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejection_PersistsAcrossSubsequentEgressFailureAndNeverLaunches(bool failLastProbe)
    {
        Fixture fixture = new() { FailLastProbe = failLastProbe };
        int checks = 0;
        TaskRouteException error = await Assert.ThrowsAsync<TaskRouteException>(() => fixture.Runner.RunAsync(
            NoChild, Routes, default, default, _ => Assert.Fail("Unexpected child."),
            (_, _) => { checks++; return Task.FromResult(false); }));
        Assert.Equal("workload_rejected", error.Code);
        Assert.Equal(failLastProbe ? 2 : 3, checks);
        Assert.Equal(3, fixture.Disposed);
    }

    [Fact]
    public async Task CheckOnly_RequiresAcceptanceAndNeverPublishesChildReadiness()
    {
        Fixture fixture = new();
        TaskRouteException error = await Assert.ThrowsAsync<TaskRouteException>(() =>
            fixture.Runner.RunAsync(NoChild, Routes, default, default, checkOnly: true));
        Assert.Equal("invalid_arguments", error.Code);
        Assert.Empty(fixture.Started);

        int exit = await fixture.Runner.RunAsync(NoChild, Routes, default, default,
            _ => Assert.Fail("Unexpected child."), (_, _) => Task.FromResult(true), checkOnly: true);
        Assert.Equal(0, exit);
        Assert.Equal(2, fixture.StatusReads);
        Assert.Equal(1, fixture.Disposed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationDuringCheck_PreventsLaunchAndRetryEvenWhenCheckReturns(bool accepted)
    {
        Fixture fixture = new();
        using CancellationTokenSource startup = new();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Runner.RunAsync(
            NoChild, Routes, startup.Token, default, accept: (_, token) =>
            {
                startup.Cancel();
                Assert.True(token.IsCancellationRequested);
                return Task.FromResult(accepted);
            }));
        Assert.Single(fixture.Started);
        Assert.Equal(1, fixture.Disposed);
    }

    [Fact]
    public async Task WorkloadException_IsNotTreatedAsRetryableBackendFailure()
    {
        Fixture fixture = new();
        IOException failure = new("synthetic");
        IOException observed = await Assert.ThrowsAsync<IOException>(() => fixture.Runner.RunAsync(
            NoChild, Routes, default, default, accept: (_, _) => Task.FromException<bool>(failure)));
        Assert.Same(failure, observed);
        Assert.Single(fixture.Started);
        Assert.Equal(1, fixture.Disposed);
    }

    [Theory]
    [InlineData("stopped", false)]
    [InlineData("stopped", true)]
    [InlineData("pid", false)]
    [InlineData("ticks", false)]
    [InlineData("endpoint", false)]
    [InlineData("node", false)]
    [InlineData("backend", false)]
    public async Task ChangedBackendAfterAcceptance_InvalidatesRoute(string change, bool checkOnly)
    {
        Fixture fixture = new()
        {
            NextStatus = status => change switch
            {
                "stopped" => status with { IsRunning = false },
                "pid" => status with { ProcessId = 456 },
                "ticks" => status with { ProcessStartedUtcTicks = 9 },
                "endpoint" => status with { LocalEndpoint = new Uri("http://127.0.0.1:1/") },
                "node" => status with { NodeId = "different" },
                _ => status with { BackendName = "different" }
            }
        };
        TaskRouteException error = await Assert.ThrowsAsync<TaskRouteException>(() => fixture.Runner.RunAsync(
            NoChild, [Routes[0]], default, default, _ => Assert.Fail("Unexpected child."),
            (_, _) => Task.FromResult(true), checkOnly));
        Assert.Equal("backend_failed", error.Code);
        Assert.Equal(1, fixture.Disposed);
    }

    /// <summary>Records the order of cleanup, egress, status and transport disposal for each candidate.</summary>
    private sealed class Fixture : IEgressProbe
    {
        public readonly List<string> Started = [];
        public bool Cleaned;
        public Uri? Probed;
        public int StatusReads;
        public int Disposed;
        public bool FailLastProbe { get; init; }
        public Func<BackendStatus, BackendStatus>? NextStatus { get; init; }
        public TaskRouteRunner Runner => new(port => new Backend(this, port),
            new MultiTargetEgressVerifier(this, [new Uri("http://127.0.0.1/")], 1), () => Cleaned = true);

        public Task<EgressProbeResult> ProbeAsync(Uri proxyEndpoint, Uri target, CancellationToken cancellationToken = default)
        {
            Assert.True(Cleaned);
            Probed = proxyEndpoint;
            bool success = !FailLastProbe || Started.Count != Routes.Length;
            return Task.FromResult(new EgressProbeResult(success, target, TimeSpan.Zero, success ? 200 : 403,
                success ? EgressFailureKind.None : EgressFailureKind.Http, "synthetic"));
        }
    }

    /// <summary>Simulates a mixed listener reporting a SOCKS endpoint while the child uses HTTP.</summary>
    private sealed class Backend(Fixture fixture, int port) : IProxyBackend
    {
        public BackendCapabilities Capabilities => throw new NotSupportedException();
        public Task StartAsync(ProxyNode node, CancellationToken cancellationToken = default)
        {
            fixture.Started.Add(node.Id);
            fixture.Cleaned = false;
            fixture.Probed = null;
            fixture.StatusReads = 0;
            return Task.CompletedTask;
        }
        public Task<BackendStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            Assert.NotNull(fixture.Probed);
            BackendStatus status = new(true, 123, fixture.Started.Last(), new Uri($"socks5://127.0.0.1:{port}"),
                BackendName: "fixture") { ProcessStartedUtcTicks = 1 };
            return Task.FromResult(++fixture.StatusReads == 1 ? status : fixture.NextStatus?.Invoke(status) ?? status);
        }
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SwitchNodeAsync(ProxyNode node, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() { fixture.Disposed++; return ValueTask.CompletedTask; }
    }
}
