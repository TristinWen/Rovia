using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Rovia.Runtime.Tasks;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

/// <summary>Use the same redacted task reports as the CLI. No node configuration is read here.</summary>
public partial class ActivityWindow : Window
{
    private readonly Func<CancellationToken, string[], Task<CommandResult>> _run;
    private readonly CancellationTokenSource _closed = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _busy;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private sealed record Row(string SessionId, DateTimeOffset StartedAt, string Mode, TaskPathEvidence Path,
        string? Outcome, TaskEvent[]? Events, string? Standby);
    private Row[] _rows = [];
    private Row? Current => Items.SelectedIndex is int i && i >= 0 && i < _rows.Length ? _rows[i] : null;

    public ActivityWindow() : this(DesktopRuntime.DataDirectory) { }
    internal ActivityWindow(string dir) : this(new DesktopRuntime(dir).RunAsync)
    {
        Memory.Content = Pick("Route memory", "线路记忆");
        Memory.Click += async (_, _) => await new RouteMemoryWindow(dir).ShowDialog(this);
        PlanTask.Click += async (_, _) => await new SessionPlannerWindow(dir).ShowDialog(this);
    }
    internal ActivityWindow(Func<CancellationToken, string[], Task<CommandResult>> run)
    {
        _run = run;
        InitializeComponent();
        Title = Heading.Text = TaskCenter;
        LiveLabel.Text = Pick("Running", "正在运行");
        RecordedLabel.Text = Pick("Recorded sessions", "已记录会话");
        LostLabel.Text = Pick("Route losses", "线路丢失");
        PlanTask.Content = Pick("Plan a task", "规划任务");
        Reload.Content = Pick("Refresh", "刷新");
        Stop.Content = Pick("Stop this session", "停止此会话");
        Clear.Content = Pick("Clear timeline history", "清空时间线记录");
        Scope.Text = Pick("TCP samples only. Local matches do not verify upstream, DNS or UDP. Process exit cannot certify the work.",
            "仅采样 TCP。本地端口匹配无法证明上游出口、DNS 或 UDP 路径。进程退出不代表任务验收通过。");
        Items.SelectionChanged += (_, _) => Display();
        Reload.Click += async (_, _) => await Refresh();
        Clear.Click += async (_, _) =>
        {
            if (await ConfirmationDialog.ShowAsync(this, TaskCenter, Pick("Delete all saved timelines?", "删除全部已保存的时间线？"), Pick("Delete", "删除")))
                await Refresh("incident", "clear");
        };
        Stop.Click += async (_, _) =>
        {
            if (Current is { Outcome: null } row && await ConfirmationDialog.ShowAsync(this, TaskCenter,
                Pick("Stop the selected child? Unsaved work may be lost.", "停止选中会话的子进程？未保存的工作可能丢失。"), Pick("Stop", "停止")))
                await Refresh("disconnect", "--session", row.SessionId, "--wait");
        };
        Opened += async (_, _) => { _timer.Start(); await Refresh(); };
        _timer.Tick += async (_, _) => { if (IsActive && IsVisible) await Refresh(); };
        Closed += (_, _) => { _timer.Stop(); _closed.Cancel(); };
    }

