using System.Diagnostics;
using System.Globalization;
using Rovia.Core.Models;

namespace Rovia.Runtime.Tasks;

/// <summary>Represents a safe, user-facing task error without forwarding child or backend messages.</summary>
public sealed class TaskRouteException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>Parses only the launcher options before -- and passes the remaining arguments verbatim.</summary>
public sealed record TaskLaunch(string Profile, string Executable, string[] Arguments, TimeSpan Timeout, bool DryRun)
{
    public static TaskLaunch Parse(string[] args)
    {
        int separator = Array.IndexOf(args, "--");
        if (separator < 1 || separator + 1 >= args.Length || string.IsNullOrWhiteSpace(args[separator + 1]))
            throw new TaskRouteException("invalid_arguments");
        string? profile = null;
        TimeSpan timeout = TimeSpan.FromMinutes(2);
        HashSet<string> flags = new(StringComparer.Ordinal);
        for (int i = 1; i < separator; i++)
        {
            if (!flags.Add(args[i]))
                throw new TaskRouteException("invalid_arguments");
            switch (args[i])
            {
                case "--profile" when i + 1 < separator && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                    profile = args[++i];
                    break;
                case "--timeout-ms" when i + 1 < separator:
                    timeout = ParseTimeout(args[++i]);
                    break;
                case "--dry-run" or "--json": break;
                case "--strict": throw new TaskRouteException("unsupported_policy");
                default: throw new TaskRouteException("invalid_arguments");
            }
        }
        bool dryRun = flags.Contains("--dry-run");
        if (string.IsNullOrWhiteSpace(profile) || (!dryRun && flags.Contains("--json")))
            throw new TaskRouteException("invalid_arguments");
        return new(profile, args[separator + 1], args[(separator + 2)..], timeout, dryRun);
    }

    public static TimeSpan ParseTimeout(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int ms) && ms is >= 1 and <= 600000
            ? TimeSpan.FromMilliseconds(ms) : throw new TaskRouteException("invalid_arguments");

    public bool Automatic => Profile.Equals("auto", StringComparison.OrdinalIgnoreCase);

    public ProxyNode[] Resolve(IReadOnlyList<ProxyNode> nodes, bool hasRoutingPolicy,
        Func<string, string?>? publicNodeId = null)
    {
        if (nodes.Count == 0)
            throw new TaskRouteException("profile_not_found");
        IEnumerable<ProxyNode> selection = nodes;
        if (!Automatic)
        {
            ProxyNode? exact = nodes.FirstOrDefault(node => node.Id == Profile ||
                (Profile.StartsWith("route_", StringComparison.Ordinal) && publicNodeId?.Invoke(node.Id) == Profile));
            ProxyNode[] matches = exact is not null ? [exact] :
                nodes.Where(node => Profile.Equals(node.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
                throw new TaskRouteException(matches.Length == 0 ? "profile_not_found" : "profile_ambiguous");
            selection = matches;
        }
        ProxyNode[] compatible = selection.Where(node => !hasRoutingPolicy || !UsesXray(node)).ToArray();
        return compatible.Length == 0 ? throw new TaskRouteException("unsupported_policy") : compatible;
    }

    public static bool UsesXray(ProxyNode node) =>
        string.Equals(node.Transport?.Type, "xhttp", StringComparison.OrdinalIgnoreCase);

    public static bool IsCodex(string executable)
    {
        string name = Path.GetFileName(executable);
        return name.Equals("codex", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("codex.exe", StringComparison.OrdinalIgnoreCase);
    }

    public ProcessStartInfo CreateChild(Uri endpoint)
    {
        if (endpoint.Scheme != "http" || endpoint.Host != "127.0.0.1" || !string.IsNullOrEmpty(endpoint.UserInfo))
            throw new TaskRouteException("invalid_endpoint");
        // A workload check can take seconds. Recheck overrides against the actual port just before launch.
        if (IsCodex(Executable) && CodexProxySettings.Conflicts(endpoint.Port))
            throw new TaskRouteException("codex_proxy_mismatch");
        ProcessStartInfo start = new(Executable) { UseShellExecute = false };
        foreach (string argument in Arguments)
            start.ArgumentList.Add(argument);

        // A standalone CLI has no Desktop package identity. Keep its sandbox policy and user flags intact.
        if (OperatingSystem.IsWindows() && IsCodex(Executable))
        {
            start.Environment.Remove("CODEX_WINDOWS_REGISTERED_CORE");
            start.Environment.Remove("CODEX_WINDOWS_SANDBOX_PACKAGE_FAMILY");
        }

        // Remove mixed-case inherited overrides too. Curl intentionally checks lower-case http_proxy.
        string[] overrides = ["http_proxy", "https_proxy", "all_proxy", "no_proxy"];
        foreach (string key in start.Environment.Keys.Where(key =>
            overrides.Contains(key, StringComparer.OrdinalIgnoreCase) || key.StartsWith("ROVIA_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        foreach (string key in overrides)
        {
            string value = key == "no_proxy" ? string.Empty : endpoint.GetLeftPart(UriPartial.Authority);
            start.Environment[key] = value;
            if (!OperatingSystem.IsWindows())
                start.Environment[key.ToUpperInvariant()] = value;
        }
        return start;
    }
}
