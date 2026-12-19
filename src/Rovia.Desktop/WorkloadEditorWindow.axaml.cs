using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Tasks;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

/// <summary>Edits a local workload using saved service aliases without contacting any target.</summary>
public partial class WorkloadEditorWindow : Window
{
    private static readonly JsonSerializerOptions Settings = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private const int MaxServices = 6;
    private readonly string _directory;
    private readonly List<ServiceRow> _services = [];
    private readonly string[] _aliases = [];
    private bool _saving;

    public WorkloadEditorWindow() : this(DesktopRuntime.DataDirectory) { }

    internal WorkloadEditorWindow(string directory, string? name = null)
    {
        _directory = directory;
        InitializeComponent();
        Title = Heading.Text = name is null ? Pick("New workload", "新建任务清单") : Pick("Edit workload", "编辑任务清单");
        Description.Text = Pick("Set the response limits each service must meet for task readiness.",
            "设置任务验收时各服务需满足的响应时间上限。");
        NameLabel.Text = Pick("Workload name", "清单名称");
        NameInput.Watermark = Pick("For example, coding-assistant", "例如 coding-assistant");
        AutomationProperties.SetName(NameInput, NameLabel.Text);
        NameHelp.Text = Pick("1–40 letters A–Z, digits, hyphens or underscores", "1–40 个英文字母、数字、连字符或下划线");
        ServicesLabel.Text = Pick("Required services", "依赖服务");
        AddLabel.Text = Pick("Add service", "添加服务");
        TargetLabel.Text = Pick("Service alias", "服务别名");
        FirstLabel.Text = Pick("First byte limit", "首字节上限");
        GapLabel.Text = Pick("Stream gap limit", "流式读取间隔上限");
        LimitHelp.Text = Pick("Leave the stream gap blank to check only the first byte of the response body.",
            "流式读取间隔留空时，仅检查响应正文的首字节到达时间。");
        TargetHelp.Text = Pick($"Add targets in {ControlCenter} → {Inspector}.",
            $"如需添加服务目标，请前往「{ControlCenter} → {Inspector}」。");
        SaveButton.Content = Pick("Save workload", "保存清单");
        try
        {
            WorkloadPlan? plan = name is null ? null : WorkloadPlan.Load(directory, name);
            NameInput.Text = name ?? "";
            _aliases = ReadAliases();
            if (_aliases.Length == 0)
            {
                Unavailable(Pick("Add a service target first, then reopen this editor.", "请先添加服务目标，再重新打开编辑器。"));
                return;
            }
            if (plan is null) AddService();
            else foreach (WorkloadNeed need in plan.Needs) AddService(need);
        }
        catch (Exception error) when (IsLocalError(error))
        {
            Unavailable(Pick("Could not open the workload or service targets. Check the local files.",
                "无法读取清单或服务目标，请检查本地配置文件。"));
            return;
        }
        NameInput.TextChanged += (_, _) => ValidateForm();
        Opened += (_, _) => NameInput.Focus();
        Closing += (_, args) => args.Cancel = _saving;
        ValidateForm();
    }

    private static bool IsLocalError(Exception error) =>
        error is JsonException or IOException or UnauthorizedAccessException or ArgumentException or FormatException;

    private string[] ReadAliases()
    {
        string path = Path.Combine(_directory, "service-targets.json");
        if (!File.Exists(path))
            return [];
        using FileStream input = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length > 65536)
            throw new IOException();
        ServiceTargets targets = JsonSerializer.Deserialize<ServiceTargets>(input, Settings) ?? throw new JsonException();
        if (targets.Targets is null)
            throw new JsonException();
        foreach (string alias in targets.Targets.Keys)
            _ = targets.Resolve(alias);
        return targets.Targets.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private void Unavailable(string reason)
    {
        NameInput.IsEnabled = AddButton.IsEnabled = SaveButton.IsEnabled = Table.IsVisible = LimitHelp.IsVisible = false;
        Empty.IsVisible = true;
        EmptyText.Text = reason;
        CountText.Text = "0 / 6";
        Feedback.Text = Pick("No changes made.", "未作任何更改。");
    }

