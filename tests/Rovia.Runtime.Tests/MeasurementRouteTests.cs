using Rovia.Runtime.Runtime;

namespace Rovia.Runtime.Tests;

/// <summary>Checks identity before accepting path observations.</summary>
public sealed class MeasurementRouteTests
{
    [Fact]
    public void RejectsSwitchesAndBackendRestartsEvenWithTheSamePid()
    {
        RuntimeState state = new() { IsRunning = true, BackendProcessId = 42, BackendStartedUtcTicks = 123 };
        Assert.True(state.SameMeasurementRoute(state with { UpdatedAt = DateTimeOffset.UtcNow }));
        Assert.False(state.SameMeasurementRoute(state with { Switching = true }));
        Assert.False(state.SameMeasurementRoute(state with { BackendStartedUtcTicks = 456 }));
        Assert.False(state.SameMeasurementRoute(null));
    }
}
