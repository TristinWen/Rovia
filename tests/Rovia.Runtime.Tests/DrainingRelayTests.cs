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
    public async Task RetirementFreesSaturatedSlotsForImmediateRetriesWithoutReplayingOldBytes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var first = Sink();
        using var second = Sink();
        await using var relay = new DrainingRelay(Port(first), maxConnections: 2);
        using var a = new TcpClient();
        using var b = new TcpClient();
        await a.ConnectAsync(IPAddress.Loopback, relay.Port, token);
        using var left = await first.AcceptTcpClientAsync(token);
        await b.ConnectAsync(IPAddress.Loopback, relay.Port, token);
        using var stalled = await first.AcceptTcpClientAsync(token);
        await ExpectAsync(a, left, 1, token);
        await ExpectAsync(b, stalled, 2, token);
        b.Client.Shutdown(SocketShutdown.Send);
        await ClosedAsync(stalled, token);

        relay.Pause();
        Assert.Throws<ArgumentOutOfRangeException>(() => relay.SwitchAndRetire(relay.Port));
        await ExpectAsync(a, left, 3, token);
        relay.SwitchAndRetire(Port(second));

        using var retry = new TcpClient();
        await retry.ConnectAsync(IPAddress.Loopback, relay.Port, token);
        using var right = await second.AcceptTcpClientAsync(token);
        await ExpectAsync(retry, right, 4, token);
        await ExpectAsync(right, retry, 5, token);
        await ClosedAsync(a, token);
        await ClosedAsync(left, token);
        await ClosedAsync(b, token);
        Assert.False(first.Pending());
        Assert.False(second.Pending());
        Assert.False(relay.Completion.IsCompleted);
    }

    [Fact]
    public async Task RetirementDisconnectsDuringPeerVerificationAndReleasesTheSlotBeforeVerificationReturns()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var first = Sink();
        using var second = Sink();
        using var release = new ManualResetEventSlim();
        TaskCompletionSource verifying = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int primary = Port(first);
        await using var relay = new DrainingRelay(primary, 1, 0, (port, _) =>
        {
            if (port != primary) return true;
            verifying.TrySetResult();
            release.Wait(token);
            return true;
        });
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, relay.Port, token);
        using var peer = await first.AcceptTcpClientAsync(token);
        try
        {
            await verifying.Task.WaitAsync(token);
            await client.GetStream().WriteAsync(new byte[] { 7, 8 }, token);
            await Task.Run(() => relay.SwitchAndRetire(Port(second))).WaitAsync(token);
            await ClosedAsync(peer, token);
            await ClosedAsync(client, token);
            using var retry = new TcpClient();
            await retry.ConnectAsync(IPAddress.Loopback, relay.Port, token);
            using var replacement = await second.AcceptTcpClientAsync(token);
            await ExpectAsync(retry, replacement, 9, token);
            Assert.False(second.Pending());
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task RepeatedRetirementBoundsBlockedVerifiersAndPauseDoesNotAcceptNewStreams()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        using var first = Sink();
        using var second = Sink();
        using var release = new ManualResetEventSlim();
        TaskCompletionSource one = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource two = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        await using var relay = new DrainingRelay(Port(first), 1, 0, (_, _) =>
        {
            (Interlocked.Increment(ref checks) == 1 ? one : two).TrySetResult();
            release.Wait(token);
            return true;
        });
        try
        {
            relay.Pause();
            using var paused = new TcpClient();
            await paused.ConnectAsync(IPAddress.Loopback, relay.Port, token);
            await ClosedAsync(paused, token);
            Assert.False(first.Pending());
            relay.SwitchTo(Port(first));
            using var a = new TcpClient();
            await a.ConnectAsync(IPAddress.Loopback, relay.Port, token);
            await one.Task.WaitAsync(token);
            relay.SwitchAndRetire(Port(second));
            using var b = new TcpClient();
            await b.ConnectAsync(IPAddress.Loopback, relay.Port, token);
            await two.Task.WaitAsync(token);
            relay.SwitchAndRetire(Port(first));
            using var extra = new TcpClient();
            await extra.ConnectAsync(IPAddress.Loopback, relay.Port, token);
            await ClosedAsync(extra, token);
            Assert.Equal(2, Volatile.Read(ref checks));
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task ConcurrentDisposalAndRetirementCloseBlockedReadsAndPreventFurtherSwitches()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var first = Sink();
        using var second = Sink();
        await using var relay = new DrainingRelay(Port(first));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, relay.Port, token);
        using var peer = await first.AcceptTcpClientAsync(token);
        await ExpectAsync(client, peer, 42, token);
        TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Retire()
        {
            await start.Task;
            try { relay.SwitchAndRetire(Port(second)); }
            catch (ObjectDisposedException) { }
        }
        async Task Dispose()
        {
            await start.Task;
            await relay.DisposeAsync();
        }
        var both = Task.WhenAll(Retire(), Dispose());
        start.SetResult();
        await both.WaitAsync(token);
        await ClosedAsync(peer, token);
        await ClosedAsync(client, token);
        Assert.True(relay.Completion.IsCompletedSuccessfully);
        Assert.Throws<ObjectDisposedException>(() => relay.SwitchAndRetire(Port(second)));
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
