using System.Net;
using System.Net.NetworkInformation;
using Rovia.Platform.Windows.Proxy;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Runtime;

internal static partial class RoviaCli
{
    private static int ConfiguredListenerPort =>
        int.TryParse(Environment.GetEnvironmentVariable("ROVIA_LISTEN_PORT"), out int port) ? port : 2080;

    private static int Doctor(string[] args, string directory, string operationId)
    {
        string[] input = args.Skip(1).Where(a => a != "--json").ToArray();
        if (input is ["--fix" or "--restore", "--dry-run" or "--apply"])
            return RepairDoctor(directory, operationId, input[0] == "--restore", input[1] == "--apply");
        bool explain = input.Contains("--explain");
        var options = input.Where(a => a != "--explain").ToArray();
        if (input.Length - options.Length > 1 || options is not ([] or ["--app", "codex" or "git" or "npm" or "pip" or "nuget"]))
            return WriteAgentResult("doctor", errorCode: "invalid_arguments", operationId: operationId);

        string? selected = options.LastOrDefault();
        List<DoctorFinding> checks = [];
        int? systemPort = InspectProxy(checks);
        InspectListener(directory, systemPort, checks);
        InspectInterfaces(checks);
        string variables = string.Join('\n', new[] { "http_proxy", "https_proxy", "all_proxy", "no_proxy" }
            .SelectMany(key => new[] { key, key.ToUpperInvariant() }).Distinct(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Where(key => Environment.GetEnvironmentVariable(key) is not null)
            .Select(key => $"{key}={Environment.GetEnvironmentVariable(key)}"));
        checks.Add(DoctorSettings.Inspect("environment", variables, systemPort));

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        static string Setting(string key, string fallback) =>
            Environment.GetEnvironmentVariable(key) is { Length: > 0 } value ? value : fallback;
        void Add(string source, string file)
        {
            if (selected is null || selected == source)
                checks.Add(DoctorSettings.Read(source, file, systemPort));
        }

        Add("codex", CodexEnvironmentFile());
        Add("git", Setting("GIT_CONFIG_GLOBAL", Path.Combine(Setting("HOME", home), ".gitconfig")));
        Add("npm", Setting("NPM_CONFIG_USERCONFIG", Path.Combine(home, ".npmrc")));
        Add("pip", Setting("PIP_CONFIG_FILE", Path.Combine(roaming, "pip", "pip.ini")));
        Add("nuget", Path.Combine(roaming, "NuGet", "NuGet.Config"));
        string[]? advice = explain ? checks.Where(item => item.Level != "info")
            .Select(item => item.Reason switch
            {
                "different-port" or "custom-proxy" or "bypass" or "local-override" => "review-app-proxy-precedence",
                "port-occupied" or "owner-mismatch" => "review-listener-owner",
                "no-listener" => "check-local-proxy",
                "multiple-tunnels" => "check-tun-routes",
                "no-resolver" or "multiple-resolvers" => "check-dns-path",
                "pac" or "custom-system" => "review-windows-settings",
                _ => "verify-settings-manually"
            }).Distinct().ToArray() : null;
        return WriteAgentResult("doctor", new DoctorReport(checks, checks.Count(c => c.Level == "review"), false, advice),
            operationId: operationId);
    }

    private static string CodexEnvironmentFile()
    {
        string? home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        return Path.Combine(home, ".env");
    }

    private static int? InspectProxy(List<DoctorFinding> checks)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var settings = new WindowsSystemProxySettings().Read();
                var port = settings.GetLoopbackPort();
                if (!string.IsNullOrEmpty(settings.AutoConfigUrl)) checks.Add(new("windows", "unknown", "pac"));
                else if (!settings.Enabled) checks.Add(new("windows", "info", "off"));
                else if (port is null) checks.Add(new("windows", "unknown", "custom-system"));
                else checks.Add(WindowsLoopbackListener.GetOwner(port.Value) is null
                    ? new("windows", "review", "no-listener") : new("windows", "info", "local-listener"));
                return port;
            }
            catch (Exception e) when (Unavailable(e)) { }
        }
        checks.Add(new("windows", "unknown", "unreadable"));
        return null;
    }

    private static void InspectListener(string directory, int? systemPort, List<DoctorFinding> checks)
    {
        try
        {
            var host = new RuntimeStateStore(Path.Combine(directory, "runtime-state.json")).Read();
            if (host is { IsRunning: true })
            {
                if (!RuntimeStateStore.HasLiveBackend(host))
                    checks.Add(new("rovia", "review", "owner-mismatch"));
                else if (host.TrafficMode == "tun")
                    checks.Add(new("rovia", "info", "tun-active"));
                else if (OperatingSystem.IsWindows() && Uri.TryCreate(host.LocalEndpoint, UriKind.Absolute, out Uri? endpoint)
                         && endpoint.Host == "127.0.0.1" && endpoint.Port > 0)
                {
                    var owner = WindowsLoopbackListener.GetOwner(endpoint.Port);
                    checks.Add(owner is null || owner.Value.ProcessId != host.BackendProcessId ||
                        owner.Value.StartedUtcTicks != host.BackendStartedUtcTicks
                        ? new("rovia", "review", "owner-mismatch")
                        : systemPort != endpoint.Port ? new("rovia", "review", "different-port")
                        : new("rovia", "info", "local-listener"));
                }
                else checks.Add(new("rovia", "unknown", "unreadable"));
            }
            else
            {
                int port = ConfiguredListenerPort;
                if (port is < 1 or > 65535)
                {
                    checks.Add(new("rovia", "unknown", "unreadable"));
                    return;
                }
                bool occupied = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                    .Any(l => l.Port == port && (l.Address.Equals(IPAddress.Loopback) || l.Address.Equals(IPAddress.Any)));
                checks.Add(occupied ? new("rovia", "review", "port-occupied") : new("rovia", "info", "off"));
            }
        }
        catch (Exception e) when (Unavailable(e)) { checks.Add(new("rovia", "unknown", "unreadable")); }
    }

    private static void InspectInterfaces(List<DoctorFinding> checks)
    {
        try
        {
            var live = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback).ToList();
            int tunnels = live.Count(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                new[] { "wintun", "wireguard", "warp", "sing-box", "rovia" }.Any(marker =>
                    adapter.Name.Contains(marker, StringComparison.OrdinalIgnoreCase) ||
                    adapter.Description.Contains(marker, StringComparison.OrdinalIgnoreCase)));
            int resolvers = live.SelectMany(adapter => adapter.GetIPProperties().DnsAddresses)
                .Distinct().Count();
            checks.Add(tunnels > 1 ? new("tun", "review", "multiple-tunnels") :
                new("tun", "info", tunnels == 0 ? "no-tunnel" : "one-tunnel"));
            checks.Add(resolvers switch
            {
                0 => new("dns", "review", "no-resolver"),
                1 => new("dns", "info", "one-resolver"),
                _ => new("dns", "info", "multiple-resolvers")
            });
        }
        catch (Exception e) when (Unavailable(e))
        {
            checks.Add(new("tun", "unknown", "unreadable"));
            checks.Add(new("dns", "unknown", "unreadable"));
        }
    }

    private static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException or
        NotSupportedException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or
        System.Text.Json.JsonException or FormatException or OverflowException or System.Security.SecurityException;
}
