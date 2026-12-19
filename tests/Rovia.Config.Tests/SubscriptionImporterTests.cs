using System.Text;
using Rovia.Config.Parsing;
using Rovia.Config.Subscriptions;
using Rovia.Core.Models;

namespace Rovia.Config.Tests;

/// <summary>Validates Base64 subscription parsing and stable node deduplication.</summary>
public sealed class SubscriptionImporterTests
{
    [Fact]
    public void Parse_DefaultsSupportAllProtocolsAndSkipMalformedEntriesInFeeds()
    {
        string vmess = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"id":"11111111-1111-1111-1111-111111111111","add":"example.org","port":"443"}"""));
        string[] links =
        [
            "vless://11111111-1111-1111-1111-111111111111@example.org:443",
            "trojan://example@example.org:443",
            $"vmess://{vmess}",
            "ss://aes-256-gcm:example@example.org:8388"
        ];
        ProxyProtocol[] expected = [ProxyProtocol.Vless, ProxyProtocol.Trojan, ProxyProtocol.Vmess, ProxyProtocol.Shadowsocks];
        Assert.Equal(expected, links.Select(link => ProxyLinkParsers.Parse($" {link} ").Protocol));
        string[] malformed = ["vmess://W10=", "trojan://x@example.org:443?sni=a&sni=b", "ss://aes-256-gcm:x@example.org:0"];
        foreach (string link in malformed)
            Assert.Throws<ProxyLinkParseException>(() => ProxyLinkParsers.Parse(link));

        SubscriptionImporter importer = new(ProxyLinkParsers.CreateDefault());
        SubscriptionImportResult result = importer.Import(string.Join('\n', malformed.Concat(links)));

        Assert.Equal(expected, result.Nodes.Select(node => node.Protocol));
        Assert.Equal(malformed.Length, result.Warnings.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportAsync_RejectsOversizedDownloadsEvenWithoutAContentLength(bool includeLength)
    {
        using HttpClient client = new(new OversizedResponseHandler(includeLength));
        SubscriptionImporter importer = new(ProxyLinkParsers.CreateDefault(), client);

        IOException error = await Assert.ThrowsAnyAsync<IOException>(() => importer.ImportAsync(new("https://example.org/sub")));

        Assert.Contains("4 MiB", error.Message);
    }

    [Fact]
    public void Import_DecodesAndDeduplicatesEntries()
    {
        string link = "vless://11111111-1111-1111-1111-111111111111@example.com:443?security=tls#Node";
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{link}\n{link}"));
        SubscriptionImporter importer = new([new VlessLinkParser()]);

        SubscriptionImportResult result = importer.Import(encoded, "test");

        Assert.Single(result.Nodes);
        Assert.Equal(1, result.DuplicateCount);
        Assert.Equal("test", result.Nodes[0].Metadata["subscriptionSource"]);
    }

    /// <summary>Provides an oversized in-memory feed, optionally with an unknown content length.</summary>
    private sealed class OversizedResponseHandler(bool includeLength) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ByteArrayContent content = new(new byte[4 * 1024 * 1024 + 1]);
            if (!includeLength)
                content.Headers.ContentLength = null;
            return Task.FromResult(new HttpResponseMessage { Content = content });
        }
    }
}
