using Rovia.Core.Models;

namespace Rovia.Core.Routing;

/// <summary>Selects explicitly grouped transport alternatives without inventing server capabilities.</summary>
public static class FallbackCandidateSelector
{
    public const string GroupMetadataKey = "rovia-fallback-group";

    // Apply preference only to the already eligible candidates. Preserve their relative score order.
    public static IReadOnlyList<ProxyNode> ForStableStartup(IReadOnlyList<ProxyNode> eligible, string? preferredId) =>
        string.IsNullOrWhiteSpace(preferredId) ? eligible :
            eligible.OrderByDescending(n => n.Id == preferredId).ToArray();

    public static IReadOnlyList<ProxyNode> ForManualSelection(ProxyNode primary, IReadOnlyList<ProxyNode> nodes)
    {
        if (!primary.Metadata.TryGetValue(GroupMetadataKey, out string? group) || string.IsNullOrWhiteSpace(group))
            return [primary];

        return nodes
            .Where(node => node.Id == primary.Id ||
                           node.Metadata.TryGetValue(GroupMetadataKey, out string? candidateGroup) &&
                           candidateGroup.Equals(group, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(node => node.Id == primary.Id)
            .ThenBy(node => node.Id, StringComparer.Ordinal)
            .ToArray();
    }
}
