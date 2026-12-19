using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>Uses synthetic replies only. A partial success on two routes cannot qualify either one.</summary>
public sealed class WorkloadGateTests
{
    private static readonly Uri Proxy = new("http://127.0.0.1:12345/");
    internal static readonly WorkloadPlan Plan = new(1, [new("model", 900, 300), new("git", 800)]);
    internal static readonly ServiceTargets Targets = new()
    {
        Targets = { ["model"] = new("https://model.example.org/sample"), ["git"] = new("https://git.example.org/status") }
    };
    private static ServiceDiagnosticResult Reply(string alias, bool stream, int ms) =>
        new(alias, stream, "ok", 200, 1, 10, ms, stream ? 42 : null, ms+42, 3, stream ? 3 : 1, true);

    [Fact]
    public async Task ChangedSharedRouteDiscardsEvenAFullySuccessfulTrial()
    {
        WorkloadGate gate = new(Plan, Targets, (_, alias, stream, _) => Task.FromResult(Reply(alias, stream, 125)));
        var error = await Assert.ThrowsAsync<TaskRouteException>(() =>
            gate.AcceptWhileCurrentAsync(Proxy, _ => Task.FromResult(false), default));
        Assert.Equal("route_changed", error.Code);
        Assert.Empty(gate.Trials);
        Assert.True(await gate.AcceptWhileCurrentAsync(Proxy, _ => Task.FromResult(true), default));
        Assert.Single(gate.Trials);
    }

    [Fact]
    public async Task ConcurrentChecksRequireASingleSuitableCandidate()
    {
        int count = 0, candidate = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkloadGate gate = new(Plan, Targets, async (endpoint, alias, stream, token) =>
        {
            Assert.Equal(Proxy, endpoint);
            Assert.Equal(alias == "model", stream);
            if (++count % 2 == 0) both.TrySetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
            return Reply(alias, stream, ((candidate == 0 && stream) || (candidate == 1 && !stream)) ? 999 : 55);
        });
        Assert.False(await gate.AcceptAsync(Proxy, default));
        candidate++;
        Assert.False(await gate.AcceptAsync(Proxy, default));
        candidate++;
        Assert.True(await gate.AcceptAsync(Proxy, default));
        Assert.Equal(6, count);
        Assert.Equal(new[] { false, false, true }, gate.Trials.Select(t => t.Passed));
        await Assert.ThrowsAsync<TaskRouteException>(() => gate.AcceptAsync(Proxy, default));
    }

    [Fact]
    public async Task MismatchFailureAndCancellationAreNeverPasses()
    {
        WorkloadGate gate = new(Plan, Targets, (_, _, stream, _) =>
            stream ? Task.FromResult(Reply("wrong-target", true, 1)) : throw new HttpRequestException("private"));
        Assert.False(await gate.AcceptAsync(Proxy, default));
        Assert.All(Assert.Single(gate.Trials).Checks, row => Assert.NotEqual("pass", row.Verdict));
        await Assert.ThrowsAsync<TaskRouteException>(() => gate.AcceptAsync(new("http://public.example.com"), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.AcceptAsync(Proxy, new(true)));
        Assert.Single(gate.Trials);
        Assert.Throws<ArgumentException>(() => new WorkloadGate(Plan, new ServiceTargets()));
    }
}
