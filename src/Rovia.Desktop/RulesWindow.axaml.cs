using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Input.Platform;
using Rovia.Config.Storage;
using Rovia.Core.Policies;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

public partial class RulesWindow : Window
{
    private static readonly string[] Strategies = ["as_is", "prefer_ipv4", "prefer_ipv6", "ipv4_only", "ipv6_only"];
    private readonly RuleProfiles store;
    private readonly string _directory;
    private readonly List<RoutingRule> rows = [];
    private RoutingConfiguration profile = new();
    private readonly string[] actions = [ProxyRoute, Direct, Block];
    internal sealed record Preview(string Number, string Title, string Target, IBrush Accent, string Detail);

    public RulesWindow() : this(DesktopRuntime.DataDirectory) { }

    internal RulesWindow(string directory)
    {
        _directory = directory;
        store = new(directory);
        InitializeComponent();
        Library.PlaceholderText = Pick("Saved profiles", "已保存的方案");
        OpenProfile.Content = Pick("Load", "加载");
        Global.Content = Pick("Global", "全局代理");
        Bypass.Content = Pick("Bypass CN", "绕过大陆");
        FileImport.Content = Pick("Import file", "文件导入");
        Url.Watermark = Pick("HTTPS · Rovia or v2rayN JSON", "HTTPS · 支持 Rovia / v2rayN 分流 JSON");
        Paste.Content = Pick("Paste", "剪贴板导入");
        Copy.Content = Pick("Copy JSON", "复制 JSON");
        Download.Content = Pick("Import URL", "从网址导入");
        OrderHint.Text = Pick("First match wins", "按顺序匹配，首条命中生效");
        Fallback.Text = Pick("Unmatched → app rules → proxy", "未命中 → 应用分流 → 默认代理");
        Remove.Content = Pick("Delete", "删除");
        RuleName.Watermark = Pick("Rule name", "规则别名");
        EnabledBox.Content = Pick("Enabled", "启用");
        Alias.Watermark = Pick("Profile name", "规则集别名");
        ToolTip.SetTip(Priority, Pick("Profile sort order", "规则集排序"));
        Ipv6.Content = Pick("DNS IPv6", "DNS 优先 IPv6");
        Resolution.ItemsSource = new[] { Pick("Keep hostnames", "保留目标域名"), Pick("Prefer IPv4", "分流前优先 IPv4"),
            Pick("Prefer IPv6", "分流前优先 IPv6"), Pick("IPv4 only", "分流前仅查 IPv4"), Pick("IPv6 only", "分流前仅查 IPv6") };
        ToolTip.SetTip(Resolution, Pick("Resolving first sends DNS queries before matching blocked domains.",
            "开启分流前解析时，被阻断的域名也可能先发出 DNS 查询。"));
        Outbound.ItemsSource = actions;
        Network.ItemsSource = new[] { "TCP + UDP", "TCP", "UDP" };
        Network.SelectedIndex = Outbound.SelectedIndex = 0;
        Ports.Watermark = Pick("Ports   443, 8000-8100", "端口   443, 8000-8100");
        Protocols.Watermark = Pick("Protocol   tls, http", "协议   tls, http");
        MatchHint.Text = Pick("One per line", "匹配条件，每行一条") + "   domain:example.org · full:a.org · ip:10.0.0.0/8 · process:app.exe · geoip:private · geosite:google";
        Browse.Content = Pick("Local set", "本地规则集");
        AddRow.Content = Pick("Add rule", "追加规则");
        UpdateRow.Content = Pick("Update row", "更新选中行");
        OpenLab.Content = Pick("Route lab", "分流实验室");
        SaveProfile.Content = Pick("Save preset", "保存方案");
        ApplyProfile.Content = Pick("Save and apply", "保存并应用");
        try { RefreshNames(); LoadProfile(store.Read()); }
        catch { Error(); }
    }

    private void RefreshNames()
    {
        Library.ItemsSource = store.Names();
        Library.SelectedItem = Alias.Text;
    }

    private void Error() => Notice.Text = Pick("Check the profile, match fields and source.", "请检查方案名称、匹配条件和导入来源。");
    private void LoadProfile(RoutingConfiguration value)
    {
        profile = value;
        Alias.Text = value.Name;
        Priority.Value = value.Order;
        Resolution.SelectedIndex = Array.IndexOf(Strategies, value.DomainStrategy);
        Ipv6.IsChecked = value.Dns.PreferIpv6;
        rows.Clear();
        rows.AddRange(value.Rules);
        Redraw(0);
        Notice.Text = Pick("Add or update rows before saving. Changes take effect on reconnect.",
            "编辑后先追加或更新选中行。应用方案后重新连接生效。");
    }

