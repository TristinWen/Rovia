namespace Rovia.Runtime.Monitoring;

/// <summary>Coalesces external events that require immediate route re-evaluation.</summary>
public sealed class RouteEvaluationSignal
{
    private readonly SemaphoreSlim _pending = new(0, 1);

    public void Pulse()
    {
        // Serialize concurrent address and availability notifications into one pending evaluation.
        lock (_pending)
        {
            if (_pending.CurrentCount == 0)
                _pending.Release();
        }
    }

    // A timed wait removes itself on expiry, so idle periods never accumulate abandoned readers.
    public Task WaitAsync(TimeSpan maximumDelay, CancellationToken cancellationToken = default) =>
        _pending.WaitAsync(maximumDelay, cancellationToken);
}
