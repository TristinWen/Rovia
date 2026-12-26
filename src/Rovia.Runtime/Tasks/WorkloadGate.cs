using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Rovia.Runtime.Diagnostics;

namespace Rovia.Runtime.Tasks;

/// <summary>Only numeric slots and timings leave the sampler. A trial belongs to one candidate.</summary>
public sealed record WorkloadTrial(WorkloadCheck[] Checks)
{
    public bool Passed => Checks.Length > 0 && Checks.All(row => row.Verdict == "pass");
}

/// <summary>Resolves the whole plan before probing. Success requires all dependencies on the same proxy.</summary>
public sealed class WorkloadGate
{
    public const int CandidateLimit = 3;
    private readonly WorkloadPlan _plan;
    private readonly Func<Uri, string, bool, CancellationToken, Task<ServiceDiagnosticResult>> _probe;
    private readonly List<WorkloadTrial> _trials = [];

    public IReadOnlyList<WorkloadTrial> Trials => _trials;
    // Process-local only, never serialize the source IDs.
    internal List<string?> Sources { get; } = [];
    public string TargetKey { get; }

    public WorkloadGate(WorkloadPlan plan, ServiceTargets targets)
        : this(plan, targets, new ServiceDiagnostic(targets).RunAsync) { }

    internal WorkloadGate(WorkloadPlan plan, ServiceTargets targets,
        Func<Uri, string, bool, CancellationToken, Task<ServiceDiagnosticResult>> probe)
    {
        plan.Validate();
        _plan = plan with { Needs = [.. plan.Needs] };
        _probe = probe;
        TargetKey = Identity(_plan, targets);
    }

    // Bind replay to the same ordered targets, not to a mutable file name or a threshold.
    public static string Identity(WorkloadPlan plan, ServiceTargets targets) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            plan.Needs.Select(n => new[] { n.Target, targets.Resolve(n.Target).AbsoluteUri }))));

    /// <summary>Standby checks are fresh probes, never primary-route training samples.</summary>
    public async Task<bool> CheckStandbyAsync(Uri endpoint, CancellationToken token) =>
        (await MeasureAsync(endpoint, token)).Passed;

    public async Task<bool> AcceptAsync(Uri endpoint, CancellationToken token)
    {
        WorkloadTrial trial = await MeasureAsync(endpoint, token);
        return Publish(trial, token);
    }

    /// <summary>Publish a shared-route trial only while the host still owns the same proxy.</summary>
    public async Task<bool> AcceptWhileCurrentAsync(Uri endpoint, Func<CancellationToken, Task<bool>> current,
        CancellationToken token)
    {
        WorkloadTrial trial = await MeasureAsync(endpoint, token);
        if (!await current(token)) throw new TaskRouteException("route_changed");
        return Publish(trial, token);
    }

    // A managed backend can exit while services are being sampled. Keep the trial local until
    // the runner has revalidated its identity, including for a negative workload decision.
    internal bool Publish(WorkloadTrial trial, CancellationToken token, string? source = null)
    {
        token.ThrowIfCancellationRequested();
        _trials.Add(trial);
        Sources.Add(source);
        return trial.Passed;
    }

    internal async Task<WorkloadTrial> MeasureAsync(Uri endpoint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!DiagnosticHttp.IsProxy(endpoint) || _trials.Count >= CandidateLimit)
            throw new TaskRouteException("invalid_endpoint");

        // All requests start together, with a joint deadline in addition to per-service budgets.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(32));
        long start = Stopwatch.GetTimestamp();
        async Task<WorkloadSample> MeasureAsync(WorkloadNeed need, int slot)
        {
            bool stream = need.MaxGapMs.HasValue;
            try
            {
                var result = await _probe(endpoint, need.Target, stream, timeout.Token);
                if (result.Target == need.Target && result.Stream == stream)
                    return WorkloadEvaluator.Sample(slot, result);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            return new(slot, null, null, "service-error");
        }

        var samples = await Task.WhenAll(_plan.Needs.Select(MeasureAsync));
        token.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested || Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(32))
            throw new TaskRouteException("timeout");
        return new WorkloadTrial(WorkloadEvaluator.Evaluate(_plan, samples));
    }
}
