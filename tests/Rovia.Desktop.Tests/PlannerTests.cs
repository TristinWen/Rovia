using Avalonia.Headless.XUnit;
using Avalonia.Headless;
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

    [AvaloniaFact]
    public void SelectionNeverStartsAClient()
    {
        CultureInfo.CurrentUICulture = new("zh-CN");
        List<string> calls = [];
        var window = new SessionPlannerWindow((_, args) =>
        {
            calls.Add(args[0]);
            return Task.FromResult(new CommandResult(0, args[0] == "list"
                ? """{"schemaVersion":1,"result":{"nodes":[{"protocol":"hysteria2","nodeId":"route_111111111111111111111111"},{"protocol":"vless","nodeId":"route_222222222222222222222222"}]}}"""
                : """{"schemaVersion":1,"result":{"profiles":["Dev"]}}""", ""));
        });
        try
        {
            window.Show();
            window.Backup.SelectedIndex = 2;
            Assert.False(window.Copy.IsEnabled);
            window.Primary.SelectedIndex = 1;
            window.Duration.SelectedIndex = 1;
            Assert.Contains("--standby", window.Command.Text);
            Assert.Contains("900000", window.Command.Text);
            Assert.Equal(new[]{"list","rules"}, calls);
            using var frame = window.CaptureRenderedFrame();
            if (Environment.GetEnvironmentVariable("ROVIA_TEST_FRAMES") is { Length: > 0 } dir)
                frame!.Save(Path.Combine(dir, "planner-zh.png"));
        }
        finally { window.Close(); }
    }
}
