using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rovia.Runtime.Tasks;

/// <summary>One service alias and its inclusive response budgets in milliseconds.</summary>
public sealed record WorkloadNeed(string Target, int FirstByteMs, int? MaxGapMs = null);

/// <summary>Stores versioned, local workload requirements without resolving or contacting their targets.</summary>
public sealed record WorkloadPlan(int Version, WorkloadNeed[] Needs)
{
    private const int MaxFileBytes = 16 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        MaxDepth = 4
    };

    public void Validate()
    {
        if (Version != 1 || Needs is not { Length: >= 1 and <= 6 })
            throw new ArgumentException("Expected version 1 and one to six workload requirements.");
        HashSet<string> aliases = new(StringComparer.Ordinal);
        foreach (WorkloadNeed need in Needs)
        {
            if (need is null || !Simple(need.Target, 48) || !aliases.Add(need.Target))
                throw new ArgumentException("Workload targets must be distinct service aliases.");
            if (need.FirstByteMs is < 1 or > 30000 || need.MaxGapMs is < 1 or > 5000)
                throw new ArgumentException("Expected first-byte budgets of 1–30000 ms and optional gaps of 1–5000 ms.");
        }
    }

    public static WorkloadPlan Load(string directory, string name)
    {
        CheckName(name);
        if (!Index(Folder(directory)).TryGetValue(name, out string? path))
            throw new FileNotFoundException("Workload plan not found.");
        using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length > MaxFileBytes)
            throw new JsonException("Workload plan exceeds 16 KiB.");
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        try
        {
            ReadOnlyMemory<byte> payload = bytes;
            if (payload.Span.StartsWith(Encoding.UTF8.Preamble))
                payload = payload[Encoding.UTF8.Preamble.Length..];
            using JsonDocument document = JsonDocument.Parse(payload, new() { MaxDepth = Json.MaxDepth });
            RejectDuplicateKeys(document.RootElement);
            WorkloadPlan plan = document.RootElement.Deserialize<WorkloadPlan>(Json) ?? throw new JsonException();
            plan.Validate();
            return plan;
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            throw new JsonException("Invalid workload plan. Check version, aliases and timing budgets.");
        }
    }

    public void Save(string directory, string name)
    {
        CheckName(name);
        WorkloadPlan plan = this with { Needs = Needs?.ToArray() ?? [] };
        plan.Validate();
        string folder = Folder(directory);
        Directory.CreateDirectory(folder);

        // Serialize case-insensitive name resolution across CLI and Desktop, even on case-sensitive volumes.
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToUpperInvariant())))[..24];
        using Mutex writer = new(false, $"Rovia.Workloads.{key}");
        bool acquired;
        try { acquired = writer.WaitOne(TimeSpan.FromSeconds(3)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
            throw new IOException("Workload storage is busy.");
        try
        {
            string path = Index(folder).GetValueOrDefault(name) ?? Path.Combine(folder, name + ".json");
            RejectLink(path);
            string temporary = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp");
            try
            {
                using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(output, plan, Json);
                File.Move(temporary, path, true);
            }
            finally { File.Delete(temporary); }
        }
        finally { writer.ReleaseMutex(); }
    }

    public static string[] List(string directory) => [.. Index(Folder(directory)).Keys];

    private static SortedDictionary<string, string> Index(string folder)
    {
        SortedDictionary<string, string> files = new(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(folder))
            return files;
        foreach (string path in Directory.EnumerateFiles(folder))
        {
            if (!Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
                continue;
            string name = Path.GetFileNameWithoutExtension(path);
            if (!ValidName(name) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                continue;
            if (!files.TryAdd(name, path))
                throw new IOException("Duplicate workload names differ only in case.");
        }
        return files;
    }

    private static string Folder(string directory)
    {
        string folder = Path.Combine(Path.GetFullPath(directory), "workloads");
        RejectLink(folder);
        return folder;
    }

    private static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Workload storage cannot use links.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static void CheckName(string name)
    {
        if (!ValidName(name))
            throw new ArgumentException("Expected a simple workload name of 1–40 letters, digits, hyphens or underscores.");
    }

    private static bool ValidName(string name)
    {
        if (!Simple(name, 40))
            return false;
        string upper = name.ToUpperInvariant();
        return upper is not ("CON" or "PRN" or "AUX" or "NUL") &&
               !(upper.Length == 4 && upper[..3] is "COM" or "LPT" && upper[3] is >= '1' and <= '9');
    }

    private static bool Simple(string? value, int limit) =>
        !string.IsNullOrEmpty(value) && value.Length <= limit && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static void RejectDuplicateKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
                RejectDuplicateKeys(item);
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> keys = new(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!keys.Add(property.Name))
                    throw new JsonException();
                RejectDuplicateKeys(property.Value);
            }
        }
    }
}
