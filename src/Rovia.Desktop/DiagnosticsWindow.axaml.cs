using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Rovia.Runtime.Diagnostics;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

/// <summary>Displays safe, versioned measurements for explicitly configured endpoints.</summary>
public partial class DiagnosticsWindow : Window
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Settings = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly Func<CancellationToken, string[], Task<CommandResult>> _run;
    private readonly string _targetsPath;
    private readonly CancellationTokenSource _closed = new();
    private bool _busy, _privacyReady;

    public DiagnosticsWindow() : this(DesktopRuntime.DataDirectory) { }

    internal DiagnosticsWindow(string directory) : this(directory, new DesktopRuntime(directory).RunAsync) { }

    internal DiagnosticsWindow(string directory, Func<CancellationToken, string[], Task<CommandResult>> run)
    {
        InitializeComponent();
        _run = run;
        _targetsPath = Path.Combine(directory, "service-targets.json");
        Title = Heading.Text = Pick("Connection diagnostics", "连接诊断");
        ConnectionMode.Text = Unknown;
        ToolTip.SetTip(RefreshButton, Pick("Refresh local report", "刷新本地报告"));
        Avalonia.Automation.AutomationProperties.SetName(RefreshButton, Pick("Refresh", "刷新"));
        ServiceTitle.Text = Pick("Service response", "服务响应");
        Aliases.PlaceholderText = Pick("Select a saved target", "选择已保存的目标");
        StreamChoice.Content = Pick("Sample stream", "流式采样");
        RunService.Content = Pick("Test response", "测试响应");
        AliasInput.Watermark = Pick("Target alias", "目标别名");
        SaveButton.Content = Pick("Save", "保存");
        ConnectLabel.Text = Pick("Local TCP", "本地连接");
        HeadersLabel.Text = Pick("Headers", "响应头");
        FirstLabel.Text = Pick("First byte", "首字节");
        GapLabel.Text = Pick("Longest gap", "最长读取间隔");
        PrivacyTitle.Text = Pick("Privacy checks", "隐私检查");
        RunPrivacy.Content = Pick("Test configured paths", "测试已配置路径");
        Disclosure.Text = Pick("System tests can reveal your direct IP address or DNS resolver to the test servers you configured.",
            "系统路径测试可能向你配置的检测服务器暴露直连 IP 地址或 DNS 解析器。");
        CloseButton.Content = Pick("Close", "关闭");
        Aliases.SelectionChanged += (_, _) => ResetMetrics();
        StreamChoice.IsCheckedChanged += (_, _) => ResetMetrics();
        Opened += async (_, _) => await RefreshAsync();
        Closed += (_, _) => _closed.Cancel();
        ShowEditor(false);
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _busy = ActivityBar.IsVisible = busy;
        Editor.IsEnabled = TargetBar.IsEnabled = EditButton.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy && !Editor.IsVisible;
        RunPrivacy.IsEnabled = !busy && _privacyReady && !Editor.IsVisible;
        RunService.IsEnabled = !busy && Aliases.SelectedItem is string;
        Footer.Text = message ?? Pick("Results apply only to the sampled requests.", "检测结果仅适用于本次采样请求。");
    }

    private void ResetMetrics()
    {
        ConnectValue.Text = HeadersValue.Text = FirstValue.Text = GapValue.Text = "—";
        ServiceStatus.Text = Aliases.SelectedItem is string
            ? Pick("A heartbeat may arrive before the first model token.", "服务心跳可能早于模型生成的首个词元到达。")
            : Pick("Add a public HTTPS health endpoint to measure response timing.", "添加公开的 HTTPS 健康检查地址即可测量响应时间。");
        RunService.IsEnabled = !_busy && Aliases.SelectedItem is string;
    }

    private async void RefreshClicked(object? sender, RoutedEventArgs args) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_busy)
            return;
        try { LoadAliases(Aliases.SelectedItem as string); }
        catch (Exception error) when (IsSettingsError(error))
        {
            Aliases.ItemsSource = null;
            ResetMetrics();
            ServiceStatus.Text = Pick("Check service-targets.json before continuing.", "请先检查 service-targets.json 的格式和地址。");
        }
        await ReadPrivacyAsync(false);
    }

    private void LoadAliases(string? selected)
    {
        string[] names = ReadTargets().Targets.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        Aliases.ItemsSource = names;
        Aliases.SelectedItem = selected is not null && names.Contains(selected) ? selected : names.FirstOrDefault();
        ResetMetrics();
    }

    private ServiceTargets ReadTargets()
    {
        if (!File.Exists(_targetsPath))
            return new();
        using FileStream input = new(_targetsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length > 65536)
            throw new IOException();
        ServiceTargets targets = JsonSerializer.Deserialize<ServiceTargets>(input, Settings) ?? throw new JsonException();
        if (targets.Targets is null)
            throw new JsonException();
        foreach (string name in targets.Targets.Keys)
            _ = targets.Resolve(name);
        return targets;
    }

    private static bool IsSettingsError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or FormatException or JsonException;

    private void ShowEditor(bool show)
    {
        Editor.IsVisible = show;
        TargetBar.IsVisible = !show;
        EditButton.Content = show ? Cancel : Pick("Add or update target", "添加或更新目标");
        EditorHelp.Text = Pick("Use a new alias or reuse one to replace its URL. Public HTTPS only. Keep credentials out of this local file.",
            "输入新别名即可添加，同名则更新。仅使用公开的 HTTPS 地址，请勿在本地配置中填写凭据。");
        AliasInput.Text = UrlInput.Text = "";
        SetBusy(false);
        if (show)
            AliasInput.Focus();
    }

    private void EditClicked(object? sender, RoutedEventArgs args) => ShowEditor(!Editor.IsVisible);

    private void SaveClicked(object? sender, RoutedEventArgs args)
    {
        string alias = AliasInput.Text?.Trim() ?? "";
        try
        {
            if (!Uri.TryCreate(UrlInput.Text?.Trim(), UriKind.Absolute, out Uri? uri))
                throw new ArgumentException();
            ServiceTargets targets = ReadTargets();
            targets.Targets[alias] = uri;
            _ = targets.Resolve(alias);
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(targets, Settings);
            if (json.Length > 65536)
                throw new IOException();
            Directory.CreateDirectory(Path.GetDirectoryName(_targetsPath)!);
            string temporary = $"{_targetsPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temporary, json);
                File.Move(temporary, _targetsPath, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            ShowEditor(false);
            LoadAliases(alias);
            Footer.Text = Pick("Target saved locally. No requests sent.", "目标已保存在本地，尚未发送请求。");
        }
        catch (ArgumentException)
        {
            EditorHelp.Text = Pick("Use 1–48 letters, digits, _ or - and a public HTTPS URL without credentials, query or fragment.",
                "别名限 1–48 个英文字母、数字、下划线或连字符。公开 HTTPS 地址中请勿包含凭据、查询参数或片段。");
        }
        catch (Exception error) when (IsSettingsError(error))
        {
            EditorHelp.Text = Pick("Could not save. Check service-targets.json and local write access.", "保存失败，请检查 service-targets.json 和本地写入权限。");
        }
    }

    private async void ServiceClicked(object? sender, RoutedEventArgs args)
    {
        if (_busy || Aliases.SelectedItem is not string alias)
            return;
        ResetMetrics();
        SetBusy(true, Pick("Measuring response through the active proxy…", "正在通过当前代理测量服务响应…"));
        bool stream = StreamChoice.IsChecked == true;
        string[] command = stream ? ["diagnose", "--target", alias, "--stream", "--json"] : ["diagnose", "--target", alias, "--json"];
        try
        {
            ServiceDiagnosticResult? result = await GetReportAsync<ServiceDiagnosticResult>(command, ServiceStatus);
            if (result is null)
                return;
            if (result.Target != alias || result.Stream != stream)
            {
                ServiceStatus.Text = InvalidResponse;
                return;
            }
            ConnectValue.Text = Metric(result.ConnectMs);
            HeadersValue.Text = Metric(result.HeadersMs);
            FirstValue.Text = Metric(result.FirstByteMs);
            GapValue.Text = Metric(result.LargestGapMs);
            string http = result.HttpStatus is >= 100 and < 600 ? $"HTTP {result.HttpStatus}   ·   " : "";
            string reads = stream ? Pick($"   ·   {result.ReadCount} reads", $"   ·   读取 {result.ReadCount} 次") : "";
            ServiceStatus.Text = $"{http}{ServiceMessage(result.Status)}   ·   {Metric(result.TotalMs)}{reads}";
        }
        finally { SetBusy(false); }
    }

    private static string Metric(double? ms) => ms is >= 0 and < 100000 ? $"{ms:0.#} ms" : "—";

    private static string ServiceMessage(string status) => status switch
    {
        "ok" => Pick("Sample complete", "采样完成"),
        "sample-limit" => Pick("64 KiB sampled", "已采样 64 KiB"),
        "no-content" => Pick("Empty response body", "响应正文为空"),
        "single-read" => Pick("One read, gap unavailable", "仅一次读取，无法计算间隔"),
        "authentication-required" => Pick("Authentication required", "需要身份验证"),
        "access-denied" => Pick("Access denied", "访问被拒绝"),
        "not-found" => Pick("Endpoint unavailable", "目标地址不存在"),
        "redirect" => Pick("Redirect blocked", "未跟随重定向"),
        "rate-limited" => Pick("Rate limited", "请求频率受限"),
        "stream-stalled" => Pick("Stream stalled", "流式响应停滞"),
        "stream-interrupted" => Pick("Stream interrupted", "流式响应中断"),
        "first-byte-timeout" => Pick("First byte timed out", "首字节超时"),
        "headers-timeout" => Pick("Response headers timed out", "响应头超时"),
        "total-timeout" or "upstream-timeout" or "connect-timeout" => Pick("Request timed out", "请求超时"),
        "tls-failed" => Pick("TLS failed", "TLS 连接失败"),
        "proxy-tunnel-failed" => Pick("Proxy tunnel failed", "代理通道失败"),
        _ => Pick("Request failed", "请求失败")
    };

    private async void PrivacyClicked(object? sender, RoutedEventArgs args)
    {
        if (!_busy && _privacyReady)
            await ReadPrivacyAsync(true);
    }

    private async Task ReadPrivacyAsync(bool active)
    {
        _privacyReady = false;
        SetBusy(true, active ? Pick("Testing configured paths…", "正在检测已配置的路径…") : Pick("Reading local status…", "正在读取本地状态…"));
        try
        {
            string[] args = active ? ["privacy", "--test", "--json"] : ["privacy", "--json"];
            PrivacyReport? report = await GetReportAsync<PrivacyReport>(args, PrivacyStatus);
            if (report?.Checks is null || report.Checks.Count != 5 || report.Checks.Any(item => item is null))
            {
                if (report is not null)
                    PrivacyStatus.Text = InvalidResponse;
                ConnectionMode.Text = Unknown;
                Observations.ItemsSource = null;
                return;
            }
            ConnectionMode.Text = report.Mode switch
            {
                "system-proxy" => Proxy,
                "tun" => "TUN",
                "disconnected" => Offline,
                _ => Unknown
            };
            Observations.ItemsSource = report.Checks.Select(DiagnosticRow.From).ToArray();
            _privacyReady = report.Tested || report.Checks.Any(item => item.Reason == "ready");
            PrivacyStatus.Text = report.Tested
                ? Pick("Results compare the observed path with your saved references.", "检测结果根据本次观察值与已配置的参考地址比对得出。")
                : report.Checks.All(item => item.Reason == "not-configured")
                    ? Pick("Add endpoints and reference addresses in privacy-checks.json.", "请在 privacy-checks.json 中设置检测地址和参考出口。")
                    : Pick("Local readiness report. No network probes sent.", "本地配置检查完成，尚未发送网络探测请求。");
        }
        finally { SetBusy(false); }
    }

    private static string InvalidResponse => Pick("Could not verify the local diagnostic response.", "无法验证本地诊断结果。");

    private async Task<T?> GetReportAsync<T>(string[] arguments, TextBlock status) where T : class
    {
        try
        {
            CommandResult command = await _run(_closed.Token, arguments);
            Envelope<T>? reply = JsonSerializer.Deserialize<Envelope<T>>(command.Output, Web);
            if (reply is { SchemaVersion: 1 } && reply.Operation == arguments[0])
            {
                if (command.ExitCode == 0 && reply is { State: "ok", Error: null, Result: not null })
                    return reply.Result;
                status.Text = reply.Error?.Code switch
                {
                    "not_connected" => Pick("Connect a route first.", "请先连接节点。"),
                    "route_changed" => Pick("Route changed. Run the test again.", "线路已切换，请重新检测。"),
                    "target_not_configured" => Pick("Check the saved target and refresh.", "请检查已保存的目标并刷新。"),
                    "privacy_settings_invalid" => Pick("Check privacy-checks.json and refresh.", "请检查 privacy-checks.json 后刷新。"),
                    _ => InvalidResponse
                };
                return null;
            }
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { return null; }
        catch (Exception error) when (IsSettingsError(error) || error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        status.Text = InvalidResponse;
        return null;
    }

    private void CloseClicked(object? sender, RoutedEventArgs args) => Close();

    /// <summary>Reads only the stable command fields needed for safe display.</summary>
    private sealed record Envelope<T>(int SchemaVersion, string Operation, string State, T? Result, Failure? Error);
    /// <summary>Ignores raw messages and exposes only known error codes for translation.</summary>
    private sealed record Failure(string Code);
}

/// <summary>Maps the five known paths to translated display labels without reflecting arbitrary CLI output.</summary>
internal sealed record DiagnosticRow(string Path, string Via, string Detail, string Outcome, IBrush Accent)
{
    public static DiagnosticRow From(PrivacyCheck item)
    {
        string path = item.Path switch
        {
            "dns" => "DNS", "ipv4" => "IPv4", "ipv6" => "IPv6", "udp" => "UDP", "quic" => "QUIC", _ => "—"
        };
        string via = item.Via switch
        {
            "system-dns" => Pick("System resolver", "系统解析器"),
            "loopback-proxy" => Pick("Local proxy", "本地代理"),
            "system" => Pick("System route", "系统路由"),
            _ => "—"
        };
        string detail = item.Reason switch
        {
            "ready" => Pick("Ready to test", "可以检测"),
            "not-connected" => Pick("Connect first", "请先连接节点"),
            "not-configured" => Pick("No endpoint", "未设置检测地址"),
            "invalid-endpoint" => Pick("Check endpoint", "请检查检测地址"),
            "system-consent-required" => Pick("System tests disabled", "未启用系统路径检测"),
            "invalid-references" => Pick("Check references", "请检查参考地址"),
            "missing-references" => Pick("Reference needed", "缺少参考地址"),
            "timeout" => Pick("Timed out", "检测超时"),
            "transport-unavailable" => Pick("Transport unavailable", "传输不可用"),
            "wrong-address-family" => Pick("IP version mismatch", "IP 版本不符"),
            "unrecognized-egress" => Pick("No reference match", "未匹配参考地址"),
            "invalid-observation" => Pick("Unverified reply", "无法核实响应"),
            "direct-reference-match" or "proxy-reference-match" => Pick("Reference matched", "已匹配参考地址"),
            _ => Pick("No usable result", "无可用结果")
        };
        (string outcome, string color) = item switch
        {
            { Verified: true, Outcome: "proxy" } => (Pick("Proxy", "经代理"), "#74E7CE"),
            { Verified: true, Outcome: "direct" } => (Pick("Direct", "直连"), "#FFAC98"),
            { Outcome: "unsupported" } => (Pick("Unsupported", "不支持"), "#E9BC85"),
            { Reason: "ready" } => (Pick("Ready", "待测"), "#79D4FF"),
            _ => (Pick("Unknown", "未知"), "#9FB3CD")
        };
        return new(path, via, detail, outcome, new SolidColorBrush(Color.Parse(color)));
    }
}
