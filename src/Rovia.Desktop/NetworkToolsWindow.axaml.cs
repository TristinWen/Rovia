using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Rovia.Config.Storage;
using Rovia.Core.Policies;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

/// <summary>Local controls only. Each action is scoped to one session, app name or executable path.</summary>
public partial class NetworkToolsWindow : Window
{
    internal sealed record SessionRow(string Id, string State, string Summary);
    internal sealed record PolicyRow(string Name, RouteAction Action, string Label);
    private readonly string _directory;
    private readonly ApplicationRouteStore _rules;
    private readonly Func<CancellationToken, string[], Task<CommandResult>> _run;
    private readonly CancellationTokenSource _closed = new();
    private static readonly RouteAction[] Actions = [RouteAction.Proxy, RouteAction.Direct, RouteAction.Block];

    public NetworkToolsWindow() : this(DesktopRuntime.DataDirectory) { }

    internal NetworkToolsWindow(string directory, Func<CancellationToken, string[], Task<CommandResult>>? run = null)
    {
        _directory = directory;
        _rules = new(directory);
        _run = run ?? new DesktopRuntime(directory).RunAsync;
        InitializeComponent();
        Opened += async (_, _) => await RefreshAsync();
        Closed += (_, _) => _closed.Cancel();
        PathText.TextChanged += (_, _) => FirewallState.Text = "";
    }

    private async Task<JsonElement> InvokeAsync(params string[] command)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var result = await _run(deadline.Token, [.. command, "--json"]);
        using var json = JsonDocument.Parse(result.Output);
        var root = json.RootElement;
        if (result.ExitCode != 0 || root.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidOperationException();
        return root.GetProperty("result").Clone();
    }

    private void ReadRules()
    {
        PolicyRow[] rows = _rules.Read().OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Select(p => new PolicyRow(p.Key, p.Value, p.Value switch
            {
                RouteAction.Proxy => ProxyRoute, RouteAction.Direct => Labels.Direct, _ => Block
            })).ToArray();
        PolicyList.ItemsSource = rows;
        EmptyPolicies.IsVisible = rows.Length == 0;
    }

    private int _generation;
    internal async Task RefreshAsync()
    {
        int version = ++_generation;
        Feedback.Text = "";
        try { ReadRules(); }
        catch { Feedback.Text = Pick("Cannot read application rules.", "无法读取应用分流规则。"); }
        try
        {
            var snapshot = await InvokeAsync("sessions");
            if (version != _generation) return;
            var rows = snapshot.GetProperty("sessions").EnumerateArray().Select(s =>
            {
                string id = s.GetProperty("sessionId").GetString()!;
                if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException();
                string state = s.GetProperty("state").GetString() switch
                {
                    "running" => Pick("Running", "运行中"),
                    "starting" => Pick("Starting", "启动中"),
                    "stopping" => Pick("Stopping", "停止中"),
                    _ => Unknown
                };
                string started = s.GetProperty("startedAt").GetDateTimeOffset().ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                return new SessionRow(id, state, $"{s.GetProperty("backend").GetString() ?? "—"}  ·  {started}");
            }).ToArray();
            EmptyTasks.Text = NoTasks;
            SessionList.ItemsSource = rows;
            EmptyTasks.IsVisible = rows.Length == 0;
        }
        catch
        {
            if (version != _generation) return;
            SessionList.ItemsSource = null;
            EmptyTasks.IsVisible = true;
            EmptyTasks.Text = Pick("Session status unavailable", "暂时无法获取会话状态");
        }
    }

    private async void ReloadClicked(object? sender, RoutedEventArgs args) => await RefreshAsync();
    private async void RulesClicked(object? sender, RoutedEventArgs args) => await new RulesWindow(_directory).ShowDialog(this);
    private async void InspectorClicked(object? sender, RoutedEventArgs args) => await new DiagnosticsWindow(_directory).ShowDialog(this);
    private void SessionChanged(object? sender, SelectionChangedEventArgs args) =>
        StopButton.IsEnabled = SessionList.SelectedItem is SessionRow;

