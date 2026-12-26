using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

public class RouteMemoryTests
{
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
