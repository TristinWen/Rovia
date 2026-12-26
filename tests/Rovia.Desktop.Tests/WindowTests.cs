using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Rovia.Config.Storage;
using Rovia.Core.Models;
using Rovia.Runtime.Runtime;
using Rovia.Runtime.Tasks;

[assembly: AvaloniaTestApplication(typeof(Rovia.Desktop.Tests.TestApp))]

namespace Rovia.Desktop.Tests;

/// <summary>Renders the real XAML and fonts into a virtual display.</summary>
public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia().WithInterFont().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>Exercises real controls against a temporary library and an isolated control pipe.</summary>
public sealed class WindowTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rovia-window-");
    private readonly string _pipe = $"rovia-ui-{Guid.NewGuid():N}";

    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public void Hy2OverridesPreserveEscapedCredentialsAndAliases()
    {
        string link = InputDialog.WithOverrides("hy2://a%40b@host:443?up=1&obfs=salamander&obfs-password=x%26yx#demo",
            "443,5000-5100", "30", "8", "");
        var node = Config.Parsing.ProxyLinkParsers.Parse(link);
        Assert.Equal("demo", node.Name);
        Assert.Equal("x&yx", node.Credentials.Username);
        Assert.Equal(8, node.Quic!.UpMbps);
        Assert.Equal("5000:5100", node.Quic.Ports[1]);
    }

    [Fact]
    public void ConnectionLabelsKeepTransitionDirectionWhenTheHostChangesState()
    {
        Assert.Equal(Labels.Connecting, MainWindow.ConnectionLabel(true, false, false, true, false).Text);
        Assert.Equal(Labels.Stopping, MainWindow.ConnectionLabel(true, true, false, false, false).Text);
        Assert.Equal(Labels.Unknown, MainWindow.ConnectionLabel(false, false, true, false, false).Text);
        Assert.Equal(Labels.Offline, MainWindow.ConnectionLabel(false, false, false, false, false).Text);
        Assert.Equal(Labels.Online, MainWindow.ConnectionLabel(false, false, false, true, false).Text);
    }

    [AvaloniaFact]
    public void TrayPreferenceIsOptInAndSurvivesRestarts()
    {
        if (!OperatingSystem.IsWindows()) return;
        MainWindow window = new(_directory.FullName, _pipe);
        Assert.False(window.TrayToggle.IsChecked);
        window.TrayToggle.IsChecked = true;
        window.Close();
        MainWindow next = new(_directory.FullName, _pipe);
        Assert.True(next.TrayToggle.IsChecked);
        next.TrayToggle.IsChecked = false;
        next.Close();
        Assert.False(File.Exists(Path.Combine(_directory.FullName, "minimize-to-tray")));
    }

    [AvaloniaFact]
    public void RoutingPresetsRemainDraftsUntilSaved()
    {
        CultureInfo.CurrentUICulture = new("zh-CN");
        var window = new RulesWindow(_directory.FullName);
        try
        {
            window.Show();
            window.Bypass.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(6, window.Items.ItemCount);
            Assert.Equal("443", window.Ports.Text);
            Capture(window, "routing-zh");
            window.SaveProfile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Single(new RuleProfiles(_directory.FullName).Names());
            Assert.False(File.Exists(Path.Combine(_directory.FullName, "routing.json")));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void GuardChecksEligibilityBeforeRequestingConfirmation()
    {
        CultureInfo.CurrentUICulture = new("en-US");
        List<string[]> requests = [];
        NetworkToolsWindow window = new(_directory.FullName, (_, args) =>
        {
            if (args[0] == "sessions") return Task.FromResult(new CommandResult(0,
                """{"schemaVersion":1,"result":{"sessions":[]}}""", ""));
            requests.Add(args);
            return Task.FromResult(new CommandResult(0,
                """{"schemaVersion":1,"result":{"targetEligible":true,"isAdministrator":false,"supported":true}}""", ""));
        });
        try
        {
            window.Show();
            window.Tabs.SelectedIndex = 2;
            string path = Path.Combine(_directory.FullName, "sample.exe");
            window.PathText.Text = path;
            window.EnableGuard.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { "guard", "enable", path, "--dry-run", "--json" }, Assert.Single(requests));
            Assert.Contains("administrator", window.Feedback.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task CancelReleasesReadinessControlsAndSignalsTheCli()
    {
        string directory = _directory.FullName;
        new WorkloadPlan(1, [new("api", 200)]).Save(directory, "test");
        File.WriteAllText(Path.Combine(directory, "service-targets.json"),
            """{"targets":{"api":"https://api.example.org/check"}}""");
        WorkloadWindow window = new(directory, async (token, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            throw new InvalidOperationException();
        });
        try
        {
            window.Show();
            Task active = window.MeasureAsync();
            Assert.True(window.Waiting.IsVisible);
            window.CancelCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await active.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(window.Waiting.IsVisible);
            Assert.True(window.TestRoutes.IsEnabled);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ReadinessExplainsEachDependencyAndSimulatesWithoutNetwork()
    {
        CultureInfo.CurrentUICulture = new("zh-CN");
        var dir = _directory.FullName;
        string json = """{"targets":{"model":"https://model.example.org/test","repo":"https://git.example.org/","packages":"https://packages.example.org/"}}""";
        File.WriteAllText(Path.Combine(dir, "service-targets.json"), json);
        var targets = System.Text.Json.JsonSerializer.Deserialize<Rovia.Runtime.Diagnostics.ServiceTargets>(json,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        WorkloadPlan plan = new(1, [new("model", 1200, 300), new("repo", 650), new("packages", 500)]);
        plan.Save(dir, "coding");
        WorkloadGate dummy = new(plan, targets);
        WorkloadTrial failed = new(WorkloadEvaluator.Evaluate(plan,
            [new(0, 862, 463, "ok"), new(1, 298, null, "ok"), new(2, 149, null, "ok")]));
        var entry = new WorkloadReceipt(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, dummy.TargetKey,
            "rejected", plan.Needs.Select(n => new WorkloadLimit(n.FirstByteMs, n.MaxGapMs)).ToArray(), [failed]);
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        File.WriteAllText(Path.Combine(dir, "workload-history.json"), System.Text.Json.JsonSerializer.Serialize(new[] { entry }, options));
        int calls = 0;
        WorkloadWindow window = new(dir, (_, args) =>
        {
            calls++;
            Assert.Equal(new[] { "preflight", "--profile", "auto", "--workload", "coding", "--json", "--no-receipt" }, args);
            var reply = new { schemaVersion = 1, operation = "preflight", state = "error", error = new { code = "workload_rejected" },
                result = new { trials = new[] { failed } } };
            return Task.FromResult(new CommandResult(2, System.Text.Json.JsonSerializer.Serialize(reply, options), ""));
        });
        try
        {
            window.Show();
            Assert.True(window.TestRoutes.IsEnabled);
            window.Keep.IsChecked = false;
            await window.MeasureAsync();
            Assert.Equal("验收未通过", window.Headline.Text);
            var first = Assert.IsType<WorkloadWindow.Item>(window.Evidence.Items[0]);
            Assert.Equal("流式停顿超限", first.Verdict);
            Assert.Equal("463 / 300", first.Gap);
            Capture(window, "readiness");
            window.Receipts.SelectedIndex = 0;
            Assert.True(window.Replay.IsEnabled);
            window.Replay.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("离线复判", window.Headline.Text);
            Assert.Equal(1, calls);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public async Task CodexExampleAndPreflightShareTheSameProxyAndReceiptOptions(string culture)
    {
        CultureInfo.CurrentUICulture = new(culture);
        string directory = _directory.FullName;
        new WorkloadPlan(1, [new("model", 900)]).Save(directory, "coding");
        File.WriteAllText(Path.Combine(directory, "service-targets.json"),
            """{"targets":{"model":"https://model.example.org/"}}""");
        List<string[]> calls = [];
        WorkloadWindow window = new(directory, (_, args) =>
        {
            calls.Add(args);
            return Task.FromResult(new CommandResult(2,
                """{"schemaVersion":1,"operation":"preflight","state":"error","error":{"code":"system_proxy_mismatch"},"result":{"trials":[]}}""", ""));
        }) { Width = 740, Height = 625 };
        try
        {
            window.Show();
            Assert.Equal(0, window.RouteChoice.SelectedIndex);
            Assert.False(window.CopyExample.IsVisible);
            Assert.True(window.DenyDirect.IsVisible);
            window.DenyDirect.IsChecked = true;
            Assert.Contains("--deny-direct", window.Example.Text);
            window.RouteChoice.SelectedItem = window.ActiveProxy;
            Assert.False(window.DenyDirect.IsVisible);
            Assert.True(window.CopyExample.IsVisible);
            Assert.True(window.CopyExample.IsEnabled);
            Assert.Equal("rovia run --active --workload coding -- codex.exe", window.Example.Text);
            window.Keep.IsChecked = false;
            Assert.Equal("rovia run --active --workload coding --no-receipt -- codex.exe", window.Example.Text);
            Assert.Empty(calls);
            await window.MeasureAsync();
            Assert.Equal(new[] { "preflight", "--active", "--workload", "coding", "--json", "--no-receipt" }, Assert.Single(calls));
            Assert.Contains("Rovia", window.Details.Text);
            Capture(window, culture == "zh-CN" ? "readiness-codex" : "readiness-codex-en");
            window.RouteChoice.SelectedItem = window.SystemProxy;
            Assert.DoesNotContain("Rovia", window.Details.Text);
            Assert.True(window.CopyExample.IsEnabled);
            Assert.Contains("DNS", window.ScopeHint.Text);
            Assert.Contains(culture == "zh-CN" ? "信任" : "trust", window.ScopeHint.Text);
            Assert.Equal("rovia run --system --workload coding --no-receipt -- codex.exe", window.Example.Text);
            window.Keep.IsChecked = true;
            Assert.Equal("rovia run --system --workload coding -- codex.exe", window.Example.Text);
            Assert.Single(calls);
            await window.MeasureAsync();
            Assert.Equal(new[] { "preflight", "--system", "--workload", "coding", "--json" }, calls[1]);
            Assert.Contains("127.0.0.1", window.Details.Text);
            Capture(window, culture == "zh-CN" ? "readiness-system" : "readiness-system-en");
            window.RouteChoice.SelectedIndex = 0;
            Assert.Contains("--profile auto", window.Example.Text);
            Assert.DoesNotContain("Codex", window.Example.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("127.0.0.1", window.Details.Text);
            Assert.False(window.ScopeHint.IsVisible);
            Assert.Equal(2, calls.Count);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ReadinessShowsActionableEmptyStateWithoutStartingTheCli()
    {
        CultureInfo.CurrentUICulture = new("en-US");
        WorkloadWindow window = new(_directory.FullName, (_, _) => throw new InvalidOperationException());
        try
        {
            window.Show();
            Assert.False(window.TestRoutes.IsEnabled);
            Assert.False(window.Replay.IsEnabled);
            Assert.Contains("service targets", window.Headline.Text);
            Capture(window, "ready-empty");
            window.RouteChoice.SelectedItem = window.ActiveProxy;
            Assert.False(window.CopyExample.IsEnabled);
            window.RouteChoice.SelectedItem = window.SystemProxy;
            Assert.False(window.CopyExample.IsEnabled);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task TaskSnapshotAndApplicationRulesUseOnlyLocalData()
    {
        CultureInfo.CurrentUICulture = new("zh-CN");
        string[]? last = null;
        NetworkToolsWindow window = new(_directory.FullName, (_, args) =>
        {
            last = args;
            return Task.FromResult(new CommandResult(0,
                """{"schemaVersion":1,"result":{"sessions":[{"sessionId":"923700a552624123afde638fe5a27f03","state":"running","backend":"sing-box","startedAt":"2026-03-01T09:00:00Z"}]}}""", ""));
        });
        try
        {
            window.Show();
            await WaitAsync(() => window.SessionList.ItemCount == 1);
            Assert.Equal(new[] { "sessions", "--json" }, last);
            window.SessionList.SelectedIndex = 0;
            Assert.True(window.StopButton.IsEnabled);
            Capture(window, "tools");
            window.Tabs.SelectedIndex = 1;
            window.AppText.Text = "editor.exe";
            window.ActionBox.SelectedIndex = 2;
            window.SaveRuleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync(() => window.PolicyList.ItemCount == 1);
            Assert.Equal("Block", new ApplicationRouteStore(_directory.FullName).Read()["editor.exe"].ToString());
            Capture(window, "app-rules");
            window.Tabs.SelectedIndex = 2;
            Capture(window, "protection");
            Assert.Equal(new[] { "sessions", "--json" }, last);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task EmptyLibraryOffersImportAndDisablesInapplicableActions()
    {
        CultureInfo.CurrentUICulture = new("en-US");
        MainWindow window = new(_directory.FullName, _pipe) { Width = 900, Height = 610 };
        try
        {
            window.Show();
            await WaitAsync(() => window.NodeCountText.Text == "0");
            Assert.Equal("Import link", window.PowerText.Text);
            Assert.False(window.SpeedButton.IsEnabled);
            Assert.False(window.DiagnoseButton.IsEnabled);
            Capture(window, "empty");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SearchAndLiveStatusTrackDifferentRoutesAndRecoverFromExternalStop()
    {
        CultureInfo.CurrentUICulture = new("zh-CN");
        JsonNodeRepository routes = new(Path.Combine(_directory.FullName, "nodes.json"));
        string[] cities = ["Tokyo", "Singapore", "Hong Kong", "Frankfurt", "London", "Seattle"];
        routes.AddRange(cities.Select((city, i) => new ProxyNode
        {
            Id = i.ToString(), Name = city + " 0" + (i + 1), Host = $"route-{i + 1}.example", Port = 443,
            Protocol = (ProxyProtocol)(i % 3)
        }).ToArray());
        RuntimeStateStore store = new(Path.Combine(_directory.FullName, "runtime-state.json"));
        RuntimeState state = new()
        {
            IsRunning = true, ProcessId = Environment.ProcessId, StartedAt = DateTimeOffset.UtcNow.AddMinutes(-18),
            NodeId = "0", NodeName = "Tokyo 01", BackendName = "sing-box", TrafficMode = "system-proxy",
            ProxyLatencyMs = 42, DownloadMbps = 98, LocalEndpoint = "http://127.0.0.1:6080",
            LastMessage = "Proxy egress verified."
        };
        store.Write(state);
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(30));
        RuntimeControlServer server = new(_pipe, () => state, stop.Cancel, liveLogProvider: _ => []);
        Task serve = server.RunAsync(stop.Token);
        MainWindow window = new(_directory.FullName, _pipe);
        try
        {
            window.Show();
            await WaitAsync(() => window.StatusText.Text == "已连接");
            Assert.Contains("6080", window.EndpointText.Text);
            Assert.Equal("42 ms", window.LatencyText.Text);
            Assert.False(window.ModeComboBox.IsEnabled);
            Assert.False(window.StableToggle.IsEnabled);
            Assert.Equal(6, window.NodeList.ItemCount);
            Assert.Contains("系统代理", (window.ModeComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString());
            Capture(window, "connected");
            window.NodeList.SelectedIndex = 0;
            Assert.False(window.DeleteButton.IsEnabled);
            window.SearchBox.Text = "singApore";
            await WaitAsync(() => window.NodeList.ItemCount == 1);
            window.NodeList.SelectedIndex = 0;
            Assert.True(window.DeleteButton.IsEnabled);
            Assert.Contains("Tokyo", window.RouteText.Text);
            store.Write(state with { IsRunning = false, LastMessage = "Disconnected cleanly." });
            await WaitAsync(() => window.StatusText.Text == "未连接");
            Assert.Equal("—", window.LatencyText.Text);
            Assert.True(window.ModeComboBox.IsEnabled);
            Assert.Contains("Singapore", window.RouteText.Text);
            window.SearchBox.Text = "missing";
            await WaitAsync(() => window.NodeList.ItemCount == 0);
            Assert.True(window.ResetButton.IsVisible);
            Assert.False(window.PowerButton.IsEnabled);
            window.AutoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync(() => window.NodeList.ItemCount == 6);
            Assert.Null(window.NodeList.SelectedItem);
            Assert.True(window.PowerButton.IsEnabled);
            Capture(window, "disconnected");
        }
        finally
        {
            window.Close();
            stop.Cancel();
            await serve;
        }
    }

    [AvaloniaFact]
    public async Task MismatchedSessionIsNeverShownAsConnected()
    {
        CultureInfo.CurrentUICulture = new("en-US");
        RuntimeStateStore store = new(Path.Combine(_directory.FullName, "runtime-state.json"));
        RuntimeState state = new() { IsRunning = true, ProcessId = Environment.ProcessId, StartedAt = DateTimeOffset.UtcNow };
        store.Write(state);
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(15));
        RuntimeControlServer server = new(_pipe, () => state with { ProcessId = 0 }, stop.Cancel);
        Task serve = server.RunAsync(stop.Token);
        MainWindow window = new(_directory.FullName, _pipe);
        try
        {
            window.Show();
            await WaitAsync(() => window.StatusText.Text == "Status unavailable");
            Assert.False(window.SpeedButton.IsEnabled);
            Assert.Equal("Check status", window.PowerText.Text);
            Capture(window, "unavailable");
        }
        finally
        {
            window.Close();
            stop.Cancel();
            await serve;
        }
    }

    [AvaloniaFact]
    public async Task RestoredManagementWindowDisconnectsOnlyItsOwnHostWhenClicked()
    {
        var store = new RuntimeStateStore(Path.Combine(_directory.FullName, "runtime-state.json"));
        RuntimeState state = new()
        {
            IsRunning = true, ProcessId = Environment.ProcessId, StartedAt = DateTimeOffset.UtcNow,
            TrafficMode = "tun-proxy", LocalEndpoint = "socks5://127.0.0.1:10808/", NodeId = "fixture"
        };
        store.Write(state);
        int requests = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        RuntimeControlServer server = new(_pipe, () => state, () =>
        {
            Interlocked.Increment(ref requests);
            store.Write(state with { IsRunning = false, LastMessage = "Disconnected cleanly." });
        }, liveLogProvider: _ => []);
        Task serve = server.RunAsync(stop.Token);
        var window = new MainWindow(_directory.FullName, _pipe,
            connect: (_, _, _, _, _) => throw new InvalidOperationException("Unexpected connection"));
        try
        {
            window.Show();
            await WaitAsync(() => window.PowerText.Text == Labels.Disconnect);
            window.TrayToggle.IsChecked = true;
            window.WindowState = WindowState.Minimized;
            await WaitAsync(() => !window.IsVisible);
            window.RestoreWindow();
            window.RestoreWindow();
            await WaitAsync(() => window.IsVisible && window.WindowState != WindowState.Minimized);
            Assert.Equal(Labels.Disconnect, window.PowerText.Text);
            Assert.True(window.PowerButton.IsEnabled);
            Assert.Equal(0, Volatile.Read(ref requests));

            window.PowerButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync(() => window.StatusText.Text == Labels.Offline);
            Assert.Equal(1, Volatile.Read(ref requests));
            Assert.False(store.Read()!.IsRunning);
        }
        finally
        {
            window.Close();
            stop.Cancel();
            await serve;
        }
    }

    private static async Task WaitAsync(Func<bool> ready)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(6));
        while (!ready()) await Task.Delay(30, timeout.Token);
    }

    private static void Capture(Window window, string name)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("ROVIA_TEST_FRAMES") is { Length: > 0 } directory)
            frame.Save(Path.Combine(directory, name + ".png"));
    }
}
