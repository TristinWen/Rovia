using Rovia.Runtime.Monitoring;

namespace Rovia.Runtime.Tests;

/// <summary>Verifies that network events wake a single evaluation without accumulating stale work.</summary>
public sealed class RouteEvaluationSignalTests
{
    [Fact]
    public async Task Pulse_WakesWaiterBeforePeriodicDelay()
    {
        RouteEvaluationSignal signal = new();
        Task waiting                 = signal.WaitAsync(TimeSpan.FromSeconds(10));

        signal.Pulse();

        await waiting.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task BurstBeforeWait_IsConsumedByOneEvaluationEvenAtDeadline()
    {
        RouteEvaluationSignal signal = new();
        Parallel.For(0, 100, _ => signal.Pulse());

        await signal.WaitAsync(TimeSpan.Zero);

        using CancellationTokenSource cancellation = new();
        Task waiting = signal.WaitAsync(Timeout.InfiniteTimeSpan, cancellation.Token);
        Assert.False(waiting.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task TimeoutsAndCancellation_LeaveNextPulseAvailable()
    {
        RouteEvaluationSignal signal = new();
        for (int tick = 0; tick < 100; tick++)
            await signal.WaitAsync(TimeSpan.Zero);
        using CancellationTokenSource cancellation = new();
        Task cancelled = signal.WaitAsync(Timeout.InfiniteTimeSpan, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        Task waiting = signal.WaitAsync(Timeout.InfiniteTimeSpan);
        Assert.False(waiting.IsCompleted);
        signal.Pulse();
        await waiting.WaitAsync(TimeSpan.FromSeconds(1));
    }
}
