using Rovia.Backends.SingBox;

namespace Rovia.Backends.Tests;

/// <summary>Checks virtual interface startup without changing the machine's routes.</summary>
public class WindowsTunnelReadinessTests
{
    [Fact]
    public async Task RequiresConsecutiveReadyObservations()
    {
        int calls = 0;
        await WindowsTunnelReadiness.WaitAsync(() => ++calls != 2, () => false, default);
        Assert.Equal(5, calls);
    }

    [Fact]
    public async Task FailsClosedOnLossTimeoutOrCancellation()
    {
        await Assert.ThrowsAsync<IOException>(() => WindowsTunnelReadiness.WaitAsync(() => true, () => true, default));
        await Assert.ThrowsAsync<TimeoutException>(() => WindowsTunnelReadiness.WaitAsync(() => false, () => false, default, TimeSpan.Zero));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WindowsTunnelReadiness.WaitAsync(() => true, () => false, new(true)));
        if (OperatingSystem.IsWindows()) Assert.False(WindowsTunnelReadiness.IsReady(Guid.NewGuid().ToString("N")));
    }
}
