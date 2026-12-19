using System.Diagnostics;

namespace Rovia.Runtime.Tasks;

/// <summary>Owns one client process tree while an externally managed loopback route stays current.</summary>
public sealed class ActiveTaskRunner
{
    private ActiveTaskRunner() { }

    public static async Task<int> RunAsync(TaskLaunch launch, TaskRoute route,
        Func<CancellationToken, Task<bool>> stillCurrent, CancellationToken startup,
        CancellationToken lifetime, Action<TaskRoute> ready, Action onLaunched)
    {
        if (launch.DryRun) throw new TaskRouteException("invalid_arguments");
        if (route.Port is < 1 or > 65535) throw new TaskRouteException("invalid_endpoint");
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(startup, lifetime);
        var client = launch.CreateChild(new Uri($"http://127.0.0.1:{route.Port}"));
        await RequireCurrentAsync(stillCurrent, preparation.Token);
        preparation.Token.ThrowIfCancellationRequested();

        using Process child = Start(client);
        try
        {
            // Record the launch before any cancellation, identity lookup or readiness publication.
            onLaunched();
            preparation.Token.ThrowIfCancellationRequested();
            ready(route with { Child = TaskProcess.Capture(child.Id) });
            lifetime.ThrowIfCancellationRequested();
            Task exited = child.WaitForExitAsync();
            using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
            while (!exited.IsCompleted)
            {
                Task<bool> tick = timer.WaitForNextTickAsync(lifetime).AsTask();
                if (await Task.WhenAny(exited, tick) == exited) break;
                await tick;
                if (!exited.IsCompleted) await RequireCurrentAsync(stillCurrent, lifetime);
            }
            await exited;
            // A short task may exit before the first tick, or lose its route after the last one.
            await RequireCurrentAsync(stillCurrent, lifetime);
            return child.ExitCode;
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (child.HasExited) { }
                await child.WaitForExitAsync();
            }
        }
    }

    private static async Task RequireCurrentAsync(Func<CancellationToken, Task<bool>> stillCurrent,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool current;
        try { current = await stillCurrent(token).WaitAsync(token); }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            throw new TaskRouteException("route_changed");
        }
        token.ThrowIfCancellationRequested();
        if (!current) throw new TaskRouteException("route_changed");
    }

    private static Process Start(ProcessStartInfo start)
    {
        try { return Process.Start(start) ?? throw new TaskRouteException("launch_failed"); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new TaskRouteException("launch_failed");
        }
    }
}
