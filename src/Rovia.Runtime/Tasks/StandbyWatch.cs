namespace Rovia.Runtime.Tasks;

/// <summary>A fast transport check supplements, never replaces, the full workload checks.
/// Only one check can run. Its result cannot authorize a switch across a polling gap.</summary>
internal sealed class StandbyWatch(
    Func<bool, CancellationToken, Task<bool>> reachable,
    Func<CancellationToken, Task<bool>> verifyBackup,
    Func<long> clock) : IAsyncDisposable
{
    internal const int IntervalMs = 2_000;
    private const int FreshMs = 1_500;
    private long _last = clock(), _next = clock() + IntervalMs;
    private CancellationTokenSource? _round;
    private Task<long?>? _candidate;

    // The backend serializes polls and disposal. A slow network must not block
    // the 250 ms process identity checks or prevent the client from exiting.
    internal async Task<bool> PollAsync()
    {
        long now = clock();
        if (now - _last >= 15_000)
        {
            await ResetAsync();
            _next = now;
        }
        _last = now;
        if (_candidate == null && now >= _next)
        {
            _round = new();
            _candidate = CheckAsync(_round.Token);
        }
        if (_candidate is not { IsCompleted: true }) return false;
        long? approved = await _candidate;
        _candidate = null;
        _round!.Dispose();
        _round = null;
        long end = clock();
        _next = end + IntervalMs;
        return approved.HasValue && end - approved.Value is >= 0 and < FreshMs && end - now < 15_000;
    }

    private async Task<long?> CheckAsync(CancellationToken token)
    {
        long started = clock();
        if (await reachable(false, token) || clock() - started >= 15_000) return null;
        using var checking = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Run independent fresh connections on the primary in parallel with
        // the standby's full egress, workload and process identity checks.
        var backup = verifyBackup(checking.Token);
        try
        {
            if (await reachable(true, token)) return null;
            long failed = clock();
            if (!await backup) return null;
            long verified = clock();
            // Slow workload acceptance can outlast a brief primary outage.
            if (verified - failed >= FreshMs && await reachable(true, token)) return null;
            token.ThrowIfCancellationRequested();
            long end = clock();
            return end - started < 15_000 && end - verified < 12_000 ? end : null;
        }
        finally
        {
            checking.Cancel();
            try { await backup; }
            catch (OperationCanceledException) when (checking.IsCancellationRequested) { }
        }
    }

    private async Task ResetAsync()
    {
        if (_round == null) return;
        _round.Cancel();
        try { await _candidate!; }
        catch (OperationCanceledException) when (_round.IsCancellationRequested) { }
        finally
        {
            _candidate = null;
            _round.Dispose();
            _round = null;
        }
    }

    public async ValueTask DisposeAsync() => await ResetAsync();
}
