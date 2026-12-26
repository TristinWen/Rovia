using Rovia.Backends;
using Rovia.Backends.SingBox;
using Rovia.Backends.Xray;
using Rovia.Config.Storage;
using Rovia.Core.Engine;
using Rovia.Core.Failover;
using Rovia.Core.Health;
using Rovia.Core.Models;
using Rovia.Core.Policies;
using Rovia.Core.Repositories;
using Rovia.Core.Routing;
using Rovia.Platform.Windows.Security;
using Rovia.Runtime.Tasks;

/// <summary>Runs one foreground program with a verified, isolated HTTP proxy environment.</summary>
internal static partial class RoviaCli
{
    private static async Task<int> RunTaskAsync(string[] args, string dataDirectory, string operationId)
    {
        bool checkOnly = args[0].Equals("preflight", StringComparison.OrdinalIgnoreCase);
        string operation = checkOnly ? "preflight" : "run";
        WorkloadRequest? request = null;
        bool json = checkOnly || args.TakeWhile(arg => arg != "--").Contains("--json");
        string? sessionId = null;
        bool launched = false;
        using CancellationTokenSource lifetime = new();
        if (checkOnly && Console.IsInputRedirected && Environment.GetEnvironmentVariable("ROVIA_PREFLIGHT_OWNER") == "stdin")
            _ = WatchPreflightOwnerAsync(Console.In, lifetime);
        using CancellationTokenSource startup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            request = WorkloadRequest.Parse(args, dataDirectory, checkOnly);
            if (!request.Launch.DryRun && !request.Active && !request.SkipHistory && request.Gate != null &&
                request.Standby == null && MemoryMode(dataDirectory) != "off")
                request = request with { Access = RouteMemory.AccessClass() };
            TaskLaunch launch = request.Launch;
            WorkloadGate? gate = request.Gate;
            startup.CancelAfter(launch.Timeout);
            var shared = request.Active ? await SharedStateAsync(dataDirectory, request.SystemProxy, startup.Token) : null;
            bool codex = !checkOnly && TaskLaunch.IsCodex(launch.Executable);
            bool systemConflict = codex && !request.Active && SystemProxyPresent();
            bool pinned = codex && CodexProxySettings.Conflicts(shared?.Endpoint.Port);
            string? conflict = pinned ? "codex_proxy_mismatch" : systemConflict && !request.AcceptSystemConflict ? "system_proxy_mismatch" : null;
            if (conflict is not null && !launch.DryRun) throw new TaskRouteException(conflict);
            string path = Path.Combine(dataDirectory, "nodes.json");
            string routingPath = Path.Combine(dataDirectory, "routing.json");
            SingBoxOptions routing = request.SystemProxy ? new() : CreateOptions(dataDirectory);
            if (request.Policy != null)
            {
                try
                {
                    var policy = new RuleProfiles(dataDirectory).Read(request.Policy);
                    routing = routing with
                    {
                        HasRoutingFile = true, DomainStrategy = policy.DomainStrategy, DnsPolicy = policy.Dns,
                        RoutingRules = new ApplicationRouteStore(dataDirectory).Merge(policy.Rules.Where(r => r.Enabled).ToArray())
                    };
                }
                catch (Exception ex) when (IsDiagnosticConfigFailure(ex) || ex is InvalidDataException)
                { throw new TaskRouteException("invalid_configuration"); }
            }
            int directRulesBlocked = 0;
            if (request.DenyDirect)
            {
                // Keep ordering, predicates, rejects and DNS intact. Never proxy LAN traffic as an implicit fallback.
                directRulesBlocked = routing.RoutingRules.Count(r => r.Action == RouteAction.Direct);
                routing = routing with
                {
                    RoutingRules = routing.RoutingRules.Select(r =>
                        r.Action == RouteAction.Direct ? r with { Action = RouteAction.Block } : r).ToArray()
                };
            }
            // A rule matching the sampler differently from the client would invalidate its evidence.
            if (gate is not null && (shared?.Host is { WorkloadCompatible: not true } ||
                routing.RoutingRules.Any(r => r.Action == RouteAction.Direct || r.ProcessNames.Count > 0)))
                throw new TaskRouteException("unsupported_policy");
            bool hasPolicy = request.Policy != null || File.Exists(routingPath) || routing.RoutingRules.Count != 0;
            ProxyNode[] Resolve(IReadOnlyList<ProxyNode> nodes)
            {
                var primary = launch.Resolve(nodes, hasPolicy, AgentNodeId);
                if (request.Standby == null) return primary;
                var other = (launch with { Profile = request.Standby }).Resolve(nodes, hasPolicy, AgentNodeId).Single();
                if (AgentNodeId(primary[0].Id) == AgentNodeId(other.Id) ||
                    routing.RoutingRules.Any(r => r.Action == RouteAction.Direct || r.ProcessNames.Count > 0))
                    throw new TaskRouteException("unsupported_policy");
                return [primary[0], other];
            }
            ProxyNode[] candidates = request.Active ? [] : launch.DryRun
                ? Resolve(JsonNodeRepository.ReadRouteMetadata(path))
                : JsonNodeRepository.ReadForLaunch(path, new WindowsCredentialProtector(), Resolve);
            startup.Token.ThrowIfCancellationRequested();
            if (launch.DryRun)
            {
                var plan = new
                {
                    mode = request.SystemProxy ? "system" : request.Active ? "shared" : checkOnly ? "preflight" : "task",
                    standby = request.Standby != null,
                    periodicHealthChecks = request.Standby != null,
                    fastFailover = request.Standby != null && !request.LowTrafficStandby,
                    heartbeatIntervalMs = request.Standby != null && !request.LowTrafficStandby
                        ? StandbyBackend.HeartbeatIntervalMs : (int?)null,
                    taskPolicy = request.Policy != null,
                    request.CodexEvents,
                    request.DurationMs,
                    request.AcceptSystemConflict,
                    savesIncident = !checkOnly && !request.SkipHistory,
                    systemProxyConflict = systemConflict,
                    codexProxyConflict = pinned,
                    launchAllowed = conflict is null,
                    changesSystemProxy = false,
                    workload = request.Plan?.Needs.Select((n, slot) => new { slot, n.FirstByteMs, n.MaxGapMs }),
                    candidateLimit = request.Active ? 1 : gate is null ? candidates.Length : Math.Min(candidates.Length, WorkloadGate.CandidateLimit),
                    launchesChild = !checkOnly && conflict is null,
                    savesReceipt = gate is not null && !request.SkipHistory,
                    affectedApplications = checkOnly ? [] : new[] { "specified child and its proxy-aware descendants" },
                    backend = request.Active ? [shared!.BackendName] : candidates.Select(n => TaskLaunch.UsesXray(n) ? "Xray" : "sing-box").Distinct().ToArray(),
                    dnsPolicy = request.SystemProxy ? "external-unknown" : request.Active ? "active host" : TaskDnsPolicy(candidates, routing),
                    routingRules = routing.RoutingRules.Count,
                    request.DenyDirect,
                    directRulesBlocked,
                    mayRouteDirect = request.SystemProxy || routing.RoutingRules.Any(rule => rule.Action == RouteAction.Direct),
                    requiredPermissions = request.SystemProxy ? new[] { "read Windows proxy and local listener identity", "verify egress via the external proxy" } : request.Active ? new[] { "read active Rovia system proxy", "verify egress on the active route" } : checkOnly ? ["read saved route", "start backend", "verify egress and services"] : new[] { "read saved route", "start backend and child", "bind loopback", "verify HTTP egress" },
                    undo = request.Active ? "The shared proxy remains connected." : checkOnly ? "The temporary proxy stops after validation." : "Stop the child or press Ctrl+C. No system settings change.",
                    coverage = TaskCoverage,
                    strict = false,
                    startupTimeoutMs = launch.Timeout.TotalMilliseconds
                };
                if (json)
                    return WriteAgentResult(operation, plan, operationId: operationId, state: "planned");
                if (request.DenyDirect) Console.WriteLine($"Task only: {directRulesBlocked} direct rules changed to block.");
                if (conflict is not null) Console.WriteLine(AgentFailure(conflict).Message);
                if (plan.fastFailover) Console.WriteLine($"Standby heartbeat every ~{plan.heartbeatIntervalMs} ms. Confirmed transport loss closes old connections. Only the client can retry.");
                Console.WriteLine($"Child only via {string.Join(" / ", plan.backend)}. {plan.dnsPolicy} {plan.coverage}");
                Console.WriteLine($"Permissions: {string.Join(", ", plan.requiredPermissions)}. {plan.undo}");
                return 0;
            }

            sessionId = Guid.NewGuid().ToString("N");
            TaskSessionStore sessions = new(dataDirectory);
            string directory = sessions.SessionDirectory(sessionId);
            WindowsTaskJob.AttachCurrentLauncher();
            PrivateTaskDirectory.Create(directory);
            int exit;
            try
            {
                await using TaskSessionHost host = new(sessions, sessionId, shared?.Host?.ProxyRemoteDns ?? routing.DnsPolicy.ProxyRemoteQueries, lifetime,
                    samplePath: Rovia.Platform.Windows.Proxy.WindowsTaskPath.Sample,
                    recordHistory: !checkOnly && !request.SkipHistory);
                startup.Token.ThrowIfCancellationRequested();
                if (request.SystemProxy && !checkOnly) Console.Error.WriteLine("External Windows proxy. Its DNS and upstream policies are unknown.");
                if (!checkOnly) Console.Error.WriteLine($"Rovia task {sessionId}, operation {operationId}. {TaskCoverage}");
                if (systemConflict && request.AcceptSystemConflict)
                    Console.Error.WriteLine("Windows proxy conflict acknowledged. Verify actual TCP observations with paths --json.");
                void Ready(TaskRoute route)
                {
                    startup.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (request.DurationMs is int duration) lifetime.CancelAfter(duration);
                    host.Ready(route);
                }
                if (shared is not null)
                    exit = await host.ObserveExitAsync(OnSharedRouteAsync(dataDirectory, shared, request, checkOnly, startup.Token, lifetime.Token,
                        Ready, () => launched = true));
                else
                {
                    var probe = launch.Automatic ? TransportProbe.ForLaunch() : null;
                    ProxyBackendRouter CreateTaskBackend(int port) => new(dataDirectory,
                        routing with
                        {
                            ListenAddress = "127.0.0.1", ListenPort = port, WorkingDirectory = directory,
                            Mode = SingBoxConnectionMode.SystemProxy, LogLevel = "error"
                        },
                        new XrayOptions { ListenPort = port, WorkingDirectory = directory, LogLevel = "error" }) { LaunchProbe = probe };
                    if (probe != null)
                    {
                        MemoryNodeRepository snapshot = new();
                        foreach (ProxyNode node in candidates)
                            snapshot.Add(node);
                        await using AdaptiveRouteEngine engine = new(snapshot, new HealthMonitor(probe),
                            new RouteScorer(), new RouteSelector(), new FailoverEngine(), CreateTaskBackend(0), new RoutingPolicy());
                        candidates = (await engine.RankNodesAsync(startup.Token))
                            .Where(row => row.Health.State != NodeHealthState.Offline).Select(row => row.Node).ToArray();
                    }
                    var verifier = new MultiTargetEgressVerifier(Rovia.Runtime.Diagnostics.DiagnosticHttp.ReachabilityProbe());
                    StandbyBackend? standby = null;
                    Rovia.Core.Abstractions.IProxyBackend Backend(int port)
                    {
                        if (request.Standby == null) return CreateTaskBackend(port);
                        async Task<bool> Verify(Uri endpoint, CancellationToken token) =>
                            (await verifier.VerifyFirstSuccessAsync(endpoint, token)).Success;
                        return standby = new StandbyBackend(port, CreateTaskBackend, candidates[1], Verify,
                            host.ClearBackendConfigs, host.StandbyEvent)
                        {
                            CheckWorkload = gate == null ? null : gate.CheckStandbyAsync,
                            FastFailover = !request.LowTrafficStandby,
                            VerifyPeer = OperatingSystem.IsWindows() ? Rovia.Platform.Windows.Proxy.WindowsTaskPathGuard.Verify : null
                        };
                    }
                    TaskRouteRunner runner = new(Backend, verifier, host.ClearBackendConfigs);
                    if (gate is not null) candidates = PreferMeasured(candidates.Take(WorkloadGate.CandidateLimit).ToArray(), request, dataDirectory);
                    exit = await host.ObserveExitAsync(runner.RunAsync(launch, request.Standby == null ? candidates : candidates[..1], startup.Token, lifetime.Token, Ready,
                        checkOnly: checkOnly, onLaunched: () => { launched = true; standby?.Arm(); }, workload: gate,
                        agentEvent: request.CodexEvents ? host.AgentEvent : null));
                }
            }
            finally
            {
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
            var saved = SaveReceipt(request, dataDirectory, checkOnly ? "passed" : exit == 0 ? "completed" : "child-error");
            if (!checkOnly && saved.Storage != "off")
                Console.Error.WriteLine($"Rovia receipt {saved.Id ?? saved.Storage}.");
            if (checkOnly)
                return WriteAgentResult(operation, new { trials = gate!.Trials, launched, receiptId = saved.Id, storage = saved.Storage }, sessionId,
                    operationId: operationId, state: "passed");
            return exit;
        }
        catch (Exception error)
        {
            string code = error switch
            {
                TaskRouteException task => task.Code,
                OperationCanceledException when lifetime.IsCancellationRequested => "cancelled",
                OperationCanceledException or TimeoutException => "timeout",
                _ => "backend_failed"
            };
            var saved = request?.Gate is not null && sessionId is not null
                ? SaveReceipt(request, dataDirectory, WorkloadReceipt.FailureOutcome(code, launched))
                : (Id: (string?)null, Storage: "off");
            if (json)
                return WriteAgentResult(operation, request?.Gate is { } attempted ? new { trials = attempted.Trials, launched, receiptId = saved.Id, storage = saved.Storage } : null,
                    sessionId, errorCode: code, operationId: operationId);
            if (launched)
                Console.Error.WriteLine("The child process started and may have completed work. Do not retry automatically.");
            if (saved.Storage != "off") Console.Error.WriteLine($"Rovia receipt {saved.Id ?? saved.Storage}.");
            Console.Error.WriteLine($"Rovia task {operationId}: {code}. {AgentFailure(code).Message}");
            return code == "cancelled" ? 130 : 2;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private const string TaskCoverage = "HTTP proxy environment only. Clients may bypass it. Direct sockets, client DNS, UDP and QUIC are not enforced.";

    private static string TaskDnsPolicy(IEnumerable<ProxyNode> nodes, SingBoxOptions routing)
    {
        List<string> policies = [];
        if (nodes.Any(node => !TaskLaunch.UsesXray(node)))
            policies.Add(routing.DnsPolicy.ProxyRemoteQueries
                ? "sing-box uses bootstrap DNS and a proxied resolver." : "sing-box uses bootstrap DNS and a direct resolver.");
        if (nodes.Any(TaskLaunch.UsesXray))
            policies.Add("Xray uses backend DNS defaults.");
        return string.Join(" ", policies);
    }
}
