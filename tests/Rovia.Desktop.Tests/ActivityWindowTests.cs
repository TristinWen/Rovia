using System.Globalization;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;

namespace Rovia.Desktop.Tests;

public class ActivityWindowTests
{
    [AvaloniaFact]
    public void TimelineDistinguishesProcessExitAndObservedProxy()
    {
        CultureInfo.CurrentUICulture = new("zh-CN");
        var window = new ActivityWindow((_, args) => Task.FromResult(new CommandResult(0, args[0] == "paths"
            ? """{"schemaVersion":1,"operation":"paths","result":{"sessions":[]}}"""
            : """{"schemaVersion":1,"operation":"incident","result":{"incidents":[{"sessionId":"12345678123456781234567812345678","startedAt":"2026-01-02T13:21:04Z","outcome":"exit-zero","path":{"samples":48,"expected":40,"peakWorkingSetBytes":280000000,"cpuMs":2174},"events":[{"at":"2026-01-02T13:21:04Z","code":"route-ready"},{"at":"2026-01-02T13:21:05Z","code":"child-started"},{"at":"2026-01-02T13:21:07Z","code":"expected-peer"},{"at":"2026-01-02T13:21:30Z","code":"exit-zero"}]}]}}""", "")));
        try
        {
            window.Show();
            Assert.Equal("1", window.Recorded.Text);
            Assert.Contains("预期本地代理", window.Verdict.Text);
            Assert.False(window.Stop.IsVisible);
            Assert.Equal(1, Avalonia.Controls.Grid.GetRow(window.Summary));
            using var frame = window.CaptureRenderedFrame();
            if (Environment.GetEnvironmentVariable("ROVIA_TEST_FRAMES") is { Length: > 0 } dir)
                frame!.Save(Path.Combine(dir, "activity-zh.png"));
        }
        finally { window.Close(); }
    }
}
