using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using Rovia.Config.Storage;
using Rovia.Core.Abstractions;

namespace Rovia.Config.Subscriptions;

/// <summary>Persists subscription definitions atomically in a UTF-8 JSON document.</summary>
public sealed class JsonSubscriptionStore(string path, ICredentialProtector? protector = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path = Path.GetFullPath(path);

    public IReadOnlyList<SubscriptionDefinition> GetAll()
    {
        IReadOnlyList<SubscriptionDefinition> definitions = Load(out bool migrate);
        if (!migrate)
            return definitions;
        return ExecuteWrite(() =>
        {
            IReadOnlyList<SubscriptionDefinition> current = Load(out bool stillRequired);
            if (stillRequired)
                Save(current);
            return current;
        });
    }

    private IReadOnlyList<SubscriptionDefinition> Load(out bool migrate)
    {
        migrate = false;
        if (!File.Exists(_path))
            return [];
        using FileStream stream = AtomicJsonFile.OpenRead(_path);
        try
        {
            JsonArray records = JsonNode.Parse(stream)?.AsArray() ?? [];
            migrate = DecodeSources(records);
            return records.Deserialize<List<SubscriptionDefinition>>(JsonOptions) ?? [];
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or
                                      Win32Exception or CryptographicException or ArgumentException)
        {
            throw new IOException("Unable to read subscription data for the current user.");
        }
    }

    private bool DecodeSources(JsonArray records)
    {
        bool migrate = false;
        foreach (JsonNode? record in records)
        {
            if (record?["Source"]?.GetValue<string>() is not { } source)
                throw new IOException("Missing subscription source.");
            if (protector is not null && protector.IsProtected(source))
                source = protector.Unprotect(source);
            else if (protector is not null)
                migrate = true;
            if (!Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
                throw new IOException("Invalid subscription source or missing credential protector.");
            record["Source"] = source;
            migrate |= RedactUrlError(record);
        }
        return migrate;
    }

    private static bool RedactUrlError(JsonNode record)
    {
        if (record["LastError"]?.GetValue<string>().Contains("://", StringComparison.Ordinal) != true)
            return false;
        record["LastError"] = "Subscription refresh failed.";
        return true;
    }

    public void Upsert(SubscriptionDefinition definition)
    {
        ExecuteWrite(() =>
        {
            Dictionary<string, SubscriptionDefinition> definitions = Load(out _).ToDictionary(item => item.Id, StringComparer.Ordinal);
            definitions[definition.Id] = definition;
            Save(definitions.Values);
            return true;
        });
    }

    public bool Remove(string id)
    {
        return ExecuteWrite(() =>
        {
            List<SubscriptionDefinition> definitions = [.. Load(out _)];
            bool removed = definitions.RemoveAll(item => item.Id == id) > 0;
            if (removed)
                Save(definitions);
            return removed;
        });
    }

    private void Save(IEnumerable<SubscriptionDefinition> definitions)
    {
        JsonArray records = JsonSerializer.SerializeToNode(definitions, JsonOptions)!.AsArray();
        foreach (JsonNode? record in records)
        {
            RedactUrlError(record!);
            if (protector is not null)
                record!["Source"] = protector.Protect(record["Source"]!.GetValue<string>());
        }
        AtomicJsonFile.Write(_path, records, JsonOptions);
    }

    private T ExecuteWrite<T>(Func<T> action)
    {
        string mutexId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path)))[..24];
        using Mutex mutex = new(false, $"Rovia.SubscriptionStore.{mutexId}");
        bool acquired;
        try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
            throw new IOException("Timed out waiting to update the subscription store.");
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }
}
