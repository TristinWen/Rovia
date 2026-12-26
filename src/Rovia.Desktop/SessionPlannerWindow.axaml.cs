using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Rovia.Runtime.Tasks;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

/// <summary>Compose a foreground CLI session. Reading a project never starts a program or a probe.</summary>
public partial class SessionPlannerWindow : Window
{
    private readonly Func<CancellationToken, string[], Task<CommandResult>> _run;
    private readonly CancellationTokenSource _closed = new();
    private readonly List<string> _routes = ["auto"];
    private readonly int[] _minutes = [0, 15, 30, 60, 120, 240, 480];
    private bool _loaded, _valid = true;
    private int _revision;

    public SessionPlannerWindow() : this(DesktopRuntime.DataDirectory) { }
    internal SessionPlannerWindow(string directory) : this(new DesktopRuntime(directory).RunAsync) { }
    internal SessionPlannerWindow(Func<CancellationToken, string[], Task<CommandResult>> run)
    {
        InitializeComponent();
        _run = run;
        Title = Heading.Text = Pick("Plan a Codex session", "规划 Codex 会话");
        ProjectLabel.Text = Pick("Project requirements  ·  .rovia.yaml", "项目网络要求  ·  .rovia.yaml");
        CopyTemplate.Content = Pick("Copy YAML template", "复制 YAML 模板");
        Browse.Content = Pick("Choose folder", "选择目录");
        Reset.Content = Pick("Reset", "重置");
        Folder.Watermark = Pick("Optional local folder", "可选，本地项目目录");
        PrimaryLabel.Text = Pick("Primary route", "主线路");
        BackupLabel.Text = Pick("Backup route", "备用线路");
        FastFailover.Content = Pick("Fast failover", "快速切换");
        FastFailover.IsCheckedChanged += (_, _) => Update();
        RulesLabel.Text = Pick("Session routing policy", "会话分流方案");
        DurationLabel.Text = Pick("Stop the client after", "自动停止客户端");
        Duration.ItemsSource = _minutes.Select(m => m == 0 ? Pick("Unlimited", "不限时") : $"{m} " + Pick("min", "分钟")).ToArray();
        Duration.SelectedIndex = 0;
        Deny.Content = Pick("Block direct rules including LAN for this project", "本项目临时阻断所有直连规则，包括局域网");
        Overlap.Content = Pick("Allow Windows proxy overlap · actual path may differ", "允许与系统代理共存（实际路径可能不同，仍检查 Codex 配置冲突）");
        Overlap.IsCheckedChanged += (_, _) => Update();
        Private.Content = Pick("Skip receipts and timeline history", "不保存回执和时间线");
        Hint.Text = Pick("Preview stays offline. A deadline stops the client. Run the command in a trusted PowerShell terminal.",
            "预览不联网。到达时限将终止客户端。请在可信的 PowerShell 终端执行命令。");
        Preview.Content = Pick("Check launch plan", "检查启动条件");
        Copy.Content = Pick("Copy PowerShell command", "复制 PowerShell 命令");
        foreach (var box in new[] { Primary, Backup, Rules, Duration })
            box.SelectionChanged += (_, _) => Update();
        Deny.IsCheckedChanged += (_, _) => Update();
        Private.IsCheckedChanged += (_, _) => Update();
        Reset.Click += async (_, _) => await Project(null);
        Browse.Click += async (_, _) =>
        {
            try
            {
                var folders = await StorageProvider.OpenFolderPickerAsync(new() { AllowMultiple = false });
                if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path) await Project(path);
            }
            catch { Note.Text = Pick("Folder unavailable", "目录不可用"); }
        };
        Copy.Click += async (_, _) => await ToClipboard(Command.Text!);
        CopyTemplate.Click += async (_, _) => await ToClipboard(ProjectNetwork.Template);
        Preview.Click += async (_, _) =>
        {
            int revision = _revision;
            try
            {
                var plan = await Query(Args(true));
                if (_revision == revision)
                    Note.Text = plan.GetProperty("codexProxyConflict").GetBoolean() ? Pick("Codex overrides its proxy. Open Doctor.", "Codex 存在代理覆盖，请打开网络体检。")
                        : plan.GetProperty("systemProxyConflict").GetBoolean() && Overlap.IsChecked != true ? Pick("Windows already uses a proxy. Review in Doctor.", "系统已有代理，请先通过网络体检确认。")
                        : Pick("Offline preview passed. Live routes are checked on launch.", "离线检查通过。启动时仍会验证实际线路。");
            }
            catch { if (_revision == revision) Note.Text = Pick("Check route, direct rules and project aliases.", "请检查节点、直连规则和项目服务别名。"); }
        };
        Opened += async (_, _) => await Load();
        Closed += (_, _) => _closed.Cancel();
        Preview.IsEnabled = Copy.IsEnabled = Deny.IsEnabled = false;
    }

    private async Task ToClipboard(string text)
    {
        try { await Clipboard!.SetTextAsync(text); Note.Text = Pick("Copied", "已复制"); }
        catch { Note.Text = Pick("Clipboard unavailable", "剪贴板不可用"); }
    }

    private async Task<JsonElement> Query(params string[] args)
    {
        var reply = await _run(_closed.Token, args);
        using var doc = JsonDocument.Parse(reply.RequireSuccess());
        if (doc.RootElement.GetProperty("schemaVersion").GetInt32() != 1) throw new InvalidDataException();
        return doc.RootElement.GetProperty("result").Clone();
    }

    private async Task Load()
    {
        try
        {
            var nodes = (await Query("list", "--json")).GetProperty("nodes");
            var labels = new List<string>();
            foreach (var node in nodes.EnumerateArray())
            {
                var id = node.GetProperty("nodeId").GetString()!;
                if (id.Length != 30 || !id.StartsWith("route_") || !id.Skip(6).All(char.IsAsciiHexDigit)) continue;
                _routes.Add(id);
                labels.Add($"{node.GetProperty("protocol").GetString()}   ·   {id[6..16]}");
            }
            Primary.ItemsSource = labels.Prepend(Pick("Automatic", "自动选路")).ToArray();
            Backup.ItemsSource = labels.Prepend(Pick("Disabled", "关闭")).ToArray();
            Rules.ItemsSource = (await Query("rules", "list", "--json")).GetProperty("profiles").EnumerateArray()
                .Select(x => x.GetString()).Prepend(Pick("Use active policy", "使用当前方案")).ToArray();
            Primary.SelectedIndex = Backup.SelectedIndex = Rules.SelectedIndex = 0;
            _loaded = true;
            await Project(null);
        }
        catch { Note.Text = Pick("Unable to read local routes.", "无法读取本地线路。"); }
    }

    private async Task Project(string? folder)
    {
        _valid = folder == null;
        Deny.IsEnabled = folder != null;
        if (folder == null) Deny.IsChecked = false;
        Folder.Text = folder ?? "";
        Update();
        if (folder == null) { Targets.Text = Pick("No project checks selected", "未指定项目验收"); return; }
        try
        {
            var info = await Query("check", "--workspace", folder, "--json");
            if (Folder.Text != folder) return;
            Targets.Text = string.Join("    ·    ", info.GetProperty("needs").EnumerateArray().Select(n =>
                $"{n.GetProperty("target")}  {n.GetProperty("firstByteMs")} ms"));
            _valid = true;
            Update();
        }
        catch { if (Folder.Text == folder) Targets.Text = Pick("Review .rovia.yaml and service aliases.", "请检查 .rovia.yaml 及本地服务别名。"); }
    }

    private string[] Args(bool preview)
    {
        List<string> args = ["run", "--profile", _routes[Primary.SelectedIndex]];
        if (Backup.SelectedIndex > 0)
        {
            args.AddRange(["--standby", _routes[Backup.SelectedIndex]]);
            if (FastFailover.IsChecked == false) args.Add("--standby-low-traffic");
        }
        if (Rules.SelectedIndex > 0) args.AddRange(["--policy", (string)Rules.SelectedItem!]);
        if (!string.IsNullOrEmpty(Folder.Text)) args.AddRange(["--workspace", Folder.Text]);
        if (Deny.IsChecked == true) args.Add("--deny-direct");
        if (Overlap.IsChecked == true) args.Add("--accept-system-conflict");
        if (Private.IsChecked == true) args.Add("--no-receipt");
        if (_minutes[Duration.SelectedIndex] is int m && m > 0) args.AddRange(["--duration-ms", (m * 60000).ToString()]);
        if (preview) args.AddRange(["--dry-run", "--json"]);
        return [.. args, "--", "codex"];
    }

    // Reject smart quotes too: PowerShell treats these as quote delimiters.
    internal static string Quote(string arg)
    {
        if (arg.Any(c => char.IsControl(c) || c is '\u2018' or '\u2019' or '\u201a' or '\u201b')) throw new InvalidDataException();
        return arg.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? arg : "'" + arg.Replace("'", "''") + "'";
    }

    private void Update()
    {
        _revision++;
        Preview.IsEnabled = Copy.IsEnabled = false;
        FastFailover.IsEnabled = StandbyHint.IsVisible = Backup.SelectedIndex > 0;
        StandbyHint.Text = (FastFailover.IsChecked == false
            ? Pick("Low traffic skips the extra HTTPS checks. ", "低流量模式会跳过额外的 HTTPS 探测。")
            : Pick("A healthy route gets one extra HTTPS check about every 2 s. ", "线路正常时，约每 2 秒额外发起一次 HTTPS 探测。"))
            + Pick("Both modes verify both routes at launch and keep workload checks. Confirmed loss may close stalled connections. Rovia never replays tasks.",
                "两种模式都会在启动时验证主备线路，并保留工作流检查。确认断线后可能关闭停滞连接，任务不会重放。");
        Command.Text = Note.Text = "";
        if (!_loaded || !_valid) return;
        if (_routes.Count == 1) { Note.Text = Pick("Import a route first.", "请先导入节点。"); return; }
        if (Backup.SelectedIndex > 0 && (Primary.SelectedIndex == 0 || Primary.SelectedIndex == Backup.SelectedIndex))
        {
            Note.Text = Pick("Choose two different named routes.", "请选择两条不同的指定线路。");
            return;
        }
        try
        {
            string cli = Path.Combine(AppContext.BaseDirectory, "runtime", "rovia.exe");
            if (!File.Exists(cli)) cli = Path.Combine(AppContext.BaseDirectory, "rovia.exe");
            Command.Text = "& " + Quote(cli) + " " + string.Join(" ", Args(false).Select(Quote));
            Preview.IsEnabled = Copy.IsEnabled = true;
        }
        catch { Note.Text = Pick("Review the selected names.", "请检查选中的名称。"); }
    }
}
