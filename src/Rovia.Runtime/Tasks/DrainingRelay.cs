using System.Net;
using System.Net.Sockets;

namespace Rovia.Runtime.Tasks;

/// <summary>
/// Pins each accepted TCP stream to one verified loopback upstream. Switches never reconnect,
/// replay, inspect or migrate bytes already sent. The caller owns both upstream lifetimes.
/// </summary>
public sealed class DrainingRelay : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource _streams = new();
    private readonly TcpListener _listener;
    private readonly object _gate = new();
    private readonly int _limit;
    private readonly Func<int, int, bool>? _verifyPeer;
    private int _upstream;
    private Task? _disposing;

    public DrainingRelay(int initialPort, int maxConnections = 128, int listenPort = 0)
        : this(initialPort, maxConnections, listenPort, null) { }

    internal DrainingRelay(int initialPort, int maxConnections, int listenPort, Func<int, int, bool>? verifyPeer, bool reserveOnly = false)
    {
        _verifyPeer = verifyPeer;
        if (reserveOnly ? initialPort != 0 : initialPort is < 1 or > 65535 || initialPort == listenPort)
            throw new ArgumentOutOfRangeException(nameof(initialPort));
        if (maxConnections is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(maxConnections));
        _limit = maxConnections;
        _upstream = initialPort;
        _listener = new TcpListener(IPAddress.Loopback, listenPort) { ExclusiveAddressUse = true };
        try
        {
            _listener.Start(maxConnections);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            if (Port == initialPort) throw new InvalidOperationException("Cannot relay to the same listener.");
            Completion = AcceptAsync(_stop.Token);
        }
        catch
        {
            _listener.Stop();
            _streams.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    public int Port { get; }
    public Task Completion { get; }

    public void SwitchTo(int otherPort) => Switch(otherPort, retire: false);

    // Only after confirmed transport loss. The application decides whether to retry.
    internal void SwitchAndRetire(int otherPort) => Switch(otherPort, retire: true);

    private void Switch(int otherPort, bool retire)
    {
        if (otherPort is < 1 or > 65535 || otherPort == Port)
            throw new ArgumentOutOfRangeException(nameof(otherPort));
        CancellationTokenSource? prior = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested || _disposing != null, this);
            if (retire)
            {
                prior = _streams;
                _streams = new();
            }
            _upstream = otherPort;
        }
        if (prior != null)
        {
            using (prior) prior.Cancel();
        }
    }

    // Stop forwarding new clients when the original listener has disappeared. Already accepted
    // streams retain their upstream. Resume only after the replacement has been verified.
    internal void Pause()
    {
        lock (_gate) _upstream = 0;
    }

    private bool Full(List<(CancellationToken Group, Task Forward)> active, CancellationToken group)
    {
        if (active.Count < _limit) return false;
        // Reserve a full set of retry slots while old callbacks finish, but bound
        // outstanding work even if a peer check blocks through repeated cutovers.
        if (active.Count >= 2 * _limit) return true;
        int count = 0;
        foreach (var item in active)
            if (item.Group == group && ++count >= _limit) return true;
        return false;
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        List<(CancellationToken Group, Task Forward)> active = [];
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                active.RemoveAll(item => item.Forward.IsCompletedSuccessfully);
                int port;
                CancellationToken group;
                CancellationTokenSource stream;
                lock (_gate)
                {
                    // Pin the port and subscribe to its retirement in one operation.
                    port = _upstream;
                    group = _streams.Token;
                    if (port == 0 || Full(active, group) || token.IsCancellationRequested)
                    {
                        client.Dispose();
                        continue;
                    }
                    stream = CancellationTokenSource.CreateLinkedTokenSource(group);
                }
                active.Add((group, ForwardAsync(client, port, stream)));
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested &&
            ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        finally
        {
            _stop.Cancel();
            _listener.Stop();
            CancellationTokenSource remaining;
            lock (_gate) remaining = _streams;
            using (remaining) remaining.Cancel();
            await Task.WhenAll(active.Select(item => item.Forward)).ConfigureAwait(false);
        }
    }

    private async Task ForwardAsync(TcpClient client, int port, CancellationTokenSource stream)
    {
        using (stream)
        using (client)
        using (var upstream = new TcpClient(AddressFamily.InterNetwork))
        // A synchronous peer check cannot observe cancellation. Close the underlying
        // sockets even if that check is still running or a read is stalled.
        using (stream.Token.UnsafeRegister(static socket => ((Socket)socket!).Dispose(), client.Client))
        using (stream.Token.UnsafeRegister(static socket => ((Socket)socket!).Dispose(), upstream.Client))
        {
            try
            {
                client.NoDelay = upstream.NoDelay = true;
                var connect = upstream.ConnectAsync(IPAddress.Loopback, port, stream.Token);
                // A synchronously completed loopback connect must not run a blocking
                // identity check inline on the accept loop.
                if (_verifyPeer != null)
                    await connect.AsTask().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                else
                    await connect.ConfigureAwait(false);
                stream.Token.ThrowIfCancellationRequested();
                // Check this exact established connection before forwarding a single byte. A listening
                // port can change owners between the health poll and ConnectAsync.
                if (_verifyPeer != null && (upstream.Client.LocalEndPoint is not IPEndPoint source ||
                    !source.Address.Equals(IPAddress.Loopback) || !_verifyPeer(port, source.Port))) return;
                stream.Token.ThrowIfCancellationRequested();
                var inbound = client.GetStream();
                var outbound = upstream.GetStream();
                await Task.WhenAll(Copy(inbound, outbound, upstream.Client, stream),
                    Copy(outbound, inbound, client.Client, stream)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or
                ObjectDisposedException or InvalidOperationException)
            {
                // One broken connection must not affect other streams or cause an implicit retry.
            }
        }
    }

    private static async Task Copy(NetworkStream source, NetworkStream target, Socket peer, CancellationTokenSource stream)
    {
        try
        {
            await source.CopyToAsync(target, 16384, stream.Token).ConfigureAwait(false);
            // Half-close normally so the peer can finish its response after request EOF.
            peer.Shutdown(SocketShutdown.Send);
        }
        catch
        {
            stream.Cancel();
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_disposing ??= StopAsync());
    }

    private async Task StopAsync()
    {
        _stop.Cancel();
        try { await Completion.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
}
