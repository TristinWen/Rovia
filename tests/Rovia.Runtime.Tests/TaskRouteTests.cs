using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Rovia.Core.Abstractions;
using Rovia.Core.Health;
using Rovia.Core.Models;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>Confines synthetic environment values to one test at a time.</summary>
[CollectionDefinition("Task launcher environment", DisableParallelization = true)]
public sealed class LauncherEnvironmentCollection { }

[Collection("Task launcher environment")]
public sealed class TaskLaunchIdentityTests
{
    [Theory]
    [InlineData("codex", true)]
    [InlineData("CODEX.Exe", true)]
    [InlineData("tools/bin/coDeX", true)]
    [InlineData("codex/other.exe", false)]
    [InlineData("codex.exe.bak", false)]
    [InlineData("codex-helper.exe", false)]
    [InlineData("mycodex", false)]
    [InlineData("codex.cmd", false)]
    public void MatchesOnlyStandaloneCodexFileNames(string path, bool expected) =>
        Assert.Equal(expected, TaskLaunch.IsCodex(path));

    private sealed class TemporaryCodexHome : IDisposable
    {
        private readonly string? _saved = Environment.GetEnvironmentVariable("CODEX_HOME");
        public string PathName { get; } = Directory.CreateTempSubdirectory().FullName;
        public TemporaryCodexHome() => Environment.SetEnvironmentVariable("CODEX_HOME", PathName);

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", _saved);
            Directory.Delete(PathName, true);
        }
    }

    [Fact]
    public void ChangedCodexHomeIsCheckedAtChildCreation()
    {
        using var home = new TemporaryCodexHome();
        var launch = TaskLaunch.Parse(["run", "--profile", "work", "--", "codex.exe"]);
        Assert.False(CodexProxySettings.Conflicts(null));
        File.WriteAllText(Path.Combine(home.PathName, ".env"), "HTTP_PROXY=http://127.0.0.1:2080");
        launch.CreateChild(new Uri("http://127.0.0.1:2080"));
        Assert.Equal("codex_proxy_mismatch", Assert.Throws<TaskRouteException>(
            () => launch.CreateChild(new Uri("http://127.0.0.1:2081"))).Code);
    }

    [Fact]
    public void CodexDropsOnlyDesktopIdentityHintsOnWindows()
    {
        const string core = "CODEX_WINDOWS_REGISTERED_CORE";
        const string family = "CODEX_WINDOWS_SANDBOX_PACKAGE_FAMILY";
        const string policy = "CODEX_SANDBOX_NETWORK_DISABLED";
        const string token = "CODEX_TEST_TOKEN";
        using var home = new TemporaryCodexHome();
        string[] keys = [core, family, policy, token];
        var saved = keys.ToDictionary(k => k, k => Environment.GetEnvironmentVariable(k));
        try
        {
            foreach (string key in keys) Environment.SetEnvironmentVariable(key, "1");
            var codex = TaskLaunch.Parse(["run", "--profile", "work", "--",
                Path.Combine("tools", "Codex.EXE"), "exec", "--sandbox", "read-only"]);
            Uri endpoint = new("http://127.0.0.1:2080");
            var child = codex.CreateChild(endpoint);
            Assert.Equal(!OperatingSystem.IsWindows(), child.Environment.ContainsKey(core));
            Assert.Equal(!OperatingSystem.IsWindows(), child.Environment.ContainsKey(family));
            Assert.Equal("1", child.Environment[policy]);
            Assert.Equal("1", child.Environment[token]);
            Assert.Equal(new[] { "exec", "--sandbox", "read-only" }, child.ArgumentList);
            var other = (codex with { Executable = "codex-helper.exe" }).CreateChild(endpoint);
            foreach (string key in keys)
            {
                Assert.Equal("1", other.Environment[key]);
                Assert.Equal("1", Environment.GetEnvironmentVariable(key));
            }
        }
        finally
        {
            foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }
}

