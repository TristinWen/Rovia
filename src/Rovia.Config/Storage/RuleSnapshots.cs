using System.Text.Json;

namespace Rovia.Config.Storage;

/// <summary>Explicit, bounded snapshots of routing.json only. An absent policy is distinct from an empty one.</summary>
public sealed class RuleSnapshots(string directory)
{
    public sealed record Entry(string Id, DateTime SavedUtc);
    private readonly string _folder = Path.Combine(directory, "rule-snapshots");
    private readonly string _active = Path.Combine(directory, "routing.json");

    private string FileFor(string id)
    {
        if (!Guid.TryParseExact(id, "N", out var key)) throw new ArgumentException();
        if (Directory.Exists(_folder) && (File.GetAttributes(_folder) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException();
        return Path.Combine(_folder, key.ToString("N") + ".json");
    }

    public Entry[] List()
    {
        if (!Directory.Exists(_folder)) return [];
        var root = new DirectoryInfo(_folder);
        if (root.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        return root.EnumerateFiles("*.json")
            .Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                Guid.TryParseExact(Path.GetFileNameWithoutExtension(f.Name), "N", out _))
            .Select(f => new Entry(Path.GetFileNameWithoutExtension(f.Name), f.LastWriteTimeUtc))
            .OrderByDescending(e => e.SavedUtc).ToArray();
    }

    public string Capture()
    {
        var id = Guid.NewGuid().ToString("N");
        var path = FileFor(id);
        var profile = File.Exists(_active) ? new RuleProfiles(directory).Read() : null;
        if (profile != null && RuleProfiles.Format(profile).Length > 1024 * 1024) throw new InvalidDataException();
        AtomicJsonFile.Write(path, profile, new JsonSerializerOptions
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });
        foreach (var old in List().Where(e => e.Id != id).Skip(11)) File.Delete(FileFor(old.Id));
        return id;
    }

    public void Restore(string id)
    {
        var path = FileFor(id);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        using var stream = AtomicJsonFile.OpenRead(path);
        if (stream.Length > 4 * 1024 * 1024) throw new InvalidDataException();
        var json = new StreamReader(stream).ReadToEnd();
        if (json == "null") new RuleProfiles(directory).Reset();
        else new JsonRoutingConfigurationStore(_active).Write(RuleProfiles.Parse(json));
    }
}
