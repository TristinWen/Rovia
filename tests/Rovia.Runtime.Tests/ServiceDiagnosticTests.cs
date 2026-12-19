using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Rovia.Core.Health;
using Rovia.Runtime.Diagnostics;

namespace Rovia.Runtime.Tests;

/// <summary>Exercises transport policy and timings using deterministic handlers and a rejecting loopback proxy.</summary>
public sealed class ServiceDiagnosticTests
{
    private static readonly Uri Target = new("https://inference.example.org/stream");
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);

    [Theory]
    [InlineData("http://example.org/health")]
    [InlineData("https://localhost/")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://example.org:8443/")]
    [InlineData("https://user:pass@example.org/")]
    [InlineData("https://example.org/?token=secret")]
    [InlineData("https://example.org/#secret")]
    public void RefusesNonPublicOrCredentialBearingUrls(string url)
    {
        ServiceTargets settings = new() { Targets = new() { ["ai"] = new(url) } };
        Assert.Throws<ArgumentException>(() => settings.Resolve("ai"));
        Assert.Throws<ArgumentException>(() => settings.Resolve("https://arbitrary.example.org"));
    }

    [Theory]
    [InlineData("http://192.0.2.1:8080")]
    [InlineData("http://localhost:2080")]
    [InlineData("socks5://user:pass@127.0.0.1:2080")]
    [InlineData("http://127.0.0.1:2080/bypass")]
    public void RejectsNonLoopbackOrUnsafeProxies(string url) =>
        Assert.Throws<ArgumentException>(() => DiagnosticHttp.ThroughProxy(new(url)));

    [Theory]
    [InlineData("http")]
    [InlineData("socks5")]
    public async Task ServiceDialIsConfinedToLoopbackProxy(string scheme)
    {
        using TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        ServiceTargets settings = new() { Targets = new() { ["ai"] = Target } };
        Task<ServiceDiagnosticResult> run = new ServiceDiagnostic(settings).RunAsync(
            new Uri($"{scheme}://{proxy.LocalEndpoint}"), "ai", cancellationToken: timeout.Token);
        using (TcpClient connection = await proxy.AcceptTcpClientAsync(timeout.Token))
        {
            NetworkStream socket = connection.GetStream();
            if (scheme == "http")
            {
                using StreamReader reader = new(socket, leaveOpen: true);
                Assert.Equal("CONNECT inference.example.org:443 HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
                while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } header)
                    Assert.DoesNotContain("Authorization", header);
                await socket.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), timeout.Token);
            }
            else
            {
                byte[] hello = new byte[3];
                await socket.ReadExactlyAsync(hello, timeout.Token);
                Assert.Equal(new byte[] { 5, 1, 0 }, hello);
                await socket.WriteAsync(new byte[] { 5, 255 }, timeout.Token);
            }
        }
        ServiceDiagnosticResult result = await run;
        Assert.NotNull(result.ConnectMs);
        Assert.False(result.SampleComplete);
        Assert.Null(result.FirstByteMs);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    [InlineData("socks5")]
    public async Task DefaultDiagnosticsUseTheLoopbackProxyAndNeverResolveAHostLocally(string scheme)
    {
        using TcpListener proxy = new(IPAddress.Loopback, 0);
        proxy.Start();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        var diagnostic = new MultiTargetDiagnostic(DiagnosticHttp.ReachabilityProbe(), [Target]);
        var run = diagnostic.RunAsync(new Uri($"{scheme}://{proxy.LocalEndpoint}"), timeout.Token);
        using (TcpClient connection = await proxy.AcceptTcpClientAsync(timeout.Token))
        {
            NetworkStream socket = connection.GetStream();
            if (scheme == "http")
            {
                using StreamReader reader = new(socket, leaveOpen: true);
                Assert.Equal("CONNECT inference.example.org:443 HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
                while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
                await socket.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), timeout.Token);
            }
            else if (scheme == "https")
            {
                byte[] header = new byte[1];
                await socket.ReadExactlyAsync(header, timeout.Token);
                Assert.Equal(22, header[0]); // TLS handshake, never a plaintext CONNECT.
            }
            else
            {
                byte[] greeting = new byte[3];
                await socket.ReadExactlyAsync(greeting, timeout.Token);
                await socket.WriteAsync(new byte[] { 5, 0 }, timeout.Token);
                byte[] request = new byte[5];
                await socket.ReadExactlyAsync(request, timeout.Token);
                Assert.Equal(3, request[3]); // SOCKS5 domain name, no locally resolved IP.
                byte[] host = new byte[request[4]];
                await socket.ReadExactlyAsync(host, timeout.Token);
                Assert.Equal(Target.Host, Encoding.ASCII.GetString(host));
                await socket.WriteAsync(new byte[] { 5, 4, 0, 1, 0, 0, 0, 0, 0, 0 }, timeout.Token);
            }
        }
        proxy.Stop();
        var result = Assert.Single(await run);
        Assert.False(result.Egress.Success);
        Assert.Null(result.DnsResolved);
        Assert.Empty(result.Addresses);
    }

    [Theory]
    [InlineData(301, "redirect")]
    [InlineData(401, "authentication-required")]
    [InlineData(403, "access-denied")]
    [InlineData(429, "rate-limited")]
    [InlineData(504, "upstream-timeout")]
    [InlineData(503, "service-error")]
    public async Task ReportsStatusWithoutReadingOrExportingSensitiveMetadata(int code, string expected)
    {
        ServiceDiagnosticResult result = await Measure(new Stub((_, _) =>
        {
            HttpResponseMessage response = new((HttpStatusCode)code) { Content = new StringContent("private-body") };
            response.Headers.Add("X-Secret", "private-header");
            return Task.FromResult(response);
        }));
        Assert.Equal(expected, result.Status);
        Assert.Equal(code, result.HttpStatus);
        Assert.Equal(0, result.BytesRead);
        string json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("private", json);
        Assert.DoesNotContain(Target.Host, json);
    }

    [Fact]
    public async Task SamplesSeveralReadsAndDistinguishesAFirstByteCheck()
    {
        ServiceDiagnosticResult stream = await Measure(Feed(new Chunks("abcdef")));
        Assert.Equal("ok", stream.Status);
        Assert.Equal(3, stream.ReadCount);
        Assert.Equal(6, stream.BytesRead);
        Assert.True(stream.FirstByteMs >= stream.HeadersMs);
        Assert.NotNull(stream.LargestGapMs);
        Assert.True(stream.SampleComplete);
        ServiceDiagnosticResult quick = await Measure(Feed(new Chunks("abcdef")), stream: false);
        Assert.Equal(1, quick.BytesRead);
        Assert.Null(quick.LargestGapMs);
        Assert.Equal("no-content", (await Measure(Feed(new Chunks("")))).Status);
        Assert.Equal("single-read", (await Measure(Feed(new Chunks("a")))).Status);
    }

    [Fact]
    public async Task BoundsTheResponseAndDoesNotPretendToHaveReachedEof()
    {
        ServiceDiagnosticResult sample = await Measure(Feed(new MemoryStream(new byte[128 * 1024])));
        Assert.Equal("sample-limit", sample.Status);
        Assert.Equal(64 * 1024, sample.BytesRead);
    }

    [Fact]
    public async Task SeparatesTimeoutStagesAndForwardsCallerCancellation()
    {
        TimeSpan brief = TimeSpan.FromMilliseconds(50);
        Stub Wait() => new(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        });
        Assert.Equal("headers-timeout", (await Measure(Wait(), header: brief)).Status);
        Assert.Equal("first-byte-timeout", (await Measure(Feed(new Chunks("", true)), idle: brief)).Status);
        ServiceDiagnosticResult stalled = await Measure(Feed(new Chunks("ok", true)), idle: brief);
        Assert.Equal("stream-stalled", stalled.Status);
        Assert.NotNull(stalled.LargestGapMs);
        Assert.False(stalled.SampleComplete);
        Assert.Equal("total-timeout", (await Measure(Wait(), total: brief)).Status);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Measure(Wait(), token: new(true)));
    }

    private static Task<ServiceDiagnosticResult> Measure(HttpMessageHandler stub, bool stream = true, TimeSpan? header = null,
        TimeSpan? idle = null, TimeSpan? total = null, CancellationToken token = default) =>
        ServiceDiagnostic.MeasureAsync("ai", Target, stream, notify => { notify(1); return stub; },
            header ?? Budget, idle ?? Budget, total ?? Budget, token);

    private static Stub Feed(Stream body) => new((_, _) =>
        Task.FromResult(new HttpResponseMessage { Content = new StreamContent(body) }));

    /// <summary>Captures the generated GET before returning a synthetic result.</summary>
    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            Assert.Null(request.Headers.Authorization);
            return send(request, token);
        }
    }

    /// <summary>Provides two-byte chunks, then EOF or an interruptible stall.</summary>
    private sealed class Chunks(string text, bool stall = false) : MemoryStream(Encoding.UTF8.GetBytes(text))
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (stall && Position == Length)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, 2)], cancellationToken);
        }
    }
}