    /// <summary>Controls for one service, with optional stream sampling when a gap is specified.</summary>
    private sealed record ServiceRow(Grid Container, ComboBox Target, TextBox First, TextBox Gap, Button Remove);

    private static TextBox Budget(int? value) => new()
    {
        Classes = { "budget" },
        Text = value?.ToString(CultureInfo.InvariantCulture),
        InnerRightContent = new TextBlock
        {
            Text = "ms", Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        }
    };

    private string? NextAlias() => _aliases.FirstOrDefault(alias =>
        !_services.Any(row => row.Target.SelectedItem as string == alias));

    private void AddService(WorkloadNeed? need = null)
    {
        ComboBox target = new()
        {
            ItemsSource = _aliases, HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedItem = need is null ? NextAlias() : _aliases.FirstOrDefault(alias => alias == need.Target),
            PlaceholderText = Pick("Select a service", "选择服务"), Height = 40
        };
        TextBox first = Budget(need?.FirstByteMs ?? 3000);
        TextBox gap = Budget(need?.MaxGapMs);
        gap.Watermark = Pick("Optional", "可选");
        Button remove = new()
        {
            Classes = { "remove" }, Width = 36, Height = 36, VerticalAlignment = VerticalAlignment.Center,
            Content = new Avalonia.Controls.Shapes.Path
            {
                Width = 18, Height = 18, StrokeThickness = 1.5, Stroke = Brush.Parse("#A4BCD6"),
                Data = Geometry.Parse("M2,4 H16 M6,4 V2 H12 V4 M4,5 L5,16 H13 L14,5 M7.5,7.5 V13 M10.5,7.5 V13")
            }
        };
        ToolTip.SetTip(remove, Pick("Remove service", "移除服务"));
        Grid row = new() { ColumnDefinitions = new("*,140,148,36"), ColumnSpacing = 12 };
        foreach (Control control in new Control[] { target, first, gap, remove })
        {
            Grid.SetColumn(control, row.Children.Count);
            row.Children.Add(control);
        }
        ServiceRow service = new(row, target, first, gap, remove);
        _services.Add(service);
        Rows.Children.Add(row);
        target.SelectionChanged += (_, _) => ValidateForm();
        first.TextChanged += (_, _) => ValidateForm();
        gap.TextChanged += (_, _) => ValidateForm();
        remove.Click += (_, _) =>
        {
            if (_services.Count <= 1 || !_services.Remove(service)) return;
            Rows.Children.Remove(row);
            ValidateForm();
        };
    }

    private void AddClicked(object? sender, RoutedEventArgs args)
    {
        if (_services.Count >= MaxServices || NextAlias() is null) return;
        AddService();
        ValidateForm();
        _services[^1].Target.Focus();
        _services[^1].Container.BringIntoView();
    }

