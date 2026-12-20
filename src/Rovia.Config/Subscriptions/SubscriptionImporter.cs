using System.Security.Cryptography;
using System.Text;
using Rovia.Config.Parsing;
using Rovia.Core.Models;

namespace Rovia.Config.Subscriptions;

/// <summary>Downloads, decodes, parses, and deduplicates proxy subscription entries.</summary>
public sealed class SubscriptionImporter(IEnumerable<IProxyLinkParser> parsers, HttpClient? httpClient = null)
{
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { UseCookies = false });
    private readonly IReadOnlyList<IProxyLinkParser> _parsers = [.. parsers];
    private readonly HttpClient _httpClient = httpClient ?? SharedClient;

    public async Task<SubscriptionImportResult> ImportAsync(Uri source, CancellationToken cancellationToken = default)
    {
        if (!source.IsAbsoluteUri || source.Scheme is not ("http" or "https"))
            throw new SubscriptionImportException("Subscription URL must use HTTP or HTTPS.");

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using HttpResponseMessage response = await _httpClient.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            string content = await ReadContentAsync(response.Content, timeout.Token);
            SubscriptionImportResult result = Import(content, source.ToString());
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Nodes.Count == 0)
                throw new SubscriptionImportException("The subscription contained no valid supported nodes.");
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionImportException("Subscription download timed out.");
        }
        catch (HttpRequestException error) when (error.StatusCode is { } status)
        {
            throw new SubscriptionImportException($"Subscription download failed (HTTP {(int)status}).");
        }
        catch (Exception error) when (error is HttpRequestException or (IOException and not SubscriptionImportException))
        {
            // Transport errors can include the request URL and provider credentials.
            throw new SubscriptionImportException("Subscription download failed.");
        }
    }

    private static async Task<string> ReadContentAsync(HttpContent content, CancellationToken cancellationToken)
    {
        const string tooLarge = "Subscription exceeds the 4 MiB download limit.";
        if (content.Headers.ContentLength > MaxResponseBytes)
            throw new SubscriptionImportException(tooLarge);

        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + count > MaxResponseBytes)
                throw new SubscriptionImportException(tooLarge);
            buffer.Write(chunk, 0, count);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimStart('\uFEFF');
    }

    public SubscriptionImportResult Import(string content, string source = "manual")
    {
        string sourceKey = SubscriptionDefinition.SourceKey(source);
        using StringReader reader = new(TryDecodeBase64(content.Trim()).TrimStart('\uFEFF'));
        List<ProxyNode> nodes = [];
        List<string> warnings = [];
        HashSet<string> fingerprints = new(StringComparer.Ordinal);
        int duplicates = 0;
        while (reader.ReadLine() is { } raw)
        {
            string line = raw.Trim();
            if (line.Length == 0)
                continue;
            IProxyLinkParser? parser = _parsers.FirstOrDefault(candidate => candidate.CanParse(line));
            if (parser is null)
            {
                warnings.Add("Skipped an unsupported subscription entry.");
                continue;
            }
            try
            {
                ProxyNode parsed = ProxyLinkParsers.Parse(parser, line);
                string fingerprint = Fingerprint(parsed);
                if (!fingerprints.Add(fingerprint))
                {
                    duplicates++;
                    continue;
                }
                Dictionary<string, string> metadata = new(parsed.Metadata, StringComparer.OrdinalIgnoreCase)
                {
                    ["subscriptionSource"] = sourceKey,
                    ["fingerprint"]        = fingerprint
                };
                nodes.Add(parsed with { Id = fingerprint[..24], Metadata = metadata });
            }
            catch (ProxyLinkParseException)
            {
                warnings.Add("Skipped an invalid subscription entry.");
            }
        }
        return new(nodes, duplicates, warnings);
    }

    private static string TryDecodeBase64(string value)
    {
        if (value.Contains("://", StringComparison.Ordinal))
            return value;
        try
        {
            string normalized = value.Replace('-', '+').Replace('_', '/');
            normalized = normalized.PadRight((normalized.Length + 3) / 4 * 4, '=');
            return Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
        }
        catch (FormatException)
        {
            return value;
        }
    }

    private static string Fingerprint(ProxyNode node)
    {
        string canonical = $"{node.Protocol}|{node.Host.ToLowerInvariant()}|{node.Port}|{node.Credentials.Username}|{node.Transport?.Type}|{node.Transport?.Path}";
        if (node.Quic is not null)
            canonical += $"|{node.Credentials.Password}|{node.Tls?.ServerName}|{System.Text.Json.JsonSerializer.Serialize(node.Quic)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}

/// <summary>Reports a safe provider error without the request URL or response content.</summary>
internal sealed class SubscriptionImportException(string message) : IOException(message);
