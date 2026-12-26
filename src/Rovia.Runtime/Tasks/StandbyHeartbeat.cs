using Rovia.Core.Health;
using Rovia.Runtime.Diagnostics;

namespace Rovia.Runtime.Tasks;

/// <summary>One session, one numeric primary proxy. An HTTP error from the authenticated
/// target still proves transport reachability. Service eligibility is evaluated separately.</summary>
internal sealed class StandbyHeartbeat : IDisposable
{
    private readonly Uri _proxy;
    private readonly HttpClient _client;
    private readonly MultiTargetEgressVerifier _confirm;
    private Uri _target = new("https://www.google.com/generate_204");

    public StandbyHeartbeat(Uri proxy, Func<int, bool>? verifyPeer)
        : this(proxy, () => DiagnosticHttp.ThroughProxy(proxy, verifyPeer: verifyPeer)) { }

    internal StandbyHeartbeat(Uri proxy, Func<HttpMessageHandler> create)
    {
        _proxy = proxy;
        var handler = create();
        if (handler is SocketsHttpHandler sockets)
            sockets.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
        _client = new(handler) { Timeout = TimeSpan.FromMilliseconds(1500) };
        // Never trust a single endpoint or a stale pooled HTTP connection.
        _confirm = new(new HttpEgressProbe(TimeSpan.FromMilliseconds(2200),
            _ => create()), maximumAttempts: 1);
    }

    public async Task<bool> ReachableAsync(bool confirm, CancellationToken token)
    {
        try
        {
            if (confirm)
            {
                var result = await _confirm.VerifyFirstSuccessAsync(_proxy, token);
                // A provider may be unavailable on this particular route. Avoid
                // escalating to all endpoints on every tick for the same provider.
                var responding = result.FastestSuccess ?? result.Results.FirstOrDefault(x => x.StatusCode.HasValue);
                if (responding == null) return false;
                _target = responding.Target;
                return true;
            }
            using HttpRequestMessage request = new(HttpMethod.Head, _target);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        catch (HttpRequestException) { return false; }
    }

    public void Dispose() => _client.Dispose();
}
