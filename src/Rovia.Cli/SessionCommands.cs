using Rovia.Runtime.Tasks;

/// <summary>Controls a single foreground task without loading profiles or touching the global runtime.</summary>
internal static partial class RoviaCli
{
    private static async Task<int> SessionCommandAsync(string[] args, string dataDirectory, string operationId)
    {
        string command = args[0].ToLowerInvariant();
        string? id = null;
        bool json = args.Contains("--json", StringComparer.Ordinal);
        try
        {
            TimeSpan timeout = TimeSpan.FromSeconds(10);
            HashSet<string> flags = new(StringComparer.Ordinal);
            for (int i = 1; i < args.Length; i++)
            {
                if (!flags.Add(args[i]))
                    throw new TaskRouteException("invalid_arguments");
                switch (args[i])
                {
                    case "--session" when command is "status" or "disconnect" &&
                        i + 1 < args.Length && TaskSessionStore.ValidId(args[i + 1]):
                        id = args[++i];
                        break;
                    case "--wait" when command == "disconnect": break;
                    case "--json": break;
                    case "--cleanup" when command == "sessions": break;
                    case "--timeout-ms" when i + 1 < args.Length:
                        timeout = TaskLaunch.ParseTimeout(args[++i]);
                        break;
                    default: throw new TaskRouteException("invalid_arguments");
                }
            }

            TaskSessionStore store = new(dataDirectory);
            using CancellationTokenSource deadline = new(timeout);
            if (command == "sessions")
            {
                if (flags.Contains("--cleanup"))
                {
                    TaskCleanupResult sweep = store.CleanupStale(deadline.Token);
                    if (json)
                        return WriteAgentResult(command, sweep, operationId: operationId,
                            errorCode: sweep.Failed > 0 ? "session_cleanup_failed" : null);
                    Console.WriteLine($"Removed {sweep.Removed}, live {sweep.Live}, skipped {sweep.Skipped}, failed {sweep.Failed}.");
                    return sweep.Failed == 0 ? 0 : 2;
                }
                TaskSessionInfo[] sessions = store.Active(deadline.Token).OrderBy(s => s.CreatedAt).ToArray();
                if (json)
                    return WriteAgentResult(command, new { sessions = sessions.Select(SessionView).ToArray() },
                        operationId: operationId, state: "ok");
                foreach (TaskSessionInfo session in sessions)
                    Console.WriteLine($"{session.Id}\t{session.State}\t{session.CreatedAt:O}");
                return 0;
            }
            if (id is null)
                throw new TaskRouteException("invalid_arguments");

            if (command == "disconnect")
            {
                bool stopped = await store.DisconnectAsync(id, flags.Contains("--wait"), deadline.Token);
                string state = stopped ? "stopped" : "stopping";
                if (json)
                    return WriteAgentResult(command, new { stopped }, id, operationId: operationId, state: state);
                Console.WriteLine($"task {id} {state}");
                return 0;
            }

            TaskSessionInfo info = store.Find(id) ?? throw new TaskRouteException("session_not_found");
            if (json)
                return WriteAgentResult(command, SessionView(info), id, operationId: operationId, state: info.State);
            Console.WriteLine($"task {id} {info.State}. {TaskCoverage}");
            return 0;
        }
        catch (Exception error)
        {
            string code = error switch
            {
                TaskRouteException task => task.Code,
                OperationCanceledException or TimeoutException => "timeout",
                _ => "session_unavailable"
            };
            if (json)
                return WriteAgentResult(command, sessionId: id, errorCode: code, operationId: operationId);
            Console.Error.WriteLine($"Task control: {code}.");
            return 2;
        }
    }

    private static object SessionView(TaskSessionInfo session)
    {
        TaskRoute? route = session.Route;
        string? backend = route?.Backend switch { "Xray" => "Xray", "sing-box" => "sing-box", "external" => "external", _ => null };
        return new
        {
            sessionId = session.Id,
            state = session.State,
            mode = backend == "external" ? "system" : route?.Shared == true ? "shared" : "task",
            startedAt = session.CreatedAt.ToUniversalTime(),
            standby = session.Standby,
            backendAtStart = backend,
            backend = session.Standby == "standby-promoted" ? null : backend,
            dnsPolicy = session.Standby == "standby-promoted" ? "standby" : backend switch
            {
                "Xray" => "backend-default",
                "external" => "external-unknown",
                "sing-box" => session.ProxyDns ? "local-bootstrap-proxied-resolver" : "local-bootstrap-direct-resolver",
                _ => "pending"
            },
            routeHealth = route is null ? "pending" : "verified_at_start",
            verifiedAt = route?.VerifiedAt.ToUniversalTime(),
            measurementAgeMs = route is null ? (double?)null : Math.Max(0, (DateTimeOffset.UtcNow - route.VerifiedAt).TotalMilliseconds),
            latencyMs = route?.LatencyMs,
            path = session.Path ?? new TaskPathEvidence(),
            coverage = TaskCoverage
        };
    }
}
