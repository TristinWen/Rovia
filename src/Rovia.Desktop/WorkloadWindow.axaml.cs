using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Tasks;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

/// <summary>A read-only test of task requirements. No executable or user credential enters this window.</summary>
public partial class WorkloadWindow : Window
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _directory;
    private readonly WorkloadHistory _history;
    private readonly Func<CancellationToken, string[], Task<CommandResult>> _run;
    private WorkloadPlan? _plan;
    private string? _targetKey;
    private WorkloadReceipt[] _receipts = [];
    private WorkloadTrial[] _trials = [];
    private WorkloadLimit[] _limits = [];
    private CancellationTokenSource? _pending;

    public WorkloadWindow() : this(DesktopRuntime.DataDirectory) { }

    internal WorkloadWindow(string directory, Func<CancellationToken, string[], Task<CommandResult>>? run = null)
    {
        _directory = directory;
        _history = new(directory);
        _run = run ?? new DesktopRuntime(directory).RunAsync;
        InitializeComponent();
        Plans.SelectionChanged += (_, _) => SelectPlan();
        RouteChoice.SelectionChanged += (_, _) => SelectPlan();
        Trials.SelectionChanged += (_, _) => DisplayTrial();
        Receipts.SelectionChanged += (_, _) => ShowReceipt(false);
        DenyDirect.Content = Pick("Task only · block direct rules, including LAN. Keep global settings.",
            "仅此任务 · 将直连规则改为阻断（包括局域网），全局设置不变");
        DenyDirect.IsCheckedChanged += (_, _) => SelectPlan();
        Keep.IsCheckedChanged += (_, _) => ExampleText();
        Closed += (_, _) => _pending?.Cancel();
        LoadPlans();
    }

    private void LoadPlans(string? selected = null)
    {
        try
        {
            var names = WorkloadPlan.List(_directory);
            Plans.ItemsSource = names;
            Plans.SelectedIndex = Math.Max(0, Array.FindIndex(names, n => n.Equals(selected, StringComparison.OrdinalIgnoreCase)));
            SelectPlan();
        }
        catch { SetEmpty(Pick("Review local workload files.", "请检查本地任务清单文件。")); }
    }

    private bool UseSystem => RouteChoice.SelectedItem == SystemProxy;
    private bool Shared => UseSystem || RouteChoice.SelectedItem == ActiveProxy;
    private string[] RouteOptions => UseSystem ? ["--system"] : Shared ? ["--active"] :
        DenyDirect.IsChecked == true ? ["--profile", "auto", "--deny-direct"] : ["--profile", "auto"];

    private void ExampleText()
    {
        DenyDirect.IsVisible = !Shared;
        var opt = Keep.IsChecked == true ? "" : " --no-receipt";
        var program = Shared ? "codex.exe" : "<program>";
        TestRoutes.Content = Shared ? MeasureActive : MeasureNow;
        ModeHint.Text = UseSystem
            ? Pick("Test the existing Windows proxy on 127.0.0.1 without changing settings or launching Codex.",
                "验收 Windows 当前使用的 127.0.0.1 本机代理，不修改设置，不启动 Codex。")
            : Shared ? Pick("Test the system proxy managed by Rovia without launching Codex.", "验收由 Rovia 管理的系统代理，不启动 Codex。")
            : ReadinessHint;
        ScopeHint.IsVisible = CopyExample.IsVisible = Shared;
        ScopeHint.Text = UseSystem ? SystemScope : ActiveScope;
        CopyExample.Content = CopyCommand;
        CopyExample.IsEnabled = Shared && _plan is not null;
        Example.Text = $"rovia run {string.Join(' ', RouteOptions)} --workload {Plans.SelectedItem as string ?? "<name>"}{opt} -- {program}";
    }

    private async void CopyClicked(object? sender, RoutedEventArgs args)
    {
        if (!CopyExample.IsEnabled || Example.Text is not { } command) return;
        try
        {
            if (Clipboard is null) throw new InvalidOperationException();
            await Clipboard.SetTextAsync(command);
            if (command == Example.Text) CopyExample.Content = Pick("Copied", "已复制");
        }
        catch { CopyExample.Content = Pick("Select to copy", "请选中后复制"); }
    }

    private void SetEmpty(string message)
    {
        _plan = null;
        _targetKey = null;
        _receipts = [];
        _trials = [];
        Receipts.ItemsSource = null;
        Trials.ItemsSource = null;
        Evidence.ItemsSource = null;
        Trials.IsVisible = Headings.IsVisible = false;
        GettingStarted.IsVisible = true;
        Receipts.PlaceholderText = NoReceipts;
        TestRoutes.IsEnabled = Replay.IsEnabled = false;
        Edit.IsEnabled = Plans.SelectedItem is string;
        SetHeadline(message);
        Details.Text = "";
        ExampleText();
    }

    private (WorkloadPlan Plan, string Key) Resolve(string name)
    {
        var plan = WorkloadPlan.Load(_directory, name);
        using FileStream file = new(Path.Combine(_directory, "service-targets.json"), FileMode.Open,
            FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length > 65536) throw new InvalidDataException();
        var targets = JsonSerializer.Deserialize<ServiceTargets>(file, new JsonSerializerOptions(Json)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException();
        return (plan, WorkloadGate.Identity(plan, targets));
    }

    private void SelectPlan()
    {
        SetEmpty(Pick("Add service targets, then create a workload.", "先添加服务目标，再新建任务清单。"));
        if (Plans.SelectedItem is not string name) return;
        try
        {
            (_plan, _targetKey) = Resolve(name);
            ExampleText();
            TestRoutes.IsEnabled = Headings.IsVisible = true;
            GettingStarted.IsVisible = false;
            SetHeadline(Pick("Ready to test", "待验收"));
            Details.Text = Pick("Values show observed time / limit. A dash means no sample or no limit.",
                "数值为实测耗时 / 上限，横线表示暂无样本或未设置上限。");
            Display([], CurrentLimits());
            LoadHistory();
        }
        catch { SetEmpty(Pick("Review the workload and its service targets.", "请检查清单与服务目标是否匹配。")); }
    }

    private void LoadHistory()
    {
        try
        {
            _receipts = _history.Read().Where(r => r.TargetKey == _targetKey).ToArray();
            Receipts.PlaceholderText = _receipts.Length > 0 ? Pick("Select a receipt", "选择本地回执") : NoReceipts;
            Receipts.ItemsSource = _receipts.Select(r =>
                $"{r.RecordedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}   ·   {Outcome(r.Outcome)}   ·   {r.Id[..6]}").ToArray();
            Receipts.SelectedIndex = -1;
        }
        catch { Details.Text = Pick("Cannot read local receipts.", "无法载入本地回执。"); }
        Replay.IsEnabled = false;
    }

    private WorkloadLimit[] CurrentLimits() => _plan!.Needs.Select(n => new WorkloadLimit(n.FirstByteMs, n.MaxGapMs)).ToArray();

    private void ShowReceipt(bool simulate)
    {
        int i = Receipts.SelectedIndex;
        Replay.IsEnabled = i >= 0 && i < _receipts.Length;
        if (!Replay.IsEnabled || _plan is null) return;
        var row = _receipts[i];
        var trials = simulate ? row.Replay(_plan, _targetKey!) : row.Trials;
        SetHeadline(simulate ? Pick("Offline simulation · ", "离线复判 · ") +
                (trials.Length == 0 ? Pick("No samples", "无样本") :
                 trials.Any(t => t.Passed) ? Pick("Meets limits", "符合阈值") : Pick("Does not meet limits", "不符合阈值"))
            : Pick("Receipt · ", "历史回执 · ") + Outcome(row.Outcome));
        Details.Text = simulate
            ? Pick("Current limits applied to old samples. No new requests or permission to launch.", "用当前阈值复判旧样本，未发起请求，不可用于启动。")
            : Pick("Historical measurements and limits. Edit the workload, then recheck this receipt offline.", "展示当时的实测值和上限。编辑清单后，可选择这条回执离线复判。");
        Display(trials, simulate ? CurrentLimits() : row.Limits);
    }

    private static string Outcome(string value) => value switch
    {
        "passed" => Pick("Passed", "验收通过"),
        "completed" => Pick("Completed", "任务完成"),
        "child-error" => Pick("Client error", "程序异常退出"),
        "cancelled" => Pick("Cancelled", "已取消"),
        "interrupted" => Pick("Interrupted", "任务中断"),
        "rejected" => Pick("Rejected", "验收未通过"),
        _ => Pick("Unavailable", "不可用")
    };

    private void SetHeadline(string text, bool? passed = null)
    {
        Headline.Text = text;
        Headline.Foreground = Brush.Parse(passed switch { true => "#68E3B2", false => "#FFC082", _ => "#A8DEFF" });
    }

    private void Display(WorkloadTrial[] trials, WorkloadLimit[] limits)
    {
        _trials = trials;
        _limits = limits;
        Trials.ItemsSource = trials.Select((t, i) =>
            $"{TrialName} {i + 1}   ·   {t.Checks.Count(c => c.Verdict == "pass")} / {t.Checks.Length}").ToArray();
        Trials.IsVisible = trials.Length > 0;
        Trials.SelectedIndex = trials.Length - 1;
        DisplayTrial();
    }

    internal sealed record Item(string Alias, string First, string Gap, double FirstRatio, double GapRatio,
        IBrush FirstColor, IBrush GapColor, string Verdict, IBrush Color);
    private static double Ratio(int? ms, int? limit) => ms.HasValue && limit > 0 ? Math.Min(100, ms.Value * 100d / limit.Value) : 0;
    private static IBrush Gauge(int? ms, int? limit) => Brush.Parse(ms > limit ? "#FFA66F" : "#61D1FA");
    private static string Metric(int? ms, int? limit) => limit == null ? "—" : $"{ms?.ToString() ?? "—"} / {limit}";
    private void DisplayTrial()
    {
        if (_plan == null) return;
        int index = Trials.SelectedIndex;
        var trial = index >= 0 && index < _trials.Length ? _trials[index] : null;
        Evidence.ItemsSource = _plan.Needs.Select((need, slot) =>
        {
            var limit = _limits[slot];
            var check = trial?.Checks.FirstOrDefault(c => c.Sample.Slot == slot);
            int? first = check?.Sample.FirstByteMs, gap = check?.Sample.MaxGapMs;
            var verdict = check?.Verdict switch
            {
                "pass" => Pick("Pass", "达标"),
                "first-byte" => Pick("Slow first byte", "首字节超时"),
                "stream-gap" => Pick("Stream gap", "流式停顿超限"),
                "service-error" => Pick("Service error", "服务请求失败"),
                "insufficient" => Pick("Insufficient data", "样本不足"),
                _ => "—"
            };
            return new Item(need.Target, Metric(first, limit.FirstByteMs), Metric(gap, limit.MaxGapMs),
                Ratio(first, limit.FirstByteMs), Ratio(gap, limit.MaxGapMs),
                Gauge(first, limit.FirstByteMs), Gauge(gap, limit.MaxGapMs), verdict,
                Brush.Parse(check == null ? "#97AABF" : check.Verdict == "pass" ? "#68E3B2" : "#FFC082"));
        }).ToArray();
    }

    private async void TargetsClicked(object? sender, RoutedEventArgs args)
    {
        await new DiagnosticsWindow(_directory).ShowDialog(this);
        SelectPlan();
    }

    private async Task EditorAsync(string? name)
    {
        var saved = await new WorkloadEditorWindow(_directory, name).ShowDialog<string?>(this);
        if (saved is not null) LoadPlans(saved);
    }
    private async void NewClicked(object? sender, RoutedEventArgs args) => await EditorAsync(null);
    private async void EditClicked(object? sender, RoutedEventArgs args) => await EditorAsync(Plans.SelectedItem as string);
    private void ReplayClicked(object? sender, RoutedEventArgs args) => ShowReceipt(true);
    private async void ClearClicked(object? sender, RoutedEventArgs args)
    {
        if (!await ConfirmationDialog.ShowAsync(this, DiscardHistory,
            Pick("Delete local receipts for all workloads?", "删除所有任务清单的本地回执？"), DiscardHistory)) return;
        try { await Task.Run(_history.Clear); SelectPlan(); }
        catch { Details.Text = Pick("Could not clear local receipts.", "无法清空本地回执。"); }
    }

    private async void MeasureClicked(object? sender, RoutedEventArgs args)
    {
        var message = UseSystem
            ? Pick("Use the current Windows proxy to check egress and send public GET requests to the saved targets? Only continue if you trust this local proxy. Its upstream route and DNS are unknown.",
                "通过 Windows 当前的本机代理检查出口并访问公开检测目标？上游线路和 DNS 未知，请仅在信任该代理时继续。")
            : Shared ? Pick("Check egress and send public GET requests through the connected Rovia system proxy? This test will not launch Codex.",
                "通过已连接的 Rovia 系统代理检查出口并访问清单中的公开检测目标？本次验收不会启动 Codex。")
            : Pick("Check egress and send public GET requests to each saved target on up to three candidates? This can take two minutes.",
                "将检查出口，并通过最多三条候选线路访问清单中的公开检测目标。最长约两分钟。");
        if (!Shared && DenyDirect.IsChecked == true)
            message += Pick(" Direct rules will reject traffic in this temporary proxy.", " 临时代理中的直连规则将阻断相关流量。");
        var title = Shared ? MeasureActive : MeasureNow;
        if (await ConfirmationDialog.ShowAsync(this, title, message, title))
            await MeasureAsync();
    }

    private void CancelClicked(object? sender, RoutedEventArgs args) => _pending?.Cancel();

    internal async Task MeasureAsync()
    {
        if (_plan == null || Plans.SelectedItem is not string name || _pending != null) return;
        Controls.IsEnabled = false;
        Measuring.Text = Shared ? Pick("Testing the connected proxy without launching Codex.", "正在验收当前代理，不会启动 Codex。") : MeasuringWorkload;
        Waiting.IsVisible = true;
        _pending = new(TimeSpan.FromSeconds(135));
        try
        {
            Receipts.SelectedIndex = -1;
            SetHeadline(Pick("Testing dependencies together…", "正在并行验收各项依赖…"));
            Details.Text = Pick("The system proxy is unchanged.", "本次验收不修改系统代理。");
            Display([], CurrentLimits());
            string[] options = Keep.IsChecked == true ? [] : ["--no-receipt"];
            var result = await _run(_pending.Token, ["preflight", .. RouteOptions, "--workload", name, "--json", .. options]);
            using JsonDocument document = JsonDocument.Parse(result.Output);
            var response = document.RootElement;
            var current = Resolve(name);
            if (current.Key != _targetKey || !_plan.Needs.SequenceEqual(current.Plan.Needs) ||
                response.GetProperty("schemaVersion").GetInt32() != 1 || response.GetProperty("operation").GetString() != "preflight")
                throw new InvalidDataException();
            var data = response.GetProperty("result");
            WorkloadTrial[] trials = data.ValueKind == JsonValueKind.Object
                ? data.GetProperty("trials").Deserialize<WorkloadTrial[]>(Json) ?? [] : [];
            bool passed = result.ExitCode == 0 && response.GetProperty("state").GetString() == "passed" &&
                trials.LastOrDefault()?.Passed == true && trials.Last().Checks.Length == _plan.Needs.Length;
            string? error = result.ExitCode != 0 ? response.GetProperty("error").GetProperty("code").GetString() : null;
            SetHeadline(passed ? Outcome("passed") : error == "workload_rejected" ? Outcome("rejected") : Outcome("unavailable"), passed);
            Display(trials, CurrentLimits());
            Details.Text = error switch
            {
                "system_proxy_mismatch" when UseSystem => Pick("Windows must already use a single proxy at 127.0.0.1 with a port and no PAC script.",
                    "请检查 Windows 代理。仅支持单个 127.0.0.1 地址和端口，不能同时使用 PAC 脚本。"),
                "not_connected" or "system_proxy_mismatch" => Pick("Connect Rovia in system proxy mode and retry.", "请先使用 Rovia 的系统代理模式连接，再重试。"),
                "route_changed" when UseSystem => Pick("The proxy or its listener changed or could not be verified. Check the local proxy before retrying.",
                    "代理或监听进程发生变化，或无法核实其身份。请检查本机代理后重试。"),
                "route_changed" => Pick("The route changed. Test the new connection again.", "线路已变更，请重新验收当前连接。"),
                "unsupported_policy" when !Shared && DenyDirect.IsChecked != true =>
                    Pick("For direct rules, try blocking them for this task. Process rules remain incompatible.",
                        "可勾选仅此任务阻断直连规则后重试。按进程分流仍不兼容。"),
                "unsupported_policy" => Pick("Review direct, per-app or incompatible backend policies.", "请检查直连、应用分流规则及后端兼容性。"),
                "profile_not_found" or "no_route" => Pick("Import a compatible, reachable route first.", "请先导入兼容且可用的节点。"),
                "workload_rejected" => Pick("No route met every limit. Compare the samples by trial.", "没有线路同时达标。可切换采样批次查看每项差距。"),
                _ when passed => Pick("Sample / limit in ms. This test does not guarantee future traffic.", "实测耗时 / 上限，单位毫秒。仅反映本次采样。"),
                _ when UseSystem => Pick("Check the local Windows proxy and service targets.", "请检查 Windows 本机代理与服务目标。"),
                _ => Pick("Check your targets, routes and local backend installation.", "请检查服务目标、可用节点与本机后端安装。")
            };
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("storage", out var storage) && storage.GetString() == "unavailable")
                Details.Text += Pick(" Receipt not saved.", " 回执未保存。");
            LoadHistory();
        }
        catch (OperationCanceledException)
        {
            SetHeadline(Pick("Check cancelled", "验收已取消"));
            Details.Text = Shared ? Pick("Only the test was cancelled.", "仅取消本次验收。")
                : Pick("The temporary session has been asked to stop.", "已请求停止临时会话。");
        }
        catch { SetHeadline(Pick("Result unavailable. Refresh the workload.", "验收结果不可用，请重新选择清单。"), false); }
        finally { _pending.Dispose(); _pending = null; Waiting.IsVisible = false; Controls.IsEnabled = true; }
    }
}
