using Rovia.Core.Abstractions;
using Rovia.Core.Health;
using Rovia.Core.Models;

namespace Rovia.Core.Tests;

/// <summary>Validates independent multi-target proxy diagnostics.</summary>
public sealed class MultiTargetDiagnosticTests
{
    [Fact]
    public async Task RunAsync_PreservesSuccessAndFailurePerTarget()
    {
        Uri first = new("https://127.0.0.1/one");
        Uri second = new("https://127.0.0.1/two");
        IReadOnlyList<DiagnosticTargetResult> results = await new MultiTargetDiagnostic(new StubProbe(first), [first, second])
            .RunAsync(new("http://127.0.0.1:2080"));
        Assert.Equal(new[] { first, second }, results.Select(result => result.Target));
        Assert.All(results, result =>
        {
            Assert.Null(result.DnsResolved);
            Assert.Empty(result.Addresses);
        });
        Assert.True(results[0].Egress.Success);
        Assert.False(results[1].Egress.Success);
    }

    [Fact]
    public async Task RunAsync_DoesNotRetryConnectivityFailuresOrSwallowCancellation()
    {
        var probe = new FailureProbe();
        var diagnostic = new MultiTargetDiagnostic(probe);
        var rows = await diagnostic.RunAsync(new("http://127.0.0.1:2080"));
        Assert.Equal(3, rows.Count);
        Assert.Equal(3, probe.Calls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            diagnostic.RunAsync(new("http://127.0.0.1:2080"), new CancellationToken(true)));
        Assert.Equal(3, probe.Calls);
    }

    private sealed class FailureProbe : IEgressProbe
    {
        public int Calls;

        public Task<EgressProbeResult> ProbeAsync(Uri proxyEndpoint, Uri target, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new EgressProbeResult(false, target, TimeSpan.Zero, null, EgressFailureKind.Connection, "test"));
        }
    }

    private sealed class StubProbe(Uri success) : IEgressProbe
    {
        public Task<EgressProbeResult> ProbeAsync(Uri proxyEndpoint, Uri target, CancellationToken cancellationToken = default) =>
            Task.FromResult(new EgressProbeResult(target == success, target, TimeSpan.Zero, target == success ? 204 : 500,
                target == success ? EgressFailureKind.None : EgressFailureKind.Http, string.Empty));
    }
}
