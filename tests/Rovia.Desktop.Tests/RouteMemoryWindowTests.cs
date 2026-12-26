using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Rovia.Runtime.Tasks;

namespace Rovia.Desktop.Tests;

/// <summary>Simulate CLI responses to exercise route evidence, explicit mode changes and history deletion.</summary>
public sealed class RouteMemoryWindowTests
{
    [AvaloniaFact]
    public void InvalidTargetsDoNotExposeRawErrorsOrPreventDisablingMemory()
    {
        var commands = new List<string>();
        RouteMemoryWindow window = new("unused", (_, args) =>
        {
            commands.Add(string.Join(" ", args));
            string data = args[0] == "workloads"
                ? """{"names":["missing"]}"""
                : """{"mode":"observe","maxReceipts":32,"halfLifeDays":7}""";
            if (args.Contains("--workload"))
                return Task.FromResult(new CommandResult(2, "", "secret-local-url"));
            return Task.FromResult(new CommandResult(0,
                $$$"""{"operation":"{{{args[0]}}}","schemaVersion":1,"state":"ok","result":{{{data}}}}""", ""));
        });
        try
        {
            window.Show();
            Assert.Equal(0, window.Rows.ItemCount);
            Assert.DoesNotContain("secret-local-url", window.Status.Text);
            window.Mode.SelectedIndex = 0;
            Assert.True(window.SaveMode.IsEnabled);
            window.SaveMode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("memory off --json", commands);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    public void MemoryModesAreExplicitAndClearRequiresConfirmation(string culture)
    {
        CultureInfo.CurrentUICulture = new(culture);
        var calls = new List<string>();
        bool confirmed = false, cleared = false;
        string mode = "off";
        RouteEvidence[] evidence = [
            new("route_1234567890abcdef12345678", 5, 4, 1, 3, 510, 120, .690, true)
                { EffectiveWeight = 4.2, RecentSamples = 4, RecentP95SlowestMs = 480 },
            new("route_abcdef1234567890abcdef12", 2, 1, 0, 0, 780, null, .445, false)
        ];
        RouteMemoryWindow window = new("unused", (_, args) =>
        {
            calls.Add(string.Join(" ", args));
            if (args[0] == "memory" && args.Length == 3) mode = args[1];
            if (args[0] == "receipts") cleared = true;
            object result = args[0] switch
            {
                "memory" => new { mode, maxReceipts = 32, halfLifeDays = 7, evidence = cleared ? [] : evidence },
                "workloads" => new { names = new[] { "coding", "building" } },
                _ => new { cleared }
            };
            var response = new { schemaVersion = 1, state = "ok", operation = args[0], result };
            return Task.FromResult(new CommandResult(0,
                JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)), ""));
        }, () => Task.FromResult(confirmed));
        try
        {
            window.Show();
            Assert.Equal("memory --workload coding --json", calls.Last());
            Assert.Contains("1 / 2", window.Summary.Text);
            Assert.Contains("32", window.Retention.Text);
            Assert.Equal(2, window.Rows.ItemCount);
            var first = Assert.IsType<RouteMemoryWindow.Item>(window.Rows.Items[0]);
            Assert.Equal("510", first.First);
            Assert.Equal("4 / 5", first.PassRatio);
            Assert.Contains("480", first.Details);
            Assert.NotEqual(first.Confidence, Assert.IsType<RouteMemoryWindow.Item>(window.Rows.Items[1]).Confidence);
            window.Plans.SelectedIndex = 1;
            Assert.Equal("memory --workload building --json", calls.Last());
            window.Mode.SelectedIndex = 1;
            Assert.True(window.SaveMode.IsEnabled);
            Assert.Equal("off", mode);
            window.SaveMode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("observe", mode);
            Assert.False(window.SaveMode.IsEnabled);
            window.Mode.SelectedIndex = 2;
            window.SaveMode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("prefer", mode);
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            if (Environment.GetEnvironmentVariable("ROVIA_TEST_FRAMES") is { Length: > 0 } directory)
                frame.Save(Path.Combine(directory, "memory-" + culture + ".png"));
            window.ClearHistory.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(cleared);
            confirmed = true;
            window.ClearHistory.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("receipts --clear --confirm --json", calls);
            Assert.Equal(0, window.Rows.ItemCount);
            Assert.Equal("prefer", mode);
        }
        finally { window.Close(); }
    }
}
