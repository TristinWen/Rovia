using Rovia.Config.Storage;
using Rovia.Core.Policies;
using Rovia.Platform.Windows.Security;

/// <summary>CLI previews are read-only. Machine-wide firewall changes require a separate explicit confirmation.</summary>
internal static partial class RoviaCli
{
    private static string[] PolicyOperands(string[] args, out bool dryRun, out bool confirmed)
    {
        dryRun = args.Contains("--dry-run");
        confirmed = args.Contains("--confirm");
        string[] words = args.Skip(1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
        if (words.Length + 1 + (dryRun ? 1 : 0) + (confirmed ? 1 : 0) + (args.Contains("--json") ? 1 : 0) != args.Length)
            throw new ArgumentException("Unknown or repeated option.");
        return words;
    }

    private static int AppRules(string[] args, string directory, string id)
    {
        string[] words = PolicyOperands(args, out bool preview, out bool confirmed);
        if (confirmed) throw new ArgumentException();
        ApplicationRouteStore store = new(directory);
        if (words is ["list"])
        {
            var applications = store.Read().OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Select(p => new { app = p.Key, action = p.Value.ToString().ToLowerInvariant() }).ToArray();
            return WriteAgentResult("apps", new { applications, backend = "sing-box", applies = "next-connection" }, operationId: id);
        }
        if (words is not (["set", _, _] or ["remove", _]))
            throw new ArgumentException();
        string app = ApplicationRouteStore.Validate(words[1]);
        RouteAction? action = words.Length == 2 ? null : words[2] switch
        {
            "proxy" => RouteAction.Proxy,
            "block" => RouteAction.Block,
            "direct" => RouteAction.Direct,
            _ => throw new ArgumentException()
        };
        var before = store.Read();
        if (!preview) store.Set(app, action);
        return WriteAgentResult("apps", new
        {
            app, before = before.TryGetValue(app, out var old) ? old.ToString().ToLowerInvariant() : null,
            after = action?.ToString().ToLowerInvariant(), backend = "sing-box", applies = "next-connection",
            coverage = "traffic received by sing-box after explicit routing rules", requiresReconnect = true
        }, operationId: id, state: preview ? "planned" : "ok");
    }

    private static int Guard(string[] args, string id)
    {
        string[] words = PolicyOperands(args, out bool preview, out bool confirmed);
        if (words is not ["enable" or "disable" or "status", _] || preview && confirmed)
            throw new ArgumentException();
        var plan = ApplicationGuard.Plan(words[1]);
        bool enable = words[0] == "enable";
        bool requiresAdministrator = words[0] != "status";
        bool isAdministrator = WindowsPrivileges.IsAdministrator;
        bool targetExists = File.Exists(plan.Executable);
        bool targetEligible = !enable || targetExists && Path.GetFileName(plan.Executable).ToLowerInvariant()
            is not ("rovia.exe" or "rovia.desktop.exe" or "sing-box.exe" or "xray.exe");
        if (preview)
            return WriteAgentResult("guard", new
            {
                action = words[0], rule = plan.Name, persistent = true, requiresAdministrator, isAdministrator,
                targetExists, targetEligible, supported = OperatingSystem.IsWindows(), trafficVerified = false,
                scope = "one executable across Windows users", policy = "block outbound non-loopback IPv4 and IPv6",
                limitations = "other local proxies, OS DNS and helper processes are outside this rule",
                undo = "guard disable <same-path> --confirm"
            }, operationId: id, state: "planned");
        if (!OperatingSystem.IsWindows()) return WriteAgentResult("guard", errorCode: "unsupported_policy", operationId: id);
        if (requiresAdministrator)
        {
            if (!confirmed || !isAdministrator)
                return WriteAgentResult("guard", errorCode: "access_denied", operationId: id);
            if (!targetEligible)
                throw new ArgumentException();
        }
        var guard = new ApplicationGuard(new WindowsApplicationFirewall());
        string status = words[0] == "status" ? guard.Status(plan) : guard.Set(plan, enable);
        return WriteAgentResult("guard", new { status, rule = plan.Name, trafficVerified = false }, operationId: id);
    }
}
