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

    // Never persist the system bypass list or assume ownership of a listener outside the task.
    private sealed record SharedProxy(Uri Endpoint, SystemProxySnapshot Settings,
        (int ProcessId, long StartedUtcTicks) Owner, RuntimeState? Host)
    {
        public string BackendName => Host?.BackendName ?? "external";

        public bool Matches(SharedProxy current) =>
            Endpoint == current.Endpoint && Settings == current.Settings && Owner == current.Owner &&
            (Host is null ? current.Host is null : Host.SameMeasurementRoute(current.Host));
    }

    // --active always requires Rovia's host. Only an explicit --system can use another local proxy.
    private static async Task<SharedProxy> SharedStateAsync(string directory, bool system, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new TaskRouteException("unsupported_policy");
        token.ThrowIfCancellationRequested();
        RuntimeState? host = null;
        if (!system)
        {
            host = await DiagnosticStateAsync(directory).WaitAsync(token);
            if (host is not { TrafficMode: "system-proxy" or "tun-proxy", LocalEndpoint: not null })
                throw new TaskRouteException("not_connected");
            if (!RuntimeStateStore.HasLiveBackend(host)) throw new TaskRouteException("route_changed");
        }
        var settings = new WindowsSystemProxySettings().Read();
        if (settings.GetLoopbackPort() is not int port) throw new TaskRouteException("system_proxy_mismatch");
        if (host is not null)
        {
            Uri endpoint = new(host.LocalEndpoint!);
            if (endpoint.Host != "127.0.0.1" || endpoint.Port != port || settings.Override != "<local>")
                throw new TaskRouteException("system_proxy_mismatch");
        }
        var owner = WindowsLoopbackListener.GetOwner(port) ?? throw new TaskRouteException("route_changed");
        if (host is not null && (owner.ProcessId != host.BackendProcessId || owner.StartedUtcTicks != host.BackendStartedUtcTicks))
            throw new TaskRouteException("route_changed");
        return new(new Uri($"http://127.0.0.1:{port}"), settings, owner, host);
    }

    private static async Task<int> OnSharedRouteAsync(string directory, SharedProxy expected,
        WorkloadRequest request, bool checkOnly, CancellationToken startup, CancellationToken lifetime,
        Action<TaskRoute> ready, Action launched)
    {
        async Task<bool> Current(CancellationToken token)
        {
            try { return expected.Matches(await SharedStateAsync(directory, request.SystemProxy, token)); }
            catch (TaskRouteException) { return false; }
        }

        var endpoint = expected.Endpoint;
        var egress = await new MultiTargetEgressVerifier(new HttpEgressProbe()).VerifyFirstSuccessAsync(endpoint, startup);
        if (egress.FastestSuccess is not { } sample) throw new TaskRouteException("egress_failed");
        if (!await Current(startup)) throw new TaskRouteException("route_changed");
        if (request.Gate is { } gate && !await gate.AcceptWhileCurrentAsync(endpoint, Current, startup))
            throw new TaskRouteException("workload_rejected");
        if (checkOnly) return 0;
        TaskRoute route = new(expected.BackendName, endpoint.Port, DateTimeOffset.UtcNow,
            sample.Duration.TotalMilliseconds) { Shared = true };
        return await ActiveTaskRunner.RunAsync(request.Launch, route, Current, startup, lifetime, ready, launched);
    }
}
