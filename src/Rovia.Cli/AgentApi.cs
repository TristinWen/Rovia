using System.Security.Cryptography;
using System.Text.Json;
using Rovia.Runtime.Runtime;

internal static partial class RoviaCli
{
    private const int AgentSchemaVersion = 1;
    private static readonly JsonSerializerOptions AgentJson = new(JsonSerializerDefaults.Web);
    private static readonly string[] AgentOperations =
    [
        "capabilities", "status", "list", "rank", "probe", "history", "speed-test", "diagnose",
        "connect", "connect-auto", "disconnect"
    ];

    /// <summary>Stable error categories that never carry exception text or caller input.</summary>
    private sealed record AgentError(string Code, string Message, bool Retryable);

    /// <summary>Machine-readable result, independent of the Desktop runtime protocol.</summary>
    private sealed record AgentReply(int SchemaVersion, string Operation, string OperationId, string? SessionId,
        string State, object? Result, AgentError? Error);

    private static AgentError AgentFailure(string code) => code switch
    {
        "receipt_not_found" => new(code, "Refresh local receipts.", false),
        "workload_mismatch" => new(code, "Replay requires the same ordered targets.", false),
        "invalid_workload" => new(code, "Check the workload name, version, targets and thresholds.", false),
        "workload_rejected" => new(code, "No candidate met all requirements. Review each trial before starting a task.", false),
        "unsupported_policy" => new(code, "This backend or task cannot enforce the requested policy.", false),
        "codex_proxy_mismatch" => new(code, "Check proxy overrides in the Codex home .env. Use matching loopback settings without external bypasses.", false),
        "system_proxy_mismatch" => new(code, "Use --active for a connected Rovia proxy or --system for a trusted Windows proxy on 127.0.0.1 with no PAC.", false),
        "profile_not_found" => new(code, "Choose a saved route.", false),
        "profile_ambiguous" => new(code, "Select a unique route ID.", false),
        "no_route" => new(code, "No compatible route responded.", false),
        "cancelled" => new(code, "Task cancelled.", false),
        "backend_failed" => new(code, "Proxy backend failed.", false),
        "output_failed" => new(code, "Client output failed. Check completed work before retrying.", false),
        "egress_failed" => new(code, "Proxy egress was not verified.", false),
        "interrupted" => new(code, "Task interrupted.", false),
        "launch_failed" => new(code, "Cannot start the requested client.", false),
        "invalid_endpoint" => new(code, "Loopback proxy endpoint required.", false),
        "session_not_found" => new(code, "Task session not found.", false),
        "session_cleanup_failed" => new(code, "Close files held by stale tasks, then retry sessions --cleanup --json.", true),
        "cleanup_failed" => new(code, "Close files held by the task, then retry disconnect --session <id> --wait.", true),
        "session_unavailable" => new(code, "Unable to contact this task.", false),
        "target_not_configured" => new(code, "Configure a named HTTPS target.", false),
        "profile_not_active" => new(code, "Select the active route.", false),
        "route_changed" => new(code, "The route changed during the measurement.", false),
        "privacy_settings_invalid" => new(code, "Review the local privacy check settings.", false),
        "invalid_arguments"     => new(code, "Check command arguments and flags.", false),
        "unsupported_operation" => new(code, "Use capabilities to list supported operations.", false),
        "invalid_configuration" => new(code, "Check the saved configuration.", false),
        "access_denied"         => new(code, "Check local storage permissions.", false),
        "not_connected"         => new(code, "Connect a route first.", false),
        "already_connected"     => new(code, "Review the current session before changing routes.", false),
        "no_nodes"              => new(code, "Add a route first.", false),
        "node_not_found"        => new(code, "Refresh the route list and check the identifier.", false),
        "timeout"               => new(code, "The operation timed out. Check status before retrying.", true),
        "busy"                  => new(code, "A measurement is in progress. Wait before retrying.", true),
        "measurement_failed"    => new(code, "No new measurement is available.", true),
        "diagnosis_failed"      => new(code, "No diagnostic target was reachable.", true),
        "connection_failed"     => new(code, "The requested connection could not be established.", false),
        "unavailable"           => new(code, "Local data or runtime control is unavailable.", true),
        _                       => new("operation_failed", "The operation could not be completed.", false)
    };

