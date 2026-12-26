using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Rovia.Runtime.Diagnostics;

namespace Rovia.Desktop.Tests;

/// <summary>Exercises translated diagnosis and safe previews using only synthetic reports.</summary>
public sealed class DoctorWindowTests
{
    [AvaloniaFact]
    public void InspectionIsReadOnlyAndCopyRowsContainOnlyKnownFields()
    {
        CultureInfo.CurrentUICulture = new("zh-CN");
        List<string> commands = [];
        DoctorWindow window = new((_, args) =>
        {
            commands.Add(string.Join(" ", args));
            return args.Contains("--dry-run")
                ? Reply("planned", new { eligible = false, reason = "mixed-settings" })
                : Reply("ok", new DoctorReport([
                    new("windows", "info", "local-listener"), new("rovia", "info", "off"),
                    new("tun", "info", "one-tunnel"), new("dns", "info", "multiple-resolvers"),
                    new("environment", "info", "no-key"), new("codex", "review", "different-port"),
                    new("git", "info", "no-file"), new("npm", "review", "custom-proxy"),
                    new("pip", "info", "no-key"), new("nuget", "unknown", "secret")], 2, false, null));
        });
        try
        {
            window.Show();
            Assert.Equal("doctor --json", Assert.Single(commands));
            Assert.Equal("网络体检", window.Title);
            Assert.Equal(5, window.AppRows.ItemCount);
            Assert.DoesNotContain("secret", window.AppRows.Items.OfType<DoctorRow>().Last().Detail);
            Assert.Equal("2 项待检查", window.Summary.Text);
            window.FixButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("doctor --fix --dry-run --json", commands.Last());
            Assert.Equal(2, commands.Count);
            Assert.Contains("手动", window.Note.Text);
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            if (Environment.GetEnvironmentVariable("ROVIA_TEST_FRAMES") is { Length: > 0 } dir)
                frame.Save(Path.Combine(dir, "doctor-zh.png"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void UnknownSchemaDoesNotExposeMessages()
    {
        CultureInfo.CurrentUICulture = new("en-US");
        DoctorWindow window = new((_, _) => Task.FromResult(
            new CommandResult(0, """{"schemaVersion":8,"operation":"doctor","error":"secret"}""", "secret")));
        try
        {
            window.Show();
            Assert.Equal("Unavailable", window.Summary.Text);
            Assert.False(window.CopyButton.IsEnabled);
            Assert.DoesNotContain("secret", window.Note.Text);
        }
        finally { window.Close(); }
    }

    private static Task<CommandResult> Reply(string state, object result) =>
        Task.FromResult(new CommandResult(0, JsonSerializer.Serialize(new { schemaVersion = 1, operation = "doctor", state, result },
            new JsonSerializerOptions(JsonSerializerDefaults.Web)), ""));
}
