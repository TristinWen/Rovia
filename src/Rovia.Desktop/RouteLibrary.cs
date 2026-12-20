using Rovia.Config.Parsing;
using Rovia.Config.Storage;
using Rovia.Config.Subscriptions;
using Rovia.Core.Abstractions;
using Rovia.Core.Models;
using Rovia.Platform.Windows.Security;

namespace Rovia.Desktop;

/// <summary>Only exposes fields needed to render, select and diagnose a saved route.</summary>
internal sealed record RouteItem(string Id, string Name, string Host, int Port, string Protocol, string? Probe = null)
{
    public string Endpoint => $"{Host}:{Port}";
    public bool Offline => Probe == "unreachable";
    public bool Reachable => Probe is not null and not "unreachable" and not "unknown";

    public static RouteItem From(ProxyNode node) => new(node.Id,
        string.IsNullOrWhiteSpace(node.Name) ? node.Host : node.Name, node.Host, node.Port, node.Protocol switch
        {
            ProxyProtocol.Vless => "VLESS",
            ProxyProtocol.Vmess => "VMess",
            ProxyProtocol.Tuic => "TUIC",
            ProxyProtocol.Hysteria2 => "Hysteria2",
            _ => node.Protocol.ToString()
        });

    public bool Matches(string query) =>
        Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Protocol.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Endpoint.Contains(query, StringComparison.OrdinalIgnoreCase);

    // A temporary resolved transport gets an "@address" suffix in the host.
    public bool IsActive(string? nodeId) => nodeId == Id || nodeId?.StartsWith(Id + "@", StringComparison.Ordinal) == true;
}

/// <summary>Runs JSON, credential protection and subscription parsing away from the UI thread.</summary>
internal sealed class RouteLibrary
{
    private readonly Lazy<JsonNodeRepository> _nodes;
    private readonly Lazy<JsonSubscriptionStore> _providers;
    private readonly SubscriptionImporter _importer;

    public RouteLibrary(string directory, ICredentialProtector? protector = null, HttpClient? http = null)
    {
        protector ??= new WindowsCredentialProtector();
        _nodes = new(() => new(Path.Combine(directory, "nodes.json"), protector));
        _providers = new(() => new(Path.Combine(directory, "subscriptions.json"), protector));
        _importer = new(ProxyLinkParsers.CreateDefault(), http);
    }

    public Task<RouteItem[]> LoadAsync() =>
        Task.Run(() => _nodes.Value.GetAll().Select(RouteItem.From).ToArray());

    public Task<RouteItem> ImportLinkAsync(string link) => Task.Run(() =>
    {
        ProxyNode node = ProxyLinkParsers.Parse(link);
        _nodes.Value.Add(node);
        return RouteItem.From(node);
    });

    public Task<bool> RemoveAsync(string id) => Task.Run(() => _nodes.Value.Remove(id));

    public Task<(int Count, int Skipped)> ImportSubscriptionAsync(Uri source, bool schedule, CancellationToken token) =>
        Task.Run(async () =>
        {
            SubscriptionImportResult result;
            if (schedule)
            {
                string id = SubscriptionDefinition.SourceId(source);
                SubscriptionDefinition provider = _providers.Value.GetAll().FirstOrDefault(item => item.Id == id)
                    ?? new() { Id = id, Source = source, Name = source.Host };
                SubscriptionRefreshService service = new(_providers.Value, _nodes.Value, _importer);
                result = await service.RefreshAsync(provider with { Enabled = true }, token);
            }
            else
            {
                result = await _importer.ImportAsync(source, token);
                token.ThrowIfCancellationRequested();
                _nodes.Value.AddRange(result.Nodes);
            }
            return (result.Nodes.Count, result.DuplicateCount + result.Warnings.Count);
        }, token);
}
