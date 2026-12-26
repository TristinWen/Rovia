using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

public class RouteMemoryTests
{
    private static WorkloadReceipt Sample(DateTimeOffset at, string route, int first, int? gap = null) =>
        new(Guid.NewGuid().ToString("N"), at, "target", "passed", [new(3000, gap == null ? null : 2000)],
            [new([new(new(0, first, gap, "ok"), "pass")])]) { Routes = [route] };

    [Fact]
    public void ClearLatencyWinCanBreakTheFeedbackLoopWithoutMovingUnknownOrMixedSlots()
    {
        var now = DateTimeOffset.UtcNow;
        var rows = Enumerable.Range(0, 10).Select(_ => Sample(now, "slow", 900))
            .Concat(Enumerable.Range(0, 3).Select(_ => Sample(now, "fast", 100)))
            .Concat(Enumerable.Range(0, 9).Select(_ => Sample(now, "mixed", 100)))
            .Append(Sample(now, "mixed", 1900))
            .Append(Sample(now.AddDays(-8), "fast", 950))
            .Append(Sample(now, "cold", 10));
        var evidence = RouteMemory.Summarize(rows, new(1, [new("model", 1000)]), "target", now);
        Assert.Equal(new[] { "slow", "mixed", "fast", "cold" }, evidence.Select(e => e.Route));
        var fast = evidence.Single(e => e.Route == "fast");
        Assert.Equal(950, fast.P95FirstByteMs);
        Assert.Equal(100, fast.RecentP95SlowestMs);
        Assert.True(fast.LatencyQualified);
        string[] input = ["slow", "mixed", "fast"];
        Assert.Equal(new[] { "fast", "mixed", "slow" }, RouteMemory.Prefer(input, evidence, id => id));
        Assert.Equal(new[] { "slow", "mixed", "fast" }, input);
        Assert.Equal(new[] { "fast", "cold", "slow" },
            RouteMemory.Prefer(new[] { "slow", "cold", "fast" }, evidence, id => id));
        Assert.Equal(new[] { "unknown", "slow", "mixed" },
            RouteMemory.Prefer(new[] { "unknown", "mixed", "slow" }, evidence, id => id));
    }

    [Theory]
    [InlineData(500, 401, "first")]
    [InlineData(1000, 851, "first")]
    [InlineData(500, 400, "second")]
    [InlineData(1000, 850, "second")]
    public void LatencyPreferenceRequiresBothAbsoluteAndRelativeImprovement(int first, int second, string expected)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = Enumerable.Range(0, 3).Select(_ => Sample(now, "first", first))
            .Concat(Enumerable.Range(0, 9).Select(_ => Sample(now, "second", second)));
        var evidence = RouteMemory.Summarize(rows, new(1, [new("model", 1000)]), "target", now);
        var ranked = RouteMemory.Prefer(new[] { "first", "second" }, evidence, id => id);
        Assert.Equal(expected, ranked[0]);
    }

    [Fact]
    public void LatencyPreferenceUsesWholeTrialsAndRequiresThreeRecentUninterruptedPasses()
    {
        var now = DateTimeOffset.UtcNow;
        WorkloadReceipt TwoServices(int days = 0, string outcome = "passed") =>
            Sample(now.AddDays(-days), "route", 100) with
            {
                Outcome = outcome,
                Limits = [new(1000, null), new(1000, null)],
                Trials = [new([new(new(0, 100, null, "ok"), "pass"), new(new(1, 700, null, "ok"), "pass")])]
            };
        RouteEvidence Evaluate(WorkloadReceipt third) => Assert.Single(RouteMemory.Summarize(
            [TwoServices(), TwoServices(), third], new(1, [new("model", 1000), new("git", 1000)]), "target", now));
        Assert.Equal(700, Evaluate(TwoServices()).RecentP95SlowestMs);
        Assert.True(Evaluate(TwoServices()).LatencyQualified);
        Assert.False(Evaluate(TwoServices(8)).LatencyQualified);
        Assert.False(Evaluate(TwoServices(outcome: "interrupted")).LatencyQualified);
    }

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

    [Theory]
    [InlineData("output_failed", true, "unavailable")]
    [InlineData("cleanup_failed", true, "unavailable")]
    [InlineData("cancelled", true, "cancelled")]
    [InlineData("interrupted", true, "interrupted")]
    [InlineData("route_changed", true, "interrupted")]
    [InlineData("route_changed", false, "unavailable")]
    [InlineData("workload_rejected", false, "rejected")]
    public void ReceiptSeparatesLauncherErrorsFromRouteLoss(string code, bool launched, string expected) =>
        Assert.Equal(expected, WorkloadReceipt.FailureOutcome(code, launched));

    [Fact]
    public void CancelledOrUnavailableTasksCannotQualifyOrPenalizeARoute()
    {
        var now = DateTimeOffset.UtcNow;
        WorkloadReceipt Row(string outcome) => new(Guid.NewGuid().ToString("N"), now, "target", outcome,
            [new(1000, null)], [new([new(new(0, 420, null, "ok"), "pass")])]) { Routes = ["route"] };
        WorkloadPlan plan = new(1, [new("model", 500)]);
        var rows = new[] { Row("completed"), Row("interrupted"), Row("cancelled"), Row("unavailable") };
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
