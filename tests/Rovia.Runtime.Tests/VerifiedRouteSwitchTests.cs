using Rovia.Core.Models;
using Rovia.Runtime.Monitoring;

namespace Rovia.Runtime.Tests;

/// <summary>Proves rollback, interruption and stop semantics without any real endpoints.</summary>
public sealed class VerifiedRouteSwitchTests
{
    private readonly ProxyNode _previous = new() { Id = "old" };
    private readonly ProxyNode _next = new() { Id = "new" };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoresAndVerifiesPreviousRouteOnFailure(bool failsToStart)
    {
        List<string> attempts = [];
        VerifiedRouteSwitch change = new((node, _) =>
        {
            attempts.Add(node.Id);
            if (node == _next && failsToStart) throw new IOException();
            return Task.CompletedTask;
        }, _ => Task.FromResult(attempts.Last() == _previous.Id));
        Assert.Equal(_previous, await change.ApplyAsync(_previous, _next, default));
        Assert.Equal(["new", "old"], attempts);
    }

    [Fact]
    public async Task RejectsDoubleFailure()
    {
        VerifiedRouteSwitch change = new((_, _) => Task.CompletedTask, _ => Task.FromResult(false));
        await Assert.ThrowsAsync<IOException>(() => change.ApplyAsync(_previous, _next, default));
    }

    [Fact]
    public async Task CancellationDoesNotReconnect()
    {
        using CancellationTokenSource stop = new();
        int calls = 0;
        VerifiedRouteSwitch change = new((_, _) =>
        {
            calls++;
            stop.Cancel();
            return Task.CompletedTask;
        }, _ => Task.FromResult(false));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => change.ApplyAsync(_previous, _next, stop.Token));
        Assert.Equal(1, calls);
    }
}
