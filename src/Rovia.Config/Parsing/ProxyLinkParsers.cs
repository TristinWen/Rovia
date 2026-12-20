using System.Text.Json;
using Rovia.Core.Models;

namespace Rovia.Config.Parsing;

/// <summary>Shares protocol selection and validation across CLI, Desktop and subscription imports.</summary>
public static class ProxyLinkParsers
{
    public static IProxyLinkParser[] CreateDefault() =>
        [new VlessLinkParser(), new TrojanLinkParser(), new VmessLinkParser(), new ShadowsocksLinkParser(), new QuicLinkParser()];

    public static ProxyNode Parse(string input)
    {
        string link = input.Trim();
        IProxyLinkParser parser = CreateDefault().FirstOrDefault(item => item.CanParse(link))
            ?? throw new ProxyLinkParseException("Expected a VLESS, Trojan, VMess Shadowsocks, Hysteria2 or TUIC v5 share link.");
        return Parse(parser, link);
    }

    internal static ProxyNode Parse(IProxyLinkParser parser, string link)
    {
        try
        {
            ProxyNode node = parser.Parse(link);
            if (string.IsNullOrWhiteSpace(node.Host) || node.Port is < 1 or > 65535)
                throw new ProxyLinkParseException("The share link must contain a valid host and port.");
            return node;
        }
        catch (ProxyLinkParseException) { throw; }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException or InvalidOperationException)
        {
            // A malformed query or non-object JSON value must not abort the entire subscription.
            throw new ProxyLinkParseException("The share link contains malformed parameters.");
        }
    }
}
