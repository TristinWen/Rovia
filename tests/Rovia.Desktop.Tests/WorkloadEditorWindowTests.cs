using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rovia.Runtime.Tasks;

namespace Rovia.Desktop.Tests;

/// <summary>Exercises the editor with local, synthetic targets on a virtual display.</summary>
public sealed class WorkloadEditorWindowTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rovia-editor-");
    private string Root => _directory.FullName;
    private string Targets => Path.Combine(Root, "service-targets.json");

    public void Dispose() => _directory.Delete(recursive: true);

    [AvaloniaFact]
    public async Task CreateChecksLimitsAndAliasesBeforeSavingLocalPlan()
    {
        CultureInfo.CurrentUICulture = new("zh-CN");
        Configure("code-search", "model-api", "package-index");
        Window owner = new();
        owner.Show();
        try
        {
            WorkloadEditorWindow editor = new(Root);
            Task<string?> result = editor.ShowDialog<string?>(owner);
            Assert.Equal("新建任务清单", editor.Title);
            Assert.False(Row(editor, 0).Remove.IsEnabled);
            foreach (string name in new[] { "", "CON", "pRn", "com1", "Lpt9", "../demo", "a b", "中文", new string('a', 41) })
            {
                Set(editor.NameInput, name);
                Assert.False(editor.SaveButton.IsEnabled);
            }
            Set(editor.NameInput, "coding-assistant");
            Click(editor.AddButton);
            Click(editor.AddButton);
            Assert.False(editor.AddButton.IsEnabled);
            Assert.Equal("3 / 6", editor.CountText.Text);
            var (_, first, gap, _) = Row(editor, 1);
            Set(first, "1600");
            Set(gap, "450");
            Set(Row(editor, 2).First, "2200");
            Assert.True(editor.SaveButton.IsEnabled);
            Capture(editor, "workload-editor-zh");
            Set(first, "0");
            Assert.False(editor.SaveButton.IsEnabled);
            Set(first, "30001");
            Assert.False(editor.SaveButton.IsEnabled);
            Set(first, "30000");
            Assert.True(editor.SaveButton.IsEnabled);
            foreach (string value in new[] { "-1", "1.5", "0", "5001", " " })
            {
                Set(gap, value);
                Assert.False(editor.SaveButton.IsEnabled);
            }
            Set(gap, "5000");
            Assert.True(editor.SaveButton.IsEnabled);
            Row(editor, 1).Alias.SelectedIndex = 0;
            Assert.False(editor.SaveButton.IsEnabled);
            Row(editor, 1).Alias.SelectedIndex = 1;
            Set(first, "1600");
            Set(gap, "450");
            Click(Row(editor, 2).Remove);
            Assert.True(editor.AddButton.IsEnabled);
            Set(Row(editor, 0).First, "1");
            Set(Row(editor, 0).Gap, "1");
            Set(Row(editor, 0).Gap, "");
            Click(editor.SaveButton);
            Assert.Equal("coding-assistant", await result.WaitAsync(TimeSpan.FromSeconds(5)));
            WorkloadPlan plan = WorkloadPlan.Load(Root, "coding-assistant");
            Assert.Equal(1, plan.Version);
            Assert.Equal(new WorkloadNeed[] { new("code-search", 1), new("model-api", 1600, 450) }, plan.Needs);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task ExistingPlanPreservesOrderAndRequiresExplicitOverwrite()
    {
        CultureInfo.CurrentUICulture = new("en-US");
        string[] aliases = ["model-api", "code-search", "package-index", "source-control", "tools", "vector-db", "extra"];
        Configure(aliases);
        WorkloadPlan original = new(1, aliases.Take(6).Select((alias, i) => new WorkloadNeed(alias, 1000 + 200 * i, i == 0 ? 800 : null)).ToArray());
        original.Save(Root, "Coding");
        Window owner = new();
        owner.Show();
        try
        {
            WorkloadEditorWindow editor = new(Root, "Coding");
            Task<string?> result = editor.ShowDialog<string?>(owner);
            Assert.Equal("Edit workload", editor.Title);
            Assert.Equal("Coding", editor.NameInput.Text);
            Assert.Equal("model-api", Row(editor, 0).Alias.SelectedItem);
            Assert.Equal("800", Row(editor, 0).Gap.Text);
            Assert.Equal(6, editor.Rows.Children.Count);
            Assert.False(editor.AddButton.IsEnabled);
            Capture(editor, "workload-editor-en");
            Set(editor.NameInput, "coding");
            Set(Row(editor, 0).Gap, "600");
            Click(editor.SaveButton);
            ConfirmationDialog first = Assert.Single(editor.OwnedWindows.OfType<ConfirmationDialog>());
            Assert.Equal("Replace workload?", first.Title);
            first.Close();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal(original.Needs, WorkloadPlan.Load(Root, "Coding").Needs);
            Assert.False(result.IsCompleted);
            Click(editor.SaveButton);
            ConfirmationDialog second = Assert.Single(editor.OwnedWindows.OfType<ConfirmationDialog>());
            Click(second.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Replace")));
            Assert.Equal("Coding", await result.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(600, WorkloadPlan.Load(Root, "Coding").Needs[0].MaxGapMs);
            Assert.Equal("Coding", Assert.Single(WorkloadPlan.List(Root)));
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public void MissingOrInvalidTargetsNeverExposeEndpointDetails()
    {
        CultureInfo.CurrentUICulture = new("zh-CN");
        WorkloadEditorWindow empty = new(Root);
        try
        {
            empty.Show();
            Assert.Contains("网络工具 → 隐私与测速", empty.TargetHelp.Text);
            Assert.False(empty.AddButton.IsEnabled);
            Assert.False(empty.SaveButton.IsEnabled);
            Capture(empty, "workload-editor-empty");
        }
        finally { empty.Close(); }
        File.WriteAllText(Targets, """{"targets":{"test":"https://private.example.org/api?token=SECRET"}}""");
        WorkloadEditorWindow invalid = new(Root);
        try
        {
            invalid.Show();
            Assert.True(invalid.Empty.IsVisible);
            Assert.Empty(invalid.Rows.Children);
            Assert.False(invalid.SaveButton.IsEnabled);
            Assert.DoesNotContain(invalid.GetVisualDescendants().OfType<TextBlock>(), t =>
                t.Text?.Contains("private.example.org") == true || t.Text?.Contains("SECRET") == true);
        }
        finally { invalid.Close(); }
    }

    [AvaloniaFact]
    public async Task RemovedServiceCannotBeSavedAndCancelReturnsNoPlan()
    {
        CultureInfo.CurrentUICulture = new("en-US");
        Configure("catalog");
        new WorkloadPlan(1, [new("retired", 800)]).Save(Root, "backup");
        Window owner = new();
        owner.Show();
        try
        {
            WorkloadEditorWindow editor = new(Root, "backup");
            Task<string?> result = editor.ShowDialog<string?>(owner);
            Assert.Null(Row(editor, 0).Alias.SelectedItem);
            Assert.False(editor.SaveButton.IsEnabled);
            Set(editor.NameInput, "other");
            Row(editor, 0).Alias.SelectedIndex = 0;
            Configure("replacement");
            Click(editor.SaveButton);
            Assert.Contains("Reopen", editor.Feedback.Text);
            Click(editor.CancelButton);
            Assert.Null(await result.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("backup", Assert.Single(WorkloadPlan.List(Root)));
        }
        finally { owner.Close(); }
    }

    private void Configure(params string[] aliases) => File.WriteAllText(Targets,
        JsonSerializer.Serialize(new { targets = aliases.ToDictionary(a => a, a => $"https://health.example.org/{a}") }));

    private static (ComboBox Alias, TextBox First, TextBox Gap, Button Remove) Row(WorkloadEditorWindow editor, int index)
    {
        var children = ((Grid)editor.Rows.Children[index]).Children;
        return ((ComboBox)children[0], (TextBox)children[1], (TextBox)children[2], (Button)children[3]);
    }

    private static void Set(TextBox input, string text)
    {
        input.Text = text;
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Button button)
    {
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void Capture(Window window, string name)
    {
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("ROVIA_TEST_FRAMES") is { Length: > 0 } directory)
            frame.Save(Path.Combine(directory, name + ".png"));
    }
}
