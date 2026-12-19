using System.Net;
using System.Net.Sockets;
using System.Text;
using Rovia.Core.Health;
using Rovia.Core.Models;

namespace Rovia.Core.Tests;

/// <summary>Validates warmed latency and bounded throughput measurement through an HTTP proxy.</summary>
public sealed class HttpProxyPerformanceProbeTests
{
    [Fact]
    public async Task MeasureAsync_ReportsLatencyAndBoundedDownload()
    {
        await using LocalServer server = new("bounded");
        using HttpProxyPerformanceProbe probe = new(
            new(server.Endpoint, "latency"), new(server.Endpoint, "download"),
            latencySamples: 2, maximumBytes: 4096, maximumDownloadDuration: TimeSpan.FromSeconds(1), timeout: TimeSpan.FromSeconds(5));

        ProxyPerformance result = await probe.MeasureAsync(server.Endpoint);
        Assert.NotNull(result.LatencyMs);
        Assert.True(result.DownloadMbps > 0);
        Assert.Equal(4096, result.DownloadedBytes);
    }

    [Theory]
    [InlineData("stall-headers")]
    [InlineData("stall-body")]
    public async Task DownloadDeadlinePreservesLatencyDuringStalls(string scenario)
    {
        await using LocalServer server = new(scenario);
        using var probe = server.CreateProbe(TimeSpan.FromMilliseconds(350));
        var result = await probe.MeasureAsync(server.Endpoint).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.True(server.Stalled.Task.IsCompleted);
        Assert.NotNull(result.LatencyMs);
        Assert.Null(result.DownloadMbps);
        Assert.Contains("timed out", result.Message);
    }

    [Theory]
    [InlineData("stall-latency")]
    [InlineData("stall-body")]
    public async Task CallerCancellationPropagatesDuringEitherPhase(string scenario)
    {
        await using LocalServer server = new(scenario);
        using var probe = server.CreateProbe(TimeSpan.FromSeconds(10));
        using CancellationTokenSource stop = new();
        var pending = probe.MeasureAsync(server.Endpoint, stop.Token);
        await server.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task DisablesCookieReplayAndDoesNotFollowRedirects()
    {
        await using LocalServer server = new("redirect");
        using var probe = server.CreateProbe(TimeSpan.FromSeconds(2));
        var result = await probe.MeasureAsync(server.Endpoint);
        Assert.NotNull(result.LatencyMs);
        Assert.Null(result.DownloadMbps);
        Assert.False(server.CookieSeen);
        Assert.False(server.RedirectFollowed);
    }

    /// <summary>Exercises the real HTTP stack against a loopback-only listener.</summary>
    private sealed class LocalServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _server;
        public Uri Endpoint { get; }
        public bool CookieSeen { get; private set; }
        public bool RedirectFollowed { get; private set; }
        public TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LocalServer(string scenario)
        {
            _listener.Start();
            Endpoint = new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
            _server = ServeScenarioAsync(scenario, _stop.Token);
        }

        public HttpProxyPerformanceProbe CreateProbe(TimeSpan budget) =>
            new(new(Endpoint, "latency"), new(Endpoint, "download"), latencySamples: 1, maximumDownloadDuration: budget);

        private async Task ServeScenarioAsync(string scenario, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(token);
                await using NetworkStream stream = client.GetStream();
                using StreamReader reader = new(stream, Encoding.ASCII, leaveOpen: true);
                string request = await reader.ReadLineAsync(token) ?? "";
                while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
                    CookieSeen |= line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase);
                RedirectFollowed |= request.Contains("/unexpected");
                if (scenario == "stall-latency" || request.Contains("/download") && scenario.StartsWith("stall-"))
                {
                    if (scenario == "stall-body")
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 512\r\n\r\nx"u8.ToArray(), token);
                    Stalled.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    break;
                }
                if (scenario == "bounded" && request.Contains("/download"))
                {
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 8192\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                    await stream.WriteAsync(new byte[8192], token);
                    continue;
                }
                string response = request.Contains("/download")
                    ? $"HTTP/1.1 302 Found\r\nLocation: {Endpoint}unexpected"
                    : "HTTP/1.1 200 OK\r\nSet-Cookie: test=private; Path=/";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _server; }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
            _stop.Dispose();
        }
    }
}
