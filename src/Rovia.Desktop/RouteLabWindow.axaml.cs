using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Rovia.Config.Storage;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

/// <summary>Compare the editor draft against the saved routing file without starting a backend.</summary>
public partial class RouteLabWindow : Window
{
    private readonly RuleSnapshots _store;
    private readonly RoutingConfiguration _before;
    private readonly RoutingConfiguration _after;
    private RuleSnapshots.Entry[] _entries = [];

    public RouteLabWindow() : this(DesktopRuntime.DataDirectory, new()) { }

    internal RouteLabWindow(string directory, RoutingConfiguration draft)
    {
        var profiles = new RuleProfiles(directory);
        _store = new RuleSnapshots(directory);
        _before = profiles.AnalysisPolicy(profiles.Read());
        _after = profiles.AnalysisPolicy(draft);
        InitializeComponent();
        Heading.Text = Title = Pick("Route lab", "分流实验室");
        Scope.Text = Pick("Offline preview with app rules. No DNS or network requests. Row numbers include disabled rules.",
            "离线比较已保存配置和编辑器草稿，包含应用分流。不会访问网络或解析 DNS。行号包含停用的规则。");
        Domain.Watermark = Pick("Domain · example.org", "域名 · example.org");
        Ip.Watermark = Pick("Destination IP", "目标 IP");
        Port.Watermark = Pick("Port", "端口");
        ProcessName.Watermark = Pick("Process · git.exe", "进程 · git.exe");
        Network.ItemsSource = new[] { "tcp", "udp" };
        Protocol.ItemsSource = new[] { Pick("Protocol", "应用协议"), "tls", "http", "dns", "quic", "ssh", "stun", "bittorrent" };
        Inbound.ItemsSource = new[] { "mixed-in", "tun-in" };
        Network.SelectedIndex = Protocol.SelectedIndex = Inbound.SelectedIndex = 0;
        CurrentLabel.Text = Pick("Saved policy", "当前配置");
        DraftLabel.Text = Pick("Editor draft", "编辑器草稿");
        Preview.Content = Pick("Compare", "比较路径");
        Lint.Content = Pick("Inspect rules", "检查规则");
        RunSuite.Content = Pick("Test clipboard JSON", "用剪贴板 JSON 测试");
        Capture.Content = Pick("Snapshot saved policy", "快照当前配置");
        Restore.Content = Pick("Restore", "恢复快照");
        Library.PlaceholderText = Pick("No routing snapshots", "暂无分流快照");
        Notice.Text = Pick("Keeps 12 local routing and DNS snapshots. App rules and drafts are excluded.",
            "仅保留最近 12 份分流和 DNS 快照，应用规则和未保存的草稿不在快照内。");
        TestHint.Text = """{"tests":[{"domain":"example.org","port":443,"network":"tcp","expect":"proxy"}]}""";
        foreach (var field in new[] { Domain, Ip, Port, ProcessName })
            field.TextChanging += (_, _) => ClearPreview();
        foreach (var field in new[] { Network, Protocol, Inbound })
            field.SelectionChanged += (_, _) => ClearPreview();
        ClearPreview();
        ShowFindings();
        RefreshSnapshots();
    }

    private void ClearPreview() => Current.Text = Proposed.Text = "—";

    private static string Display(RouteDecision result)
    {
        string decision = result.Action switch
        {
            "direct" => Direct, "proxy" => ProxyRoute, "block" => Block,
            _ => Pick("Unknown", "待验证")
        };
        string reason = result.Reason switch
        {
            "fallback" => Pick("Default", "默认出口"),
            "rule-set" => Pick("External set", "需规则集"),
            "ip-required" => Pick("IP required", "需目标 IP"),
            "domain-required" => Pick("Domain required", "需域名"),
            "regex" => Pick("Backend regex", "需后端匹配正则"),
            "metadata-required" => Pick("Missing fields", "缺少连接信息"),
            "tun-dns" => Pick("TUN DNS", "TUN DNS 策略"),
            _ => ""
        };
        var source = result.Row > 0 ? $"#{result.Row} " : "";
        return $"{decision}  ·  {source}{reason}".TrimEnd();
    }

