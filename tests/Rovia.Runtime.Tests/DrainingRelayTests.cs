using System.Net;
using System.Net.Sockets;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>All endpoints are local. Distinct sinks prove old and new streams cannot cross after switching.</summary>
public sealed class DrainingRelayTests
{
    private static TcpListener Sink()
    {
        TcpListener listener = new(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        listener.Start();
        return listener;
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static async Task ExpectAsync(TcpClient source, TcpClient target, byte value, CancellationToken token)
    {
        await source.GetStream().WriteAsync(new byte[] { value }, token);
        byte[] data = new byte[1];
        await target.GetStream().ReadExactlyAsync(data, token);
        Assert.Equal(value, data[0]);
    }

    [Fact]
    public async Task SwitchLeavesBothDirectionsOfExistingConnectionPinnedAndHonorsHalfClose()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        using var first = Sink();
        using var second = Sink();
        await using var relay = new DrainingRelay(Port(first));
        using var a = new TcpClient();
        await a.ConnectAsync(IPAddress.Loopback, relay.Port, token);
        using var left = await first.AcceptTcpClientAsync(token);
        await ExpectAsync(a, left, 1, token);

        relay.SwitchTo(Port(second));
        using var b = new TcpClient();
        await b.ConnectAsync(IPAddress.Loopback, relay.Port, token);
        using var right = await second.AcceptTcpClientAsync(token);
        await ExpectAsync(b, right, 2, token);
        await ExpectAsync(a, left, 3, token);
        await ExpectAsync(right, b, 4, token);

        var request = a.GetStream();
        var response = left.GetStream();
        a.Client.Shutdown(SocketShutdown.Send);
        Assert.Equal(0, await left.GetStream().ReadAsync(new byte[1], token));
        await response.WriteAsync(new byte[] { 5 }, token);
        byte[] reply = new byte[1];
        await request.ReadExactlyAsync(reply, token);
        Assert.Equal(5, reply[0]);
        Assert.False(first.Pending());
        Assert.False(second.Pending());
        Assert.False(relay.Completion.IsCompleted);
        await relay.DisposeAsync().AsTask().WaitAsync(token);
        Assert.True(relay.Completion.IsCompletedSuccessfully);
        await ClosedAsync(b, token);
        await ClosedAsync(right, token);
        await ClosedAsync(left, token);
        Assert.Throws<ObjectDisposedException>(() => relay.SwitchTo(Port(second)));
        using var late = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(() => late.ConnectAsync(IPAddress.Loopback, relay.Port, token).AsTask());
    }

    [Fact]
    public async Task RejectedPeerReceivesNoPayloadEvenWhenClientHasBufferedWrites()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        using var first = Sink();
        int seen = 0;
        await using var relay = new DrainingRelay(Port(first), 2, 0, (_, port) =>
        {
            Interlocked.Exchange(ref seen, port);
            return false;
        });
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, relay.Port, token);
        try { await client.GetStream().WriteAsync(new byte[] { 1, 2, 3 }, token); }
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
        using var peer = await first.AcceptTcpClientAsync(token);
        int sourcePort = ((IPEndPoint)peer.Client.RemoteEndPoint!).Port;
        await ClosedAsync(peer, token);
        Assert.Equal(sourcePort, Volatile.Read(ref seen));
    }

    [Fact]
    public async Task SaturatedRelayRejectsExtraConnectionsAndPreservesExistingStream()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        using var first = Sink();
        using var reserved = Sink();
        int listen = Port(reserved);
        reserved.Stop();
        await using var relay = new DrainingRelay(Port(first), maxConnections: 1, listenPort: listen);
        Assert.Equal(listen, relay.Port);
        using var a = new TcpClient();
        await a.ConnectAsync(IPAddress.Loopback, relay.Port, token);
        using var left = await first.AcceptTcpClientAsync(token);
        using var b = new TcpClient();
        await b.ConnectAsync(IPAddress.Loopback, relay.Port, token);
        await ClosedAsync(b, token);
        await ExpectAsync(a, left, 77, token);
        Assert.False(first.Pending());
        Assert.Throws<ArgumentOutOfRangeException>(() => relay.SwitchTo(relay.Port));
        Assert.Throws<ArgumentOutOfRangeException>(() => relay.SwitchTo(0));
    }

    private static async Task ClosedAsync(TcpClient client, CancellationToken token)
    {
        try { Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], token)); }
        catch (IOException) { /* A reset also terminates the stream. */ }
        catch (InvalidOperationException) when (!client.Connected) { }
    }
}
