using System.IO.Pipes;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Runtime;

namespace Rovia.Runtime.Tests;

/// <summary>Validates named-pipe runtime commands.</summary>
public sealed class RuntimeControlTests
{
    [Fact]
    public async Task SendAsync_ReturnsStatusAndRequestsDisconnect()
    {
        string pipeName = $"rovia-tests-{Guid.NewGuid():N}";
        bool stopped    = false;
        using CancellationTokenSource cancellation = new();
        RuntimeControlServer server = new(pipeName, () => new RuntimeState { IsRunning = true, ProcessId = Environment.ProcessId },
            () => stopped = true, liveLogProvider: sequence => [new(sequence + 1, DateTimeOffset.UtcNow, "INFO", "live")]);
        Task serverTask = server.RunAsync(cancellation.Token);
        RuntimeControlClient client = new(pipeName);

        RuntimeState status = await client.SendAsync("status");
        IReadOnlyList<RuntimeLiveLogEntry> logs = await client.ReadLiveLogsAsync(4);
        RuntimeState disconnect = await client.SendAsync("disconnect");
        cancellation.Cancel();
        await serverTask;

        Assert.True(status.IsRunning);
        Assert.True(disconnect.IsRunning);
        Assert.True(stopped);
        Assert.Equal(5, logs.Single().Sequence);
    }

    [Fact]
    public async Task Disconnect_CancelsInFlightMeasurementWhileStatusAndLogsRemainAvailable()
    {
        string pipeName = $"rovia-tests-{Guid.NewGuid():N}";
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int measurements = 0;
        int stops = 0;
        bool cancelled = false;
        async Task Measure(CancellationToken token)
        {
            Interlocked.Increment(ref measurements);
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { cancelled = token.IsCancellationRequested; }
        }
        RuntimeControlServer server = new(pipeName, () => new() { IsRunning = true },
            () => Interlocked.Increment(ref stops), Measure,
            sequence => [new(sequence + 1, DateTimeOffset.UtcNow, "INFO", "live")]);
        Task running = server.RunAsync(timeout.Token);
        RuntimeControlClient client = new(pipeName);
        Task<RuntimeState> measurement = client.SendAsync("speed-test", Timeout.InfiniteTimeSpan, timeout.Token);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            Assert.True((await client.SendAsync("status")).IsRunning);
            Assert.Equal(5, (await client.ReadLiveLogsAsync(4)).Single().Sequence);
            RuntimeState busy = await client.SendAsync("speed-test");
            Assert.Contains("in progress", busy.LastMessage);
            Assert.Equal(1, measurements);
            await client.SendAsync("disconnect");
            await running.WaitAsync(timeout.Token);
            Assert.Equal(1, stops);
            Assert.True(cancelled);
            Assert.False(timeout.IsCancellationRequested);
        }
        finally
        {
            timeout.Cancel();
            try { await measurement; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            await running;
        }
    }

    [Fact]
    public async Task IdleClient_DoesNotBlockStatusOrShutdown()
    {
        string pipeName = $"rovia-tests-{Guid.NewGuid():N}";
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        RuntimeControlServer server = new(pipeName, () => new() { IsRunning = true }, () => { });
        Task running = server.RunAsync(timeout.Token);
        await using NamedPipeClientStream idle = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await idle.ConnectAsync(timeout.Token);
            RuntimeState status = await new RuntimeControlClient(pipeName).SendAsync("status");
            Assert.True(status.IsRunning);
        }
        finally
        {
            timeout.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task FailedMeasurement_ReleasesSlotAndKeepsServerAvailable()
    {
        string pipeName = $"rovia-tests-{Guid.NewGuid():N}";
        int attempts = 0;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        RuntimeControlServer server = new(pipeName, () => new() { IsRunning = true }, () => { },
            _ => ++attempts == 1 ? Task.FromException(new IOException("private details")) : Task.CompletedTask);
        Task running = server.RunAsync(timeout.Token);
        RuntimeControlClient client = new(pipeName);
        try
        {
            RuntimeState failed = await client.SendAsync("speed-test");
            Assert.Equal("Speed test failed.", failed.LastMessage);
            Assert.True((await client.SendAsync("speed-test")).IsRunning);
            Assert.Equal(2, attempts);
        }
        finally
        {
            timeout.Cancel();
            await running;
        }
    }
}
