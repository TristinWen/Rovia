using Rovia.Core.Models;

namespace Rovia.Runtime.Monitoring;

/// <summary>Commits a switch only after egress is proven, restoring the last route on failure.</summary>
public sealed class VerifiedRouteSwitch(Func<ProxyNode, CancellationToken, Task> connect,
    Func<CancellationToken, Task<bool>> verify)
{
    public async Task<ProxyNode> ApplyAsync(ProxyNode? previous, ProxyNode selected, CancellationToken token)
    {
        try
        {
            await connect(selected, token);
            if (await verify(token)) return selected;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or
                                    HttpRequestException or NotSupportedException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
        }

        token.ThrowIfCancellationRequested();
        if (previous is not null)
        {
            await connect(previous, token);
            if (await verify(token)) return previous;
        }
        throw new IOException("Neither the new route nor the previous route passed egress verification.");
    }
}
