using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>Uses real clients and a loopback listener owned by the test instead of the task.</summary>
public sealed class ActiveTaskRunnerTests
{
    private static TaskLaunch Command(string script, string shellScript) => OperatingSystem.IsWindows()
        ? new("active", Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-Command", script], TimeSpan.FromSeconds(10), false)
        : new("active", "/bin/sh", ["-c", shellScript], TimeSpan.FromSeconds(10), false);

    private static TaskLaunch Sleeping => Command("Start-Sleep 30", "exec sleep 30");
    private static TaskRoute Route => new("shared", 12345, DateTimeOffset.UtcNow, 1);

    [Fact]
    public async Task ClientUsesSharedPortAndPreservesExitCode()
    {
        var command = Command("if ($env:HTTP_PROXY -eq 'http://127.0.0.1:12345') { exit 37 }; exit 1",
            "[ \"$http_proxy\" = http://127.0.0.1:12345 ] && exit 37; exit 1");
        int launches = 0, publications = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var startup = new CancellationTokenSource();
        int exit = await ActiveTaskRunner.RunAsync(command, Route, _ => Task.FromResult(true),
            startup.Token, deadline.Token, route =>
            {
                Assert.Equal(1, launches);
                Assert.Equal(12345, route.Port);
                publications++;
                startup.Cancel();
            }, () => launches++);
        Assert.Equal(37, exit);
        Assert.Equal(1, launches);
        Assert.Equal(1, publications);
    }

    [Fact]
    public async Task RouteLostBeforeFirstPollInvalidatesAnOtherwiseSuccessfulExit()
    {
        bool current = true;
        int launches = 0;
        var error = await Assert.ThrowsAsync<TaskRouteException>(() => ActiveTaskRunner.RunAsync(
            Command("exit 0", "exit 0"), Route, _ => Task.FromResult(current), default, default, route =>
            {
                current = false;
                // Have the client exit before the timer starts, independent of shell startup speed.
                using Process? child = route.Child?.Open();
                if (child is not null) Assert.True(child.WaitForExit(10_000));
            }, () => launches++));
        Assert.Equal("route_changed", error.Code);
        Assert.Equal(1, launches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostOrUnverifiableRoutePreventsLaunch(bool fault)
    {
        int launches = 0;
        var error = await Assert.ThrowsAsync<TaskRouteException>(() => ActiveTaskRunner.RunAsync(Sleeping, Route,
            _ => fault ? throw new IOException("private endpoint") : Task.FromResult(false),
            default, default, _ => Assert.Fail("Unexpected child."), () => launches++));
        Assert.Equal("route_changed", error.Code);
        Assert.Equal(0, launches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RouteLossAndCancellationStopOnlyTheOwnedClient(bool cancel)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var owner = Process.GetCurrentProcess();
        var route = Route with { Port = port, Transport = TaskProcess.Capture(owner) };
        int probes = 0, launches = 0;
        TaskProcess? child = null;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<int> run = ActiveTaskRunner.RunAsync(Sleeping, route, _ =>
        {
            if (++probes == 1) return Task.FromResult(true);
            if (cancel) lifetime.Cancel();
            return Task.FromResult(false);
        }, default, lifetime.Token, r => child = r.Child, () => launches++);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else Assert.Equal("route_changed", (await Assert.ThrowsAsync<TaskRouteException>(() => run)).Code);
        Assert.Equal(1, launches);
        Assert.Equal(2, probes);
        Assert.NotNull(child);
        using Process? stopped = child.Open();
        Assert.Null(stopped);
        Assert.False(owner.HasExited);
        Assert.True(listener.Server.IsBound);
    }

    [Fact]
    public async Task NeverLaunchOnCancelledPreparationOrFailedProcessStart()
    {
        int starts = 0;
        using var startup = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ActiveTaskRunner.RunAsync(Sleeping, Route, _ =>
        {
            startup.Cancel();
            return Task.FromResult(true);
        }, startup.Token, default, _ => Assert.Fail("Unexpected child."), () => starts++));
        TaskLaunch missing = Sleeping with { Executable = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")) };
        var error = await Assert.ThrowsAsync<TaskRouteException>(() => ActiveTaskRunner.RunAsync(missing, Route,
            _ => Task.FromResult(true), default, default, _ => Assert.Fail("Unexpected child."), () => starts++));
        Assert.Equal("launch_failed", error.Code);
        Assert.Equal(0, starts);
    }
}
