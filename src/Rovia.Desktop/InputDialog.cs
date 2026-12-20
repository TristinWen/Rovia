using Rovia.Config.Parsing;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Rovia.Desktop;

/// <summary>Collects a share link or provider URL without showing the pasted credential on screen.</summary>
internal sealed class InputDialog : Window
{
    private InputDialog(bool subscription)
    {
        Title = subscription ? Labels.AddFeed : Labels.Import;
        Width = 496;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        TextBox input = new()
        {
            Watermark = subscription ? Labels.FeedHint : Labels.Paste,
            PasswordChar = '●', RevealPassword = false
        };
        CheckBox remember = new() { Content = Labels.Schedule, IsVisible = subscription };
        TextBlock hint = new()
        {
            Text = subscription ? Labels.Pick("Only saved subscriptions refresh automatically. Use HTTPS when available.",
                "仅保存后才会自动刷新，建议使用 HTTPS。") : "VLESS  ·  VMess  ·  Trojan  ·  Shadowsocks  ·  HY2  ·  TUIC",
            TextWrapping = TextWrapping.Wrap, Classes = { "subtle" }
        };
        Button cancel = new() { Content = Labels.Cancel, IsCancel = true };
        Button ok = new() { Content = Labels.Confirm, IsDefault = true, Classes = { "primary" }, IsEnabled = false };
        TextBox ports = new() { Watermark = Labels.Pick("Ports   443,5000-5100", "跳跃端口   443,5000-5100") };
        TextBox interval = new() { Watermark = Labels.Pick("Hop interval (s)", "跳跃间隔（秒）") };
        TextBox up = new() { Watermark = Labels.Pick("Upload Mbps", "上行 Mbps") };
        TextBox down = new() { Watermark = Labels.Pick("Download Mbps", "下行 Mbps") };
        StackPanel options = new() { IsVisible = false, Spacing = 8, Children =
        {
            new TextBlock { Text = Labels.Pick("HY2 overrides · leave blank to keep link values", "HY2 可选设置 · 留空沿用链接参数") },
            ports, interval, up, down
        }};
        TextBlock security = new() { IsVisible = false, TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#F7C184") };
        input.TextChanged += (_, _) =>
        {
            string text = input.Text?.Trim() ?? "";
            ok.IsEnabled = text.Length > 0;
            options.IsVisible = security.IsVisible = false;
            if (subscription || !new QuicLinkParser().CanParse(text)) return;
            security.IsVisible = true;
            try
            {
                var node = ProxyLinkParsers.Parse(text);
                options.IsVisible = node.Protocol == Rovia.Core.Models.ProxyProtocol.Hysteria2;
                security.Text = node.Quic!.CertificateHash != null ? Labels.Pick("TLS · pinned certificate", "TLS · 已配置证书指纹")
                    : node.Quic.Insecure ? Labels.Pick("Warning · this link disables certificate verification.", "警告 · 此链接关闭了证书校验。")
                    : Labels.Pick("TLS · system trust", "TLS · 使用系统信任链");
            }
            catch (FormatException) { security.Text = Labels.Pick("Check the QUIC link.", "请检查 QUIC 分享链接。"); ok.IsEnabled = false; }
        };
        ok.Click += (_, _) =>
        {
            string text = input.Text!.Trim();
            if (options.IsVisible)
            {
                text = WithOverrides(text, ports.Text, interval.Text, up.Text, down.Text);
                try { ProxyLinkParsers.Parse(text); }
                catch (FormatException) { security.Text = Labels.Pick("Check ports, seconds and Mbps.", "请检查端口、间隔秒数及带宽。"); return; }
            }
            Close(new Entry(text, remember.IsChecked == true));
        };
        cancel.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 14,
            Children =
            {
                new TextBlock { Text = Title, Classes = { "title" } }, hint, input, security, options, remember,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 10, Children = { cancel, ok }
                }
            }
        };
        Opened += (_, _) => input.Focus();
    }

    internal static string WithOverrides(string link, string? ports, string? seconds, string? up, string? down)
    {
        string[] fragment = link.Split('#', 2);
        string[] parts = fragment[0].Split('?', 2);
        var query = parts.Length == 1 ? new List<string>() : parts[1].Split('&', StringSplitOptions.RemoveEmptyEntries).ToList();
        void Set(string? value, params string[] keys)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            query.RemoveAll(pair => keys.Contains(Uri.UnescapeDataString(pair.Split('=', 2)[0]), StringComparer.OrdinalIgnoreCase));
            query.Add(keys[0] + "=" + Uri.EscapeDataString(value.Trim()));
        }
        Set(ports, "mport", "ports");
        Set(seconds, "hopInterval", "hop_interval");
        Set(up, "upmbps", "up_mbps", "up");
        Set(down, "downmbps", "down_mbps", "down");
        return parts[0] + (query.Count > 0 ? "?" + string.Join('&', query) : "") + (fragment.Length == 2 ? "#" + fragment[1] : "");
    }

    /// <summary>Short-lived dialog result. Avoid displaying the input in generated record text.</summary>
    internal sealed class Entry(string value, bool schedule)
    {
        public string Value { get; } = value;
        public bool Schedule { get; } = schedule;
    }

    public static Task<Entry?> ShowAsync(Window parent, bool subscription) =>
        new InputDialog(subscription).ShowDialog<Entry?>(parent);
}
