using Rovia.Core.Abstractions;
using Rovia.Core.Models;

namespace Rovia.Core.Health;

/// <summary>Checks proxy egress without submitting test hosts to the operating system resolver.</summary>
public sealed class MultiTargetDiagnostic(IEgressProbe egressProbe, IEnumerable<Uri>? targets = null)
{
    private readonly MultiTargetEgressVerifier _verifier = new(egressProbe, targets, maximumAttempts: 1);

    public async Task<IReadOnlyList<DiagnosticTargetResult>> RunAsync(Uri proxyEndpoint, CancellationToken cancellationToken = default)
    {
        var sweep = await _verifier.VerifyAsync(proxyEndpoint, cancellationToken);
        return sweep.Results.Select(sample => new DiagnosticTargetResult(sample.Target, null, [], sample)).ToArray();
    }
}