    private static AgentReply AgentResult(string operation, object? result = null, string? sessionId = null,
        string? errorCode = null, string? operationId = null, string? state = null) =>
        new(AgentSchemaVersion, operation, operationId ?? Guid.NewGuid().ToString("N"), sessionId,
            state ?? (errorCode is null ? "ok" : "error"), result, errorCode is null ? null : AgentFailure(errorCode));

    private static int WriteAgentResult(string operation, object? result = null, string? sessionId = null,
        string? errorCode = null, string? operationId = null, string? state = null) =>
        WriteAgentReply(AgentResult(operation, result, sessionId, errorCode, operationId, state));

    private static int WriteAgentReply(AgentReply reply)
    {
        Console.WriteLine(JsonSerializer.Serialize(reply, AgentJson));
        return reply.Error is null ? 0 : 2;
    }

    private static object AgentCapabilities() => new
    {
        mcp = new { transport = "stdio", readOnly = true, tools = McpTools.Select(tool => tool.Name).ToArray() },
        operations = AgentOperations.Concat(["rules", "incident", "paths", "check", "memory", "doctor", "workloads", "receipts", "preflight", "apps", "guard", "privacy", "sessions", "run", "import", "subscription-add"]).ToArray(),
        taskTools = new
        {
            doctor = "doctor --explain --json", project = "check --workspace . --json",
            paths = "paths --json", timeline = "incident last --json", learning = "memory --workload <name> --json",
            policy = "rules test --stdin --json", snapshot = "rules snapshot --json",
            standby = "run --profile <primary> --standby <backup> --dry-run --json -- <program>",
            standbyLowTraffic = "run --profile <primary> --standby <backup> --standby-low-traffic --dry-run --json -- <program>",
            sessionOptions = new[] { "--codex-events", "--policy", "--deny-direct", "--workspace", "--duration-ms", "--no-receipt", "--accept-system-conflict", "--standby-low-traffic" }
        },
        dryRun = new[] { "doctor", "preflight", "apps", "guard", "run", "import", "subscription-add", "connect", "connect-auto", "disconnect" },
        wait = new[] { "disconnect" },
        workload = new
        {
            version = 1, maxDependencies = 6, maxCandidates = Rovia.Runtime.Tasks.WorkloadGate.CandidateLimit,
            maxReceipts = Rovia.Runtime.Tasks.WorkloadHistory.Limit, simulationAuthorizesLaunch = false,
            discover = "workloads --json", describe = "workloads show <name> --json",
            check = "preflight --profile auto --workload <name> --json",
            launch = "run --profile auto --workload <name> -- <program>",
            sharedLaunch = "run --active --workload <name> -- <program>",
            systemLaunch = "run --system --workload <name> -- <program>"
        },
        desktopProtocol = RuntimeProtocol.Version,
        modes = new[]
        {
            new { backend = "sing-box", trafficMode = "system-proxy", customRouting = true },
            new { backend = "sing-box", trafficMode = "tun", customRouting = true },
            new { backend = "sing-box", trafficMode = "tun-proxy", customRouting = true },
            new { backend = "xray", trafficMode = "system-proxy", customRouting = false }
        },
        externalRequests = new[] { "preflight", "rank", "probe", "diagnose", "speed-test", "connect", "connect-auto", "privacy --test", "run", "subscription-add" }
    };

