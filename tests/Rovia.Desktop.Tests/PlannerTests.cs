using Avalonia.Headless.XUnit;
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Interactivity;
using System.Globalization;

namespace Rovia.Desktop.Tests;
public class PlannerTests
{
    [Fact]
    public void QuotingHandlesShellMetacharacters()
    {
        Assert.Equal("'a'';test'", SessionPlannerWindow.Quote("a';test"));
        Assert.Throws<InvalidDataException>(() => SessionPlannerWindow.Quote("a’"));
    }

    [AvaloniaTheory]
    [InlineData("zh-CN", "快速切换")]
    [InlineData("en-US", "Fast failover")]
    public void SelectionNeverStartsAClient(string culture, string label)
    {
        CultureInfo.CurrentUICulture = new(culture);
        List<string> calls = [];
        string[]? preview = null;
        var window = new SessionPlannerWindow((_, args) =>
        {
            calls.Add(args[0]);
            if (args[0] == "run")
            {
                preview = args;
                return Task.FromResult(new CommandResult(0,
                    """{"schemaVersion":1,"result":{"codexProxyConflict":false,"systemProxyConflict":false}}""", ""));
            }
            return Task.FromResult(new CommandResult(0, args[0] == "list"
                ? """{"schemaVersion":1,"result":{"nodes":[{"protocol":"hysteria2","nodeId":"route_111111111111111111111111"},{"protocol":"vless","nodeId":"route_222222222222222222222222"}]}}"""
                : """{"schemaVersion":1,"result":{"profiles":["Dev"]}}""", ""));
        });
        try
        {
            window.Show();
            Assert.Equal(label, window.FastFailover.Content);
            Assert.False(window.FastFailover.IsEnabled);
            Assert.True(window.FastFailover.IsChecked);
            Assert.False(window.StandbyHint.IsVisible);
            window.Backup.SelectedIndex = 2;
            Assert.False(window.Copy.IsEnabled);
            window.Primary.SelectedIndex = 1;
            window.Duration.SelectedIndex = 1;
            Assert.Contains("--standby", window.Command.Text);
            Assert.Contains("900000", window.Command.Text);
            Assert.True(window.FastFailover.IsEnabled);
            Assert.True(window.StandbyHint.IsVisible);
            Assert.Contains("2", window.StandbyHint.Text);
            Assert.DoesNotContain("--standby-low-traffic", window.Command.Text);
            Assert.Equal(new[]{"list","rules"}, calls);
            using var frame = window.CaptureRenderedFrame();
            if (Environment.GetEnvironmentVariable("ROVIA_TEST_FRAMES") is { Length: > 0 } dir)
                frame!.Save(Path.Combine(dir, $"planner-{culture[..2]}.png"));
            window.FastFailover.IsChecked = false;
            Assert.Contains("--standby-low-traffic", window.Command.Text);
            Assert.DoesNotContain("2", window.StandbyHint.Text);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            using var compact = window.CaptureRenderedFrame();
            if (Environment.GetEnvironmentVariable("ROVIA_TEST_FRAMES") is { Length: > 0 } compactDir)
                compact!.Save(Path.Combine(compactDir, $"planner-compact-{culture[..2]}.png"));
            Assert.True(window.BackupLabel.Bounds.Right <= window.FastFailover.Bounds.Left);
            Assert.Null(preview);
            window.Preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.NotNull(preview);
            Assert.Contains("--dry-run", preview);
            Assert.Single(preview.TakeWhile(arg => arg != "--"), arg => arg == "--standby-low-traffic");
            Assert.Equal(new[] { "--", "codex" }, preview[^2..]);
            window.Backup.SelectedIndex = 0;
            Assert.False(window.FastFailover.IsEnabled);
            Assert.False(window.StandbyHint.IsVisible);
            Assert.DoesNotContain("--standby", window.Command.Text);
            Assert.Equal(new[] { "list", "rules", "run" }, calls);
        }
        finally { window.Close(); }
    }
}
