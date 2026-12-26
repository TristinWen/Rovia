using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Rovia.Core.Models;
using Rovia.Platform.Windows.Proxy;
using Rovia.Runtime.Tasks;

#pragma warning disable CA2252, CA1416 // .NET 8 QUIC is preview. Gate at runtime.
namespace Rovia.Platform.Windows.Tests;

/// <summary>Exercise the real task environment and TCP collector against private loopback sinks.
/// No public DNS, system proxy, TUN or firewall changes. A local bypass is not evidence of WAN egress.</summary>
public sealed class TaskLeakCanaryTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public async Task ProxyAwareAndOptOutClients(bool ipv6, bool bypass, bool descendant)
    {
        if (!OperatingSystem.IsWindows() || ipv6 && !Socket.OSSupportsIPv6) return;
        using TcpListener sink = new(ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0);
        sink.Start();
        await RunAsync(sink.LocalEndpoint, bypass ? "opt-out" : "default", descendant, null,
            async (proxy, route, token) =>
            {
                using var client = await (bypass ? sink : proxy).AcceptTcpClientAsync(token);
                using var reader = new StreamReader(client.GetStream());
                string? first = await reader.ReadLineAsync(token);
                string path = bypass ? "/canary" : $"http://{sink.LocalEndpoint}/canary";
                Assert.Equal($"GET {path} HTTP/1.1", first);
                Assert.False((bypass ? proxy : sink).Pending());
                if (!bypass)
                {
                    using var owner = Process.GetCurrentProcess();
                    var status = new BackendStatus(true, owner.Id, "fixture", new Uri($"http://{proxy.LocalEndpoint}"))
                        { ProcessStartedUtcTicks = owner.StartTime.ToUniversalTime().Ticks };
                    int source = ((IPEndPoint)client.Client.RemoteEndPoint!).Port;
                    Assert.True(WindowsTaskPathGuard.Verify(status, source));
                    Assert.False(WindowsTaskPathGuard.Verify(status with { ProcessStartedUtcTicks = 1 }, source));
                }
                var sample = WindowsTaskPath.Sample(route);
                Assert.NotNull(sample);
                Assert.Equal(!bypass, sample.Expected);
                Assert.Equal(bypass, sample.OtherLoopback);
                Assert.False(sample.OffLoopback);
                if (descendant) Assert.True(sample.Descendants > 0);
                await client.GetStream().WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultHttpClientDoesNotRetryDirectlyAfterProxyDrop(bool ipv6)
    {
        if (!OperatingSystem.IsWindows() || ipv6 && !Socket.OSSupportsIPv6) return;
        using TcpListener sink = new(ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0);
        sink.Start();
        await RunAsync(sink.LocalEndpoint, "drop", true, null, async (proxy, _, token) =>
        {
            using var connection = await proxy.AcceptTcpClientAsync(token);
            using var reader = new StreamReader(connection.GetStream());
            Assert.Equal($"GET http://{sink.LocalEndpoint}/canary HTTP/1.1", await reader.ReadLineAsync(token));
            proxy.Stop();
            connection.LingerState = new LingerOption(true, 0);
        });
        // Check after the descendant exits, including retries that closed before we could sample them.
        Assert.False(sink.Pending());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UdpDnsCanBypassTcpEvidence(bool ipv6)
    {
        if (!OperatingSystem.IsWindows() || ipv6 && !Socket.OSSupportsIPv6) return;
        using var sink = new UdpClient(new IPEndPoint(ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0));
        await RunAsync(sink.Client.LocalEndPoint!, "dns", true, null, async (proxy, route, token) =>
        {
            var message = await sink.ReceiveAsync(token);
            Assert.Equal("123401000001000000000000047465737407696E76616C69640000010001", Convert.ToHexString(message.Buffer));
            AssertNoTcp(proxy, route);
            await sink.SendAsync(new byte[1], message.RemoteEndPoint, token);
        });
    }

    [Fact]
    public async Task QuicCanBypassTcpEvidence()
    {
        if (!OperatingSystem.IsWindows() || !QuicListener.IsSupported || !QuicConnection.IsSupported) return;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(2));
        // Schannel needs a temporary key container. Dispose it after the listener, without installing a trust root.
        using var certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx));
        await using var sink = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0), ApplicationProtocols = [new("rovia-test")],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultCloseErrorCode = 1, DefaultStreamErrorCode = 2, MaxInboundBidirectionalStreams = 1,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate, ApplicationProtocols = [new("rovia-test")]
                }
            })
        });
        await RunAsync(sink.LocalEndPoint, "quic", true, certificate.GetCertHashString(HashAlgorithmName.SHA256),
            async (proxy, route, token) =>
            {
                await using var peer = await sink.AcceptConnectionAsync(token);
                await using var stream = await peer.AcceptInboundStreamAsync(token);
                byte[] message = new byte[4];
                await stream.ReadExactlyAsync(message, token);
                Assert.Equal("ping"u8.ToArray(), message);
                AssertNoTcp(proxy, route);
                await stream.WriteAsync(new byte[1], completeWrites: true, token);
                await stream.WritesClosed.WaitAsync(token);
            });
    }

    private static void AssertNoTcp(TcpListener proxy, TaskRoute route)
    {
        Assert.False(proxy.Pending());
        var sample = WindowsTaskPath.Sample(route);
        Assert.NotNull(sample);
        Assert.True(sample.Descendants > 0);
        Assert.False(sample.Expected || sample.OtherLoopback || sample.OffLoopback);
    }

    private static async Task RunAsync(EndPoint target, string mode, bool descendant, string? pin,
        Func<TcpListener, TaskRoute, CancellationToken, Task> observe)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using TcpListener proxy = new(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        proxy.Start();
        int port = ((IPEndPoint)proxy.LocalEndpoint).Port;
        List<string> args = [Path.Combine(AppContext.BaseDirectory, "Rovia.TaskFixture.dll"), "canary"];
        if (descendant) args.Add("descendant");
        args.AddRange([mode, target.ToString()!, pin ?? port.ToString()]);
        var launch = new TaskLaunch("auto", "dotnet", args.ToArray(), TimeSpan.FromSeconds(15), false);
        using var child = Process.Start(launch.CreateChild(new Uri($"http://127.0.0.1:{port}")))!;
        try
        {
            TaskRoute route = new("fixture", port, DateTimeOffset.UtcNow, 0, Child: TaskProcess.Capture(child));
            await observe(proxy, route, deadline.Token);
            await child.WaitForExitAsync(deadline.Token);
            Assert.Equal(0, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
    }
}