    private static bool ValidName(string name)
    {
        if (name.Length is < 1 or > 40 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return false;
        string key = name.ToUpperInvariant();
        return key is not ("CON" or "PRN" or "AUX" or "NUL") &&
               !(key.Length == 4 && key[..3] is "COM" or "LPT" && key[3] is >= '1' and <= '9');
    }

    private static bool ReadBudget(TextBox control, int maximum, out int value) =>
        int.TryParse(control.Text, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
        value >= 1 && value <= maximum;

    private WorkloadPlan? ValidateForm()
    {
        if (_saving || _services.Count == 0) return null;
        CountText.Text = $"{_services.Count} / {MaxServices}";
        AddButton.IsEnabled = _services.Count < MaxServices && NextAlias() is not null;
        string name = NameInput.Text ?? "";
        bool invalidName = name.Length > 0 && !ValidName(name);
        NameInput.Classes.Set("invalid", invalidName);
        string? error = invalidName
            ? Pick("Use a valid, non-reserved workload name.", "请使用有效的清单名称，不能使用系统保留名称。")
            : null;
        HashSet<string> selected = new(StringComparer.Ordinal);
        List<WorkloadNeed> needs = [];
        int number = 0;
        foreach (ServiceRow service in _services)
        {
            number++;
            service.Remove.IsEnabled = _services.Count > 1;
            AutomationProperties.SetName(service.Target, $"{TargetLabel.Text} {number}");
            AutomationProperties.SetName(service.First, $"{FirstLabel.Text} {number} (ms)");
            AutomationProperties.SetName(service.Gap, $"{GapLabel.Text} {number} (ms)");
            AutomationProperties.SetName(service.Remove, Pick($"Remove service {number}", $"移除第 {number} 个服务"));

            string? alias = service.Target.SelectedItem as string;
            bool validAlias = alias is not null && selected.Add(alias);
            bool validFirst = ReadBudget(service.First, 30000, out int first);
            bool hasGap = !string.IsNullOrEmpty(service.Gap.Text);
            bool validGap = ReadBudget(service.Gap, 5000, out int gap) || !hasGap;
            service.Target.Classes.Set("invalid", !validAlias);
            service.First.Classes.Set("invalid", !validFirst);
            service.Gap.Classes.Set("invalid", !validGap);
            if (!validAlias)
                error ??= Pick("Choose a different saved service for each row.", "请为每一行选择不同的已保存服务。");
            else if (!validFirst)
                error ??= Pick("First byte must be 1–30,000 ms.", "首字节上限应为 1–30,000 ms。");
            else if (!validGap)
                error ??= Pick("Stream gap must be 1–5,000 ms or blank.", "流式读取间隔应为 1–5,000 ms 或留空。");
            else
                needs.Add(new(alias!, first, hasGap ? gap : null));
        }
        Feedback.Foreground = Brush.Parse(error is null ? "#9CAFC8" : "#F7BA91");
        Feedback.Text = error ?? Pick("Saves locally without network requests.", "仅保存到本地，不发送网络请求。");
        SaveButton.IsEnabled = name.Length > 0 && error is null;
        return SaveButton.IsEnabled ? new WorkloadPlan(1, [.. needs]) : null;
    }

    private async void SaveClicked(object? sender, RoutedEventArgs args)
    {
        WorkloadPlan? plan = ValidateForm();
        if (plan is null) return;
        string name = NameInput.Text!;
        try
        {
            plan.Validate();
            string? existing = WorkloadPlan.List(_directory).FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (!await ConfirmationDialog.ShowAsync(this, Pick("Replace workload?", "覆盖任务清单？"),
                    Pick($"Replace “{existing}” with these service limits? This overwrites its saved settings.",
                        $"确定要使用新的服务和响应上限覆盖「{existing}」的已保存设置吗？"),
                    Pick("Replace", "确认覆盖"))) return;
                name = existing;
            }
            string[] available = ReadAliases();
            if (plan.Needs.Any(need => !available.Contains(need.Target, StringComparer.Ordinal)))
            {
                Feedback.Text = Pick("A service changed. Reopen the editor to refresh.", "服务目标已变更，请重新打开编辑器。");
                return;
            }
            _saving = true;
            Scroll.IsEnabled = CancelButton.IsEnabled = SaveButton.IsEnabled = false;
            await Task.Run(() => plan.Save(_directory, name));
            _saving = false;
            Close(name);
        }
        catch (Exception error) when (IsLocalError(error))
        {
            _saving = false;
            Scroll.IsEnabled = CancelButton.IsEnabled = SaveButton.IsEnabled = true;
            Feedback.Text = Pick("Check the saved targets and local write access.", "请检查服务目标配置和本地写入权限。");
        }
    }

    private void CancelClicked(object? sender, RoutedEventArgs args) => Close();
}
