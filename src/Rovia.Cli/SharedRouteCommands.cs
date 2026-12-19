using Rovia.Core.Health;
using Rovia.Platform.Windows.Proxy;
using Rovia.Runtime.Runtime;
using Rovia.Runtime.Tasks;

internal static partial class RoviaCli
{
    private static bool SystemProxyPresent()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var current = new WindowsSystemProxySettings().Read();
        return current.Enabled || !string.IsNullOrWhiteSpace(current.AutoConfigUrl);
    }

    // Some Windows clients consult the system proxy before the child environment.
    // Only reuse an active Rovia endpoint when both control channels agree on its identity.
    private static async Task<RuntimeState> SharedStateAsync(string directory, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new TaskRouteException("unsupported_policy");
        var state = await DiagnosticStateAsync(directory).WaitAsync(token);
        if (state is not { TrafficMode: "system-proxy", LocalEndpoint: not null })
            throw new TaskRouteException("not_connected");
        // Both status snapshots can outlive the backend until the host's next supervision tick.
        if (!RuntimeStateStore.HasLiveBackend(state)) throw new TaskRouteException("route_changed");
        var endpoint = new Uri(state.LocalEndpoint);
        var settings = new WindowsSystemProxySettings().Read();
        if (endpoint.Host != "127.0.0.1" || !settings.Enabled || settings.AutoConfigUrl is not null ||
            settings.Server != $"127.0.0.1:{endpoint.Port}" || settings.Override != "<local>")
            throw new TaskRouteException("system_proxy_mismatch");
        return state;
    }

    private static async Task<int> OnSharedRouteAsync(string directory, RuntimeState expected,
        WorkloadRequest request, bool checkOnly, CancellationToken startup, CancellationToken lifetime,
        Action<TaskRoute> ready, Action launched)
    {
        async Task<bool> Current(CancellationToken token)
        {
            try { return expected.SameMeasurementRoute(await SharedStateAsync(directory, token)); }
            catch (TaskRouteException) { return false; }
        }

        var endpoint = new Uri($"http://127.0.0.1:{new Uri(expected.LocalEndpoint!).Port}");
        var egress = await new MultiTargetEgressVerifier(new HttpEgressProbe()).VerifyFirstSuccessAsync(endpoint, startup);
        if (egress.FastestSuccess is not { } sample) throw new TaskRouteException("egress_failed");
        if (!await Current(startup)) throw new TaskRouteException("route_changed");
        if (request.Gate is { } gate && !await gate.AcceptWhileCurrentAsync(endpoint, Current, startup))
            throw new TaskRouteException("workload_rejected");
        if (checkOnly) return 0;
        TaskRoute route = new(expected.BackendName ?? "unknown", endpoint.Port, DateTimeOffset.UtcNow,
            sample.Duration.TotalMilliseconds) { Shared = true };
        return await ActiveTaskRunner.RunAsync(request.Launch, route, Current, startup, lifetime, ready, launched);
    }
}
