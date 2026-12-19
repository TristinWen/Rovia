using System.Text.Json;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>Checks conservative evidence conversion and offline replay against new budgets.</summary>
public sealed class WorkloadEvaluatorTests
{
    private static ServiceDiagnosticResult Response => new("sensitive-alias", true, "ok", 200, 1.8, 100, 100.01, 30.05, 144, 8, 2, true);
    private static WorkloadPlan Plan(int first = 101, int? gap = 31) => new(1, [new("sensitive-alias", first, gap)]);
    private static WorkloadCheck Check(ServiceDiagnosticResult result, int? gap = 31) =>
        Assert.Single(WorkloadEvaluator.Evaluate(Plan(gap: gap), [WorkloadEvaluator.Sample(0, result)]));

    [Theory]
    [InlineData("ok")]
    [InlineData("sample-limit")]
    public void RoundsConservativelyAndReplaysBothBudgetsOnTheSameStoredEvidence(string status)
    {
        WorkloadSample sample = WorkloadEvaluator.Sample(0, Response with { Status = status });
        Assert.Equal(new WorkloadSample(0, 101, 31, status), sample);
        string json = JsonSerializer.Serialize(sample);
        Assert.DoesNotContain("sensitive-alias", json);
        WorkloadSample[] replay = [JsonSerializer.Deserialize<WorkloadSample>(json)!];
        Assert.Equal("pass", Assert.Single(WorkloadEvaluator.Evaluate(Plan(), replay)).Verdict);
        Assert.Equal("first-byte", Assert.Single(WorkloadEvaluator.Evaluate(Plan(100), replay)).Verdict);
        Assert.Equal("stream-gap", Assert.Single(WorkloadEvaluator.Evaluate(Plan(101, 30), replay)).Verdict);
        Assert.Equal("pass", Assert.Single(WorkloadEvaluator.Evaluate(Plan(150, 60), replay)).Verdict);
    }

    [Fact]
    public void RequiresActualStreamEvidenceForGapBudgets()
    {
        ServiceDiagnosticResult single = Response with { Stream = false, ReadCount = 1, BytesRead = 1 };
        Assert.Equal("pass", Check(single, null).Verdict);
        Assert.Null(Check(single).Sample.MaxGapMs);
        Assert.Equal("insufficient", Check(single).Verdict);
        Assert.Equal("insufficient", Check(Response with { ReadCount = 1 }).Verdict);
        Assert.Equal("insufficient", Check(Response with { LargestGapMs = null }).Verdict);
        Assert.Equal("insufficient", Check(Response with { Stream = false }).Verdict);
        Assert.Equal("insufficient", Check(Response with { Status = "sample-limit", ReadCount = 1 }, null).Verdict);
    }

    [Fact]
    public void MissingPartialAndNonFiniteDataCannotPassEvenWithLooseBudgets()
    {
        ServiceDiagnosticResult[] invalid =
        [
            Response with { SampleComplete = false },
            Response with { HttpStatus = null },
            Response with { HttpStatus = 204 },
            Response with { Status = "single-read" },
            Response with { Status = "no-content" },
            Response with { ReadCount = 0 },
            Response with { BytesRead = 0 },
            Response with { FirstByteMs = null },
            Response with { FirstByteMs = double.NaN },
            Response with { FirstByteMs = double.PositiveInfinity },
            Response with { FirstByteMs = -0.001 },
            Response with { FirstByteMs = 200, TotalMs = 100 },
            Response with { LargestGapMs = double.NegativeInfinity },
            Response with { LargestGapMs = -0.01 },
            Response with { LargestGapMs = double.NaN },
            Response with { TotalMs = double.NaN },
            Response with { ConnectMs = double.PositiveInfinity },
            Response with { HeadersMs = double.NaN }
        ];
        foreach (ServiceDiagnosticResult response in invalid)
        {
            WorkloadSample sample = WorkloadEvaluator.Sample(0, response);
            Assert.Equal("insufficient", Assert.Single(WorkloadEvaluator.Evaluate(Plan(30000, 5000), [sample])).Verdict);
        }
    }

    [Theory]
    [InlineData("ok", 401)]
    [InlineData("ok", 429)]
    [InlineData("ok", 500)]
    [InlineData("ok", 301)]
    [InlineData("stream-stalled", 200)]
    [InlineData("first-byte-timeout", 200)]
    [InlineData("total-timeout", null)]
    [InlineData("sensitive-alias", 200)]
    public void ErrorsRemainFailuresWithoutStoringTransportMessages(string status, int? code)
    {
        WorkloadCheck check = Check(Response with { HttpStatus = code, Status = status });
        Assert.Equal("service-error", check.Verdict);
        Assert.Equal("service-error", check.Sample.Status);
        Assert.DoesNotContain("sensitive-alias", JsonSerializer.Serialize(check));
        Assert.Equal("service-error", (check.Sample with { Status = "sensitive-alias" }).Status);
    }

    [Fact]
    public void MissingDuplicateAndForeignSlotsCannotMasqueradeAsEvidence()
    {
        WorkloadPlan plan = new(1, [new("first", 50), new("second", 200)]);
        WorkloadSample first = WorkloadEvaluator.Sample(0, Response);
        WorkloadSample second = WorkloadEvaluator.Sample(1, Response);
        string[] Verdicts(params WorkloadSample[] samples) => WorkloadEvaluator.Evaluate(plan, samples).Select(item => item.Verdict).ToArray();
        Assert.Equal(new[] { "first-byte", "pass" }, Verdicts(second, first));
        Assert.Equal(new[] { "insufficient", "pass" }, Verdicts(second));
        Assert.Equal(new[] { "first-byte", "insufficient" }, Verdicts(second, first, second));
        Assert.Equal(new[] { "insufficient", "insufficient" }, Verdicts(first, second, first with { Slot = 2 }));
        Assert.Equal(new[] { "insufficient", "insufficient" }, Verdicts());
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkloadEvaluator.Sample(-1, Response));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkloadEvaluator.Sample(6, Response));
    }

    [Fact]
    public void ReplayDoesNotTrustArbitraryStatusesOrNegativeTimings()
    {
        WorkloadSample[] invalid =
        [
            new(0, 1, 1, "unknown-token"),
            new(0, null, 1, "ok"),
            new(0, -1, 1, "ok"),
            new(0, 1, -1, "ok"),
            new(0, 1, null, "sample-limit")
        ];
        foreach (WorkloadSample sample in invalid)
        {
            WorkloadCheck check = Assert.Single(WorkloadEvaluator.Evaluate(Plan(), [sample]));
            Assert.NotEqual("pass", check.Verdict);
            Assert.DoesNotContain("unknown-token", JsonSerializer.Serialize(check));
        }
    }
}
