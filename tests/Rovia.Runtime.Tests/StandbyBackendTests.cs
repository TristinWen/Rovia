using System.Net;
using System.Net.Sockets;
using Rovia.Core.Abstractions;
using Rovia.Core.Models;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>Verify both backend identities, recovery timing and fail-closed behavior without external nodes.</summary>
public sealed class StandbyBackendTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly List<Fake> _cores = [];
        public readonly ProxyNode Primary = new() { Id = "one" };
        public readonly ProxyNode Backup = new() { Id = "two" };
        public Fake First => _cores[0];
        public Fake Second => _cores[1];
        public StandbyBackend Backend { get; }
        public readonly List<string> Events = [];
        public int Cleanups;
        public int Verifications;
        public bool PinError;
        public long Ticks;
        public Func<int, CancellationToken, Task<bool>> Check = (_, _) => Task.FromResult(true);

        public Fixture(int intervalMs = 0, Func<bool, CancellationToken, Task<bool>>? heartbeat = null,
            Func<Uri, CancellationToken, Task<bool>>? workload = null)
        {
            Backend = new StandbyBackend(0, Create, Backup, (uri, token) =>
            {
                Assert.Equal("http", uri.Scheme);
                Assert.Equal("127.0.0.1", uri.Host);
                Verifications++;
                return Check(uri.Port, token);
            }, () => Cleanups++, Events.Add)
            {
                CheckWorkload = workload,
                FastFailover = heartbeat != null,
                Reachability = heartbeat,
                TickCount = () => Ticks,
                ProbeInterval = TimeSpan.FromMilliseconds(intervalMs)
            };
        }

        private IProxyBackend Create(int port)
        {
            Assert.Equal(_cores.Count, Cleanups);
            var fake = new Fake(port, _cores.Count == 1 && PinError);
            _cores.Add(fake);
            return fake;
        }

        public async ValueTask DisposeAsync() => await Backend.DisposeAsync();
    }

    private sealed class Fake(int port, bool fail) : IProxyBackend
    {
        public int Port => port;
        public bool Disposed;
        public BackendStatus Status = new(false, null, null, null);
        public BackendCapabilities Capabilities => new(false, false, false, false, new HashSet<ProxyProtocol>());

        public Task StartAsync(ProxyNode node, CancellationToken cancellationToken = default)
        {
            if (fail) throw new InvalidOperationException("Unexpected certificate");
            Status = new(true, port, node.Id, new Uri($"socks5://127.0.0.1:{port}"), BackendName: "fake")
                { ProcessStartedUtcTicks = 1234 };
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            Status = Status with { IsRunning = false };
            return Task.CompletedTask;
        }

        public Task SwitchNodeAsync(ProxyNode node, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<BackendStatus> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(Status);
        public async ValueTask DisposeAsync()
        {
            Assert.False(Disposed);
            Disposed = true;
            await StopAsync();
        }
    }

    [Fact]
    public async Task ReserveBeforeConnectingAndRejectEarlyTraffic()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var pending = new DrainingRelay(0, 128, 0, null, reserveOnly: true);
        using var contender = new TcpListener(IPAddress.Loopback, pending.Port) { ExclusiveAddressUse = true };
        Assert.Throws<SocketException>(() => contender.Start());
        using var early = new TcpClient();
        await early.ConnectAsync(IPAddress.Loopback, pending.Port, timeout.Token);
        Assert.Equal(0, await early.GetStream().ReadAsync(new byte[1], timeout.Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BadPinOrFailedVerificationStopsBothCoresBeforeLaunch(bool pinError)
    {
        await using var f = new Fixture { PinError = pinError, Check = (_, _) => Task.FromResult(false) };
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Backend.StartAsync(f.Primary));
        Assert.False((await f.Backend.GetStatusAsync()).IsRunning);
        Assert.Equal(2, f.Cleanups);
        Assert.True(f.First.Disposed && f.Second.Disposed);
        Assert.Equal(new[] { "standby-unavailable" }, f.Events);
    }

    [Fact]
    public async Task ChangedBackupIdentityAfterCheckRejectsStartup()
    {
        await using var f = new Fixture();
        f.Check = (_, _) =>
        {
            f.Second.Status = f.Second.Status with { ProcessStartedUtcTicks = 4321 };
            return Task.FromResult(true);
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Backend.StartAsync(f.Primary));
        Assert.True(f.First.Disposed && f.Second.Disposed);
    }

    [Fact]
    public async Task DeadPrimaryNeverPromotesBeforeLaunch()
    {
        await using var f = new Fixture();
        await f.Backend.StartAsync(f.Primary);
        await f.First.StopAsync();
        Assert.False((await f.Backend.GetStatusAsync()).IsRunning);
        Assert.DoesNotContain("standby-promoted", f.Events);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CutoverRechecksEgressAndWorkloadTogetherAndRequiresBoth(bool egressOk, bool serviceOk)
    {
        var egress = new TaskCompletionSource<bool>();
        int services = 0;
        await using var f = new Fixture(30_000, (_, _) => Task.FromResult(false), (_, _) =>
        {
            if (++services == 1) return Task.FromResult(true);
            egress.SetResult(egressOk);
            return Task.FromResult(serviceOk);
        });
        await f.Backend.StartAsync(f.Primary);
        f.Backend.Arm();
        f.Check = (_, _) => egress.Task;
        f.Ticks = 2_000;
        var status = await f.Backend.GetStatusAsync();
        Assert.Equal(2, services);
        Assert.Equal(egressOk && serviceOk ? f.Backup.Id : f.Primary.Id, status.NodeId);
    }

    [Fact]
    public async Task FailedStartupEgressNeverProbesWorkloadTargets()
    {
        int calls = 0;
        await using var f = new Fixture(workload: (_, _) => { calls++; return Task.FromResult(true); });
        f.Check = (_, _) => Task.FromResult(false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Backend.StartAsync(f.Primary));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task FastLossConfirmsThenUsesOneFreshAcceptanceBeforeOrdinaryPoll()
    {
        List<bool> phases = [];
        await using var f = new Fixture(30_000, (confirm, _) =>
        {
            phases.Add(confirm);
            return Task.FromResult(false);
        });
        await f.Backend.StartAsync(f.Primary);
        var original = await f.Backend.GetStatusAsync();
        f.Backend.Arm();
        f.Ticks = 2_000;
        var next = await f.Backend.GetStatusAsync();
        Assert.Equal(f.Backup.Id, next.NodeId);
        Assert.Equal(original.LocalEndpoint, next.LocalEndpoint);
        Assert.Equal(new[] { false, true }, phases);
        Assert.Equal(2, f.Verifications);
        f.Ticks += 5_000;
        Assert.Equal(f.Backup.Id, (await f.Backend.GetStatusAsync()).NodeId);
        Assert.Equal(2, phases.Count);
        Assert.Single(f.Events, code => code == "standby-promoted");
    }

    [Fact]
    public async Task FailedFastAcceptanceDoesNotDisruptHealthyPrimary()
    {
        await using var f = new Fixture(30_000, (_, _) => Task.FromResult(false));
        await f.Backend.StartAsync(f.Primary);
        f.Backend.Arm();
        f.Check = (_, _) => Task.FromResult(false);
        f.Ticks = 2_000;
        Assert.Equal(f.Primary.Id, (await f.Backend.GetStatusAsync()).NodeId);
        Assert.DoesNotContain("standby-promoted", f.Events);
    }

    [Fact]
    public async Task ArmedPromotionRechecksIdentityPreservesPortAndDoesNotCycle()
    {
        await using var f = new Fixture();
        await f.Backend.StartAsync(f.Primary);
        var before = await f.Backend.GetStatusAsync();
        Assert.True(before.IsRunning);
        Assert.NotEqual(f.First.Port, before.LocalEndpoint!.Port);
        f.Backend.Arm();
        await f.First.StopAsync();
        var after = await f.Backend.GetStatusAsync();
        Assert.True(after.IsRunning);
        Assert.Equal(f.Backup.Id, after.NodeId);
        Assert.Equal(before.LocalEndpoint, after.LocalEndpoint);
        Assert.Equal(2, f.Verifications);
        Assert.Equal(new[] { "standby-ready", "primary-unhealthy", "standby-promoted" }, f.Events);
        await f.Second.StopAsync();
        Assert.False((await f.Backend.GetStatusAsync()).IsRunning);
        Assert.Equal("standby-lost", f.Events[^1]);
        await f.Backend.StopAsync();
        Assert.True(f.First.Disposed && f.Second.Disposed);
    }

    [Fact]
    public async Task OnlyConsecutiveFailuresPromoteAndExistingCoreIsKeptForDrain()
    {
        await using var f = new Fixture();
        await f.Backend.StartAsync(f.Primary);
        f.Backend.Arm();
        Queue<bool> results = new([false, true, false, false]);
        f.Check = (port, _) => Task.FromResult(port == f.Second.Port || results.Dequeue());
        for (int i = 0; i < 3; i++)
            Assert.Equal(f.Primary.Id, (await f.Backend.GetStatusAsync()).NodeId);
        Assert.Equal(f.Backup.Id, (await f.Backend.GetStatusAsync()).NodeId);
        Assert.False(f.First.Disposed);
        Assert.Equal(6, f.Verifications);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstMissGetsOnePromptRecheckAndHealthyCadenceResumes(bool recovered)
    {
        await using var f = new Fixture(30_000);
        await f.Backend.StartAsync(f.Primary);
        f.Backend.Arm();
        f.Check = (_, _) => Task.FromResult(false);
        for (int i = 0; i < 120; i++)
        {
            f.Ticks += 250;
            Assert.Equal(f.Primary.Id, (await f.Backend.GetStatusAsync()).NodeId);
        }
        Assert.Equal(2, f.Verifications);
        f.Check = (port, _) => Task.FromResult(recovered || port == f.Second.Port);
        f.Ticks += 1_999;
        Assert.Equal(f.Primary.Id, (await f.Backend.GetStatusAsync()).NodeId);
        Assert.Equal(2, f.Verifications);
        f.Ticks++;
        var active = recovered ? f.Primary.Id : f.Backup.Id;
        Assert.Equal(active, (await f.Backend.GetStatusAsync()).NodeId);
        int checks = recovered ? 3 : 4;
        Assert.Equal(checks, f.Verifications);
        for (int i = 0; i < 119; i++)
        {
            f.Ticks += 250;
            Assert.Equal(active, (await f.Backend.GetStatusAsync()).NodeId);
        }
        Assert.Equal(checks, f.Verifications);
        f.Ticks += 250;
        Assert.Equal(active, (await f.Backend.GetStatusAsync()).NodeId);
        Assert.Equal(checks + 1, f.Verifications);
    }

    [Fact]
    public async Task MissBeforeLongPollingGapDoesNotCombineWithTemporaryOutageAfterward()
    {
        await using var f = new Fixture(30_000);
        await f.Backend.StartAsync(f.Primary);
        f.Backend.Arm();
        f.Check = (_, _) => Task.FromResult(false);
        for (int i = 0; i < 120; i++)
        {
            f.Ticks += 250;
            Assert.Equal(f.Primary.Id, (await f.Backend.GetStatusAsync()).NodeId);
        }
        Assert.Equal(2, f.Verifications);

        f.Ticks += 600_000;
        Assert.Equal(f.Primary.Id, (await f.Backend.GetStatusAsync()).NodeId);
        Assert.Equal(3, f.Verifications);
        f.Check = (_, _) => Task.FromResult(true);
        for (int i = 0; i < 120; i++)
        {
            f.Ticks += 250;
            Assert.Equal(f.Primary.Id, (await f.Backend.GetStatusAsync()).NodeId);
        }
        Assert.Equal(4, f.Verifications);
        Assert.Equal(new[] { "standby-ready" }, f.Events);
    }

    [Fact]
    public async Task StallInsideConfirmationDropsBothMissesAndRechecksImmediately()
    {
        await using var f = new Fixture(2_000);
        await f.Backend.StartAsync(f.Primary);
        f.Backend.Arm();
        f.Check = (_, _) => Task.FromResult(false);
        f.Ticks += 2_000;
        Assert.Equal(f.Primary.Id, (await f.Backend.GetStatusAsync()).NodeId);

        // The process stalls after entering the poll but before the check returns.
        f.Check = (port, _) =>
        {
            if (port == f.First.Port) f.Ticks += 15_000;
            return Task.FromResult(true);
        };
        f.Ticks += 2_000;
        Assert.Equal(f.Primary.Id, (await f.Backend.GetStatusAsync()).NodeId);
        Assert.Equal(3, f.Verifications);

        // Only two fresh failures can promote. The next poll must not wait for a probe interval.
        f.Check = (port, _) => Task.FromResult(port == f.Second.Port);
        Assert.Equal(f.Primary.Id, (await f.Backend.GetStatusAsync()).NodeId);
        Assert.Equal(4, f.Verifications);
        f.Ticks += 2_000;
        Assert.Equal(f.Backup.Id, (await f.Backend.GetStatusAsync()).NodeId);
        Assert.Equal(6, f.Verifications);
    }

    [Fact]
    public async Task LongPollingGapCancelsPendingHealthProbeAndStartsFreshCheck()
    {
        await using var f = new Fixture();
        await f.Backend.StartAsync(f.Primary);
        f.Backend.Arm();
        CancellationToken pending = default;
        f.Check = async (_, token) =>
        {
            pending = token;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return false;
        };
        Assert.True((await f.Backend.GetStatusAsync()).IsRunning);
        f.Check = (port, _) => Task.FromResult(port == f.Second.Port);
        f.Ticks += 600_000;
        Assert.Equal(f.Primary.Id, (await f.Backend.GetStatusAsync()).NodeId);
        Assert.True(pending.IsCancellationRequested);
        Assert.Equal(3, f.Verifications);
        Assert.Equal(f.Backup.Id, (await f.Backend.GetStatusAsync()).NodeId);
    }

    [Fact]
    public async Task LongPollingGapNeverExcusesLostBackendIdentity()
    {
        await using var f = new Fixture(30_000);
        await f.Backend.StartAsync(f.Primary);
        f.Backend.Arm();
        f.Ticks += 600_000;
        f.First.Status = f.First.Status with { ProcessStartedUtcTicks = 4321 };
        Assert.Equal(f.Backup.Id, (await f.Backend.GetStatusAsync()).NodeId);
        f.Ticks += 600_000;
        await f.Second.StopAsync();
        Assert.False((await f.Backend.GetStatusAsync()).IsRunning);
        Assert.Equal("standby-lost", f.Events[^1]);
    }

    [Fact]
    public async Task StaleVerificationResultCannotPromoteAfterSuspendedTimer()
    {
        await using var f = new Fixture();
        await f.Backend.StartAsync(f.Primary);
        f.Backend.Arm();
        await f.First.StopAsync();
        f.Check = (_, _) =>
        {
            // Simulate the process resuming with a response queued ahead of the timeout callback.
            f.Ticks += 600_000;
            return Task.FromResult(true);
        };
        Assert.False((await f.Backend.GetStatusAsync()).IsRunning);
        Assert.DoesNotContain("standby-promoted", f.Events);
        Assert.Equal("standby-unavailable", f.Events[^1]);
    }

    [Fact]
    public async Task FailingReverificationCannotSwitch()
    {
        await using var f = new Fixture();
        await f.Backend.StartAsync(f.Primary);
        f.Backend.Arm();
        await f.First.StopAsync();
        f.Check = (_, _) => Task.FromResult(false);
        Assert.False((await f.Backend.GetStatusAsync()).IsRunning);
        Assert.DoesNotContain("standby-promoted", f.Events);
        Assert.Contains("standby-unavailable", f.Events);
    }

    [Fact]
    public async Task PendingPeriodicCheckCannotDelayStop()
    {
        await using var f = new Fixture();
        await f.Backend.StartAsync(f.Primary);
        f.Backend.Arm();
        f.Check = async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); return false; };
        Assert.True((await f.Backend.GetStatusAsync().WaitAsync(TimeSpan.FromSeconds(2))).IsRunning);
        await f.Backend.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(f.First.Disposed && f.Second.Disposed);
    }
}
