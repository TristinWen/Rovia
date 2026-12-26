using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Rovia.Backends.SingBox;
using Rovia.Core.Models;

namespace Rovia.Backends.Tests;

#pragma warning disable CA2252, CA1416
public class LaunchProbeTests
{
    [Fact]
    public async Task PinnedProbeCanPrepareOnlyItsOwnNodeAndOnlyOnce()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported) return;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(2));
        using var certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx));
        var probe = TransportProbe.ForLaunch();
        ProxyNode node;
        await using (var listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0), ApplicationProtocols = [new("h3")],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultCloseErrorCode = 1, DefaultStreamErrorCode = 2, MaxInboundBidirectionalStreams = 1,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate, ApplicationProtocols = [new("h3")]
                }
            })
        }))
        {
            node = new ProxyNode
            {
                Protocol = ProxyProtocol.Hysteria2, Host = "127.0.0.1", Port = listener.LocalEndPoint.Port,
                Credentials = new("", "example"), Tls = new(true, "localhost"),
                Quic = new() { Alpn = ["h3"], CertificateHash = certificate.GetCertHashString(HashAlgorithmName.SHA256) }
            };
            var health = await probe.ProbeAsync(node);
            Assert.Equal(1, health.SuccessRate);
        }
        // With the local listener closed, a second certificate handshake cannot succeed.
        var builder = new SingBoxConfigBuilder { LaunchProbe = probe };
        async Task RequiresHandshake(ProxyNode candidate)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            var error = await Record.ExceptionAsync(() => builder.BuildVerifiedAsync(candidate, new(), timeout.Token));
            Assert.True(error is OperationCanceledException or IOException or System.Net.Sockets.SocketException,
                error?.GetType().Name ?? "A closed endpoint unexpectedly provided a verified pin.");
        }
        await RequiresHandshake(node with { });
        await RequiresHandshake(node with { Quic = node.Quic! with { CertificateHash = new string('0', 64) } });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var config = JsonDocument.Parse(await builder.BuildVerifiedAsync(node, new(), deadline.Token));
        var tls = config.RootElement.GetProperty("outbounds")[0].GetProperty("tls");
        Assert.False(tls.TryGetProperty("insecure", out _));
        Assert.Equal(Convert.ToBase64String(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo())),
            tls.GetProperty("certificate_public_key_sha256")[0].GetString());
        await RequiresHandshake(node);
    }
}