    private async Task<JsonElement> Query(params string[] args)
    {
        var result = await _run(_closed.Token, [.. args, "--json"]);
        using var json = JsonDocument.Parse(result.RequireSuccess());
        var root = json.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1 || root.GetProperty("operation").GetString() != args[0])
            throw new InvalidDataException();
        return root.GetProperty("result").Clone();
    }

    private async Task Refresh(params string[] action)
    {
        if (_busy) return;
        _busy = true;
        Reload.IsEnabled = Stop.IsEnabled = Clear.IsEnabled = false;
        try
        {
            if (action.Length != 0) await Query(action);
            var live = (await Query("paths")).GetProperty("sessions").Deserialize<Row[]>(Web)!;
            var history = (await Query("incident", "list")).GetProperty("incidents").Deserialize<Row[]>(Web)!;
            var selected = Current?.SessionId;
            var rows = history.Concat(live).DistinctBy(x => x.SessionId).OrderBy(x => x.Outcome != null)
                .ThenByDescending(x => x.StartedAt).ToArray();
            if (rows.Any(r => r.Path == null || !Guid.TryParseExact(r.SessionId, "N", out _))) throw new InvalidDataException();
            Live.Text = rows.Count(r => r.Outcome == null).ToString();
            Recorded.Text = history.Length.ToString();
            Lost.Text = history.Count(i => i.Outcome == "route-lost").ToString();
            _rows = rows;
            Items.ItemsSource = rows.Select(x => new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = $"{x.StartedAt.LocalDateTime:MM/dd HH:mm:ss}    {x.SessionId[..7]}" },
                    new TextBlock { Text = Describe(x.Outcome), Opacity = .76, FontSize = 12 }
                }
            }).ToArray();
            Items.SelectedIndex = rows.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(rows, r => r.SessionId == selected));
            Clear.IsEnabled = history.Length > 0;
            Display();
        }
        catch
        {
            Live.Text = Recorded.Text = Lost.Text = "—";
            Items.ItemsSource = null;
            _rows = [];
            Display();
            Verdict.Text = Pick("Unable to refresh. Check CLI version and local files.", "刷新失败，请检查 CLI 版本和本地记录。");
        }
        finally { Reload.IsEnabled = true; _busy = false; }
    }

    private void Display()
    {
        Timeline.Children.Clear();
        Stop.IsVisible = Stop.IsEnabled = Current is { Outcome: null };
        if (Current is not { } row)
        {
            Verdict.Text = Pick("No task sessions yet", "还没有任务会话");
            Summary.Text = Pick("Start a program through Rovia to see the observed network path.", "使用 Rovia 启动程序后，可在这里查看实际采样路径。");
            Timeline.Children.Add(new SelectableTextBlock { Text = "rovia run --profile auto -- <program>" });
            return;
        }
        var p = row.Path;
        Verdict.Text = p.Status switch
        {
            "partial" => Pick("Local proxy observed", "已观测到预期本地代理"),
            "mixed" => Pick("Mixed TCP paths", "观测到多种 TCP 路径"),
            "mismatch" => Pick("External TCP peer observed", "观测到外部 TCP 连接"),
            _ => Pick("Insufficient evidence", "路径证据不足")
        };
        Summary.Text = Pick($"Proxy {p.Expected}/{p.Samples}    Other local {p.OtherLoopback}    External {p.OffLoopback}",
            $"预期代理 {p.Expected}/{p.Samples}    其他本地 {p.OtherLoopback}    外部 {p.OffLoopback}") +
            "\n" + Pick($"Peak {p.PeakWorkingSetBytes / 1048576d:F1} MiB   CPU {p.CpuMs} ms   Children {p.Descendants}",
            $"峰值 {p.PeakWorkingSetBytes / 1048576d:F1} MiB    CPU {p.CpuMs} ms    子进程 {p.Descendants}");
        if (row.Standby != null) Timeline.Children.Add(new TextBlock { Text = Describe(row.Standby) });
        foreach (var item in row.Events ?? [new(row.StartedAt, "running")])
            Timeline.Children.Add(new TextBlock { Text = $"{item.At.LocalDateTime:HH:mm:ss}      ·      {Describe(item.Code)}" });
    }

    private static string Describe(string? code) => code switch
    {
        "turn-started" => Pick("Codex turn started", "Codex 开始处理"),
        "turn-completed" => Pick("Codex turn completed", "Codex 回合结束"),
        "turn-failed" => Pick("Codex turn failed", "Codex 回合失败"),
        "tool-started" => Pick("Tool started", "工具开始执行"),
        "tool-completed" => Pick("Tool finished", "工具执行完成"),
        "tool-failed" => Pick("Tool failed", "工具执行失败"),
        "client-error" => Pick("Client error", "客户端报告错误"),
        "standby-ready" => Pick("Standby verified", "备用线路已验证"),
        "standby-unavailable" => Pick("Standby unavailable", "备用线路不可用"),
        "primary-unhealthy" => Pick("Primary failed verification", "主线路异常"),
        "standby-promoted" => Pick("New connections on standby", "新连接已切换至备用线路"),
        "standby-lost" => Pick("Standby lost", "备用线路丢失"),
        "route-ready" => Pick("Route verified at startup", "启动时线路验收通过"),
        "child-started" => Pick("Client launched", "客户端已启动"),
        "exit-zero" => Pick("Exit code 0", "进程退出码 0"),
        "exit-error" => Pick("Nonzero exit", "进程退出码非零"),
        "cancelled" => Pick("Cancelled", "已取消"),
        "route-lost" => Pick("Route lost", "线路丢失"),
        "interrupted" => Pick("Interrupted", "已中断"),
        "expected-peer" => Pick("Expected listener", "命中预期代理端口"),
        "other-loopback" => Pick("Other local peer", "其他本地端口"),
        "off-loopback" => Pick("External TCP peer", "外部 TCP 连接"),
        "network-changed" => Pick("Network changed", "网络发生变化"),
        "sampling-gap" or "sampling-stopped" => Pick("Sampling interrupted", "采样中断"),
        "running" or null => Pick("Running", "正在运行"),
        _ => Pick("Unknown event", "未知事件")
    };
}
