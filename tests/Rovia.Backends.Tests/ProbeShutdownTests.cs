namespace Rovia.Backends.Tests;

using SingBox;

public class ProbeShutdownTests
{
    private sealed class Slow : IAsyncDisposable
    {
        public readonly TaskCompletionSource Closed = new();
        public int Calls;
        public ValueTask DisposeAsync()
        {
            Calls++;
            return new(Closed.Task);
        }
    }

    [Fact]
    public async Task SlowCloseDoesNotBlockLaunchAndOutstandingDrainsAreBounded()
    {
        var shutdown = new ProbeShutdown(1, TimeSpan.Zero);
        Slow first = new(), second = new(), third = new();
        await shutdown.CloseAsync(first).WaitAsync(TimeSpan.FromSeconds(2));
        var queued = shutdown.CloseAsync(second);
        Assert.False(queued.IsCompleted);
        second.Closed.SetResult();
        await queued;
        first.Closed.SetResult();
        await shutdown.CloseAsync(third).WaitAsync(TimeSpan.FromSeconds(2));
        third.Closed.SetResult();
        Assert.All(new[] { first, second, third }, x => Assert.Equal(1, x.Calls));
    }

    [Fact]
    public async Task ImmediateErrorsReachTheCallerAndDelayedFailuresReleaseCapacity()
    {
        var shutdown = new ProbeShutdown(1, TimeSpan.Zero);
        Slow first = new(), second = new(), third = new();
        first.Closed.SetException(new IOException());
        await Assert.ThrowsAsync<IOException>(() => shutdown.CloseAsync(first));
        await shutdown.CloseAsync(second).WaitAsync(TimeSpan.FromSeconds(2));
        second.Closed.SetException(new IOException());
        await shutdown.CloseAsync(third).WaitAsync(TimeSpan.FromSeconds(2));
        third.Closed.SetResult();
    }
}
