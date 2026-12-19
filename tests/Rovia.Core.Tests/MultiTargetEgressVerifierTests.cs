using Rovia.Core.Abstractions;
using Rovia.Core.Health;
using Rovia.Core.Models;

namespace Rovia.Core.Tests;

/// <summary>Validates provider-independent proxy activation checks.</summary>
public sealed class MultiTargetEgressVerifierTests
{
    [Fact]
    public async Task VerifyAsync_AcceptsAnyIndependentSuccess()
    {
        Uri blocked = new("https://blocked.example/");
        Uri allowed = new("https://allowed.example/");
        EgressVerificationResult result = await new MultiTargetEgressVerifier(new StubProbe(allowed), [blocked, allowed])
            .VerifyAsync(new("http://127.0.0.1:2080"));

        Assert.True(result.Success);
        Assert.Equal(allowed, result.FastestSuccess?.Target);
        Assert.Contains("1 of 2", result.Message);
    }

    [Fact]
    public async Task VerifyAsync_ReportsEveryFailureWhenNoneSucceed()
    {
        Uri first  = new("https://first.example/");
        Uri second = new("https://second.example/");
        EgressVerificationResult result = await new MultiTargetEgressVerifier(new StubProbe(null), [first, second])
            .VerifyAsync(new("http://127.0.0.1:2080"));

        Assert.False(result.Success);
        Assert.Contains("first.example=Connection", result.Message);
        Assert.Contains("second.example=Connection", result.Message);
    }

    [Fact]
    public async Task VerifyAsync_RetriesTransientStartupFailures()
    {
        Uri target = new("https://eventual.example/");
        DelayedSuccessProbe probe = new();

        EgressVerificationResult result = await new MultiTargetEgressVerifier(
            probe, [target], maximumAttempts: 2, retryDelay: TimeSpan.Zero).VerifyAsync(new("http://127.0.0.1:2080"));

        Assert.True(result.Success);
        Assert.Equal(2, probe.Calls);
    }

    [Fact]
    public async Task FullSweepBoundsConcurrencyAndKeepsTargetOrder()
    {
        var targets = Enumerable.Range(0, 8).Select(i => new Uri($"https://service.example/{i}")).ToArray();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        var probe = new DelegateProbe(async (target, token) =>
        {
            int running = Interlocked.Increment(ref active);
            Assert.InRange(running, 1, 3);
            if (running == 3) started.TrySetResult();
            await started.Task.WaitAsync(token);
            if (target == targets[0]) await release.Task.WaitAsync(token);
            else release.TrySetResult();
            Interlocked.Decrement(ref active);
            return Success(target);
        });
        var results = await new MultiTargetEgressVerifier(probe, targets)
            .VerifyAsync(new("http://127.0.0.1:2080"), timeout.Token);
        Assert.Equal(targets, results.Results.Select(r => r.Target));
        Assert.Equal(0, active);
    }

    [Fact]
    public async Task TaskCheckCancelsAndDrainsPeersBeforeReturningTheFirstSuccess()
    {
        Uri fast = new("https://fast.example/");
        TaskCompletionSource peersStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int peers = 0, drained = 0;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        var probe = new DelegateProbe(async (target, token) =>
        {
            if (target == fast)
            {
                await peersStarted.Task.WaitAsync(token);
                return Success(target);
            }
            if (Interlocked.Increment(ref peers) == 2) peersStarted.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally
            {
                await Task.Yield();
                Interlocked.Increment(ref drained);
            }
            throw new InvalidOperationException();
        });

        var result = await new MultiTargetEgressVerifier(probe,
            [new("https://slow.example/"), new("https://slower.example/"), fast])
            .VerifyFirstSuccessAsync(new("http://127.0.0.1:2080"), timeout.Token);
        Assert.Equal(fast, Assert.Single(result.Results).Target);
        Assert.Equal(2, drained);
        Assert.False(timeout.IsCancellationRequested);
    }

    [Fact]
    public async Task TaskCheckRetriesAnEntireTransientFailureAndHonorsCallerCancellation()
    {
        int calls = 0;
        var probe = new DelegateProbe((target, _) =>
        {
            int attempt = Interlocked.Increment(ref calls);
            return Task.FromResult(attempt <= 3
                ? new EgressProbeResult(false, target, TimeSpan.Zero, null, EgressFailureKind.Timeout, "timeout")
                : Success(target));
        });
        var verifier = new MultiTargetEgressVerifier(probe, retryDelay: TimeSpan.Zero);
        var result = await verifier.VerifyFirstSuccessAsync(new("http://127.0.0.1:2080"));
        Assert.True(result.Success);
        Assert.InRange(calls, 4, 6);
        using CancellationTokenSource cancel = new();
        var cancelling = new DelegateProbe((target, _) =>
        {
            cancel.Cancel();
            return Task.FromResult(Success(target));
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new MultiTargetEgressVerifier(cancelling).VerifyFirstSuccessAsync(new("http://127.0.0.1:2080"), cancel.Token));
    }

    private static EgressProbeResult Success(Uri target) =>
        new(true, target, TimeSpan.FromMilliseconds(1), 204, EgressFailureKind.None, "ok");

    private sealed class DelegateProbe(Func<Uri, CancellationToken, Task<EgressProbeResult>> probe) : IEgressProbe
    {
        public Task<EgressProbeResult> ProbeAsync(Uri proxyEndpoint, Uri target, CancellationToken cancellationToken = default) =>
            probe(target, cancellationToken);
    }

    private sealed class StubProbe(Uri? success) : IEgressProbe
    {
        public Task<EgressProbeResult> ProbeAsync(Uri proxyEndpoint, Uri target, CancellationToken cancellationToken = default) =>
            Task.FromResult(new EgressProbeResult(target == success, target, TimeSpan.FromMilliseconds(target == success ? 5 : 10),
                target == success ? 204 : null, target == success ? EgressFailureKind.None : EgressFailureKind.Connection, "test"));
    }

    private sealed class DelayedSuccessProbe : IEgressProbe
    {
        public int Calls { get; private set; }

        public Task<EgressProbeResult> ProbeAsync(Uri proxyEndpoint, Uri target, CancellationToken cancellationToken = default)
        {
            Calls++;
            bool success = Calls > 1;
            return Task.FromResult(new EgressProbeResult(success, target, TimeSpan.FromMilliseconds(5), success ? 204 : null,
                success ? EgressFailureKind.None : EgressFailureKind.Connection, "test"));
        }
    }
}
