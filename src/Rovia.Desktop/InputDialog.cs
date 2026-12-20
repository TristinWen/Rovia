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
        input.TextChanged += (_, _) => ok.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        ok.Click += (_, _) => Close(new Entry(input.Text!.Trim(), remember.IsChecked == true));
        cancel.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 14,
            Children =
            {
                new TextBlock { Text = Title, Classes = { "title" } }, hint, input, remember,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 10, Children = { cancel, ok }
                }
            }
        };
        Opened += (_, _) => input.Focus();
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