    private static IEnumerable<string> Terms(RoutingRule rule)
    {
        if (rule.PrivateIp) yield return "geoip:private";
        foreach (var s in rule.DomainKeywords) yield return "keyword:" + s;
        foreach (var s in rule.DomainRegex) yield return "regexp:" + s;
        foreach (var s in rule.Domains) yield return "full:" + s;
        foreach (var s in rule.DomainSuffixes) yield return "domain:" + s;
        foreach (var s in rule.IpCidrs) yield return "ip:" + s;
        foreach (var s in rule.ProcessNames) yield return "process:" + s;
        foreach (var s in rule.RuleSets) yield return Path.IsPathFullyQualified(s) ? "set:" + s : s;
    }

    private void Redraw(int index)
    {
        Items.ItemsSource = rows.Select((r, i) => new Preview($"{i + 1:00}",
            (r.Enabled ? "" : Pick("[Off] ", "[停用] ")) + (r.Name.Length == 0 ? actions[(int)r.Action] : r.Name),
            actions[(int)r.Action], Brush.Parse(r.Action switch
            { RouteAction.Block => "#FF958C", RouteAction.Direct => "#71DEB4", _ => "#7EDFFF" }),
            string.Join("  ·  ", r.Networks.Concat(r.Ports).Concat(r.Protocols).Concat(r.Inbounds).Concat(Terms(r))))).ToArray();
        Items.SelectedIndex = Math.Min(index, rows.Count - 1);
        if (rows.Count == 0) Populate(new());
        UpdateRow.IsEnabled = rows.Count > 0;
    }

    private void SelectRow(object? sender, SelectionChangedEventArgs e)
    {
        if (Items.SelectedIndex is int i && i >= 0 && i < rows.Count) Populate(rows[i]);
    }

    private void Populate(RoutingRule r)
    {
        RuleName.Text = r.Name;
        EnabledBox.IsChecked = r.Enabled;
        Outbound.SelectedIndex = (int)r.Action;
        Network.SelectedIndex = r.Networks.Count != 1 ? 0 : r.Networks[0] == "udp" ? 2 : 1;
        Ports.Text = string.Join(", ", r.Ports);
        Protocols.Text = string.Join(", ", r.Protocols);
        Inbounds.Text = string.Join(", ", r.Inbounds);
        Matches.Text = string.Join("\n", Terms(r));
    }

    private static string[] Split(TextBox field) => (field.Text ?? "").Split([',','\n'],
        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private void EditClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            var terms = (Matches.Text ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            string[] Values(string prefix) => terms.Where(t => t.StartsWith(prefix, StringComparison.Ordinal))
                .Select(t => t[prefix.Length..]).ToArray();
            string[] prefixes = ["keyword:", "regexp:", "domain:", "full:", "ip:", "process:", "geoip:", "geosite:", "set:"];
            if (terms.Any(t => !prefixes.Any(p => t.StartsWith(p, StringComparison.Ordinal)))) throw new ArgumentException();
            RoutingRule row = new()
            {
                Name = RuleName.Text ?? "", Enabled = EnabledBox.IsChecked == true, Action = (RouteAction)Outbound.SelectedIndex,
                Networks = Network.SelectedIndex switch { 1 => ["tcp"], 2 => ["udp"], _ => [] },
                Ports = Split(Ports), Inbounds = Split(Inbounds), Protocols = Split(Protocols),
                DomainKeywords = Values("keyword:"), DomainRegex = Values("regexp:"),
                Domains = Values("full:"), DomainSuffixes = Values("domain:"), IpCidrs = Values("ip:"),
                ProcessNames = Values("process:"), PrivateIp = terms.Contains("geoip:private"),
                RuleSets = [.. Values("set:"), .. terms.Where(t => t != "geoip:private" &&
                    (t.StartsWith("geoip:") || t.StartsWith("geosite:")))]
            };
            RulePolicy.Validate(row);
            int i = sender == AddRow ? rows.Count : Items.SelectedIndex;
            if (i == rows.Count) rows.Add(row); else rows[i] = row;
            Redraw(i);
            Notice.Text = Pick("Draft updated. Save to keep changes.", "草稿已更新，请保存方案。");
        }
        catch { Error(); }
    }

