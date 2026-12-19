using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Tasks;
using static Rovia.Runtime.Tests.WorkloadGateTests;

namespace Rovia.Runtime.Tests;

/// <summary>Replay can adjust budgets but cannot generate evidence or authorize work.</summary>
public sealed class WorkloadHistoryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rovia-replay-");
    public void Dispose() => _directory.Delete(true);

    [Fact]
    public async Task ReplayReusesOnlyMatchingRedactedMeasurements()
    {
        int calls = 0;
        WorkloadGate gate = new(Plan, Targets, (_, alias, stream, _) =>
        {
            ++calls;
            return Task.FromResult(new ServiceDiagnosticResult(alias, stream, "ok", 200, 2, 10, 500,
                stream ? 400 : null, 900, 50, stream ? 2 : 1, true));
        });
        Assert.False(await gate.AcceptAsync(new("http://127.0.0.1:7000"), default));
        WorkloadHistory history = new(_directory.FullName);
        history.Record(Plan, gate, "rejected");
        var row = Assert.Single(history.Read());
        string json = File.ReadAllText(Assert.Single(_directory.GetFiles()).FullName);
        foreach (string text in new[] { "model", "git", "example.org", "127.0.0.1", "7000/" })
            Assert.DoesNotContain(text, json);
        WorkloadPlan adjusted = new(1, [new("model", 900, 400), new("git", 800)]);
        Assert.True(Assert.Single(row.Replay(adjusted, WorkloadGate.Identity(adjusted, Targets))).Passed);
        Assert.False(Assert.Single(row.Replay(new(1, [new("model", 900, 400), new("git", 800, 200)]), gate.TargetKey)).Passed);
        Assert.Throws<TaskRouteException>(() => row.Replay(adjusted, "different"));
        Assert.Equal(2, calls);
        Assert.False(Assert.Single(Assert.Single(history.Read()).Trials).Passed);
    }

    [Fact]
    public void BoundedHistoryRejectsUntrustedLabelsAndSupportsClear()
    {
        WorkloadHistory history = new(_directory.FullName);
        WorkloadGate gate = new(Plan, Targets);
        string first = history.Record(Plan, gate, "unavailable").Id;
        for (int i = 0; i < WorkloadHistory.Limit; i++) history.Record(Plan, gate, "unavailable");
        Assert.Equal(WorkloadHistory.Limit, history.Read().Length);
        Assert.DoesNotContain(history.Read(), r => r.Id == first);
        string path = Assert.Single(_directory.GetFiles()).FullName;
        File.WriteAllText(path, File.ReadAllText(path).Replace("unavailable", "private-input"));
        Assert.Throws<InvalidDataException>(() => history.Read());
        history.Clear();
        Assert.Empty(history.Read());
    }
}
