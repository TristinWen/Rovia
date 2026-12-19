namespace Rovia.Core.Models;

/// <summary>Describes the current lifecycle and endpoint of a proxy backend.</summary>
public sealed record BackendStatus(
    bool IsRunning,
    int? ProcessId,
    string? NodeId,
    Uri? LocalEndpoint,
    string? Error = null,
    string? BackendName = null)
{
    /// <summary>UTC creation ticks captured from the launched backend, if available.</summary>
    public long? ProcessStartedUtcTicks { get; init; }

    /// <summary>Active remote resolver routing, if exposed by the backend.</summary>
    public bool? ProxyRemoteDns { get; init; }
}
