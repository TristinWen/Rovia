using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Rovia.Core.Models;

namespace Rovia.Backends.SingBox;

#pragma warning disable CA2252, CA1416
// HY2 pins a certificate DER digest. sing-box pins SPKI. Authenticate the certificate
// before handing its public key to the transport, without sending client credentials.
internal static class QuicCertificate
{
    private static readonly ProbeShutdown Shutdown = new(8, TimeSpan.FromMilliseconds(400));

    internal static async Task<string?> ResolveAsync(ProxyNode node, CancellationToken token, bool probe = false)
    {
        if (node.Quic is null) return null;
        string? hash = node.Quic.CertificateHash;
        if (!probe && hash == null) return null;
        if (!QuicConnection.IsSupported) throw new PlatformNotSupportedException("QUIC certificate validation unavailable.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        var address = (await Dns.GetHostAddressesAsync(node.Host, ct)).OrderByDescending(ip =>
            ip.AddressFamily == AddressFamily.InterNetwork).First();
        IPEndPoint remote = new(address, node.Port);
        using UdpClient local = new(new IPEndPoint(IPAddress.Loopback, 0));
        using UdpClient upstream = new(address.AddressFamily);
        bool masked = node.Protocol == ProxyProtocol.Hysteria2 && node.Credentials.Username.Length > 0;
        Task relay = Task.CompletedTask;
        if (masked)
        {
            upstream.Connect(remote);
            remote = (IPEndPoint)local.Client.LocalEndPoint!;
            relay = ForwardAsync(local, upstream, Encoding.UTF8.GetBytes(node.Credentials.Username), ct);
        }
        string? key = null;
        bool receivedCertificate = false;
        try
        {
            var session = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
            {
                RemoteEndPoint = remote, DefaultCloseErrorCode = 0, DefaultStreamErrorCode = 0,
                ClientAuthenticationOptions = new()
                {
                    TargetHost = node.Tls!.ServerName,
                    ApplicationProtocols = node.Quic.Alpn.Select(a => new SslApplicationProtocol(a)).ToList(),
                    RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                    {
                        receivedCertificate = true;
                        if (cert is not System.Security.Cryptography.X509Certificates.X509Certificate2 leaf ||
                            (hash != null ? !leaf.GetCertHashString(HashAlgorithmName.SHA256).Equals(hash, StringComparison.OrdinalIgnoreCase)
                                : !node.Quic.Insecure && errors != SslPolicyErrors.None))
                            return false;
                        key = Convert.ToBase64String(SHA256.HashData(leaf.PublicKey.ExportSubjectPublicKeyInfo()));
                        return true;
                    }
                }
            }, ct);
            await Shutdown.CloseAsync(session);
            ct.ThrowIfCancellationRequested();
            return key ?? throw new IOException("Certificate verification failed.");
        }
        catch (System.Security.Authentication.AuthenticationException) when (!receivedCertificate && hash != null &&
            node.Protocol is ProxyProtocol.Tuic or ProxyProtocol.Hysteria2 && OpenSslQuicProbe.Executable() is string executable)
        {
            // A rejected certificate must never trigger a second trust decision.
            // A second client uses a different UDP source port. Keep the relay pinned to one peer per handshake.
            if (masked)
            {
                using UdpClient retry = new(new IPEndPoint(IPAddress.Loopback, 0));
                using UdpClient relayUpstream = new(address.AddressFamily);
                relayUpstream.Connect(address, node.Port);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var forward = ForwardAsync(retry, relayUpstream, Encoding.UTF8.GetBytes(node.Credentials.Username), stop.Token);
                try
                {
                    return await OpenSslQuicProbe.CheckAsync(executable, (IPEndPoint)retry.Client.LocalEndPoint!,
                        node.Tls!.ServerName ?? node.Host, node.Quic.Alpn, hash, ct);
                }
                finally
                {
                    stop.Cancel();
                    try { await forward; } catch (OperationCanceledException) { }
                }
            }
            return await OpenSslQuicProbe.CheckAsync(executable, remote, node.Tls!.ServerName ?? node.Host,
                node.Quic.Alpn, hash, ct);
        }
        finally
        {
            deadline.Cancel();
            try { await relay; } catch (OperationCanceledException) { }
        }
    }

    private static async Task ForwardAsync(UdpClient local, UdpClient upstream, byte[] secret, CancellationToken ct)
    {
        IPEndPoint? client = null;
        var outgoing = local.ReceiveAsync(ct).AsTask();
        var incoming = upstream.ReceiveAsync(ct).AsTask();
        while (true)
        {
            if (await Task.WhenAny(outgoing, incoming) == outgoing)
            {
                var data = await outgoing;
                outgoing = local.ReceiveAsync(ct).AsTask();
                client ??= data.RemoteEndPoint;
                if (!client.Equals(data.RemoteEndPoint)) continue;
                byte[] packet = [.. RandomNumberGenerator.GetBytes(8), .. data.Buffer];
                Transform(packet, secret);
                await upstream.SendAsync(packet, ct);
            }
            else
            {
                var data = await incoming;
                incoming = upstream.ReceiveAsync(ct).AsTask();
                if (client is null || data.Buffer.Length <= 8) continue;
                Transform(data.Buffer, secret);
                await local.SendAsync(data.Buffer.AsMemory(8), client, ct);
            }
        }
    }

    private static void Transform(byte[] packet, byte[] secret)
    {
        byte[] input = [.. secret, .. packet.AsSpan(0, 8)];
        var mask = Blake2Fast.Blake2b.ComputeHash(32, input);
        for (int i = 8; i < packet.Length; i++) packet[i] ^= mask[(i - 8) % mask.Length];
    }
}
