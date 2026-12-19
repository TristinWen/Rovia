using Rovia.Core.Engine;
using Rovia.Core.Models;

namespace Rovia.Runtime.Monitoring;

/// <summary>Periodically re-evaluates routes and switches only when the engine policy allows it.</summary>
public sealed class AdaptiveRouteMonitor(
    AdaptiveRouteEngine engine,
    RouteHistoryStore history,
    TimeSpan interval,
    HealthHistoryStore? healthHistory = null,
    RouteEvaluationSignal? evaluationSignal = null)
{
    public Func<ProxyNode, RouteChangeRecord, CancellationToken, Task>? RouteChangedAsync { get; init; }

    public Func<ProxyNode, bool>? Compatible { get; init; }
    public Func<CancellationToken, Task<bool>>? VerifyEgressAsync { get; init; }
    private int _switching;
    public bool IsSwitching => Volatile.Read(ref _switching) != 0;

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ProxyNode? previous = engine.CurrentNode;
            ProxyNode? selected = await engine.SelectBestRouteAsync(cancellationToken, Compatible);
            healthHistory?.Append(engine.GetHealth().Values);
            if (selected is not null && selected.Id != previous?.Id)
            {
                Volatile.Write(ref _switching, 1);
                try
                {
                    VerifiedRouteSwitch transition = new(engine.ConnectAsync, VerifyEgressAsync ?? (_ => Task.FromResult(true)));
                    ProxyNode active = await transition.ApplyAsync(previous, selected, cancellationToken);
                    string reason = active.Id != selected.Id
                        ? "Replacement failed verification. Previous route restored. Existing streams may be interrupted."
                        : (engine.LastSelectionDecision?.Reason ?? "Automatic switch.") + " Existing streams may be interrupted.";
                    RouteChangeRecord change = new(DateTimeOffset.UtcNow, previous?.Id, active.Id, reason);
                    if (RouteChangedAsync is not null)
                        await RouteChangedAsync(active, change, cancellationToken);
                    history.Append(change);
                }
                finally { Volatile.Write(ref _switching, 0); }
            }
            if (evaluationSignal is null)
                await Task.Delay(interval, cancellationToken);
            else
                await evaluationSignal.WaitAsync(interval, cancellationToken);
        }
    }
}
