using System.ComponentModel;
using System.Diagnostics;
using Rovia.Runtime.Runtime;

namespace Rovia.Platform.Windows.Proxy;

/// <summary>Read-only evidence for an elevated combined host. Grants no control or log access.</summary>
public static class VerifiedProxySnapshot
{
    public static RuntimeState? Read(string directory, RuntimeState before)
    {
        if (!OperatingSystem.IsWindows() || before is not { IsRunning: true, Switching: false,
            TrafficMode: "tun-proxy", HostStartedUtcTicks: > 0, BackendProcessId: > 0, BackendName: "sing-box" })
            return null;
        try
        {
            if (!RuntimeStateStore.HasLiveBackend(before)) return null;
            using var host = Process.GetProcessById(before.ProcessId);
            using var backend = Process.GetProcessById(before.BackendProcessId.Value);
            if (!string.Equals(host.ProcessName, "rovia", StringComparison.OrdinalIgnoreCase) ||
                host.SessionId != backend.SessionId || host.StartTime.ToUniversalTime().Ticks != before.HostStartedUtcTicks ||
                !before.MatchesBackend(backend.Id, backend.ProcessName, backend.StartTime.ToUniversalTime().Ticks)) return null;
            using var current = Process.GetCurrentProcess();
            if (current.SessionId != host.SessionId) return null;
            var settings = new WindowsSystemProxySettings().Read();
            if (settings.GetLoopbackPort() is not int port) return null;
            var owner = WindowsLoopbackListener.GetOwner(port);
            var after = new RuntimeStateStore(Path.Combine(directory, "runtime-state.json")).Read();
            return Match(before, after, settings, owner);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    internal static RuntimeState? Match(RuntimeState before, RuntimeState? after, SystemProxySnapshot settings,
        (int ProcessId, long StartedUtcTicks)? owner)
    {
        if (after is not { TrafficMode: "tun-proxy", BackendName: "sing-box" } ||
            !before.SameMeasurementRoute(after) || before.TrafficMode != after.TrafficMode ||
            settings.Override != "<local>" || settings.GetLoopbackPort() is not int port ||
            owner is not { } peer || !after.MatchesBackend(peer.ProcessId, "sing-box", peer.StartedUtcTicks) ||
            after.LocalEndpoint != $"socks5://127.0.0.1:{port}/") return null;

        // Disk does not establish workload eligibility, live failover state or active policy.
        return after with { WorkloadCompatible = false, RoutePolicy = null, LastMessage = "Verified local listener (read only)." };
    }
}
