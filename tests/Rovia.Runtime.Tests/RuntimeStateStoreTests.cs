using Rovia.Runtime.Runtime;

namespace Rovia.Runtime.Tests;

/// <summary>Validates cross-process runtime state persistence.</summary>
public sealed class RuntimeStateStoreTests
{
    [Fact]
    public void SharedRouteRequiresALiveBackendWithThePublishedCreationTime()
    {
        using var backend = System.Diagnostics.Process.GetCurrentProcess();
        long ticks = backend.StartTime.ToUniversalTime().Ticks;
        var state = new RuntimeState
        {
            IsRunning = true, ProcessId = backend.Id + 1,
            BackendProcessId = backend.Id, BackendStartedUtcTicks = ticks
        };
        Assert.True(RuntimeStateStore.HasLiveBackend(state));
        Assert.False(RuntimeStateStore.HasLiveBackend(state with { BackendStartedUtcTicks = ticks - 1 }));
        Assert.False(RuntimeStateStore.HasLiveBackend(state with { BackendStartedUtcTicks = null }));
        Assert.False(RuntimeStateStore.HasLiveBackend(state with { BackendProcessId = null }));
        Assert.False(RuntimeStateStore.HasLiveBackend(state with { BackendProcessId = int.MaxValue }));
        Assert.False(RuntimeStateStore.HasLiveBackend(state with { ProcessId = backend.Id }));
        Assert.False(RuntimeStateStore.HasLiveBackend(state with { IsRunning = false }));
    }

    [Fact]
    public void ReadDistinguishesARecycledHostPidFromALiveHost()
    {
        DirectoryInfo dir = Directory.CreateTempSubdirectory("rovia-pid-");
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        try
        {
            long ticks = process.StartTime.ToUniversalTime().Ticks;
            RuntimeStateStore store = new(Path.Combine(dir.FullName, "state.json"));
            var state = new RuntimeState
            {
                IsRunning = true, ProcessId = process.Id, HostStartedUtcTicks = ticks,
                BackendProcessId = 123, BackendStartedUtcTicks = ticks + 500, StartedAt = DateTimeOffset.UtcNow
            };
            store.Write(state);
            Assert.True(store.Read()!.IsRunning);
            var replaced = state with { HostStartedUtcTicks = ticks - 1 };
            Assert.False(state.SameMeasurementRoute(replaced));
            store.Write(replaced);
            var stale = store.Read()!;
            Assert.False(stale.IsRunning);
            Assert.Equal(state.BackendProcessId, stale.BackendProcessId);
            Assert.Equal(state.BackendStartedUtcTicks, stale.BackendStartedUtcTicks);
            store.Write(state with { HostStartedUtcTicks = null });
            Assert.True(store.Read()!.IsRunning); // Earlier snapshots contain only the host PID.
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Read_MarksMissingProcessAsStopped()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"rovia-runtime-{Guid.NewGuid():N}");
        string path      = Path.Combine(directory, "state.json");
        try
        {
            RuntimeStateStore store = new(path);
            store.Write(new RuntimeState { IsRunning = true, ProcessId = int.MaxValue, StartedAt = DateTimeOffset.UtcNow });

            RuntimeState? state = store.Read();

            Assert.False(state?.IsRunning);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void Read_PreservesCleanStopMessage()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"rovia-runtime-{Guid.NewGuid():N}");
        string path      = Path.Combine(directory, "state.json");
        try
        {
            RuntimeStateStore store = new(path);
            store.Write(new RuntimeState { IsRunning = false, ProcessId = int.MaxValue, LastMessage = "Disconnected cleanly." });

            RuntimeState? state = store.Read();

            Assert.Equal("Disconnected cleanly.", state?.LastMessage);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

}
