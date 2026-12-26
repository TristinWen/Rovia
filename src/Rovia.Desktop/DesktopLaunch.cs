using System.Security.Cryptography;
using System.Text;

namespace Rovia.Desktop;

/// <summary>Only an explicit connection request can start a detached host.</summary>
internal sealed record DesktopLaunch(bool Tray = false, bool Connect = false, bool Stable = false,
    string? NodeId = null, string Mode = "system-proxy")
{
    public static DesktopLaunch? Parse(string[] arguments, string? mode)
    {
        string selected = string.IsNullOrWhiteSpace(mode) ? "system-proxy" : mode.ToLowerInvariant();
        var request = new DesktopLaunch();
        for (int i = 0; i < arguments.Length; i++)
        {
            switch (arguments[i])
            {
                case "--start-in-tray" when !request.Tray:
                    request = request with { Tray = true };
                    break;
                case "--connect-auto" when !request.Connect:
                    request = request with { Connect = true };
                    break;
                case "--stable" when !request.Stable:
                    request = request with { Stable = true };
                    break;
                case "--connect" when !request.Connect && i + 1 < arguments.Length:
                    string id = arguments[++i];
                    if (string.IsNullOrWhiteSpace(id) || id.StartsWith('-')) return null;
                    request = request with { Connect = true, NodeId = id };
                    break;
                default:
                    return null;
            }
        }
        if (request.Stable && (!request.Connect || request.NodeId != null)) return null;
        if (selected is "tun" or "tun-proxy" or "system-proxy") return request with { Mode = selected };
        return request.Connect ? null : request;
    }

    // Accept the opaque route handle from `list --json` as well as a saved ID.
    public bool Matches(string id) => NodeId == id || NodeId?.StartsWith("route_", StringComparison.Ordinal) == true &&
        NodeId == "route_" + Digest(id.Split('@', 2)[0]);

    // A non-elevated tray and the explicit management window use separate activation signals.
    public static string ActivationName(string directory, bool administrator = false) =>
        @"Local\Rovia.Desktop." + (administrator ? "Admin." : "User.") +
        Digest(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).ToUpperInvariant());

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24].ToLowerInvariant();
}
