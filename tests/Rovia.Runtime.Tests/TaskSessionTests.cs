using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>Checks task ID validation, ownership evidence and idempotent local cancellation.</summary>
public sealed class TaskSessionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rovia-tasks-");
    private readonly string _id = Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData("..")]
    [InlineData("../runtime")]
    [InlineData("aabbcc")]
    [InlineData("00000000000000000000000000000000/..")]
    public void InvalidIdentifier_CannotSelectAnotherDirectory(string id)
    {
        TaskSessionStore store = new(_root.FullName);
        Assert.Throws<TaskRouteException>(() => store.Find(id));
    }

    [Fact]
    public async Task RecycledOwner_IsNotAddressed_AndOnlyKnownGeneratedFilesAreRemoved()
    {
        TaskSessionStore store = new(_root.FullName);
        string directory = store.SessionDirectory(_id);
        Directory.CreateDirectory(directory);
        using Process current = Process.GetCurrentProcess();
        TaskSessionInfo stale = new(_id, TaskProcess.Capture(current) with { StartedUtcTicks = 1 }, DateTimeOffset.UtcNow, true);
        File.WriteAllText(Path.Combine(directory, "session.json"), JsonSerializer.Serialize(stale));
        File.WriteAllText(Path.Combine(directory, "xray.json"), "synthetic");
        File.WriteAllText(Path.Combine(directory, "unrelated.txt"), "keep");
        Assert.Null(store.Find(_id));
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
        Assert.True(await store.DisconnectAsync(_id, true, timeout.Token));
        Assert.True(await store.DisconnectAsync(_id, true, timeout.Token));
        Assert.False(File.Exists(Path.Combine(directory, "xray.json")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(directory, "unrelated.txt")));
    }

    [Fact]
    public async Task FailedRecovery_KeepsSessionMarkerUntilRetryRemovesCredentials()
    {
        TaskSessionStore store = new(_root.FullName);
        string directory = store.SessionDirectory(_id);
        Directory.CreateDirectory(directory);
        string marker = Path.Combine(directory, "session.json");
        string config = Path.Combine(directory, "xray.json");
        using Process current = Process.GetCurrentProcess();
        TaskSessionInfo stale = new(_id, TaskProcess.Capture(current) with { StartedUtcTicks = 1 }, DateTimeOffset.UtcNow, true);
        File.WriteAllText(marker, JsonSerializer.Serialize(stale));
        // A directory at the reserved filename reliably denies File.Delete on Windows and Unix.
        Directory.CreateDirectory(config);
        TaskRouteException failure = await Assert.ThrowsAsync<TaskRouteException>(() =>
            store.DisconnectAsync(_id, true, CancellationToken.None));
        Assert.Equal("cleanup_failed", failure.Code);
        Assert.True(File.Exists(marker));
        Directory.Delete(config);
        File.WriteAllText(config, "synthetic");
        Assert.True(await store.DisconnectAsync(_id, true, CancellationToken.None));
        Assert.False(File.Exists(config));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task LockedConfiguration_BlocksCleanupAndKeepsRecoveryEvidence()
    {
        if (!OperatingSystem.IsWindows())
            return;
        TaskSessionStore store = new(_root.FullName);
        string directory = store.SessionDirectory(_id);
        Directory.CreateDirectory(directory);
        using CancellationTokenSource lifetime = new();
        TaskSessionHost host = new(store, _id, false, lifetime);
        string path = Path.Combine(directory, "sing-box.json");
        File.WriteAllText(path, "synthetic");
        using FileStream locked = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Equal("cleanup_failed", Assert.Throws<TaskRouteException>(host.ClearBackendConfigs).Code);
        TaskRouteException failure = await Assert.ThrowsAsync<TaskRouteException>(() => host.DisposeAsync().AsTask());
        Assert.Equal("cleanup_failed", failure.Code);
        Assert.True(File.Exists(Path.Combine(directory, "session.json")));
    }

    [Fact]
    public async Task ControlBindFailure_CancelsSessionAndRemovesUnusableRegistration()
    {
        TaskSessionStore store = new(_root.FullName);
        Directory.CreateDirectory(store.SessionDirectory(_id));
        using CancellationTokenSource lifetime = new();
        using NamedPipeServerStream occupied = new($"rovia-task-{_id}", PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        TaskSessionHost session = new(store, _id, false, lifetime);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token).WaitAsync(timeout.Token));
        TaskRouteException error = await Assert.ThrowsAsync<TaskRouteException>(() => session.DisposeAsync().AsTask());
        Assert.Equal("session_unavailable", error.Code);
        Assert.True(lifetime.IsCancellationRequested);
        Assert.False(timeout.IsCancellationRequested);
        Assert.Null(store.Find(_id));
    }

    [Fact]
    public async Task NormalHostDisposal_DoesNotCancelCompletedChildLifetime()
    {
        TaskSessionStore store = new(_root.FullName);
        Directory.CreateDirectory(store.SessionDirectory(_id));
        using CancellationTokenSource lifetime = new();
        TaskSessionHost session = new(store, _id, false, lifetime);
        await session.DisposeAsync();
        Assert.False(lifetime.IsCancellationRequested);
        Assert.Null(store.Find(_id));
    }

    [Fact]
    public async Task StopDuringStartup_CancelsOnlySelectedSession()
    {
        TaskSessionStore store = new(_root.FullName);
        string second = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(store.SessionDirectory(_id));
        Directory.CreateDirectory(store.SessionDirectory(second));
        using CancellationTokenSource first = new();
        using CancellationTokenSource other = new();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await using TaskSessionHost primary = new(store, _id, false, first);
        await using TaskSessionHost control = new(store, second, true, other);
        Assert.Equal("starting", store.Find(_id)!.State);
        Assert.False(await store.DisconnectAsync(_id, false, timeout.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Task.Delay(Timeout.InfiniteTimeSpan, first.Token).WaitAsync(timeout.Token));
        Assert.True(first.IsCancellationRequested);
        Assert.False(other.IsCancellationRequested);
        Assert.Equal("stopping", store.Find(_id)!.State);
        Assert.False(await store.DisconnectAsync(_id, false, timeout.Token));
    }

    public void Dispose() => _root.Delete(true);
}
