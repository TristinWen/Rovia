using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Rovia.Core.Health;
using Rovia.Core.Models;
using Rovia.Runtime.Runtime;
using Rovia.Runtime.Diagnostics;

internal static partial class RoviaCli
{
    private static string? AgentSessionId(RuntimeState? state)
    {
        if (state is not { IsRunning: true })
            return null;
        string identity = FormattableString.Invariant($"{state.ProcessId}/{state.StartedAt.UtcTicks}");
        return "host_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24].ToLowerInvariant();
    }

    private static object AgentMeasurement(RuntimeState state) => new
    {
        latencyMs = state.ProxyLatencyMs,
        state.DownloadMbps,
        measuredAt = state.PerformanceAt?.ToUniversalTime(),
        ageMs = state.PerformanceAt is { } at ? (long?)Math.Max(0, (DateTimeOffset.UtcNow - at).TotalMilliseconds) : null,
        partial = state.ProxyLatencyMs.HasValue != state.DownloadMbps.HasValue
    };

    private static AgentReply AgentStatus(string operation, RuntimeState? state, bool readOnly = false)
    {
        if (state is not { IsRunning: true })
            return AgentResult(operation, new { isRunning = false }, state: "stopped");

        string backend = state.BackendName switch { "sing-box" => "sing-box", "Xray" or "xray" => "xray", _ => "unknown" };
        string mode = state.TrafficMode is "tun" or "tun-proxy" or "system-proxy" ? state.TrafficMode : "unknown";
        return AgentResult(operation, new
        {
            isRunning = true,
            readOnly,
            state.Switching,
            routePolicy = state.RoutePolicy is "adaptive" or "manual" or "stable" ? state.RoutePolicy : "unknown",
            nodeId = AgentNodeId(state.NodeId),
            backend,
            trafficMode = mode,
            coverage = mode switch { "system-proxy" => "proxy-aware-clients", "tun" or "tun-proxy" => "tun-unverified", _ => "unknown" },
            dnsPolicy = backend == "xray" ? "backend-default" : state.ProxyRemoteDns switch
            {
                true => "remote-via-proxy",
                false => "remote-direct",
                null => "unreported"
            },
            routeHealth = readOnly ? "unknown" : state.FailoverState.ToString().ToLowerInvariant(),
            startedAt = state.StartedAt.ToUniversalTime(),
            updatedAt = state.UpdatedAt.ToUniversalTime(),
            measurement = AgentMeasurement(state)
        }, AgentSessionId(state), state: state.Switching ? "switching" : "running");
    }

    private static async Task<AgentReply> AgentControlAsync(string operation, string directory, bool dryRun, bool wait)
    {
        RuntimeState? stored = new RuntimeStateStore(Path.Combine(directory, "runtime-state.json")).Read();
        if (dryRun)
            return AgentResult(operation, new { dryRun = true, wouldDisconnect = stored?.IsRunning == true, wait },
                AgentSessionId(stored), state: "planned");

        if (stored is not { IsRunning: true })
            return operation is "status" or "disconnect"
                ? AgentStatus(operation, null)
                : AgentResult(operation, errorCode: "not_connected");

        RuntimeControlClient control = new($"rovia-{Environment.UserName}");
        RuntimeState active;
        if (operation == "status")
        {
            var snapshot = await ReadHostStatusAsync(directory, stored);
            if (snapshot.ReadOnly) return AgentStatus(operation, snapshot.State, readOnly: true);
            active = snapshot.State;
        }
        else active = await control.SendAsync("status");
        string? session = AgentSessionId(active);
        if (session != AgentSessionId(stored))
            return AgentResult(operation, errorCode: "unavailable");

        if (operation == "status")
            return AgentStatus(operation, active);
        if (operation == "diagnose")
            return await AgentDiagnoseAsync(active, control);
        if (operation == "speed-test")
        {
            RuntimeState measured = await control.SendAsync("speed-test", TimeSpan.FromSeconds(30));
            if (session != AgentSessionId(measured))
                return AgentResult(operation, errorCode: "unavailable");
            if (measured.PerformanceAt is null || measured.PerformanceAt <= active.PerformanceAt ||
                measured.ProxyLatencyMs is null && measured.DownloadMbps is null)
            {
                string code = measured.LastMessage switch
                {
                    "A speed test is already in progress." => "busy",
                    "Speed test timed out." or "Performance measurement timed out." => "timeout",
                    _ => "measurement_failed"
                };
                return AgentResult(operation, sessionId: session, errorCode: code);
            }
            return AgentResult(operation, AgentMeasurement(measured), session,
                state: measured.ProxyLatencyMs is null || measured.DownloadMbps is null ? "partial" : "ok");
        }

        if (operation != "disconnect")
            return AgentResult("unknown", errorCode: "unsupported_operation");

        RuntimeState stopping = await control.SendAsync("disconnect");
        if (session != AgentSessionId(stopping))
            return AgentResult(operation, errorCode: "unavailable");
        if (!wait)
            return AgentResult(operation, new { requested = true }, session, state: "disconnecting");

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await WaitForAgentProcessAsync(stopping.ProcessId, deadline.Token);
        if (stopping.BackendProcessId is int backendId)
            await WaitForAgentProcessAsync(backendId, deadline.Token);
        return AgentResult(operation, new { isRunning = false }, session, state: "stopped");
    }

    private static async Task WaitForAgentProcessAsync(int processId, CancellationToken cancellationToken)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (ArgumentException) { /* The process already exited. */ }
    }

    private static async Task<AgentReply> AgentDiagnoseAsync(RuntimeState state, RuntimeControlClient control)
    {
        if (state.Switching)
            return AgentResult("diagnose", errorCode: "route_changed");
        if (!Uri.TryCreate(state.LocalEndpoint, UriKind.Absolute, out Uri? endpoint) || !DiagnosticHttp.IsProxy(endpoint))
            return AgentResult("diagnose", errorCode: "invalid_configuration");

        IReadOnlyList<DiagnosticTargetResult> results = await new MultiTargetDiagnostic(DiagnosticHttp.ReachabilityProbe()).RunAsync(endpoint);
        if (!state.SameMeasurementRoute(await control.SendAsync("status")))
            return AgentResult("diagnose", errorCode: "route_changed");
        int succeeded = results.Count(target => target.Egress.Success);
        return AgentResult("diagnose", new
        {
            dnsProbe = "skipped",
            targets = results.Select((target, index) => new
            {
                index, target.DnsResolved, target.Egress.Success, target.Egress.StatusCode,
                failure = target.Egress.FailureKind.ToString(),
                elapsedMs = target.Egress.Duration.TotalMilliseconds
            }).ToArray()
        }, AgentSessionId(state), succeeded == 0 ? "diagnosis_failed" : null,
            state: succeeded > 0 && succeeded < results.Count ? "partial" : null);
    }
}