    private static async Task<int> RunAgentCommandAsync(string[] args)
    {
        if (!TryReadAgentOperationId(args, out args, out string? operationId))
            return WriteAgentResult("unknown", errorCode: "invalid_arguments");
        string[] positional = args.Where(arg => !arg.StartsWith("--", StringComparison.Ordinal)).ToArray();
        string operation = positional.FirstOrDefault()?.ToLowerInvariant() ?? "";
        if (!AgentOperations.Contains(operation))
            return WriteAgentResult("unknown", errorCode: "unsupported_operation", operationId: operationId);

        bool dryRun = args.Contains("--dry-run");
        bool wait = args.Contains("--wait");
        bool stable = args.Contains("--stable");
        int flags = (stable ? 1 : 0) + (args.Contains("--json") ? 1 : 0) + (dryRun ? 1 : 0) + (wait ? 1 : 0);
        if (stable && operation != "connect-auto" || args.Length != positional.Length + flags || positional.Length != (operation == "connect" ? 2 : 1) ||
            dryRun && operation is not ("connect" or "connect-auto" or "disconnect") || wait && operation != "disconnect")
            return WriteAgentResult(operation, errorCode: "invalid_arguments", operationId: operationId);

        AgentReply reply = await ExecuteAgentAsync(operation, positional.ElementAtOrDefault(1), dryRun, wait, stable);
        return WriteAgentReply(operationId is null ? reply : reply with { OperationId = operationId });
    }

    private static bool TryReadAgentOperationId(string[] args, out string[] remaining, out string? operationId)
    {
        remaining = args;
        operationId = null;
        int index = Array.IndexOf(args, "--operation-id");
        if (index < 0)
            return true;
        if (index + 1 >= args.Length || Array.LastIndexOf(args, "--operation-id") != index ||
            !Guid.TryParseExact(args[index + 1], "N", out Guid id) && !Guid.TryParseExact(args[index + 1], "D", out id))
            return false;
        remaining = [.. args[..index], .. args[(index + 2)..]];
        operationId = id.ToString("N");
        return true;
    }

    // Callers must validate the operation against their own allowlist. MCP has a smaller, read-only set.
    private static async Task<AgentReply> ExecuteAgentAsync(string operation, string? nodeId = null,
        bool dryRun = false, bool wait = false, bool stable = false)
    {
        try
        {
            string directory = Environment.GetEnvironmentVariable("ROVIA_DATA_DIR")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rovia");
            return operation switch
            {
                "capabilities" => AgentResult(operation, AgentCapabilities()),
                "paths" => AgentResult(operation, new
                {
                    sessions = new Rovia.Runtime.Tasks.TaskSessionStore(directory).Active().OrderByDescending(x => x.CreatedAt)
                        .Take(32).Select(SessionView).ToArray(), coverage = PathCoverage
                }),
                "incident" => AgentResult(operation, new
                {
                    incidents = new Rovia.Runtime.Tasks.TaskIncidentHistory(directory).Read().Take(1).ToArray(),
                    coverage = PathCoverage
                }),
                "list"         => AgentResult(operation, AgentList(directory)),
                "history"      => AgentResult(operation, AgentHistory(directory)),
                "probe" or "rank" => await AgentMeasureRoutesAsync(operation, directory),
                "connect" or "connect-auto" => await AgentConnectAsync(operation, directory, nodeId, dryRun, stable),
                "status" or "speed-test" or "diagnose" or "disconnect" =>
                    await AgentControlAsync(operation, directory, dryRun, wait),
                _ => AgentResult("unknown", errorCode: "unsupported_operation")
            };
        }
        catch (Exception error)
        {
            string code = error switch
            {
                UnauthorizedAccessException => "access_denied",
                OperationCanceledException or TimeoutException => "timeout",
                JsonException or CryptographicException or InvalidDataException or NotSupportedException => "invalid_configuration",
                IOException => "unavailable",
                InvalidOperationException when operation is "connect" or "connect-auto" => "connection_failed",
                _ => "operation_failed"
            };
            return AgentResult(operation, errorCode: code);
        }
    }
}
