namespace Rovia.Core.Models;

/// <summary>Reports egress evidence. DnsResolved is null when local DNS was deliberately skipped.</summary>
public sealed record DiagnosticTargetResult(Uri Target, bool? DnsResolved, IReadOnlyList<string> Addresses, EgressProbeResult Egress);
