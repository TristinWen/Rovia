using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Rovia.Config.Storage;
using Rovia.Core.Models;
using Rovia.Runtime.Runtime;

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
