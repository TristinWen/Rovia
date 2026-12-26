using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Rovia.Core.Abstractions;
using Rovia.Core.Health;
using Rovia.Core.Models;

namespace Rovia.Runtime.Tasks;

/// <summary>Describes verified proxy readiness without exposing node names, arguments or credentials.</summary>
public sealed record TaskRoute(string Backend, int Port, DateTimeOffset VerifiedAt, double LatencyMs,
    TaskProcess? Transport = null, TaskProcess? Child = null)
{
    /// <summary>The desktop host owns the backend and port for a shared task.</summary>
    public bool Shared { get; init; }
}

/// <summary>Owns one pinned loopback route until the child exits, fails or is explicitly cancelled.</summary>
public sealed class TaskRouteRunner(Func<int, IProxyBackend> createBackend, MultiTargetEgressVerifier verifier,
    Action? clearBackendConfigs = null)
{
    public async Task<int> RunAsync(TaskLaunch launch, IEnumerable<ProxyNode> candidates,
        CancellationToken startup, CancellationToken lifetime, Action<TaskRoute>? ready = null,
        Func<Uri, CancellationToken, Task<bool>>? accept = null, bool checkOnly = false, Action? onLaunched = null,
        WorkloadGate? workload = null, Action<string>? agentEvent = null)
    {
        // Earlier callers supplied gate.AcceptAsync as the generic callback. Give those calls
        // the same staged publication semantics as an explicitly supplied workload.
        if (workload is null && accept?.Target is WorkloadGate gate && accept == gate.AcceptAsync)
        {
            workload = gate;
            accept = null;
        }
        if (launch.DryRun || (checkOnly && accept is null && workload is null) || (accept is not null && workload is not null))
            throw new TaskRouteException("invalid_arguments");
        using CancellationTokenSource preparation = CancellationTokenSource.CreateLinkedTokenSource(startup, lifetime);
        preparation.Token.ThrowIfCancellationRequested();
        using Mutex lease = ReservePort(out int port);
        Uri endpoint = new($"http://127.0.0.1:{port}");
        string failure = "no_route";
        bool rejected = false;
        foreach (ProxyNode node in candidates)
        {
            preparation.Token.ThrowIfCancellationRequested();
            await using IProxyBackend backend = createBackend(port);
            TaskRoute route;
            BackendStatus verified;
            try
            {
                await backend.StartAsync(node, preparation.Token);
                // Backend readiness means it has consumed its configuration. Remove credentials
                // before verification or child launch. Failure must not fall back to another route.
                clearBackendConfigs?.Invoke();
                // Both sing-box mixed and Xray HTTP inbounds accept the exact URL supplied to the child.
                EgressVerificationResult result = await verifier.VerifyFirstSuccessAsync(endpoint, preparation.Token);
                if (result.FastestSuccess is not { } sample)
                {
                    failure = "egress_failed";
                    continue;
                }
                verified = await backend.GetStatusAsync(preparation.Token);
                if (!verified.IsRunning || verified.LocalEndpoint?.Port != port || verified.LocalEndpoint.Host != "127.0.0.1")
                    throw new InvalidOperationException("Backend did not open the selected endpoint.");
                route = new(verified.BackendName ?? "unknown", port, DateTimeOffset.UtcNow,
                    sample.Duration.TotalMilliseconds, TransportIdentity(verified));
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException
                or NotSupportedException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                // A failed startup may have written a partial configuration before returning.
                clearBackendConfigs?.Invoke();
                failure = "backend_failed";
                continue;
            }

            preparation.Token.ThrowIfCancellationRequested();
            if (accept is not null || workload is not null)
            {
                // Callback failures are terminal. A workload trial is provisional until the second
                // status read confirms that the same backend served the entire measurement.
                WorkloadTrial? trial = workload is null ? null : await workload.MeasureAsync(endpoint, preparation.Token);
                bool allowed = trial?.Passed ?? await accept!(endpoint, preparation.Token);
                preparation.Token.ThrowIfCancellationRequested();
                BackendStatus current = await backend.GetStatusAsync(preparation.Token);
                preparation.Token.ThrowIfCancellationRequested();
                if (!current.IsRunning || current.LocalEndpoint != verified.LocalEndpoint ||
                    current.BackendName != verified.BackendName || current.NodeId != verified.NodeId ||
                    current.ProcessId != verified.ProcessId || current.ProcessStartedUtcTicks != verified.ProcessStartedUtcTicks ||
                    TransportIdentity(current) != route.Transport)
                {
                    failure = "backend_failed";
                    continue;
                }
                if (trial is not null)
                    workload!.Publish(trial, preparation.Token, node.Id);
                if (!allowed)
                {
                    rejected = true;
                    continue;
                }
                if (checkOnly)
                    return 0;
            }

            // Never retry or replay a child after it has been launched.
            var client = launch.CreateChild(endpoint);
            client.RedirectStandardOutput = agentEvent != null;
            using var outputStop = agentEvent == null ? null : CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            Task? output = null;
            using Process child = StartChild(client);
            try
            {
                // Process.Start is the point of no return, even if readiness publication fails.
                onLaunched?.Invoke();
                preparation.Token.ThrowIfCancellationRequested();
                ready?.Invoke(route with { Child = TaskProcess.Capture(child.Id) });
                if (agentEvent != null)
                    output = CodexEvents.Start(child.StandardOutput.BaseStream, agentEvent, outputStop!.Token);
                Task exited = child.WaitForExitAsync();
                using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(250));
                while (!exited.IsCompleted)
                {
                    Task<bool> tick = timer.WaitForNextTickAsync(lifetime).AsTask();
                    if (output != null)
                    {
                        var completed = await Task.WhenAny(exited, tick, output);
                        if (completed == output)
                        {
                            await output;
                            output = null;
                        }
                    }
                    if (await Task.WhenAny(exited, tick) == exited) break;
                    await tick;
                    if (!(await backend.GetStatusAsync(lifetime)).IsRunning)
                        throw new TaskRouteException("interrupted");
                }
                await exited;
                if (output != null)
                {
                    // A descendant may still own the write end of the inherited pipe.
                    try { await output.WaitAsync(TimeSpan.FromSeconds(5), lifetime); }
                    catch (TimeoutException) { throw new TaskRouteException("output_failed"); }
                }
                return child.ExitCode;
            }
            finally
            {
                outputStop?.Cancel();
                if (!child.HasExited)
                {
                    try { child.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (child.HasExited) { }
                    await child.WaitForExitAsync();
                }
                if (output != null) await CodexEvents.SettleAsync(output);
            }
        }
        preparation.Token.ThrowIfCancellationRequested();
        throw new TaskRouteException(rejected ? "workload_rejected" : failure);
    }

    private static TaskProcess? TransportIdentity(BackendStatus status) =>
        status.ProcessId is int id && status.ProcessStartedUtcTicks is long ticks
            ? new TaskProcess(id, ticks)
            : TaskProcess.Capture(status.ProcessId);

    private static Process StartChild(ProcessStartInfo start)
    {
        try { return Process.Start(start) ?? throw new TaskRouteException("launch_failed"); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new TaskRouteException("launch_failed");
        }
    }

    private static Mutex ReservePort(out int port)
    {
        // The backend must bind the socket itself. Hold an additional cross-launcher lease over that gap.
        for (int attempt = 0; attempt < 10; attempt++)
        {
            using TcpListener socket = new(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
            socket.Start();
            port = ((IPEndPoint)socket.LocalEndpoint).Port;
            Mutex lease = new(false, $"Rovia.Task.Port.{port}", out bool created);
            if (created)
                return lease;
            lease.Dispose();
        }
        throw new TaskRouteException("backend_failed");
    }
}
