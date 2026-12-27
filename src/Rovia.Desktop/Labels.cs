using System.Globalization;

namespace Rovia.Desktop;

/// <summary>Desktop copy follows the system UI language. CLI output remains independent.</summary>
public static class Labels
{
    public static string Pick(string english, string chinese) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? chinese : english;

    public static string TaskCenter => Pick("Task center", "任务中心");
    public static string Doctor => Pick("Doctor", "网络体检");
    public static string RuleProfilesTitle => Pick("Routing rules", "分流规则");
    public static string ControlCenter => Pick("Network tools", "网络工具");
    public static string Stable => Pick("Stable session", "长连接优先");
    public static string StableTip => Pick("Keep a healthy automatic route even if another scores higher.", "仅在需要故障恢复时切换自动线路。");
    public static string Inspector => Pick("Privacy & timing", "隐私与测速");
    public static string Tasks => Pick("Task sessions", "任务会话");
    public static string AppRoutes => Pick("App routing", "应用分流");
    public static string Guard => Pick("Kill switch", "断线保护");
    public static string LaunchHint => Pick("Use a private route, the connected Rovia proxy (--active) or a trusted local Windows proxy (--system). Closing this panel leaves tasks running.", "可使用独立线路、已连接的 Rovia 代理（--active）或可信的本机 Windows 代理（--system）。关闭面板不影响正在运行的任务。");
    public static string NoTasks => Pick("No running tasks", "暂无运行中的任务");
    public static string Reload => Pick("Refresh", "刷新");
    public static string StopTask => Pick("Stop selected task", "停止选中任务");
    public static string PolicyHint => Pick("Match executable names in sing-box after existing routing rules. Changes apply on reconnect. Only traffic received by the proxy can match.", "sing-box 先执行已有规则，再按程序名分流。重新连接后生效，仅处理实际进入代理的流量。");
    public static string AppName => Pick("Executable name, e.g. editor.exe", "程序名，例如 editor.exe");
    public static string ProxyRoute => Pick("Proxy", "代理");
    public static string Direct => Pick("Direct", "直连");
    public static string Block => Pick("Block", "阻止");
    public static string Save => Pick("Save rule", "保存规则");
    public static string Remove => Pick("Remove rule", "移除规则");
    public static string GuardHint => Pick("For a single executable, block outbound traffic except loopback. Applies to all Windows users, persists after exit and requires an administrator.", "阻止指定程序向本机回环以外的地址发送流量。影响所有 Windows 用户，退出后仍生效，修改需要管理员权限。");
    public static string Limit => Pick("Other local proxies, system DNS and helper processes are outside this rule. Use only with a local proxy, not TUN.", "其他本地代理、系统 DNS 和辅助进程不受本规则限制。仅适合配合本地代理使用，不适用于 TUN。");
    public static string Browse => Pick("Browse", "浏览");
    public static string GuardTarget => Pick("Full path to the protected .exe", "受保护程序的 .exe 完整路径");
    public static string Arm => Pick("Enable protection", "开启保护");
    public static string Disarm => Pick("Remove protection", "解除保护");
    public static string TaskStart => Pick("Run a task from your terminal", "从终端启动任务");
    public static string Transition => Pick("Verifying route", "验证线路中");
    public static string AppEmpty => Pick("No application overrides", "暂无应用分流规则");
    public static string NextConnect => Pick("Changes apply on the next connection.", "设置在下一次连接时生效。");
    public static string McpHint => Pick("Read-only agent tools over stdio", "只读 AI 工具 · 本地标准输入输出");
    public static string MeasuringWorkload => Pick("Testing up to three routes. No app will be launched.", "正在验收最多三条候选线路，不会启动应用。");
    public static string FirstStep => Pick("01    Save public HTTPS health endpoints without keys or tokens.", "01    添加无需密钥的公开 HTTPS 健康检测地址。");
    public static string SecondStep => Pick("02    Choose services and set timing limits for each one.", "02    选择任务依赖的服务，分别设定首字节和停顿上限。");
    public static string ThirdStep => Pick("03    Test a route, then inspect or replay the results offline.", "03    验收线路，查看各项差距，或用旧样本离线复判。");
    public static string Readiness => Pick("Task readiness", "任务验收");
    public static string ReadinessHint => Pick("Test all services together on one route, without running a client.", "在同一条线路上同时检测所有依赖，不会启动应用。");
    public static string TargetSettings => Pick("Service targets", "服务目标");
    public static string ChooseWorkload => Pick("Select a workload", "选择任务清单");
    public static string EditWorkload => Pick("Edit", "编辑");
    public static string NewWorkload => Pick("New workload", "新建清单");
    public static string MeasureNow => Pick("Test auto routes", "验收自动线路");
    public static string RouteSource => Pick("Proxy for this workload", "任务代理来源");
    public static string PrivateRoute => Pick("Private · auto", "独立选路");
    public static string RoviaRoute => Pick("Rovia proxy", "Rovia 代理");
    public static string WindowsRoute => Pick("Windows proxy", "Windows 代理");
    public static string MeasureActive => Pick("Test current proxy", "验收当前代理");
    public static string ActiveScope => Pick("Connect Rovia in system proxy mode first. Only proxy-aware traffic is covered. Conflicting proxy settings in the Codex .env file block launch.",
        "先连接 Rovia 系统代理。仅覆盖遵循代理的流量。若 Codex 的 .env 指定了其他代理，将阻止启动。");
    public static string SystemScope => Pick("Only use a local proxy you trust. Its upstream route and DNS are unknown. Traffic may bypass the proxy. A conflicting proxy in the Codex .env file blocks launch.",
        "仅使用你信任的本机代理。上游线路和 DNS 未知，可能直连。Codex 的 .env 代理设置冲突会阻止启动。");
    public static string CopyCommand => Pick("Copy command", "复制命令");
    public static string TrialName => Pick("Trial", "本次采样");
    public static string Dependency => Pick("Dependency", "服务依赖");
    public static string FirstMs => Pick("First byte · ms", "首字节 · 毫秒");
    public static string GapMs => Pick("Max gap · ms", "最长间隔 · 毫秒");
    public static string Decision => Pick("Finding", "判定");
    public static string PastSamples => Pick("Local receipts for these targets", "相同服务组合的本地回执");
    public static string RetainLocal => Pick("Save this test", "保存本次验收");
    public static string NoReceipts => Pick("No matching receipts", "没有匹配的回执");
    public static string ReplayLocal => Pick("Recheck budgets offline", "按当前阈值离线复判");
    public static string DiscardHistory => Pick("Clear all", "清空全部");
    public static string NewEvidence => Pick("Launch from a terminal with a fresh check. Past results cannot authorize a launch.", "从终端启动时会重新实测，历史回执不能授权启动。");
    public static string Overview => Pick("Overview", "连接概览");
    public static string Routes => Pick("Routes", "节点");
    public static string Search => Pick("Search name, host or protocol", "搜索名称、地址或协议");
    public static string Refresh => Pick("Reload routes and status", "刷新节点和状态");
    public static string Import => Pick("Import link", "导入链接");
    public static string Subscription => Pick("Subscription", "订阅");
    public static string AddFeed => Pick("Import subscription", "导入订阅");
    public static string Paste => Pick("Paste a share link", "粘贴节点分享链接");
    public static string Schedule => Pick("Save and refresh in automatic mode", "保存订阅并在自动模式下定时刷新");
    public static string FeedHint => Pick("HTTP or HTTPS subscription URL", "HTTP 或 HTTPS 订阅地址");
    public static string Cancel => Pick("Cancel", "取消");
    public static string Confirm => Pick("Import", "导入");
    public static string Delete => Pick("Delete", "删除");
    public static string DeleteTitle => Pick("Delete route", "删除节点");
    public static string Auto => Pick("Automatic", "自动选路");
    public static string Stability => Pick("Prioritize stable routes", "优先选择稳定线路");
    public static string Modes => Pick("Traffic mode", "流量模式");
    public static string Proxy => Pick("System proxy", "系统代理");
    public static string Tun => Pick("TUN · Admin", "TUN · 管理员");
    public static string TunProxy => Pick("TUN + proxy", "TUN + 系统代理");
    public static string ProxyHint => Pick("Only apps that use the system proxy are covered.", "仅接管遵循系统代理设置的应用。");
    public static string TunHint => Pick("TUN requires administrator privileges. Verify coverage after connecting.", "TUN 需要管理员权限，连接后请检查实际覆盖范围。");
    public static string TunProxyHint => Pick("Enables both TUN and Windows proxy. Requires administrator privileges.",
        "同时启用 TUN 和 Windows 系统代理，需要管理员权限。");
    public static string Probe => Pick("Test latency", "测试延迟");
    public static string Speed => Pick("Speed test", "速度测试");
    public static string Diagnose => Pick("Diagnose", "网络诊断");
    public static string Export => Pick("Export diagnostics", "导出诊断包");
    public static string Activity => Pick("Activity", "运行日志");
    public static string Clear => Pick("Clear", "清空");
    public static string LogHint => Pick("Log level applies on the next connection", "日志级别从下次连接起生效");
    public static string Uptime => Pick("Connected for", "连接时长");
    public static string Latency => Pick("Proxy latency", "代理延迟");
    public static string Download => Pick("Download", "下载速度");
    public static string LocalProxy => Pick("Local proxy", "本地代理");
    public static string MinimizeToTray => Pick("Minimize to tray", "最小化到托盘");
    public static string Startup => Pick("Startup", "自启动");
    public static string StartupTitle => Pick("Auto-connect at Windows sign-in", "登录 Windows 时自动连接");
    public static string StartupImpact => Pick(
        "When enabled, Rovia starts TUN and sets the Windows proxy to 127.0.0.1:10808 at sign-in. Other proxy apps may be unable to use this port.",
        "开启后，每次登录时 Rovia 会启动 TUN，并将系统代理设为 127.0.0.1:10808。其他代理软件可能无法使用此端口。");
    public static string StartupScope => Pick(
        "Only for your Windows account. Changes apply at next sign-in and leave your current connection unchanged.",
        "只对你的 Windows 账户生效。从下次登录起应用，不改变当前连接。");
    public static string Offline => Pick("Disconnected", "未连接");
    public static string Online => Pick("Connected", "已连接");
    public static string ReadOnlyStatus => Pick("Read only", "只读");
    public static string ManageHint => Pick("Right-click Rovia and select Run as administrator to disconnect, measure speed or view live logs.",
        "右键点击 Rovia，选择「以管理员身份运行」，即可断开连接、测速或查看实时日志。");
    public static string Unknown => Pick("Status unavailable", "状态未知");
    public static string Connecting => Pick("Connecting…", "正在连接…");
    public static string Stopping => Pick("Disconnecting…", "正在断开…");
    public static string Connect => Pick("Connect", "连接");
    public static string Disconnect => Pick("Disconnect", "断开连接");
    public static string Check => Pick("Check status", "检查状态");
    public static string NoRoute => Pick("No routes yet", "还没有节点");
    public static string EmptyHint => Pick("Import a link or subscription to begin.", "导入链接或订阅后即可连接。");
    public static string NoResults => Pick("No matching routes", "没有匹配的节点");
    public static string Reset => Pick("Clear search", "清除搜索");
    public static string NoResponse => Pick("Offline", "不可达");
    public static string Measured => Pick("Speed test complete", "测速完成");
    public static string ProbeHint => Pick("TCP / QUIC handshake latency", "测试 TCP 或 QUIC 握手耗时，与代理延迟不同");
    public static string TestHint => Pick("Measure proxy latency and download speed", "测试代理延迟和下载速度");
    public static string ActiveHint => Pick("Disconnect before changing the active route.", "请先断开连接再切换节点。");
    public static string Monitor => Pick("Waiting for events", "等待运行事件");
}