/// <summary>Runs real child workloads against fixed synthetic loopback destinations, never a remote proxy.</summary>
public sealed class TaskRouteTests
{
    [Fact]
    public void Parse_PreservesChildOptionsAndRejectsUnsupportedEnforcement()
    {
        TaskLaunch launch = TaskLaunch.Parse(["run", "--profile", "work", "--", "client", "a b", "--json", "--strict", "x&y"]);
        ProcessStartInfo start = launch.CreateChild(new Uri("http://127.0.0.1:18080"));
        Assert.Equal(new[] { "a b", "--json", "--strict", "x&y" }, start.ArgumentList);
        Assert.False(start.UseShellExecute || start.RedirectStandardError || start.RedirectStandardInput || start.RedirectStandardOutput);
        Assert.Equal("", start.Environment["no_proxy"]);
        Assert.Equal("http://127.0.0.1:18080", start.Environment["http_proxy"]);
        Assert.Equal("http://127.0.0.1:18080", start.Environment["https_proxy"]);
        Assert.Equal("unsupported_policy", Assert.Throws<TaskRouteException>(() =>
            TaskLaunch.Parse(["run", "--strict", "--profile", "work", "--", "client"])).Code);
        Assert.Throws<TaskRouteException>(() => TaskLaunch.Parse(["run", "--profile", "work", "--json", "--", "client"]));
        Assert.Throws<TaskRouteException>(() => TaskLaunch.Parse(["run", "--profile", "work", "--timeout-ms", "0", "--", "client"]));
    }

    [Fact]
    public void Resolve_RejectsAmbiguityAndUnsupportedXrayRules()
    {
        TaskLaunch launch = TaskLaunch.Parse(["run", "--profile", "work", "--dry-run", "--", "client"]);
        ProxyNode[] nodes = [new() { Id = "a", Name = "WORK" }, new() { Id = "b", Name = "work", Transport = new("xhttp") }];
        Assert.Equal("profile_ambiguous", Assert.Throws<TaskRouteException>(() => launch.Resolve(nodes, false)).Code);
        Assert.Equal("unsupported_policy", Assert.Throws<TaskRouteException>(() => (launch with { Profile = "b" }).Resolve(nodes, true)).Code);
        Assert.Equal("a", (launch with { Profile = "auto" }).Resolve(nodes, true).Single().Id);
        Assert.Equal("b", (launch with { Profile = "b" }).Resolve(nodes, false).Single().Id);
    }

    [Fact]
    public async Task ConcurrentChildren_UseIndependentRoutes_WhileControlAndOptOutGoDirect()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        DirectoryInfo output = Directory.CreateTempSubdirectory("rovia-curl-");
        ConcurrentQueue<string> observed = new();
        await using LoopbackServer destination = new(0, path =>
        {
            observed.Enqueue(path);
            return Task.FromResult(path);
        });
        int starts = 0;
        TaskCompletionSource pair = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Barrier(CancellationToken token)
        {
            if (Interlocked.Increment(ref starts) == 2)
                pair.TrySetResult();
            await pair.Task.WaitAsync(token);
        }
        string? before = Environment.GetEnvironmentVariable("HTTP_PROXY");
        string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
        TaskLaunch Client(string filename, bool bypass) => new("work", curl,
            ["-q", "--silent", "--fail", "--max-time", "5", "--output", Path.Combine(output.FullName, filename),
                .. (bypass ? new[] { "--noproxy", "*" } : Array.Empty<string>()), destination.Address + "direct"], TimeSpan.FromSeconds(10), false);
        ConcurrentBag<int> ports = [];
        TaskRouteRunner runner = new(port => new FixtureBackend(port, destination.Address, Barrier),
            new(new HttpEgressProbe(TimeSpan.FromSeconds(3)), [new Uri(destination.Address + "verify")], 1));
        Task<int> Run(string id, bool bypass = false) =>
            runner.RunAsync(Client(id, bypass), [new() { Id = id }], timeout.Token, timeout.Token, ready => ports.Add(ready.Port));
        try
        {
            Task<int> first = Run("first");
            Task<int> second = Run("second");
            TaskLaunch control = Client("control", true);
            ProcessStartInfo direct = new(curl) { UseShellExecute = false };
            foreach (string arg in control.Arguments)
                direct.ArgumentList.Add(arg);
            using Process child = Process.Start(direct)!;
            await child.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, child.ExitCode);
            Assert.Equal(new[] { 0, 0 }, await Task.WhenAll(first, second));
            Assert.Equal(2, ports.Distinct().Count());
            Assert.Equal(0, await Run("optout", true));