    private void MoveClicked(object? sender, RoutedEventArgs e)
    {
        int i = Items.SelectedIndex, j = i + (sender == Up ? -1 : 1);
        if (i < 0 || j < 0 || j >= rows.Count) return;
        (rows[i], rows[j]) = (rows[j], rows[i]);
        Redraw(j);
    }

    private void DeleteClicked(object? sender, RoutedEventArgs e)
    {
        int i = Items.SelectedIndex;
        if (i < 0) return;
        rows.RemoveAt(i);
        Redraw(i);
    }

    private RoutingConfiguration Draft() => profile with { Name = Alias.Text?.Trim() ?? "",
        DomainStrategy = Strategies[Resolution.SelectedIndex],
        Order = (int)(Priority.Value ?? 0), Rules = rows.ToArray(),
        Dns = profile.Dns with { PreferIpv6 = Ipv6.IsChecked == true } };

    private void PresetClicked(object? sender, RoutedEventArgs e)
    {
        var value = RuleProfiles.Preset(sender == Bypass);
        LoadProfile(value with
        {
            Name = Pick(value.Name, sender == Bypass ? "绕过大陆" : "全局代理"),
            Rules = value.Rules.Select(r => r with { Name = Pick(r.Name, r.Name switch
            {
                "Block QUIC" => "阻断 UDP 443", "Google" => "代理 Google",
                "LAN" => "绕过局域网 IP", "Local domains" => "绕过本地域名",
                "CN IP" => "中国大陆 IP 直连", "CN domains" => "中国大陆域名直连", _ => r.Name
            }) }).ToArray()
        });
    }

    private void LoadClicked(object? sender, RoutedEventArgs e)
    {
        try { if (Library.SelectedItem is string name) LoadProfile(store.Read(name)); }
        catch { Error(); }
    }

    private async void LabClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (await new RouteLabWindow(_directory, Draft()).ShowDialog<bool>(this))
            {
                LoadProfile(store.Read());
                Notice.Text = Pick("Restored active policy. Reconnect to apply.", "已恢复分流快照，重新连接生效。");
            }
        }
        catch { Error(); }
    }

    private async void SaveClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            bool activate = sender == ApplyProfile;
            var draft = Draft();
            if (activate && !await ConfirmationDialog.ShowAsync(this, RuleProfilesTitle,
                Pick("Replace the active rules? Direct routes bypass the proxy. Geographic sets download from GitHub on connection.",
                "替换当前分流配置？直连流量不经过代理。含地理规则的方案会在连接时从 GitHub 下载规则集。"), Save)) return;
            store.Save(draft, activate);
            RefreshNames();
            Notice.Text = activate ? Pick("Reconnect to apply.", "已应用，重新连接生效。") : Pick("Preset saved.", "已保存，当前线路不变。");
        }
        catch { Error(); }
    }

    private async void BrowseClicked(object? sender, RoutedEventArgs e)
    {
        var items = await StorageProvider.OpenFilePickerAsync(new() { FileTypeFilter =
            [new FilePickerFileType("sing-box") { Patterns = ["*.srs", "*.json"] }] });
        if (items.FirstOrDefault()?.TryGetLocalPath() is string path) Matches.Text += "\nset:" + path;
    }

    private async void CopyClicked(object? sender, RoutedEventArgs e)
    {
        try { await Clipboard!.SetTextAsync(RuleProfiles.Format(Draft())); Notice.Text = Pick("Copied.", "已复制。"); }
        catch { Error(); }
    }

    private async void ImportClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            string text;
            if (sender == Paste) text = await Clipboard!.TryGetTextAsync() ?? "";
            else if (sender == FileImport)
            {
                var files = await StorageProvider.OpenFilePickerAsync(new());
                if (files.FirstOrDefault()?.TryGetLocalPath() is not string path) return;
                if (new FileInfo(path).Length > 4194304) throw new InvalidDataException();
                text = await File.ReadAllTextAsync(path);
            }
            else
            {
                if (!Uri.TryCreate(Url.Text, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo != "")
                    throw new ArgumentException();
                using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                    { MaxResponseContentBufferSize = 1048576, Timeout = TimeSpan.FromSeconds(12) };
                text = await client.GetStringAsync(uri);
            }
            var imported = RuleProfiles.Parse(text);
            if (imported.Rules.Any(r => r.RuleSets.Any(Path.IsPathFullyQualified))) throw new InvalidDataException();
            LoadProfile(imported);
        }
        catch { Error(); }
    }
}
