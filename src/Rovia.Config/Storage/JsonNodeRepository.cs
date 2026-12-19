using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Rovia.Config.Subscriptions;
using Rovia.Core.Abstractions;
using Rovia.Core.Models;

namespace Rovia.Config.Storage;

/// <summary>Persists proxy nodes in a local UTF-8 JSON document.</summary>
public sealed class JsonNodeRepository : INodeRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;
    private readonly ICredentialProtector? _protector;
    private readonly Dictionary<string, ProxyNode> _nodes = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    public JsonNodeRepository(string path, ICredentialProtector? protector = null) : this(path, protector, out _) { }

    private JsonNodeRepository(string path, ICredentialProtector? protector, out IReadOnlyList<ProxyNode> snapshot)
    {
        _path      = Path.GetFullPath(path);
        _protector = protector;
        snapshot = Load(_path);
        if (snapshot.Any(RequiresMigration))
        {
            // Re-read under the writer lock. Migration only needs to seal clear fields.
            string Seal(string value) => protector is null || string.IsNullOrEmpty(value) || protector.IsProtected(value)
                ? value : protector.Protect(value);
            snapshot = ExecuteWrite(() =>
            {
                var migrated = Load(_path).Select(node => TransformCredentials(NormalizeSource(node), Seal)).ToArray();
                AtomicJsonFile.Write(_path, migrated, JsonOptions);
                return migrated;
            });
        }
    }

    public IReadOnlyList<ProxyNode> GetAll()
    {
        lock (_sync)
        {
            RefreshFromDisk();
            return [.. _nodes.Values];
        }
    }

    public ProxyNode? Get(string id)
    {
        lock (_sync)
        {
            RefreshFromDisk();
            return _nodes.GetValueOrDefault(id);
        }
    }

    public void Add(ProxyNode node) => AddRange([node]);

    /// <summary>Upserts a batch in one atomic write without removing nodes omitted from the batch.</summary>
    public void AddRange(IReadOnlyList<ProxyNode> nodes)
    {
        if (nodes.Count == 0)
            return;
        ExecuteWrite(() =>
        {
            RefreshFromDisk();
            foreach (ProxyNode node in nodes)
                _nodes[node.Id] = NormalizeSource(node);
            Save();
            return true;
        });
    }

    public bool Remove(string id)
    {
        return ExecuteWrite(() =>
        {
            RefreshFromDisk();
            bool removed = _nodes.Remove(id);
            if (removed)
                Save();
            return removed;
        });
    }

    public void ReplaceSubscription(string source, IReadOnlyList<ProxyNode> nodes)
    {
        string sourceKey = SubscriptionDefinition.SourceKey(source);
        ExecuteWrite(() =>
        {
            RefreshFromDisk();
            Dictionary<string, ProxyNode> existing = _nodes.Values
                .Where(node => node.Metadata.GetValueOrDefault("subscriptionSource") == sourceKey)
                .ToDictionary(node => node.Id, StringComparer.Ordinal);
            foreach (string id in existing.Keys)
                _nodes.Remove(id);
            foreach (ProxyNode node in nodes)
            {
                ProxyNode replacement = existing.TryGetValue(node.Id, out ProxyNode? previous) && !string.IsNullOrWhiteSpace(previous.Name)
                    ? node with { Name = previous.Name }
                    : node;
                _nodes[replacement.Id] = NormalizeSource(replacement, sourceKey);
            }
            Save();
            return true;
        });
    }

    /// <summary>Reads only planning fields without credential decryption or migration writes.</summary>
    public static IReadOnlyList<ProxyNode> ReadRouteMetadata(string path) =>
        Load(path).Select(RouteMetadata).ToArray();

    private static ProxyNode RouteMetadata(ProxyNode node) => new()
    {
        Id = node.Id, Name = node.Name, Protocol = node.Protocol,
        Transport = node.Transport is null ? null : new TransportOptions(node.Transport.Type)
    };

    /// <summary>Resolve profiles against metadata, then decrypt only matches from that same disk snapshot.</summary>
    public static ProxyNode[] ReadForLaunch(string path, ICredentialProtector protector,
        Func<IReadOnlyList<ProxyNode>, ProxyNode[]> select)
    {
        ArgumentNullException.ThrowIfNull(protector);
        JsonNodeRepository repository = new(path, protector, out var stored);
        Dictionary<string, ProxyNode> byId = new(StringComparer.Ordinal);
        foreach (var node in stored)
            byId[node.Id] = node;
        var selected = select(byId.Values.Select(RouteMetadata).ToArray());
        return selected.Select(node => repository.Unprotect(byId[node.Id])).ToArray();
    }

    private static IReadOnlyList<ProxyNode> Load(string path)
    {
        if (!File.Exists(path))
            return [];
        using FileStream stream = AtomicJsonFile.OpenRead(path);
        try { return JsonSerializer.Deserialize<List<ProxyNode>>(stream, JsonOptions) ?? []; }
        catch (JsonException) { throw new IOException("Unable to read the saved node list."); }
    }

    private void Save() => AtomicJsonFile.Write(_path, _nodes.Values.Select(Protect), JsonOptions);

    private void RefreshFromDisk()
    {
        _nodes.Clear();
        foreach (ProxyNode node in Load(_path).Select(Unprotect))
            _nodes[node.Id] = NormalizeSource(node);
    }

    private static ProxyNode NormalizeSource(ProxyNode node, string? sourceKey = null)
    {
        string? previous = node.Metadata.GetValueOrDefault("subscriptionSource");
        if (sourceKey is null && previous is not null)
            sourceKey = SubscriptionDefinition.SourceKey(previous);
        if (sourceKey is null || sourceKey == previous)
            return node;
        Dictionary<string, string> metadata = new(node.Metadata) { ["subscriptionSource"] = sourceKey };
        return node with { Metadata = metadata };
    }

    private T ExecuteWrite<T>(Func<T> action)
    {
        string mutexId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path)))[..24];
        using Mutex mutex = new(false, $"Rovia.NodeRepository.{mutexId}");
        bool acquired;
        try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
            throw new IOException("Timed out waiting to update the node repository.");
        try
        {
            lock (_sync)
                return action();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private bool RequiresMigration(ProxyNode node)
    {
        if (node.Metadata.TryGetValue("subscriptionSource", out string? source) && SubscriptionDefinition.SourceKey(source) != source)
            return true;
        // Password-only protocols intentionally keep the unused username empty.
        return _protector is not null && node.Credentials is { } credentials &&
               (credentials.Username is { Length: > 0 } username && !_protector.IsProtected(username) ||
                credentials.Password is { Length: > 0 } password && !_protector.IsProtected(password));
    }

    private ProxyNode Protect(ProxyNode node) => TransformCredentials(node, _protector is null ? null : _protector.Protect);
    private ProxyNode Unprotect(ProxyNode node) => TransformCredentials(node, _protector is null ? null : _protector.Unprotect);

    private static ProxyNode TransformCredentials(ProxyNode node, Func<string, string>? transform)
    {
        if (transform is null || node.Credentials is not { } credentials)
            return node;
        return node with
        {
            Credentials = new ProxyCredentials(
                transform(credentials.Username),
                credentials.Password is null ? null : transform(credentials.Password))
        };
    }
}
