using System.Globalization;

namespace Rovia.Desktop;

/// <summary>Desktop copy follows the system UI language. CLI output remains independent.</summary>
public static class Labels
{
    public static string Pick(string english, string chinese) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? chinese : english;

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
    public static string ProxyHint => Pick("Only apps that use the system proxy are covered.", "仅接管遵循系统代理设置的应用。");
    public static string TunHint => Pick("TUN requires administrator privileges. Verify coverage after connecting.", "TUN 需要管理员权限，连接后请检查实际覆盖范围。");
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
    public static string Offline => Pick("Disconnected", "未连接");
    public static string Online => Pick("Connected", "已连接");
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
    public static string ProbeHint => Pick("TCP handshake • not proxy latency", "测试 TCP 握手耗时，与代理延迟不同");
    public static string TestHint => Pick("Measure proxy latency and download speed", "测试代理延迟和下载速度");
    public static string ActiveHint => Pick("Disconnect before changing the active route.", "请先断开连接再切换节点。");
    public static string Monitor => Pick("Waiting for events", "等待运行事件");
}
