using Rovia.Core.Abstractions;
using Rovia.Core.Models;

namespace Rovia.Core.Health;

/// <summary>Verifies a proxy route against independent endpoints to avoid provider-specific false failures.</summary>
public sealed class MultiTargetEgressVerifier(
    IEgressProbe probe,
    IEnumerable<Uri>? targets = null,
    int maximumAttempts = 2,
    TimeSpan? retryDelay = null)
{
    private readonly IReadOnlyList<Uri> _targets = targets?.ToArray() ??
        [new("https://www.google.com/generate_204"), new("https://cp.cloudflare.com/generate_204"), new("https://www.msftconnecttest.com/connecttest.txt")];
    private readonly TimeSpan _retryDelay = retryDelay ?? TimeSpan.FromMilliseconds(300);

    public Task<EgressVerificationResult> VerifyAsync(Uri proxyEndpoint, CancellationToken cancellationToken = default) =>
        VerifyAsync(proxyEndpoint, false, cancellationToken);

    /// <summary>For task startup, stop and drain outstanding probes as soon as egress is confirmed.</summary>
    public Task<EgressVerificationResult> VerifyFirstSuccessAsync(Uri proxyEndpoint, CancellationToken cancellationToken = default) =>
        VerifyAsync(proxyEndpoint, true, cancellationToken);

    private async Task<EgressVerificationResult> VerifyAsync(Uri proxyEndpoint, bool firstSuccess, CancellationToken cancellationToken)
    {
        if (maximumAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumAttempts));
        EgressVerificationResult? result = null;
        for (int attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            EgressProbeResult?[] samples = new EgressProbeResult?[_targets.Count];
            using var sweep = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ParallelOptions options = new() { MaxDegreeOfParallelism = 3, CancellationToken = sweep.Token };
            try
            {
                await Parallel.ForEachAsync(Enumerable.Range(0, samples.Length), options, async (index, token) =>
                {
                    EgressProbeResult sample = await probe.ProbeAsync(proxyEndpoint, _targets[index], token);
                    samples[index] = sample;
                    if (firstSuccess && sample.Success) sweep.Cancel();
                });
            }
            catch (OperationCanceledException) when (firstSuccess && sweep.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Parallel.ForEachAsync has finished all workers. Keep only observed results.
            }
            cancellationToken.ThrowIfCancellationRequested();
            var results = samples.OfType<EgressProbeResult>().ToArray();
            result = new(results);
            bool retryable = results.All(item => item.FailureKind is EgressFailureKind.Connection or EgressFailureKind.Timeout);
            if (result.Success || !retryable || attempt == maximumAttempts)
                return result;
            await Task.Delay(_retryDelay, cancellationToken);
        }
        return result!;
    }
}
