using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Rovia.Config.Storage;
using Rovia.Core.Models;
using Rovia.Platform.Windows.Proxy;
using Rovia.Runtime.Runtime;

namespace Rovia.Desktop.Tests;

public sealed class DesktopLaunchTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rovia-start-");
    private readonly string _pipe = $"rovia-start-{Guid.NewGuid():N}";
    private readonly List<(string? Node, string Mode, bool Stable)> _calls = [];

    public void Dispose() => _dir.Delete(true);

    private MainWindow Window(string args, string? mode = null)
    {
        new JsonNodeRepository(Path.Combine(_dir.FullName, "nodes.json")).Add(new ProxyNode
        {
            Id = "first", Protocol = ProxyProtocol.Vless, Name = "First", Host = "a.example", Port = 443
        });
        var launch = DesktopLaunch.Parse(args.Split(' '), mode);
        Assert.NotNull(launch);
        return new MainWindow(_dir.FullName, _pipe, launch, (node, selectedMode, _, _, stable) =>
        {
            _calls.Add((node, selectedMode, stable));
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData("--connect")]
    [InlineData("--connect --stable")]
    [InlineData("--connect-auto --connect other")]
    [InlineData("--connect other --stable")]
    [InlineData("--connect-auto --connect-auto")]
    [InlineData("--stable")]
    [InlineData("--connect-auto --typo")]
    public void MalformedCommandsCannotStartAHost(string args) =>
        Assert.Null(DesktopLaunch.Parse(args.Split(' '), null));

    [Fact]
    public void InvalidModeCannotSilentlyDowngradeAnAutomaticConnection()
    {
        Assert.Null(DesktopLaunch.Parse(["--connect-auto"], "tun-prox"));
        Assert.Equal("tun", DesktopLaunch.Parse(["--connect-auto"], "TUN")?.Mode);
    }

    [Fact]
    public void ActivationUsesOneSignalPerDataDirectory()
    {
        var path = _dir.FullName;
        string name = DesktopLaunch.ActivationName(path);
        Assert.Equal(name, DesktopLaunch.ActivationName(Path.Combine(path, ".")));
        Assert.NotEqual(name, DesktopLaunch.ActivationName(Path.Combine(path, "other")));
        Assert.NotEqual(name, DesktopLaunch.ActivationName(path, administrator: true));
        if (!OperatingSystem.IsWindows()) return;
        using var primary = new EventWaitHandle(false, EventResetMode.AutoReset, name, out bool first);
        using var secondary = new EventWaitHandle(false, EventResetMode.AutoReset, name, out bool second);
        Assert.True(first);
        Assert.False(second);
        secondary.Set();
        Assert.True(primary.WaitOne(0));
    }

    [AvaloniaTheory]
    [InlineData("--connect first")]
    [InlineData("--connect route_a7937b64b8caa58f03721bb6")]
    public async Task HiddenStartupUsesExplicitRouteAndCombinedModeOnce(string args)
    {
        var window = Window("--start-in-tray " + args, "tun-proxy");
        try
        {
            await window.InitializeSessionAsync();
            Assert.False(window.IsVisible);
            Assert.Equal(("first", "tun-proxy", false), Assert.Single(_calls));
            window.Show();
            window.Hide();
            window.Show();
            await window.InitializeSessionAsync();
            Assert.Single(_calls);
            Assert.False(File.Exists(Path.Combine(_dir.FullName, "minimize-to-tray")));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task TrayOnlySessionCanExitWithoutEverOpeningAWindow()
    {
        var window = Window("--start-in-tray");
        bool opened = false, closed = false;
        window.Opened += (_, _) => opened = true;
        window.Closed += (_, _) => closed = true;
        try
        {
            await window.StartInTrayAsync();
            Assert.False(window.IsVisible);
            Assert.False(opened);
            Assert.Empty(_calls);
        }
        finally { window.Close(); }
        Assert.True(closed);
    }

    [AvaloniaFact]
    public async Task TrayObservesLateElevatedHostWithoutConnectingOrChangingIt()
    {
        var store = new RuntimeStateStore(Path.Combine(_dir.FullName, "runtime-state.json"));
        var state = new RuntimeState
        {
            IsRunning = true, ProcessId = Environment.ProcessId, StartedAt = DateTimeOffset.UtcNow,
            TrafficMode = "tun-proxy", LocalEndpoint = "socks5://127.0.0.1:10808/", NodeId = "first"
        };
        int checks = 0;
        bool allowed = false;
        DesktopRuntime monitor = new(_dir.FullName, _pipe, _ => allowed ? Task.FromResult(state)
            : throw new UnauthorizedAccessException(), (_, saved) => { checks++; return saved; });
        var window = new MainWindow(_dir.FullName, launch: new(Tray: true), runtime: monitor,
            connect: (_, _, _, _, _) => throw new InvalidOperationException("Unexpected start"));
        try
        {
            await window.StartInTrayAsync();
            Assert.False(window.IsVisible);
            Assert.Equal(Labels.Offline, window.StatusText.Text);
            store.Write(state);
            await window.RefreshAsync();
            Assert.False(window.IsVisible);
            Assert.Equal(Labels.Online, window.StatusText.Text);
            Assert.Contains("10808", window.EndpointText.Text);
            Assert.Equal(Labels.ReadOnlyStatus, window.PowerText.Text);
            Assert.Equal(Labels.ManageHint, window.MessageText.Text);
            Assert.False(window.SpeedButton.IsEnabled);
            Assert.False(window.PowerButton.IsEnabled);
            window.Show();
            // No log server exists. A log poll here would block until its three-second timeout.
            await window.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(checks >= 2);
            window.Hide();
            allowed = true;
            await window.RefreshAsync();
            Assert.Equal(Labels.Disconnect, window.PowerText.Text);
            Assert.True(window.PowerButton.IsEnabled);
            Assert.True(window.SpeedButton.IsEnabled);
            store.Write(state with { IsRunning = false });
            await window.RefreshAsync();
            Assert.Equal(Labels.Offline, window.StatusText.Text);
        }
        finally { window.Close(); }
    }

    [Fact]
    public async Task AFailedVerificationOrUnreachablePipeCannotAuthorizeReadOnlyStatus()
    {
        new RuntimeStateStore(Path.Combine(_dir.FullName, "runtime-state.json")).Write(new RuntimeState
        {
            IsRunning = true, ProcessId = Environment.ProcessId, StartedAt = DateTimeOffset.UtcNow
        });
        int checks = 0;
        DesktopRuntime Client(Exception error) => new(_dir.FullName, _pipe, _ => throw error,
            (_, _) => { checks++; return null; });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Client(new UnauthorizedAccessException()).ObserveAsync(CancellationToken.None));
        Assert.Equal(1, checks);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            Client(new TimeoutException()).ObserveAsync(CancellationToken.None));
        Assert.Equal(1, checks);
    }

    [AvaloniaFact]
    public async Task ChangedProxyExplainsDeniedStatusWithoutGrantingControl()
    {
        var state = new RuntimeState
        {
            IsRunning = true, ProcessId = Environment.ProcessId, StartedAt = DateTimeOffset.UtcNow,
            TrafficMode = "tun-proxy", BackendName = "sing-box", LocalEndpoint = "socks5://127.0.0.1:10808/"
        };
        new RuntimeStateStore(Path.Combine(_dir.FullName, "runtime-state.json")).Write(state);
        SystemProxySnapshot proxy = new(true, "127.0.0.1:10808", "private.example", null);
        bool verified = false;
        var runtime = new DesktopRuntime(_dir.FullName, _pipe, _ => throw new UnauthorizedAccessException(),
            (_, saved) => verified ? saved : null, () => proxy);
        var window = new MainWindow(_dir.FullName, launch: new(Tray: true, Connect: true, Mode: "tun-proxy"),
            runtime: runtime, connect: (_, _, _, _, _) => throw new InvalidOperationException("Unexpected connection"));
        try
        {
            await window.StartInTrayAsync();
            Assert.Equal(Labels.Unknown, window.StatusText.Text);
            Assert.Contains(Labels.Pick("Run as administrator", "以管理员身份运行"), window.MessageText.Text);
            Assert.DoesNotContain("private.example", window.MessageText.Text);
            Assert.Equal(Labels.Check, window.PowerText.Text);
            Assert.False(window.SpeedButton.IsEnabled);
            Assert.Equal(string.Empty, window.EndpointText.Text);
            proxy = proxy with { Override = "<local>" };
            await window.RefreshAsync();
            Assert.Equal(Labels.Unknown, window.StatusText.Text);
            Assert.DoesNotContain(Labels.Pick("Run as administrator", "以管理员身份运行"), window.MessageText.Text);
            proxy = proxy with { Server = "127.0.0.1:2080" };
            await window.RefreshAsync();
            Assert.Contains(Labels.Pick("Run as administrator", "以管理员身份运行"), window.MessageText.Text);
            proxy = proxy with { Server = "127.0.0.1:10808" };
            verified = true;
            await window.RefreshAsync();
            Assert.Equal(Labels.ReadOnlyStatus, window.PowerText.Text);
            Assert.False(window.PowerButton.IsEnabled);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task StableAutomaticConnectionUsesSystemProxyByDefault()
    {
        var window = Window("--connect-auto --stable --start-in-tray");
        try
        {
            await window.InitializeSessionAsync();
            Assert.Equal(((string?)null, "system-proxy", true), Assert.Single(_calls));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("--start-in-tray")]
    [InlineData("--start-in-tray --connect nonexistent")]
    public async Task AttachOnlyOrMissingRouteNeverFallsBackToAuto(string args)
    {
        var window = Window(args);
        try
        {
            await window.InitializeSessionAsync();
            Assert.Empty(_calls);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingOrUnconfirmedHostIsNeverReplaced(bool mismatch)
    {
        var state = new RuntimeState
        {
            IsRunning = true, ProcessId = Environment.ProcessId, StartedAt = DateTimeOffset.UtcNow,
            TrafficMode = "tun-proxy", LocalEndpoint = "http://127.0.0.1:10808", NodeId = "first"
        };
        new RuntimeStateStore(Path.Combine(_dir.FullName, "runtime-state.json")).Write(state);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        bool disconnected = false;
        var server = new RuntimeControlServer(_pipe, () => mismatch ? state with { ProcessId = 0 } : state,
            () => disconnected = true);
        Task running = server.RunAsync(stop.Token);
        var window = Window("--start-in-tray --connect-auto");
        try
        {
            await window.InitializeSessionAsync();
            Assert.Empty(_calls);
            Assert.False(disconnected);
            if (!mismatch)
            {
                Assert.Equal("tun-proxy", Assert.IsType<ComboBoxItem>(window.ModeComboBox.SelectedItem).Tag);
                Assert.Contains("10808", window.EndpointText.Text);
            }
        }
        finally
        {
            window.Close();
            stop.Cancel();
            await running;
        }
    }
}
