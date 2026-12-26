using System.Text.Json;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Tasks;
using static Rovia.Runtime.Tests.WorkloadGateTests;

namespace Rovia.Runtime.Tests;

/// <summary>Replay can adjust budgets but cannot generate evidence or authorize work.</summary>
public sealed class WorkloadHistoryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rovia-replay-");
    public void Dispose() => _directory.Delete(true);

    private WorkloadReceipt ReadReceipt(string outcome, params WorkloadTrial[] trials)
    {
        WorkloadReceipt receipt = new(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow,
            new string('a', 64), outcome, [new(30000, 5000), new(30000, null)], trials);
        File.WriteAllText(Path.Combine(_directory.FullName, "workload-history.json"),
            JsonSerializer.Serialize(new[] { receipt }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return Assert.Single(new WorkloadHistory(_directory.FullName).Read());
    }

    private static WorkloadTrial Trial(bool pass) => new([
        new(new(0, 350, 40, "ok"), "pass"),
        pass ? new(new(1, 45, null, "ok"), "pass") : new(new(1, null, null, "service-error"), "service-error")
    ]);

    [Theory]
    [InlineData("passed")]
    [InlineData("completed")]
    [InlineData("child-error")]
    [InlineData("interrupted")]
    public void SuccessfulPreflightAndChildOutcomesRequireOneFinalPass(string outcome)
    {
        WorkloadHistory history = new(_directory.FullName);
        Assert.Throws<InvalidDataException>(() => history.Record(Plan, new(Plan, Targets), outcome));
        Assert.Empty(history.Read());
        Assert.Throws<InvalidDataException>(() => ReadReceipt(outcome));
        Assert.Throws<InvalidDataException>(() => ReadReceipt(outcome, Trial(false)));
        Assert.Throws<InvalidDataException>(() => ReadReceipt(outcome, Trial(true), Trial(false)));
        Assert.Throws<InvalidDataException>(() => ReadReceipt(outcome, Trial(true), Trial(true)));
        Assert.True(ReadReceipt(outcome, Trial(false), Trial(true)).Trials[^1].Passed);
    }

    [Fact]
    public void CancellationMayHappenDuringProbesOrAfterLaunch()
    {
        Assert.Empty(ReadReceipt("cancelled").Trials);
        Assert.False(ReadReceipt("cancelled", Trial(false)).Trials[0].Passed);
        Assert.True(ReadReceipt("cancelled", Trial(true)).Trials[0].Passed);
        Assert.Throws<InvalidDataException>(() => ReadReceipt("cancelled", Trial(true), Trial(false)));
    }

    [Fact]
    public void RejectionRequiresFailedTrialsAndAQualifiedRouteStopsFurtherTrials()
    {
        Assert.Throws<InvalidDataException>(() => ReadReceipt("rejected"));
        Assert.Throws<InvalidDataException>(() => ReadReceipt("rejected", Trial(true)));
        Assert.Throws<InvalidDataException>(() => ReadReceipt("rejected", Trial(true), Trial(false)));
        Assert.Throws<InvalidDataException>(() => ReadReceipt("unavailable", Trial(true), Trial(false)));
        Assert.False(ReadReceipt("rejected", Trial(false), Trial(false)).Trials[^1].Passed);
        Assert.Empty(ReadReceipt("unavailable").Trials);
        Assert.True(ReadReceipt("unavailable", Trial(true)).Trials[^1].Passed);
    }

    [Fact]
    public void RejectsImpossibleEvidenceEvenWhenTheRecordedVerdictsAgree()
    {
        WorkloadSample[] impossible =
        [
            new(0, 0, 20, "ok"),
            new(0, 30, 0, "ok"),
            new(0, 30000, 5000, "ok"),
            new(1, 20, 10, "ok"),
            new(1, 20, 10, "sample-limit")
        ];
        foreach (WorkloadSample sample in impossible)
        {
            WorkloadTrial trial = Trial(true);
            trial.Checks[sample.Slot] = new(sample, "pass");
            Assert.Throws<InvalidDataException>(() => ReadReceipt("completed", trial));
        }
        WorkloadTrial bounded = Trial(true);
        bounded.Checks[0] = new(new(0, 25001, 5000, "sample-limit"), "pass");
        Assert.True(Assert.Single(ReadReceipt("passed", bounded).Trials).Passed);
        WorkloadTrial missing = Trial(false);
        missing.Checks[0] = new(new(0, 25, null, "ok"), "insufficient");
        Assert.Throws<InvalidDataException>(() => ReadReceipt("rejected", missing));
    }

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
