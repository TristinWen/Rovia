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
using Rovia.Runtime.Runtime;
using Rovia.Runtime.Tasks;

/// <summary>Runs one foreground program with a verified, isolated HTTP proxy environment.</summary>
internal static partial class RoviaCli
{
    private static async Task<int> RunTaskAsync(string[] args, string dataDirectory, string operationId)
    {
        bool json = args.TakeWhile(arg => arg != "--").Contains("--json");
        string? sessionId = null;
        using CancellationTokenSource lifetime = new();
        using CancellationTokenSource startup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            TaskLaunch launch = TaskLaunch.Parse(args);
            startup.CancelAfter(launch.Timeout);
            string path = Path.Combine(dataDirectory, "nodes.json");
            string routingPath = Path.Combine(dataDirectory, "routing.json");
            SingBoxOptions routing = CreateOptions(dataDirectory);
            bool hasPolicy = File.Exists(routingPath) || routing.RoutingRules.Count != 0;
            IReadOnlyList<ProxyNode> nodes = launch.DryRun
                ? JsonNodeRepository.ReadRouteMetadata(path)
                : new JsonNodeRepository(path, new WindowsCredentialProtector()).GetAll();
            ProxyNode[] candidates = launch.Resolve(nodes, hasPolicy, AgentNodeId);
            startup.Token.ThrowIfCancellationRequested();
            if (launch.DryRun)
            {
                var plan = new
                {
                    mode = "task",
                    affectedApplications = new[] { "specified child and its proxy-aware descendants" },
                    backend = candidates.Select(n => TaskLaunch.UsesXray(n) ? "Xray" : "sing-box").Distinct().ToArray(),
                    dnsPolicy = TaskDnsPolicy(candidates, routing),
                    routingRules = routing.RoutingRules.Count,
                    mayRouteDirect = routing.RoutingRules.Any(rule => rule.Action == RouteAction.Direct),
                    requiredPermissions = new[] { "read saved route", "start backend and child", "bind loopback", "verify HTTP egress" },
                    undo = "Stop the child or press Ctrl+C. No system settings change.",
                    coverage = TaskCoverage,
                    strict = false,
                    startupTimeoutMs = launch.Timeout.TotalMilliseconds
                };
                if (json)
                    return WriteAgentResult("run", plan, operationId: operationId, state: "planned");
                Console.WriteLine($"Child only via {string.Join(" / ", plan.backend)}. {plan.dnsPolicy} {plan.coverage}");
                Console.WriteLine($"Permissions: {string.Join(", ", plan.requiredPermissions)}. {plan.undo}");
                return 0;
            }

            sessionId = Guid.NewGuid().ToString("N");
            TaskSessionStore sessions = new(dataDirectory);
            string directory = sessions.SessionDirectory(sessionId);
            WindowsTaskJob.AttachCurrentLauncher();
            PrivateTaskDirectory.Create(directory);
            try
            {
                await using TaskSessionHost host = new(sessions, sessionId, routing.DnsPolicy.ProxyRemoteQueries, lifetime);
                Console.Error.WriteLine($"Rovia task {sessionId}, operation {operationId}. {TaskCoverage}");
                ProxyBackendRouter CreateTaskBackend(int port) => new(dataDirectory,
                    routing with
                    {
                        ListenAddress = "127.0.0.1", ListenPort = port, WorkingDirectory = directory,
                        Mode = SingBoxConnectionMode.SystemProxy, LogLevel = "error"
                    },
                    new XrayOptions { ListenPort = port, WorkingDirectory = directory, LogLevel = "error" });
                if (launch.Automatic)
                {
                    MemoryNodeRepository snapshot = new();
                    foreach (ProxyNode node in candidates)
                        snapshot.Add(node);
                    await using AdaptiveRouteEngine engine = new(snapshot, new HealthMonitor(new TcpNodeProbe()),
                        new RouteScorer(), new RouteSelector(), new FailoverEngine(), CreateTaskBackend(0), new RoutingPolicy());
                    candidates = (await engine.RankNodesAsync(startup.Token))
                        .Where(row => row.Health.State != NodeHealthState.Offline).Select(row => row.Node).ToArray();
                }
                TaskRouteRunner runner = new(CreateTaskBackend, new MultiTargetEgressVerifier(new HttpEgressProbe()));
                return await runner.RunAsync(launch, candidates, startup.Token, lifetime.Token, route =>
                {
                    startup.CancelAfter(Timeout.InfiniteTimeSpan);
                    RuntimePreflight.DeleteGeneratedConfigs(directory);
                    host.Ready(route);
                });
            }
            finally
            {
                RuntimePreflight.DeleteGeneratedConfigs(directory);
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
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
            if (json)
                return WriteAgentResult("run", sessionId: sessionId, errorCode: code, operationId: operationId);
            Console.Error.WriteLine($"Rovia task {operationId}: {code}.");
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
