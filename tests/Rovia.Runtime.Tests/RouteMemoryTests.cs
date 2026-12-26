using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

public class RouteMemoryTests
{
    private static WorkloadReceipt Sample(DateTimeOffset at, string route, int first, int? gap = null) =>
        new(Guid.NewGuid().ToString("N"), at, "target", "passed", [new(3000, gap == null ? null : 2000)],
            [new([new(new(0, first, gap, "ok"), "pass")])]) { Routes = [route] };

    [Fact]
    public void NeverTurnsAnUnmeasuredStreamIntoAFailureOrMixesProbeModes()
    {
        var now = DateTimeOffset.UtcNow;
        var rows = new[] { Sample(now, "a", 80), Sample(now, "b", 100, 40) };
        RouteEvidence Only(int? gap) => Assert.Single(RouteMemory.Summarize(rows,
            new(1, [new("model", 500, gap)]), "target", now));
        Assert.Equal("a", Only(null).Route);
        Assert.Equal("b", Only(100).Route);
        Assert.Equal(1, Only(100).Passed);
        Assert.Equal(0, Only(30).Passed);
    }

    [Fact]
    public void AnOldBurstOfTrialsCannotQualifyWithoutRecentEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var old = Enumerable.Range(0, 12).Select(_ => Sample(now.AddDays(-14), "old", 80));
        var rows = old.Append(Sample(now.AddSeconds(10), "old", 90));
        var evidence = Assert.Single(RouteMemory.Summarize(rows, new(1, [new("model", 500)]), "target", now));
        Assert.Equal(12, evidence.Samples);
        Assert.False(evidence.Qualified);
        Assert.Equal(0, evidence.RecentSamples);
        Assert.Equal(3, evidence.EffectiveWeight);
        var fresh = Assert.Single(RouteMemory.Summarize(rows.Append(Sample(now.AddDays(-7), "old", 80)),
            new(1, [new("model", 500)]), "target", now));
        Assert.Equal(1, fresh.RecentSamples);
        Assert.True(fresh.Qualified);
    }

    [Fact]
    public void FailedServicesDoNotContributePartialLatencyMeasurements()
    {
        var now = DateTimeOffset.UtcNow;
        var failed = Sample(now, "a", 500, 100) with
        {
            Outcome = "rejected",
            Trials = [new([new(new(0, 500, 100, "service-error"), "service-error")])]
        };
        var evidence = Assert.Single(RouteMemory.Summarize([failed], new(1, [new("model", 500, 200)]), "target", now));
        Assert.Equal(1, evidence.Samples);
        Assert.Equal(0, evidence.Passed);
        Assert.Null(evidence.P95FirstByteMs);
        Assert.Null(evidence.MaxGapMs);
    }

    [Fact]
    public void CancelledTasksCannotQualifyOrPenalizeARoute()
    {
        var now = DateTimeOffset.UtcNow;
        WorkloadReceipt Row(string outcome) => new(Guid.NewGuid().ToString("N"), now, "target", outcome,
            [new(1000, null)], [new([new(new(0, 420, null, "ok"), "pass")])]) { Routes = ["route"] };
        WorkloadPlan plan = new(1, [new("model", 500)]);
        var rows = new[] { Row("completed"), Row("interrupted"), Row("cancelled") };
        var route = Assert.Single(RouteMemory.Summarize(rows, plan, "target", now));
        Assert.Equal(2, route.Samples);
        Assert.Equal(1, route.Interrupted);
        Assert.False(route.Qualified);
        Assert.Equal(.5, route.Score);
    }

    [Fact]
    public void ReplaysThresholdsAndSeparatesProcessFromNetwork()
    {
        var now = DateTimeOffset.UtcNow;
        WorkloadReceipt Row(int days, string outcome) => new("id", now.AddDays(-days), "target", outcome,
            [new(1000, null)], [new([new(new(0, 420, null, "ok"), "pass")])]) { Routes = ["route"] };
        WorkloadReceipt[] rows = [Row(0, "interrupted"), Row(1, "completed"), Row(0, "child-error"),
            Row(31, "completed"), Row(0, "completed") with { Routes = null }];
        RouteEvidence History(int limit) => Assert.Single(RouteMemory.Summarize(rows, new(1, [new("model", limit)]), "target", now));
        var wifi = rows.Select(r => r with { Access = "wifi" });
        Assert.Empty(RouteMemory.Summarize(wifi, new(1, [new("model", 500)]), "target", now, "ethernet"));
        Assert.Single(RouteMemory.Summarize(wifi, new(1, [new("model", 500)]), "target", now, "wifi"));
        var evidence = History(500);
        Assert.True(evidence.Qualified);
        Assert.Equal(3, evidence.Passed);
        Assert.Equal(1, evidence.ZeroExits);
        Assert.Equal(1, evidence.Interrupted);
        Assert.Equal(420, evidence.P95FirstByteMs);
        Assert.Equal(0, History(100).Passed);
        Assert.Empty(RouteMemory.Summarize(rows, new(1, [new("model", 500)]), "other", now));
    }
}
