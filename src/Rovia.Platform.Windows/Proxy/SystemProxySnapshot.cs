namespace Rovia.Platform.Windows.Proxy;

/// <summary>Current-user Internet proxy settings. Only a single explicit numeric loopback endpoint can be shared.</summary>
public sealed record SystemProxySnapshot(bool Enabled, string? Server, string? Override, string? AutoConfigUrl)
{
    public int? GetLoopbackPort()
    {
        const string prefix = "127.0.0.1:";
        if (!Enabled || !string.IsNullOrEmpty(AutoConfigUrl) || Server?.StartsWith(prefix, StringComparison.Ordinal) != true)
            return null;
        return int.TryParse(Server.AsSpan(prefix.Length), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int port) && port is >= 1 and <= 65535 &&
            Server == $"{prefix}{port}" ? port : null;
    }
}
