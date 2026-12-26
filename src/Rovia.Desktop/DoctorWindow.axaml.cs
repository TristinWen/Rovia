using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Rovia.Runtime.Diagnostics;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

/// <summary>Displays only translated, local observations. Repair always requires preview and confirmation.</summary>
public partial class DoctorWindow : Window
{
    private readonly Func<CancellationToken, string[], Task<CommandResult>> _run;
    private readonly CancellationTokenSource _closed = new();
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static string InvalidResponse => Pick("Unable to verify the local report.", "无法核实本地报告。");
    private DoctorRow[] _report = [];

    public DoctorWindow() : this(DesktopRuntime.DataDirectory) { }
    internal DoctorWindow(string directory) : this(new DesktopRuntime(directory).RunAsync) { }
    internal DoctorWindow(Func<CancellationToken, string[], Task<CommandResult>> run)
    {
        _run = run;
        InitializeComponent();
        Title = Heading.Text = Pick("Network doctor", "网络体检");
        Disclosure.Text = Pick("Local settings only. No service requests or traffic checks.", "仅检查本地设置，不发送服务请求，也不验证实际流量。");
        NetworkTitle.Text = Pick("Windows & local listeners", "Windows 与本地监听器");
        AppsTitle.Text = Pick("Developer tools · user settings", "开发工具 · 用户配置");
        RepairTitle.Text = Pick("Codex proxy overrides", "Codex 代理覆盖");
        Scope.Text = Pick("Only files containing local proxy assignments alone qualify. Preview first.",
            "仅支持只含本地代理设置的 .env 文件。先预览，再决定是否修改。");
        RefreshButton.Content = Pick("Check again", "重新检查");
        CopyButton.Content = Pick("Copy report", "复制报告");
        FixButton.Content = Pick("Preview removal", "预览移除");
        RestoreButton.Content = Pick("Preview restore", "预览还原");
        CloseButton.Content = Pick("Close", "关闭");
        Opened += async (_, _) => await RefreshAsync();
        Closed += (_, _) => _closed.Cancel();
    }

    private void Busy(bool value)
    {
        RefreshButton.IsEnabled = FixButton.IsEnabled = RestoreButton.IsEnabled = !value;
        CopyButton.IsEnabled = !value && _report.Length != 0;
    }

