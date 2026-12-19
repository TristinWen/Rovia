using System.Security.Cryptography;
using System.Text;

namespace Rovia.Config.Subscriptions;

/// <summary>Describes a persisted proxy subscription provider.</summary>
public sealed record SubscriptionDefinition
{
    public string          Id              { get; init; } = Guid.NewGuid().ToString("N");
    public string          Name            { get; init; } = string.Empty;
    public Uri             Source          { get; init; } = null!;
    public bool            Enabled         { get; init; } = true;
    public TimeSpan        RefreshInterval { get; init; } = TimeSpan.FromHours(6);
    public DateTimeOffset? LastRefreshedAt { get; init; }
    public string?         LastError       { get; init; }

    public override string ToString() => $"Subscription {Id}";

    /// <summary>Matches the original CLI provider ID without persisting its access URL on every node.</summary>
    public static string SourceId(Uri source) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.ToString())))[..24].ToLowerInvariant();

    internal static string SourceKey(string source) =>
        source.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
        Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https" ? SourceId(uri) : source;
}