    private async void StopClicked(object? sender, RoutedEventArgs args)
    {
        if (SessionList.SelectedItem is not SessionRow row ||
            !await ConfirmationDialog.ShowAsync(this, StopTask,
                Pick("Terminate this task and its child processes?", "将结束此任务及其子进程，未保存的数据会丢失。") + "\n" + row.Id, StopTask))
            return;
        StopButton.IsEnabled = false;
        try
        {
            await InvokeAsync("disconnect", "--session", row.Id, "--wait");
            await RefreshAsync();
        }
        catch { Feedback.Text = Pick("Could not confirm shutdown. Refresh to check.", "未能确认已停止，请刷新会话列表。"); }
        finally { StopButton.IsEnabled = SessionList.SelectedItem is SessionRow; }
    }

    private void RuleChanged(object? sender, SelectionChangedEventArgs args)
    {
        RemoveButton.IsEnabled = PolicyList.SelectedItem is PolicyRow;
        if (PolicyList.SelectedItem is not PolicyRow row) return;
        AppText.Text = row.Name;
        ActionBox.SelectedIndex = Array.IndexOf(Actions, row.Action);
    }

    private async Task UpdateRuleAsync(string name, RouteAction? action)
    {
        try
        {
            await Task.Run(() => _rules.Set(name, action), _closed.Token);
            ReadRules();
            AppText.Text = "";
            Feedback.Text = NextConnect;
        }
        catch { Feedback.Text = Pick("Check the executable name and local permissions.", "请检查程序名和本地写入权限。"); }
    }
    private async void SaveClicked(object? sender, RoutedEventArgs args)
    {
        if (ActionBox.SelectedIndex >= 0) await UpdateRuleAsync(AppText.Text?.Trim() ?? "", Actions[ActionBox.SelectedIndex]);
    }

    private async void RemoveClicked(object? sender, RoutedEventArgs args)
    {
        if (PolicyList.SelectedItem is PolicyRow row) await UpdateRuleAsync(row.Name, null);
    }

    private async void BrowseClicked(object? sender, RoutedEventArgs args)
    {
        try
        {
            var items = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = GuardTarget, FileTypeFilter = [new FilePickerFileType("Windows") { Patterns = ["*.exe"] }]
            });
            if (items.FirstOrDefault()?.TryGetLocalPath() is string path) PathText.Text = path;
        }
        catch { Feedback.Text = GuardTarget; }
    }

    private async void GuardClicked(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string action }) return;
        string path = PathText.Text?.Trim() ?? "";
        string label = action == "enable" ? Arm : Disarm;
        FirewallState.Text = "";
        if (path == "") { Feedback.Text = GuardTarget; return; }
        Tabs.IsEnabled = false;
        Feedback.Text = "";
        try
        {
            if (action != "status")
            {
                var preview = await InvokeAsync("guard", action, path, "--dry-run");
                if (!preview.GetProperty("supported").GetBoolean())
                    Feedback.Text = Pick("Application protection requires Windows.", "应用断线保护需要 Windows。");
                else if (!preview.GetProperty("targetEligible").GetBoolean())
                    Feedback.Text = Pick("Choose an existing client executable outside Rovia and its backends.", "请选择已存在的客户端程序，不能选择 Rovia 或代理后端。");
                else if (!preview.GetProperty("isAdministrator").GetBoolean())
                    Feedback.Text = Pick("Run Rovia as administrator to change protection.", "请以管理员身份运行 Rovia 后再修改保护规则。");
                if (!string.IsNullOrEmpty(Feedback.Text) || _closed.IsCancellationRequested) return;
                if (!await ConfirmationDialog.ShowAsync(this, label, path + "\n" +
                    (action == "enable" ? GuardHint : Pick("This app could connect directly again.", "此程序将恢复直接访问网络的能力。")), label))
                    return;
            }
            string[] options = action == "status" ? [] : ["--confirm"];
            var result = await InvokeAsync(["guard", action, path, .. options]);
            FirewallState.Text = result.GetProperty("status").GetString() switch
            {
                "configured" => Pick("Rule configured. Traffic has not been verified.", "规则已配置，实际流量尚未验证。"),
                "disabled" => Pick("Protection disabled", "未开启保护"),
                "inactive" => Pick("Firewall policy inactive", "防火墙策略未生效"),
                _ => Pick("Rule conflict. Review Windows Firewall.", "规则冲突，请检查 Windows 防火墙。")
            };
        }
        catch { Feedback.Text = Pick("Check the path, administrator rights and firewall policy.", "请检查文件路径、管理员权限及防火墙策略。"); }
        finally { Tabs.IsEnabled = true; }
    }
}