    private void PreviewClicked(object? sender, RoutedEventArgs args)
    {
        try
        {
            static string? Field(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
            var query = new RouteQuery(Field(Domain), Field(Ip), Field(Port) is { } port ? ushort.Parse(port) : null,
                Network.SelectedItem as string, Field(ProcessName), Protocol.SelectedIndex > 0 ? Protocol.SelectedItem as string : null,
                Inbound.SelectedItem as string);
            Current.Text = Display(RouteLab.Explain(_before, query));
            Proposed.Text = Display(RouteLab.Explain(_after, query));
        }
        catch { Current.Text = Proposed.Text = Pick("Check input fields", "请检查输入条件"); }
    }

    private void LintClicked(object? sender, RoutedEventArgs args) => ShowFindings();

    private void ShowFindings()
    {
        var changes = RouteLab.Compare(_before, _after, []);
        var findings = RouteLab.Lint(_after);
        Summary.Text = Pick($"{changes.ChangedRows.Length} changed rows · {findings.Length} findings",
            $"{changes.ChangedRows.Length} 行变动 · {findings.Length} 条提示");
        List<string> messages = [];
        if (changes.DnsChanged || changes.StrategyChanged)
            messages.Add(Pick("DNS or resolution strategy changed", "DNS 或域名解析策略有变更"));
        foreach (var finding in findings)
        {
            var label = finding.Code switch
            {
                "shadowed" => Pick($"Shadowed by #{finding.Earlier}", $"被第 {finding.Earlier} 行覆盖"),
                "duplicate" => Pick($"Duplicate of #{finding.Earlier}", $"与第 {finding.Earlier} 行重复"),
                "workload-direct" => Pick("Direct rule · review workload compatibility", "直连规则 · 请检查任务验收兼容性"),
                "all-direct" => Pick("Direct for every port", "所有端口直连"),
                "workload-process" => Pick("Process rule · incompatible with workload checks", "进程规则 · 任务验收不支持"),
                "rule-set-unchecked" => Pick("External set requires live validation", "外部规则集需实际验证"),
                _ => Pick("Regex requires backend validation", "正则表达式需后端验证")
            };
            messages.Add($"#{finding.Row}   {label}");
        }
        if (messages.Count == 0) messages.Add(Pick("No static warnings", "未发现静态警告"));
        Report.ItemsSource = messages;
    }

    private async void TestClicked(object? sender, RoutedEventArgs args)
    {
        try
        {
            var tests = RouteLab.ParseTests(await Clipboard!.TryGetTextAsync() ?? "");
            var rows = RouteLab.Compare(_before, _after, tests).Tests;
            int passed = rows.Count(t => t.Passed == true);
            Summary.Text = Pick($"Draft tests · {passed}/{rows.Length} passed", $"草稿测试 · 通过 {passed}/{rows.Length}");
            Report.ItemsSource = rows.Select(t =>
                $"{(t.Passed == true ? "✓" : "×")}  {t.Test}    {Display(t.Current)}   →   {Display(t.Proposed)}   ·   {t.Expected}").ToArray();
        }
        catch
        {
            Summary.Text = Pick("Check clipboard JSON · up to 64 tests", "请检查剪贴板 JSON · 最多 64 项测试");
            Report.ItemsSource = null;
        }
    }

    private void RefreshSnapshots()
    {
        _entries = _store.List();
        Library.ItemsSource = _entries.Select(e => $"{e.SavedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}   ·   {e.Id[..8]}").ToArray();
        Library.SelectedIndex = _entries.Length > 0 ? 0 : -1;
        Restore.IsEnabled = _entries.Length > 0;
    }

    private void CaptureClicked(object? sender, RoutedEventArgs args)
    {
        try
        {
            _store.Capture();
            RefreshSnapshots();
            Notice.Text = Pick("Saved routing and DNS snapshot · latest 12 retained.", "已保存当前分流和 DNS 快照 · 保留最近 12 份。");
        }
        catch { Notice.Text = Pick("Could not save snapshot.", "无法保存快照。"); }
    }

    private async void RestoreClicked(object? sender, RoutedEventArgs args)
    {
        if (Library.SelectedIndex < 0) return;
        var entry = _entries[Library.SelectedIndex];
        if (!await ConfirmationDialog.ShowAsync(this, Title!,
            Pick("Replace the saved routing and DNS policy and discard editor changes? Reconnect to apply.",
                "替换当前分流和 DNS 配置并丢弃编辑器草稿？重新连接生效。"), Pick("Restore", "恢复"))) return;
        try { _store.Restore(entry.Id); Close(true); }
        catch { Notice.Text = Pick("Could not restore snapshot.", "无法恢复快照。"); }
    }
}
