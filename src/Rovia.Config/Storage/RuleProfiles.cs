using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rovia.Core.Policies;

namespace Rovia.Config.Storage;

public sealed class RuleProfiles(string directory)
{
    private readonly string folder = Path.Combine(directory, "rule-profiles");
    private readonly string active = Path.Combine(directory, "routing.json");
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true, WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(null, false) }
    };

    public static RoutingConfiguration Parse(string json)
    {
        if (json.Length > 1024 * 1024) throw new InvalidDataException();
        using var document = JsonDocument.Parse(json.TrimStart('\uFEFF'));
        var profile = V2RayNRules.Convert(document.RootElement) ??
            document.RootElement.Deserialize<RoutingConfiguration>(Options) ?? throw new InvalidDataException();
        Validate(profile);
        return profile;
    }

    public static string Format(RoutingConfiguration config) => JsonSerializer.Serialize(config, Options);

    public static void Validate(RoutingConfiguration config)
    {
        if (config.DomainStrategy is not ("as_is" or "prefer_ipv4" or "prefer_ipv6" or "ipv4_only" or "ipv6_only"))
            throw new InvalidDataException();
        if (config.Rules == null || config.Rules.Count > 512 || config.Dns == null ||
            config.Dns.RemoteResolver is not { IsAbsoluteUri: true, Scheme: "https" or "tls" or "udp", UserInfo: "" } ||
            string.IsNullOrWhiteSpace(config.Dns.LocalResolver) || config.Name == null ||
            config.Name.Length > 64 || config.Name.Any(char.IsControl)) throw new InvalidDataException();
        foreach (var row in config.Rules) RulePolicy.Validate(row);
    }

    // Never use user-provided display names as paths.
    private string FileFor(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64 || name.Any(char.IsControl))
            throw new ArgumentException("Invalid profile name.");
        string id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name)));
        return Path.Combine(folder, id + ".json");
    }

    public RoutingConfiguration Read(string? name = null)
    {
        string file = name == null ? active : FileFor(name);
        if (name == null && !File.Exists(file)) return new();
        if (new FileInfo(file).Length > 4 * 1024 * 1024) throw new InvalidDataException();
        return Parse(File.ReadAllText(file));
    }

    public string[] Names() => !Directory.Exists(folder) ? [] :
        Directory.EnumerateFiles(folder, "*.json").Select(path => Parse(File.ReadAllText(path)))
            .OrderBy(p => p.Order).ThenBy(p => p.Name).Select(p => p.Name).ToArray();

    public void Save(RoutingConfiguration config, bool activate)
    {
        Validate(config);
        if (Format(config).Length > 1024 * 1024) throw new InvalidDataException();
        new JsonRoutingConfigurationStore(FileFor(config.Name)).Write(config);
        if (activate) new JsonRoutingConfigurationStore(active).Write(config);
    }

    // Include application overrides after the editor rows. Disabled rows retain their original row numbers.
    public RoutingConfiguration AnalysisPolicy(RoutingConfiguration policy)
    {
        Validate(policy);
        return policy with { Rules = new ApplicationRouteStore(directory).Merge(policy.Rules) };
    }

    public void Remove(string name) => File.Delete(FileFor(name));
    public void Reset() => File.Delete(active);

    public static RoutingConfiguration Preset(bool bypassChina)
    {
        List<RoutingRule> rules = [new() { Name = "Block QUIC", Networks = ["udp"], Ports = ["443"], Action = RouteAction.Block }];
        if (bypassChina) rules.Add(new() { Name = "Google", RuleSets = ["geosite:google"] });
        rules.Add(new() { Name = "LAN", PrivateIp = true, Action = RouteAction.Direct });
        rules.Add(new() { Name = "Local domains", DomainSuffixes = [".local", ".lan"], Domains = ["localhost"], Action = RouteAction.Direct });
        if (bypassChina)
        {
            rules.Add(new() { Name = "CN IP", RuleSets = ["geoip:cn"], Action = RouteAction.Direct });
            rules.Add(new() { Name = "CN domains", RuleSets = ["geosite:cn"], Action = RouteAction.Direct });
        }
        return new() { Name = bypassChina ? "Bypass CN" : "Global", Rules = rules };
    }
}