    private async Task<T?> ReadAsync<T>(string state, params string[] options) where T : class
    {
        try
        {
            var result = await _run(_closed.Token, ["doctor", ..options, "--json"]);
            if (result.ExitCode == 0 && !_closed.IsCancellationRequested)
            {
                var response = JsonSerializer.Deserialize<DoctorEnvelope<T>>(result.Output, Web);
                if (response is { SchemaVersion: 1, Operation: "doctor", Error: null } && response.State == state)
                    return response.Result;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or OperationCanceledException or
            JsonException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { }
        return null;
    }

    private async Task RefreshAsync()
    {
        Busy(true);
        Summary.Text = Pick("Checking", "检查中");
        _report = [];
        NetworkRows.ItemsSource = AppRows.ItemsSource = null;
        var report = await ReadAsync<DoctorReport>("ok");
        if (report is { Checks.Count: > 0 and <= 12, NetworkProbed: false } && report.Checks.All(c => c != null))
        {
            _report = report.Checks.Select(DoctorRow.From).ToArray();
            NetworkRows.ItemsSource = _report.Where(r => !r.App).ToArray();
            AppRows.ItemsSource = _report.Where(r => r.App).ToArray();
            int count = report.Checks.Count(c => c.Level == "review");
            Summary.Text = Pick($"{count} to review", $"{count} 项待检查");
            Note.Text = Pick("Only common settings are inspected. Project files and command flags can override them.",
                "检查常见用户设置。项目配置和命令行选项仍可能改变应用行为。");
        }
        else
        {
            Summary.Text = Pick("Unavailable", "暂不可用");
            Note.Text = InvalidResponse;
        }
        Busy(false);
    }

    private async Task RepairAsync(bool restore)
    {
        Busy(true);
        try
        {
            string action = restore ? "--restore" : "--fix";
            var plan = await ReadAsync<DoctorPlan>("planned", action, "--dry-run");
            if (plan is not { Eligible: true, Changed: false, Reason: "ready", Count: > 0 } ||
                plan.Action != (restore ? "restore" : "remove-codex-overrides"))
            {
                Note.Text = plan?.Reason switch
                {
                    "restore-first" => Pick("An encrypted backup already exists. Preview restore first.", "已有加密备份，请先预览还原。"),
                    "file-changed" => Pick("The file was edited. Restore cannot overwrite it.", "文件已有其他修改，无法覆盖还原。"),
                    "missing-backup" => Pick("No saved backup.", "未找到备份。"),
                    "no-file" => Pick("No Codex .env file.", "未找到 Codex 的 .env 文件。"),
                    "mixed-settings" => Pick("Requires only literal loopback HTTP proxy lines. Review the file manually.", "仅能移除本地 HTTP 代理设置，请手动检查其他内容。"),
                    "windows-only" => Pick("Available on Windows.", "此操作仅支持 Windows。"),
                    _ => InvalidResponse
                };
                return;
            }
            var message = restore
                ? Pick($"Restore {plan.Count} Codex proxy settings from the encrypted backup? The backup will be removed.",
                    $"还原加密备份中的 {plan.Count} 项 Codex 代理设置？还原后会移除本次备份。")
                : Pick($"Remove {plan.Count} local proxy settings from Codex .env after encrypted backup? Future launches may connect directly.",
                    $"加密备份后移除 Codex .env 中的 {plan.Count} 项本地代理设置？下次启动可能使用直连。");
            if (_closed.IsCancellationRequested || !await ConfirmationDialog.ShowAsync(this, RepairTitle.Text!, message,
                restore ? Pick("Restore", "还原") : Pick("Remove", "移除"))) return;
            var done = await ReadAsync<DoctorPlan>("ok", action, "--apply");
            await RefreshAsync();
            Note.Text = done is { Changed: true } && done.Action == plan.Action
                ? Pick("Saved. Restart Codex to use the updated settings.", "设置已保存，请重启 Codex 以使用新设置。")
                : Pick("Could not confirm the change. Check the file and backup.", "无法确认修改，请检查文件与备份。");
        }
        finally { Busy(false); }
    }

    private async void CopyClicked(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is null) return;
        try
        {
            await Clipboard.SetTextAsync(string.Join(Environment.NewLine, _report.Select(r => $"{r.Source} · {r.Level} · {r.Detail}")));
            Note.Text = Pick("Redacted report copied.", "已复制脱敏报告。");
        }
        catch (Exception) { Note.Text = Pick("Clipboard unavailable.", "无法访问剪贴板。"); }
    }

    private async void FixClicked(object? sender, RoutedEventArgs e) => await RepairAsync(false);
    private async void RestoreClicked(object? sender, RoutedEventArgs e) => await RepairAsync(true);
    private async void RefreshClicked(object? sender, RoutedEventArgs e) => await RefreshAsync();
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();

    /// <summary>Reads only the CLI fields used by the window.</summary>
    private sealed record DoctorEnvelope<T>(int SchemaVersion, string Operation, string State, T? Result, JsonElement? Error);
    /// <summary>Sanitized preview with a count and no file contents.</summary>
    private sealed record DoctorPlan(string Action, bool Eligible, string Reason, int Count, bool Changed);
}

/// <summary>Maps only known identifiers to UI and clipboard strings.</summary>
internal sealed record DoctorRow(string Source, string Level, string Detail, IBrush Accent, bool App)
{
    public static DoctorRow From(DoctorFinding item)
    {
        var source = item.Source switch
        {
            "windows" => Pick("System proxy", "系统代理"), "rovia" => "Rovia",
            "environment" => Pick("Environment", "环境变量"), "dns" => "DNS", "tun" => "TUN",
            "codex" => "Codex", "git" => "Git", "npm" => "npm", "pip" => "pip", "nuget" => "NuGet",
            _ => "—"
        };
        var detail = item.Reason switch
        {
            "different-port" => Pick("Proxy port differs from Windows. Review overrides.", "代理端口与系统设置不同，请检查覆盖项。"),
            "custom-proxy" => Pick("Custom proxy setting. Check its precedence.", "存在自定义代理设置，请检查优先级。"),
            "local-override" => Pick("A local proxy is explicitly selected.", "应用指定了本地代理。"),
            "same-port" => Pick("Local proxy uses the Windows port.", "本地代理端口与系统一致。"),
            "bypass" => Pick("Some targets may skip the proxy.", "部分目标可能绕过代理。"),
            "no-key" => Pick("No recognized proxy keys.", "未发现常见代理配置项。"),
            "no-file" => Pick("User settings file absent.", "未找到用户配置文件。"),
            "off" => Pick("Inactive.", "未启用。"),
            "pac" => Pick("Windows uses a proxy script.", "Windows 已配置自动代理脚本。"),
            "custom-system" => Pick("Custom Windows proxy configuration.", "系统使用了自定义代理配置。"),
            "local-listener" => Pick("A local listener was observed.", "已发现本地监听器。"),
            "no-listener" => Pick("Unable to confirm a local listener.", "无法确认本地监听器。"),
            "port-occupied" => Pick("The configured proxy port is occupied.", "已配置的代理端口被占用。"),
            "owner-mismatch" => Pick("Check the backend process and listener owner.", "请检查后端进程与监听器归属。"),
            "tun-active" => Pick("Backend reports TUN mode.", "后端处于 TUN 模式。"),
            "multiple-tunnels" => Pick("Several possible tunnels. Check route priorities.", "检测到多个疑似隧道，请检查路由优先级。"),
            "no-tunnel" => Pick("No known active tunnel detected.", "未发现已知的活动隧道。"),
            "one-tunnel" => Pick("One possible tunnel detected.", "检测到一个疑似隧道。"),
            "one-resolver" => Pick("One resolver configured.", "已配置一个解析器。"),
            "multiple-resolvers" => Pick("Several resolvers configured. Path untested.", "配置了多个解析器，尚未验证实际路径。"),
            "no-resolver" => Pick("No resolver found on active interfaces.", "活动网络接口上未找到解析器。"),
            _ => Pick("Unable to verify the setting.", "无法核实配置。")
        };
        var (level, color) = item.Level switch
        {
            "review" => (Pick("Review", "待检查"), "#FFC180"),
            "info" => (Pick("Observed", "已检查"), "#83D9EE"),
            _ => (Pick("Unknown", "未知"), "#A1B3CA")
        };
        return new(source, level, detail, new SolidColorBrush(Color.Parse(color)),
            item.Source is "codex" or "git" or "npm" or "pip" or "nuget");
    }
}
