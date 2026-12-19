using System.Diagnostics;

namespace Rovia.Runtime.Diagnostics;

/// <summary>Named public health endpoints owned or trusted by the operator.</summary>
public sealed record ServiceTargets
{
    public Dictionary<string, Uri> Targets { get; init; } = [];

    public Uri Resolve(string alias)
    {
        if (string.IsNullOrEmpty(alias) || alias.Length > 48 ||
            !alias.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            Targets is null || !Targets.TryGetValue(alias, out Uri? target) || !DiagnosticHttp.IsService(target))
            throw new ArgumentException("Expected a configured service alias and public HTTPS health endpoint.");
        return target;
    }
}

/// <summary>Safe measurements only. FirstByteMs measures the first response body byte, not a model token.</summary>
public sealed record ServiceDiagnosticResult(
    string Target, bool Stream, string Status, int? HttpStatus, double? ConnectMs, double? HeadersMs,
    double? FirstByteMs, double? LargestGapMs, double TotalMs, int BytesRead, int ReadCount, bool SampleComplete);

/// <summary>Samples a bounded unauthenticated HTTPS response through the active Rovia proxy.</summary>
public sealed class ServiceDiagnostic(ServiceTargets targets)
{
    private const int SampleBytes = 64 * 1024;
    private static readonly TimeSpan HeaderBudget = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan IdleBudget   = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TotalBudget  = TimeSpan.FromSeconds(30);

    public Task<ServiceDiagnosticResult> RunAsync(Uri proxy, string alias, bool stream = false, CancellationToken cancellationToken = default)
    {
        Uri target = targets.Resolve(alias);
        return MeasureAsync(alias, target, stream, callback => DiagnosticHttp.ThroughProxy(proxy, callback),
            HeaderBudget, IdleBudget, TotalBudget, cancellationToken);
    }

    internal static async Task<ServiceDiagnosticResult> MeasureAsync(string alias, Uri target, bool stream,
        Func<Action<double>, HttpMessageHandler> handler, TimeSpan headerBudget, TimeSpan idleBudget, TimeSpan totalBudget,
        CancellationToken cancellationToken = default)
    {
        Stopwatch clock = Stopwatch.StartNew();
        double? connected = null, headers = null, first = null, gap = null, lastRead = null;
        int? statusCode = null;
        int bytes = 0, reads = 0;
        ServiceDiagnosticResult Report(string status, bool complete = false) =>
            new(alias, stream, status, statusCode, connected, headers, first, gap, clock.Elapsed.TotalMilliseconds, bytes, reads, complete);

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(totalBudget);
        using CancellationTokenSource stage = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using HttpClient client = new(handler(ms => connected = ms)) { Timeout = Timeout.InfiniteTimeSpan };
        using HttpRequestMessage request = new(HttpMethod.Get, target);
        try
        {
            stage.CancelAfter(headerBudget);
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stage.Token);
            headers = clock.Elapsed.TotalMilliseconds;
            statusCode = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
                return Report(Classify(statusCode.Value));

            stage.CancelAfter(idleBudget);
            await using Stream body = await response.Content.ReadAsStreamAsync(stage.Token);
            byte[] buffer = new byte[stream ? 4096 : 1];
            while (bytes < SampleBytes)
            {
                int read = await body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, SampleBytes - bytes)), stage.Token);
                if (read == 0)
                    return reads switch
                    {
                        0 => Report("no-content"),
                        1 => Report("single-read"),
                        _ => Report("ok", true)
                    };
                double now = clock.Elapsed.TotalMilliseconds;
                first ??= now;
                if (lastRead.HasValue)
                    gap = Math.Max(gap ?? 0, now - lastRead.Value);
                lastRead = now;
                reads++;
                bytes += read;
                if (!stream)
                    return Report("ok", true);
                stage.CancelAfter(idleBudget);
            }
            return Report("sample-limit", true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (deadline.IsCancellationRequested)
                return Report("total-timeout");
            if (headers is null)
                return Report(connected is null ? "connect-timeout" : "headers-timeout");
            if (lastRead is null)
                return Report("first-byte-timeout");
            gap = Math.Max(gap ?? 0, clock.Elapsed.TotalMilliseconds - lastRead.Value);
            return Report("stream-stalled");
        }
        catch (HttpRequestException error)
        {
            return Report(error.HttpRequestError switch
            {
                HttpRequestError.SecureConnectionError => "tls-failed",
                HttpRequestError.ProxyTunnelError => "proxy-tunnel-failed",
                _ => "connection-failed"
            });
        }
        catch (IOException)
        {
            return Report(headers is null ? "connection-failed" : "stream-interrupted");
        }
    }

    private static string Classify(int code) => code switch
    {
        401 or 407 => "authentication-required",
        403 or 451 => "access-denied",
        404 => "not-found",
        429 => "rate-limited",
        408 or 504 => "upstream-timeout",
        >= 300 and < 400 => "redirect",
        >= 500 => "service-error",
        _ => "http-error"
    };
}
