using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Rovia.Backends.Tests")]

namespace Rovia.Backends.SingBox;

/// <summary>Bound the wait for closing an already established, credential-free probe.
/// Only shutdown may outlive the caller. Handshake and pin validation always finish first.</summary>
internal sealed class ProbeShutdown(int capacity, TimeSpan grace)
{
    private readonly SemaphoreSlim _slots = new(capacity, capacity);

    internal async Task CloseAsync(IAsyncDisposable connection)
    {
        var closing = connection.DisposeAsync();
        if (closing.IsCompleted || !_slots.Wait(0))
        {
            await closing;
            return;
        }
        // Keep observing the native close even if its peer takes seconds to drain.
        // At capacity the next caller awaits its own close, providing backpressure.
        var drain = DrainAsync(closing);
        if (await Task.WhenAny(drain, Task.Delay(grace)) == drain)
            await drain;
        else
            _ = drain.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task DrainAsync(ValueTask closing)
    {
        try { await closing; }
        finally { _slots.Release(); }
    }
}
