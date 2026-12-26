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
    private readonly TcpListener _listener;
    private readonly object _gate = new();
    private readonly int _limit;
    private readonly Func<int, int, bool>? _verifyPeer;
    private int _upstream;
    private Task? _disposing;

    public DrainingRelay(int initialPort, int maxConnections = 128, int listenPort = 0)
        : this(initialPort, maxConnections, listenPort, null) { }

    internal DrainingRelay(int initialPort, int maxConnections, int listenPort, Func<int, int, bool>? verifyPeer)
    {
        _verifyPeer = verifyPeer;
        if (initialPort is < 1 or > 65535 || initialPort == listenPort)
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
            _stop.Dispose();
            throw;
        }
    }

    public int Port { get; }
    public Task Completion { get; }

    public void SwitchTo(int otherPort)
    {
        if (otherPort is < 1 or > 65535 || otherPort == Port)
            throw new ArgumentOutOfRangeException(nameof(otherPort));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested || _disposing != null, this);
            Volatile.Write(ref _upstream, otherPort);
        }
    }

    // Stop forwarding new clients when the original listener has disappeared. Already accepted
    // streams retain their upstream. Resume only after the replacement has been verified.
    internal void Pause() => Volatile.Write(ref _upstream, 0);

    private async Task AcceptAsync(CancellationToken token)
    {
        List<Task> active = [];
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                int port = Volatile.Read(ref _upstream);
                active.RemoveAll(t => t.IsCompletedSuccessfully);
                if (port == 0 || active.Count >= _limit || token.IsCancellationRequested)
                {
                    client.Dispose();
                    continue;
                }
                active.Add(ForwardAsync(client, port, token));
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested &&
            ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        finally
        {
            _stop.Cancel();
            _listener.Stop();
            await Task.WhenAll(active).ConfigureAwait(false);
        }
    }

    private async Task ForwardAsync(TcpClient client, int port, CancellationToken stop)
    {
        using (client)
        using (var upstream = new TcpClient(AddressFamily.InterNetwork))
        using (var stream = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            try
            {
                client.NoDelay = upstream.NoDelay = true;
                await upstream.ConnectAsync(IPAddress.Loopback, port, stream.Token).ConfigureAwait(false);
                // Check this exact established connection before forwarding a single byte. A listening
                // port can change owners between the health poll and ConnectAsync.
                if (_verifyPeer != null && (upstream.Client.LocalEndPoint is not IPEndPoint source ||
                    !source.Address.Equals(IPAddress.Loopback) || !_verifyPeer(port, source.Port))) return;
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
