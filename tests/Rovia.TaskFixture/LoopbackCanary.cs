using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;

#pragma warning disable CA2252, CA1416 // .NET 8 QUIC is preview. Only invoked on supported Windows hosts.

internal static class LoopbackCanary
{
    public static async Task<int> RunAsync(string[] args)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        if (args is ["descendant", .. var nested])
        {
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
            start.ArgumentList.Add(typeof(LoopbackCanary).Assembly.Location);
            start.ArgumentList.Add("canary");
            foreach (var arg in nested) start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            await child.WaitForExitAsync(token);
            return child.ExitCode;
        }

        if (args is not [var mode, var address, var pin] ||
            !IPEndPoint.TryParse(address, out var target) || !IPAddress.IsLoopback(target.Address))
            return 1;
        if (mode == "quic")
        {
            await using var connection = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
            {
                RemoteEndPoint = target, DefaultCloseErrorCode = 1, DefaultStreamErrorCode = 2,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost", ApplicationProtocols = [new("rovia-test")],
                    RemoteCertificateValidationCallback = (_, cert, _, _) =>
                        cert?.GetCertHashString(HashAlgorithmName.SHA256) == pin
                }
            }, token);
            await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
            await stream.WriteAsync("ping"u8.ToArray(), token);
            await stream.ReadExactlyAsync(new byte[1], token);
            return 0;
        }
        if (mode == "dns")
        {
            // Query test.invalid A at the fixture's UDP port. Never call the OS resolver.
            using var udp = new UdpClient(target.AddressFamily);
            udp.Connect(target);
            await udp.SendAsync(Convert.FromHexString("123401000001000000000000047465737407696E76616C69640000010001"), token);
            return (await udp.ReceiveAsync(token)).Buffer.Length == 1 ? 0 : 1;
        }
        if (mode is not ("default" or "opt-out" or "drop") ||
            Environment.GetEnvironmentVariable("http_proxy") != $"http://127.0.0.1:{pin}" ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("no_proxy"))) return 1;
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        if (mode == "opt-out") handler.UseProxy = false;
        using var client = new HttpClient(handler);
        try
        {
            using var response = await client.GetAsync($"http://{target}/canary", token);
            return mode != "drop" && response.StatusCode == HttpStatusCode.NoContent ? 0 : 1;
        }
        catch (HttpRequestException) when (mode == "drop") { return 0; }
    }
}
