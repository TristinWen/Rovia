using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Rovia.Platform.Windows.Security;

/// <summary>One persistent outbound rule for an executable that should only contact local proxies.</summary>
public sealed record GuardRule(string Name, string Executable, string RemoteAddresses, string Owner,
    bool Enabled = true, int Direction = 2, int Action = 0, int Protocol = 256, int Profiles = int.MaxValue,
    string LocalAddresses = "*", string InterfaceTypes = "All", bool HasInterfaceFilter = false, string ServiceName = "");

/// <summary>Small boundary for Windows firewall configuration and read-back tests.</summary>
public interface IApplicationFirewall
{
    bool LocalRulesEnabled { get; }
    GuardRule? Read(string name);
    void Add(GuardRule rule);
    void Remove(string name);
}

/// <summary>Explicitly armed per-executable kill switch. Normal proxy shutdown never removes this protection.</summary>
public sealed class ApplicationGuard(IApplicationFirewall firewall)
{
    private const string Addresses = "0.0.0.0-126.255.255.255,128.0.0.0-255.255.255.255,::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff";
    private const string Marker = "Rovia application guard v1";

    public static GuardRule Plan(string executable)
    {
        if (!Path.IsPathFullyQualified(executable) || executable.StartsWith(@"\\", StringComparison.Ordinal) ||
            executable.Any(c => char.IsControl(c) || "*?%".Contains(c)) ||
            !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Select a local .exe by absolute path.");
        string path = Path.GetFullPath(executable);
        if (OperatingSystem.IsWindows() && (path.Length < 4 || path[1] != ':' || path.AsSpan(2).Contains(':')))
            throw new ArgumentException("A local drive path is required.");
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..24];
        return new("Rovia.AppGuard." + key, path, Addresses, Marker);
    }

    private static bool Matches(GuardRule actual, GuardRule planned)
    {
        // Firewall APIs may normalize IPv6 spelling and reorder the ranges.
        static string[] Ranges(string addresses) => addresses.Split(',')
            .Select(s => string.Join("-", s.Split('-').Select(x => IPAddress.Parse(x.Trim()).ToString())))
            .Order(StringComparer.Ordinal).ToArray();
        try
        {
            return actual with { Executable = planned.Executable, RemoteAddresses = planned.RemoteAddresses } == planned &&
                   string.Equals(actual.Executable, planned.Executable, StringComparison.OrdinalIgnoreCase) &&
                   Ranges(actual.RemoteAddresses).SequenceEqual(Ranges(planned.RemoteAddresses));
        }
        catch (FormatException) { return false; }
    }

    public string Status(GuardRule plan)
    {
        GuardRule? current = firewall.Read(plan.Name);
        if (current is null) return "disabled";
        if (!Matches(current, plan)) return "conflict";
        return firewall.LocalRulesEnabled ? "configured" : "inactive";
    }

    public string Set(GuardRule plan, bool enabled)
    {
        if (plan != Plan(plan.Executable)) throw new ArgumentException("Invalid rule.");
        using Mutex gate = new(false, plan.Name);
        try { if (!gate.WaitOne(TimeSpan.FromSeconds(4))) throw new IOException("Rule busy."); }
        catch (AbandonedMutexException) { }
        try
        {
            string before = Status(plan);
            if (before == "conflict") throw new InvalidOperationException("Rule differs from the Rovia policy.");
            if (!enabled)
            {
                if (before != "disabled") firewall.Remove(plan.Name);
                if (Status(plan) != "disabled") throw new IOException("Unable to confirm removal.");
                return "disabled";
            }
            if (!firewall.LocalRulesEnabled) throw new InvalidOperationException("Firewall policy is unavailable.");
            if (before == "disabled")
            {
                firewall.Add(plan);
                try
                {
                    if (Status(plan) != "configured") throw new IOException("Cannot verify the installed rule.");
                }
                catch
                {
                    // Undo only the new rule, never an existing administrator's rule.
                    GuardRule? installed = firewall.Read(plan.Name);
                    if (installed?.Owner == Marker && string.Equals(installed.Executable, plan.Executable, StringComparison.OrdinalIgnoreCase))
                        firewall.Remove(plan.Name);
                    throw;
                }
            }
            return "configured";
        }
        finally { gate.ReleaseMutex(); }
    }
}

/// <summary>Uses Windows Defender Firewall COM APIs without starting a shell or elevating the caller.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsApplicationFirewall : IApplicationFirewall
{
    private readonly dynamic _policy = Create("HNetCfg.FwPolicy2");
    private static dynamic Create(string id) => Activator.CreateInstance(Type.GetTypeFromProgID(id, true)!)!;

    public bool LocalRulesEnabled => _policy.LocalPolicyModifyState == 0 &&
        _policy.FirewallEnabled[1] && _policy.FirewallEnabled[2] && _policy.FirewallEnabled[4];

    public GuardRule? Read(string name)
    {
        GuardRule? current = null;
        foreach (dynamic rule in _policy.Rules)
        {
            if (!string.Equals((string)rule.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (current is not null) throw new InvalidOperationException("Duplicate firewall rule.");
            current = Snapshot((object)rule);
        }
        return current;
    }

    internal static GuardRule Snapshot(object entry)
    {
        dynamic rule = entry;
        object? interfaces = rule.Interfaces;
        string types = (string?)rule.InterfaceTypes ?? "";
        return new GuardRule((string)rule.Name, (string?)rule.ApplicationName ?? "", (string?)rule.RemoteAddresses ?? "",
            (string?)rule.Description ?? "", (bool)rule.Enabled, (int)rule.Direction, (int)rule.Action,
            (int)rule.Protocol, (int)rule.Profiles, (string?)rule.LocalAddresses ?? "",
            types.Equals("All", StringComparison.OrdinalIgnoreCase) ? "All" : types,
            interfaces is not (null or Array { Length: 0 }), (string?)rule.ServiceName ?? "");
    }

    public void Add(GuardRule plan)
    {
        dynamic rule = Create("HNetCfg.FWRule");
        rule.Name = plan.Name;
        rule.Description = plan.Owner;
        rule.ApplicationName = plan.Executable;
        rule.Direction = plan.Direction;
        rule.Protocol = plan.Protocol;
        rule.Profiles = plan.Profiles;
        rule.RemoteAddresses = plan.RemoteAddresses;
        rule.Action = plan.Action;
        rule.Enabled = plan.Enabled;
        _policy.Rules.Add(rule);
    }

    public void Remove(string name) => _policy.Rules.Remove(name);
}
