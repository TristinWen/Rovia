using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rovia.Config.Storage;
using Rovia.Core.Engine;
using Rovia.Core.Models;
using Rovia.Platform.Windows.Security;
using Rovia.Runtime.Monitoring;
using Rovia.Runtime.Runtime;

internal static partial class RoviaCli
{
    /// <summary>Metadata-only catalog for previews and read-only tools, without repository migration.</summary>
    private sealed record AgentNode(string Id, ProxyProtocol Protocol, AgentTransport? Transport);

    /// <summary>Only the transport family is needed for compatibility checks.</summary>
    private sealed record AgentTransport(string? Type);

    private static AgentNode[] AgentCatalog(string directory)
    {
        string path = Path.Combine(directory, "nodes.json");
        if (!File.Exists(path))
            return [];
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        AgentNode[] nodes = JsonSerializer.Deserialize<AgentNode[]>(stream) ?? [];
        if (nodes.Any(node => node is null || string.IsNullOrWhiteSpace(node.Id)))
            throw new InvalidDataException();
        return nodes;
    }

    // A runtime ID can contain a resolved address. Return the same opaque handle across all views.
    private static string? AgentNodeId(string? id) => string.IsNullOrEmpty(id) ? null
        : "route_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.Split('@', 2)[0])))[..24].ToLowerInvariant();

    private static string AgentBackend(AgentNode node) =>
        string.Equals(node.Transport?.Type, "xhttp", StringComparison.OrdinalIgnoreCase) ? "xray" : "sing-box";

    private static object AgentList(string directory) => new
    {
        nodes = AgentCatalog(directory).Select(node => new
        {
            nodeId = AgentNodeId(node.Id),
            protocol = Enum.IsDefined(node.Protocol) ? node.Protocol.ToString().ToLowerInvariant() : "unknown",
            backend = AgentBackend(node)
        }).ToArray()
    };

    private static object AgentHealth(NodeHealth health) => new
    {
        nodeId = AgentNodeId(health.NodeId),
        state = health.State.ToString().ToLowerInvariant(),
        checkedAt = health.LastCheckedAt.ToUniversalTime(),
        health.LatencyMs,
        health.TcpHandshakeMs,
        health.JitterMs,
        health.SuccessRate,
        health.ConsecutiveFailures
    };

    private static object AgentHistory(string directory) => new
    {
        routes = new RouteHistoryStore(Path.Combine(directory, "route-history.json")).Read().TakeLast(20)
            .Select(change => new
            {
                at = change.At.ToUniversalTime(),
                previousNodeId = AgentNodeId(change.PreviousNodeId),
                currentNodeId = AgentNodeId(change.CurrentNodeId)
            }).ToArray(),
        health = new HealthHistoryStore(Path.Combine(directory, "health-history.json")).Read().TakeLast(20)
            .Select(AgentHealth).ToArray()
    };

    private static async Task<AgentReply> AgentMeasureRoutesAsync(string operation, string directory)
    {
        JsonNodeRepository repository = new(Path.Combine(directory, "nodes.json"), new WindowsCredentialProtector());
        await using AdaptiveRouteEngine engine = CreateEngine(repository, directory);
        if (operation == "probe")
            return AgentResult(operation, new { nodes = (await engine.ProbeAllAsync()).Select(AgentHealth).ToArray() });

        var ranked = await engine.RankNodesAsync();
        return AgentResult(operation, new
        {
            nodes = ranked.Select(route => new
            {
                nodeId = AgentNodeId(route.Node.Id),
                score = route.Score.Value,
                health = AgentHealth(route.Health)
            }).ToArray()
        });
    }

    private const string TunAdministrationMessage =
        "Windows TUN requires administrator rights. Run Rovia as administrator or choose system-proxy mode.";
    private static string HostMode => Environment.GetEnvironmentVariable("ROVIA_MODE")?.ToLowerInvariant() switch
    {
        "tun" => "tun",
        "tun-proxy" => "tun-proxy",
        _ => "system-proxy"
    };
    private static bool TunModeRequested => HostMode is "tun" or "tun-proxy";

    private static async Task<AgentReply> AgentConnectAsync(string operation, string directory, string? nodeId, bool dryRun, bool stable)
    {
        bool tun = TunModeRequested;
        bool requiresAdministrator = tun && OperatingSystem.IsWindows();
        bool isAdministrator = WindowsPrivileges.IsAdministrator;
        bool privilegesReady = !requiresAdministrator || isAdministrator;
        if (!dryRun && !privilegesReady)
            return AgentResult(operation, errorCode: "access_denied") with
            {
                Error = new AgentError("access_denied", TunAdministrationMessage, false)
            };
        AgentNode[] nodes = AgentCatalog(directory);
        bool automatic = operation == "connect-auto";
        if (nodes.Length == 0)
            return AgentResult(operation, errorCode: "no_nodes");

        AgentNode? selected = automatic ? null : nodes.FirstOrDefault(node => AgentNodeId(node.Id) == nodeId || node.Id == nodeId);
        if (!automatic && selected is null)
            return AgentResult(operation, errorCode: "node_not_found");

        // Only generated catalog IDs may be passed as arguments to the detached host.
        if (selected is not null && (selected.Id.Length is not (24 or 32) || !selected.Id.All(char.IsAsciiHexDigit)))
            return AgentResult(operation, errorCode: "invalid_configuration");

        RuntimeStateStore store = new(Path.Combine(directory, "runtime-state.json"));
        if (store.Read() is { IsRunning: true })
            return AgentResult(operation, errorCode: "already_connected");

        bool customRules = File.Exists(Path.Combine(directory, "routing.json")) || new ApplicationRouteStore(directory).Read().Count != 0;
        if ((tun || customRules) && (selected is null ? nodes.All(node => AgentBackend(node) == "xray") : AgentBackend(selected) == "xray"))
            return AgentResult(operation, errorCode: "invalid_configuration");
        if (dryRun)
            return AgentResult(operation, new
            {
                routePolicy = automatic ? stable || StableMode ? "stable" : "adaptive" : "manual",
                dryRun = true, automatic, customRules, nodeId = AgentNodeId(selected?.Id),
                trafficMode = HostMode,
                requiresAdministrator, isAdministrator, privilegesReady,
                changesSystemProxy = HostMode != "tun" && OperatingSystem.IsWindows(), changesRoutes = tun,
                egressChecked = false
            }, state: "planned");

        await LaunchHostAsync(stable ? [operation, "--stable"] : automatic ? [operation] : [operation, selected!.Id], directory, automatic, quiet: true);
        return store.Read() is { IsRunning: true } state
            ? AgentStatus(operation, state)
            : AgentResult(operation, errorCode: "connection_failed");
    }
}