            Assert.Equal("/first", File.ReadAllText(Path.Combine(output.FullName, "first")));
            Assert.Equal("/second", File.ReadAllText(Path.Combine(output.FullName, "second")));
            Assert.Equal("/direct", File.ReadAllText(Path.Combine(output.FullName, "control")));
            Assert.Equal("/direct", File.ReadAllText(Path.Combine(output.FullName, "optout")));
            Assert.Equal(2, observed.Count(s => s == "/direct"));
            Assert.Equal(2, observed.Count(s => s == "/first"));
            Assert.Equal(2, observed.Count(s => s == "/second"));
            Assert.Equal(before, Environment.GetEnvironmentVariable("HTTP_PROXY"));
        }
        finally { output.Delete(true); }
    }

    [Fact]
    public async Task CancellationDuringStartup_ReleasesListenerWithoutLaunchingChild()
    {
        using CancellationTokenSource startup = new();
        int allocated = 0;
        TaskRouteRunner runner = new(port => new FixtureBackend(allocated = port, "http://127.0.0.1/", token =>
        {
            startup.Cancel();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }), new(new HttpEgressProbe()));
        TaskLaunch launch = TaskLaunch.Parse(["run", "--profile", "a", "--", "never-run"]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync(launch, [new() { Id = "first" }], startup.Token, CancellationToken.None));
        Assert.True(allocated > 0);
        using TcpListener listener = new(IPAddress.Loopback, allocated);
        listener.Start();
    }

    [Fact]
    public async Task SuccessfulVerification_PreservesChildExitCode()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await using LoopbackServer destination = new(0, _ => Task.FromResult("ok"));
        TaskRouteRunner runner = new(port => new FixtureBackend(port, destination.Address, _ => Task.CompletedTask),
            new(new HttpEgressProbe(), [new Uri(destination.Address)], 1));
        TaskLaunch launch = OperatingSystem.IsWindows()
            ? new("work", Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", "exit", "37"], TimeSpan.FromSeconds(10), false)
            : new("work", "/bin/sh", ["-c", "exit 37"], TimeSpan.FromSeconds(10), false);
        Assert.Equal(37, await runner.RunAsync(launch, [new() { Id = "first" }], timeout.Token, timeout.Token));
    }

    [Fact]
    public async Task CredentialCleanupFailure_PreventsChildLaunchAndRouteRetry()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        int attempts = 0;
        TaskRouteRunner runner = new(port => new FixtureBackend(port, "http://127.0.0.1/", _ =>
        {
            attempts++;
            return Task.CompletedTask;
        }), new(new FailedProbe(), [new Uri("http://127.0.0.1/")], 1),
            () => throw new TaskRouteException("cleanup_failed"));
        TaskLaunch launch = TaskLaunch.Parse(["run", "--profile", "auto", "--", "never-run"]);
        TaskRouteException failure = await Assert.ThrowsAsync<TaskRouteException>(() =>
            runner.RunAsync(launch, [new() { Id = "first" }, new() { Id = "second" }], timeout.Token, timeout.Token));
        Assert.Equal("cleanup_failed", failure.Code);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task FailedStartup_ClearsPartialConfigurationBeforeRetry()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        int starts = 0;
        bool partial = false;
        TaskRouteRunner runner = new(port => new FixtureBackend(port, "http://127.0.0.1/", _ =>
        {
            Assert.False(partial);
            partial = true;
            starts++;
            throw new IOException();
        }), new(new FailedProbe()), () => partial = false);
        TaskLaunch launch = TaskLaunch.Parse(["run", "--profile", "auto", "--", "never-run"]);
        TaskRouteException failure = await Assert.ThrowsAsync<TaskRouteException>(() =>
            runner.RunAsync(launch, [new() { Id = "first" }, new() { Id = "second" }], timeout.Token, timeout.Token));
        Assert.Equal("backend_failed", failure.Code);
        Assert.Equal(2, starts);
        Assert.False(partial);
    }

    [Fact]
    public async Task FailedEgress_DoesNotStartChild()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        TaskRouteRunner runner = new(port => new FixtureBackend(port, "http://127.0.0.1/", _ => Task.CompletedTask),
            new(new FailedProbe(), [new Uri("http://127.0.0.1/")], 1));
        TaskLaunch launch = TaskLaunch.Parse(["run", "--profile", "a", "--", "never-run"]);
        TaskRouteException failure = await Assert.ThrowsAsync<TaskRouteException>(() =>
            runner.RunAsync(launch, [new() { Id = "a" }], timeout.Token, timeout.Token));
        Assert.Equal("egress_failed", failure.Code);
    }

    [Fact]
    public async Task BackendExit_InterruptsChildWithoutReplayingCommand()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        await using LoopbackServer destination = new(0, _ => Task.FromResult("ok"));
        int launches = 0;
        TaskProcess? owner = null;
        TaskRouteRunner runner = new(port => new FixtureBackend(port, destination.Address, _ => Task.CompletedTask, true),
            new(new HttpEgressProbe(), [new Uri(destination.Address)], 1));
        TaskLaunch launch = OperatingSystem.IsWindows()
            ? new("auto", Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                ["-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 10"], TimeSpan.FromSeconds(10), false)
            : new("auto", "/bin/sleep", ["10"], TimeSpan.FromSeconds(10), false);
        TaskRouteException failure = await Assert.ThrowsAsync<TaskRouteException>(() =>
            runner.RunAsync(launch, [new() { Id = "first" }, new() { Id = "second" }], timeout.Token,
                timeout.Token, route => { launches++; owner = route.Child; }));
        Assert.Equal("interrupted", failure.Code);
        Assert.Equal(1, launches);
        Assert.NotNull(owner);
        using Process? remaining = owner.Open();
        Assert.Null(remaining);
    }

    /// <summary>Rejects startup without opening a network connection.</summary>
    private sealed class FailedProbe : IEgressProbe
    {
        public Task<EgressProbeResult> ProbeAsync(Uri proxyEndpoint, Uri target, CancellationToken cancellationToken = default) =>
            Task.FromResult(new EgressProbeResult(false, target, TimeSpan.Zero, 403, EgressFailureKind.Http, "private detail"));
    }

    /// <summary>Forwards to one fixed loopback destination with a synthetic route marker only.</summary>
    private sealed class FixtureBackend(int port, string destination, Func<CancellationToken, Task> barrier,
        bool failAfterReady = false) : IProxyBackend
    {
        private LoopbackServer? _server;
        private int _checks;
        public BackendCapabilities Capabilities => new(false, false, false, false, new HashSet<ProxyProtocol>());
        public async Task StartAsync(ProxyNode node, CancellationToken cancellationToken = default)
        {
            _server = new(port, async _ =>
            {
                using HttpClient local = new(new SocketsHttpHandler { UseProxy = false });
                return await local.GetStringAsync(destination + node.Id);
            });
            await barrier(cancellationToken);
        }
        public Task<BackendStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new BackendStatus(!failAfterReady || ++_checks == 1, null, "fixture", new Uri(_server!.Address), BackendName: "fixture"));
        public Task StopAsync(CancellationToken cancellationToken = default) => DisposeAsync().AsTask();
        public Task SwitchNodeAsync(ProxyNode node, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => _server?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    /// <summary>Serves plain HTTP responses only on an ephemeral IPv4 loopback port.</summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly TcpListener _listener;
        private readonly Task _worker;
        public string Address { get; }

        public LoopbackServer(int port, Func<string, Task<string>> respond)
        {
            _listener = new(IPAddress.Loopback, port);
            _listener.Start();
            Address = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
            _worker = RunAsync(respond);
        }

        private async Task RunAsync(Func<string, Task<string>> respond)
        {
            while (!_stop.IsCancellationRequested)
            {
                using TcpClient socket = await _listener.AcceptTcpClientAsync(_stop.Token);
                using NetworkStream stream = socket.GetStream();
                using StreamReader reader = new(stream, leaveOpen: true);
                string? line = await reader.ReadLineAsync(_stop.Token);
                if (line is null)
                    continue;
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(_stop.Token))) { }
                string body = await respond(line.Split(' ')[1]);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { await _worker; }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            finally { _listener.Stop(); _stop.Dispose(); }
        }
    }
}
