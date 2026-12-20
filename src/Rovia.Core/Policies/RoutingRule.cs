namespace Rovia.Core.Policies;

/// <summary>Describes a language-neutral domain, IP, or process routing rule.</summary>
public sealed record RoutingRule
{
    public string Name { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public bool PrivateIp { get; init; }
    public IReadOnlyList<string> Ports { get; init; } = [];
    public IReadOnlyList<string> Networks { get; init; } = [];
    public IReadOnlyList<string> Protocols { get; init; } = [];
    public IReadOnlyList<string> Inbounds { get; init; } = [];
    public IReadOnlyList<string> RuleSets { get; init; } = [];
    public IReadOnlyList<string> DomainKeywords { get; init; } = [];
    public IReadOnlyList<string> DomainRegex { get; init; } = [];
    public IReadOnlyList<string> Domains       { get; init; } = [];
    public IReadOnlyList<string> DomainSuffixes { get; init; } = [];
    public IReadOnlyList<string> IpCidrs       { get; init; } = [];
    public IReadOnlyList<string> ProcessNames  { get; init; } = [];
    public RouteAction           Action        { get; init; } = RouteAction.Proxy;
}
