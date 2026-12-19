using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rovia.Core.Policies;

namespace Rovia.Config.Storage;

/// <summary>Manages exact process-name rules without rewriting hand-authored DNS and domain policies.</summary>
public sealed class ApplicationRouteStore(string directory)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    private readonly string _path = Path.GetFullPath(Path.Combine(directory, "applications.json"));

    public static string Validate(string name)
    {
        if (name.Length is < 5 or > 240 || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            name != name.Trim() || name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)))
            throw new ArgumentException("Use an executable name such as example.exe.");
        return name;
    }

    public IReadOnlyDictionary<string, RouteAction> Read()
    {
        Dictionary<string, RouteAction> rules = new(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(_path)) return rules;
        using FileStream file = AtomicJsonFile.OpenRead(_path);
        foreach (var (key, value) in JsonSerializer.Deserialize<Dictionary<string, RouteAction>>(file, Options)
                     ?? throw new InvalidDataException("Application rules are empty."))
            rules.Add(Validate(key), value);
        return rules;
    }

    /// <summary>Serializes desktop and CLI updates, including removals, across processes.</summary>
    public void Set(string name, RouteAction? action)
    {
        Validate(name);
        if (action.HasValue && !Enum.IsDefined(action.Value))
            throw new ArgumentOutOfRangeException(nameof(action));
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())))[..24];
        using Mutex gate = new(false, $"Rovia.Applications.{id}");
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("Application rules are busy.");
        }
        catch (AbandonedMutexException) { }
        try
        {
            Dictionary<string, RouteAction> current = new(Read(), StringComparer.OrdinalIgnoreCase);
            if (action is null) current.Remove(name);
            else current[name] = action.Value;
            AtomicJsonFile.Write(_path, current, Options);
        }
        finally { gate.ReleaseMutex(); }
    }

    public IReadOnlyList<RoutingRule> Merge(IReadOnlyList<RoutingRule> configured)
    {
        // Preserve the user's explicit rule precedence, then handle unmatched applications.
        return [.. configured, .. Read().GroupBy(entry => entry.Value).OrderBy(group => group.Key)
            .Select(group => new RoutingRule
            {
                ProcessNames = group.Select(entry => entry.Key).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                Action = group.Key
            })];
    }
}
