using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Rovia.Runtime.Tasks;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

/// <summary>Local route evidence for one workload. Reads and mutations use the same CLI as agents.</summary>
public partial class RouteMemoryWindow : Window
{
    private static readonly string[] Modes = ["off", "observe", "prefer"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Func<CancellationToken, string[], Task<CommandResult>> _run;
    private readonly CancellationTokenSource _closed = new();
    private readonly Func<Task<bool>> _confirm;
    private int _current = -1;
    private bool _busy;

    internal sealed record Item(string Id, string Route, string PassRatio, string First, string Gap, int Stops,
        string Score, string Confidence, IBrush Accent, string Details);

    public RouteMemoryWindow() : this(DesktopRuntime.DataDirectory) { }

    internal RouteMemoryWindow(string directory, Func<CancellationToken, string[], Task<CommandResult>>? run = null,
        Func<Task<bool>>? confirm = null)
    {
        _run = run ?? new DesktopRuntime(directory).RunAsync;
        InitializeComponent();
        Heading.Text = Title = Pick("Route memory", "线路记忆");
        Mode.ItemsSource = new[] { Pick("Off", "关闭"), Pick("Observe only", "仅观察"), Pick("Prefer proven routes", "优先历史表现") };
        SaveMode.Content = Pick("Apply", "应用模式");
        Reload.Content = Pick("Refresh", "刷新");
        Plans.PlaceholderText = Pick("Choose a workload", "选择任务清单");
        ClearHistory.Content = Pick("Clear all receipts", "清空所有回执");
        _confirm = confirm ?? (() => ConfirmationDialog.ShowAsync(this, Title!,
            Pick("Delete every workload receipt and its route history on this device? The memory setting stays unchanged.",
                "确认删除此设备所有任务的回执和关联线路记录？当前记忆模式保持不变。"),
            Pick("Delete receipts", "删除回执")));
        RouteLabel.Text = Pick("Route ID", "线路 ID");
        PassedLabel.Text = Pick("Pass / trials", "通过 / 采样");
        P95Label.Text = Pick("P95 first", "首字节 P95");
        GapLabel.Text = Pick("Max gap", "最长间隔");
        StopsLabel.Text = Pick("Interrupted", "中断次数");
        ScoreLabel.Text = Pick("Score", "评分");
        ConfidenceLabel.Text = Pick("Evidence", "样本可信度");
        EvidenceHint.Text = Pick("Timings in ms. Ranking requires 3 trials, at least one in the last 7 days, and total weight ≥ 2. Each launch requires fresh checks.",
            "耗时单位为毫秒。至少 3 次采样，其中近 7 天至少 1 次，累计权重达到 2 才参与排序。每次启动仍需重新验收。");
        Mode.SelectionChanged += (_, _) => DescribeMode();
        Plans.SelectionChanged += async (_, _) => { if (!_busy) await UpdateAsync(); };
        Opened += async (_, _) => await UpdateAsync(reload: true);
        Closed += (_, _) => _closed.Cancel();
    }

    private static string Details(RouteEvidence e)
    {
        string latency = e.RecentP95SlowestMs?.ToString() ?? "—";
        return Pick($"Weight ≥ {Math.Floor(e.EffectiveWeight * 100) / 100:0.00} · 7 days: {e.RecentSamples} trials · Slowest service P95: {latency} ms",
            $"有效权重 ≥ {Math.Floor(e.EffectiveWeight * 100) / 100:0.00} · 近 7 天 {e.RecentSamples} 次采样 · 最慢服务首字节 P95 为 {latency} 毫秒");
    }

    private void DescribeMode()
    {
        SaveMode.IsEnabled = _current >= 0 && Mode.SelectedIndex >= 0 && Mode.SelectedIndex != _current;
        ModeHint.Text = Mode.SelectedIndex switch
        {
            0 => Pick("Stop attaching route IDs to new receipts. Existing history remains until cleared.",
                "新回执不再关联线路 ID。已有记录会保留，可单独清空。"),
            1 => Pick("Attach local route IDs to workload receipts without changing automatic route order.",
                "在本地任务回执中记录线路 ID，保持现有自动选路顺序。"),
            2 => Pick("Rank by local scores. Among uninterrupted passes, prefer a recent P95 at least 100 ms and 15% faster.",
                "按本地评分调整自动选路。全通过且无中断时，近期 P95 至少快 100 毫秒且降幅达到 15% 才优先。"),
            _ => ""
        };
    }

    private async Task<JsonElement> Request(params string[] args)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var reply = await _run(timeout.Token, [.. args, "--json"]);
        _closed.Token.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(reply.RequireSuccess());
        var root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1 || root.GetProperty("operation").GetString() != args[0] ||
            root.GetProperty("state").GetString() != "ok") throw new InvalidDataException();
        return root.GetProperty("result").Clone();
    }

    private async Task UpdateAsync(bool reload = false, string? mode = null, bool clear = false)
    {
        if (_busy || _closed.IsCancellationRequested) return;
        _busy = true;
        Panel.IsEnabled = false;
        Rows.ItemsSource = null;
        Summary.Text = Pick("Loading…", "正在读取…");
        Empty.Text = Status.Text = "";
        try
        {
            if (clear && !(await Request("receipts", "--clear", "--confirm")).GetProperty("cleared").GetBoolean())
                throw new InvalidDataException();
            if (reload || mode != null)
            {
                var settings = mode == null ? await Request("memory") : await Request("memory", mode);
                _current = Array.IndexOf(Modes, settings.GetProperty("mode").GetString());
                if (_current < 0) throw new InvalidDataException();
                Mode.SelectedIndex = _current;
                DescribeMode();
                var count = settings.GetProperty("maxReceipts").GetInt32();
                var days = settings.GetProperty("halfLifeDays").GetInt32();
                Retention.Text = Pick($"All workloads share the latest {count} local receipts. Scores use up to 30 days of data. Weight halves every {days} days.",
                    $"所有任务共用最近 {count} 条本机回执。评分使用近 30 天的数据，样本权重每 {days} 天减半。");
            }
            if (reload)
            {
                var previous = Plans.SelectedItem as string;
                string[] names = (await Request("workloads")).GetProperty("names").Deserialize<string[]>() ?? [];
                Plans.ItemsSource = names;
                Plans.SelectedIndex = names.Length == 0 ? -1 : Math.Max(0, Array.IndexOf(names, previous));
            }
            if (Plans.SelectedItem is string name)
            {
                var result = await Request("memory", "--workload", name);
                var evidence = result.GetProperty("evidence").Deserialize<RouteEvidence[]>(Json) ?? [];
                var qualified = evidence.Count(e => e.Qualified);
                Summary.Text = Pick($"{qualified} / {evidence.Length} routes eligible", $"{qualified} / {evidence.Length} 条线路可参与排序");
                if (result.TryGetProperty("access", out var access))
                    Summary.Text += "  ·  " + (access.GetString() switch
                    {
                        "wifi" => "Wi-Fi", "ethernet" => Pick("Ethernet", "以太网"), "mixed" => Pick("Mixed", "混合网络"),
                        "other" => Pick("Other", "其他网络"), _ => Pick("Unknown", "网络未知")
                    });
                Rows.ItemsSource = evidence.Select(e => new Item(e.Route[6..16], e.Route, $"{e.Passed} / {e.Samples}",
                    e.P95FirstByteMs?.ToString() ?? "—", e.MaxGapMs?.ToString() ?? "—", e.Interrupted, e.Score.ToString("0.000"),
                    e.Qualified ? Pick("Eligible", "样本充足") : Pick("Limited", "样本不足"),
                    Brush.Parse(e.Qualified ? "#68E3B2" : "#FFC082"), Details(e))).ToArray();
                if (evidence.Length == 0)
                    Empty.Text = Pick("No matching samples. Enable observation and test a private route with this workload.",
                        "暂无匹配样本。请启用观察模式，并用当前任务清单验收独立线路。");
            }
            else
            {
                Summary.Text = Pick("No workloads", "暂无任务清单");
                Empty.Text = Pick("Create a workload in Task readiness.", "请先在任务验收页面创建清单。");
            }
            Status.Text = clear ? Pick("All workload receipts cleared.", "已清空所有任务回执。")
                : mode != null ? Pick("Mode saved for all workloads.", "已为全部任务保存模式。")
                : Pick("Local evidence only. No network test was run.", "仅查看本机记录，未发起网络检测。");
        }
        catch (Exception)
        {
            if (_closed.IsCancellationRequested) return;
            Summary.Text = Pick("Data unavailable", "数据不可用");
            Status.Text = Pick("Refresh to check the current mode, workload targets and local receipts.",
                "请刷新并检查当前模式、清单目标和本地回执。");
        }
        finally { Panel.IsEnabled = true; _busy = false; }
    }

    private async void ReloadClicked(object? sender, RoutedEventArgs e) => await UpdateAsync(reload: true);

    private async void SaveClicked(object? sender, RoutedEventArgs e)
    {
        if (SaveMode.IsEnabled) await UpdateAsync(mode: Modes[Mode.SelectedIndex]);
    }

    private async void ClearClicked(object? sender, RoutedEventArgs e)
    {
        if (!_busy && await _confirm()) await UpdateAsync(clear: true);
    }
}
