using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Rovia.Runtime.Diagnostics;

namespace Rovia.Desktop.Tests;

/// <summary>Checks both GUI locales against synthetic CLI replies. No requests leave the test process.</summary>
public sealed class DiagnosticsWindowTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rovia-diagnostics-");
    public void Dispose() => _directory.Delete(true);

    [AvaloniaFact]
    public void WindowStartsWithLocalChecksAndShowsOnlyVerifiedResults()
    {
        CultureInfo.CurrentUICulture = new("zh-CN");
        List<string> commands = [];
        DiagnosticsWindow window = new(_directory.FullName, (_, command) =>
        {
            commands.Add(string.Join(' ', command));
            bool test = command.Contains("--test");
            return Reply("privacy", new PrivacyReport("tun", test,
                new[] { "dns", "ipv4", "ipv6", "udp", "quic" }.Select(path =>
                    new PrivacyCheck(path, path == "dns" ? "system-dns" : "loopback-proxy", test ? "proxy" : "unknown",
                        test ? "proxy-reference-match" : "ready", test)).ToArray()));
        });
        try
        {
            window.Show();
            Assert.Equal("privacy --json", Assert.Single(commands));
            Assert.Equal("连接诊断", window.Title);
            Assert.False(window.RunService.IsEnabled);
            Assert.True(window.RunPrivacy.IsEnabled);
            Click(window.RunPrivacy);
            Assert.Equal("privacy --test --json", commands.Last());
            Assert.Equal(5, window.Observations.ItemCount);
            Assert.All(window.Observations.Items.OfType<DiagnosticRow>(), row => Assert.Equal("经代理", row.Outcome));
            Assert.Equal("未知", DiagnosticRow.From(new("ipv4", "system", "proxy", "probe-failed", false)).Outcome);
            Capture(window, "diagnostics-zh");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void AddAndUpdateValidateBeforeSavingAndNeverSendTheUrlAsAnArgument()
    {
        CultureInfo.CurrentUICulture = new("en-US");
        string path = Path.Combine(_directory.FullName, "service-targets.json");
        List<string> commands = [];
        DiagnosticsWindow window = new(_directory.FullName, (_, command) =>
        {
            commands.Add(string.Join(' ', command));
            return command[0] == "privacy"
                ? Reply("privacy", new PrivacyReport("system-proxy", false,
                    new[] { "dns", "ipv4", "ipv6", "udp", "quic" }.Select(item =>
                        new PrivacyCheck(item, "system", "unknown", "not-configured", false)).ToArray()))
                : Reply("diagnose", new ServiceDiagnosticResult("ai", true, "ok", 200, 1, 28, 30, 15, 64, 100, 3, true));
        });
        try
        {
            window.Show();
            Click(window.EditButton);
            window.AliasInput.Text = "ai";
            window.UrlInput.Text = "https://bad.example.org/?token=secret";
            Click(window.SaveButton);
            Assert.False(File.Exists(path));
            window.UrlInput.Text = "https://health.example.org/check";
            Click(window.SaveButton);
            Assert.Equal("ai", window.Aliases.SelectedItem);
            Click(window.EditButton);
            window.AliasInput.Text = "ai";
            window.UrlInput.Text = "https://health.example.org/stream";
            Click(window.SaveButton);
            Assert.Single(commands);
            Assert.Contains("/stream", File.ReadAllText(path));
            Assert.DoesNotContain("secret", File.ReadAllText(path));
            Click(window.RunService);
            Assert.Equal("diagnose --target ai --stream --json", commands.Last());
            Assert.Equal("30 ms", window.FirstValue.Text);
            Assert.Equal("15 ms", window.GapValue.Text);
            Assert.False(window.RunPrivacy.IsEnabled);
            Capture(window, "diagnostics-en");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void UnknownSchemaDoesNotEchoErrorOutputOrEnableActiveChecks()
    {
        CultureInfo.CurrentUICulture = new("en-US");
        DiagnosticsWindow window = new(_directory.FullName, (_, _) =>
            Task.FromResult(new CommandResult(2, """{"schemaVersion":3,"operation":"privacy","error":{"code":"secret"}}""", "secret")));
        try
        {
            window.Show();
            Assert.Contains("verify", window.PrivacyStatus.Text);
            Assert.DoesNotContain("secret", window.PrivacyStatus.Text);
            Assert.False(window.RunPrivacy.IsEnabled);
        }
        finally { window.Close(); }
    }

    private static Task<CommandResult> Reply(string operation, object result) =>
        Task.FromResult(new CommandResult(0, JsonSerializer.Serialize(new { schemaVersion = 1, operation, state = "ok", result },
            new JsonSerializerOptions(JsonSerializerDefaults.Web)), ""));

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Capture(DiagnosticsWindow window, string name)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("ROVIA_TEST_FRAMES") is { Length: > 0 } directory)
            frame.Save(Path.Combine(directory, name + ".png"));
    }
}
