using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

public partial class MainWindow
{
    private TrayIcon? tray;
    private NativeMenuItem? trayStatus;
    private WindowState restoreState = WindowState.Normal;
    private string TrayPreference => Path.Combine(_directory, "minimize-to-tray");

    private void SetupTray()
    {
        TrayToggle.IsVisible = OperatingSystem.IsWindows();
        if (!TrayToggle.IsVisible) return;
        TrayToggle.IsChecked = File.Exists(TrayPreference);
        TrayToggle.IsCheckedChanged += (_, _) =>
        {
            try
            {
                if (TrayToggle.IsChecked == true)
                {
                    Directory.CreateDirectory(_directory);
                    File.WriteAllText(TrayPreference, "1");
                }
                else File.Delete(TrayPreference);
            }
            catch (Exception ex) { Notify(Explain(ex), true); }
        };
        PropertyChanged += (_, change) =>
        {
            if (change.Property != WindowStateProperty) return;
            if (WindowState != WindowState.Minimized) { restoreState = WindowState; return; }
            if (TrayToggle.IsChecked != true || !IsVisible) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (WindowState != WindowState.Minimized || !IsVisible || TrayToggle.IsChecked != true) return;
                try
                {
                    ShowTray();
                    Hide();
                }
                catch (Exception ex) { RestoreWindow(); Notify(Explain(ex), true); }
            });
        };
        Closed += (_, _) => { tray?.Dispose(); tray = null; };
    }

    private void ShowTray()
    {
        if (tray == null)
        {
            trayStatus = new NativeMenuItem { IsEnabled = false };
            var show = new NativeMenuItem(Pick("Show Rovia", "显示 Rovia"));
            var exit = new NativeMenuItem(Pick("Exit UI (keep connection)", "退出界面（保留连接）"));
            show.Click += (_, _) => RestoreWindow();
            exit.Click += (_, _) => Close();
            tray = new TrayIcon { Icon = Icon, Menu = new NativeMenu { Items = { trayStatus, show, exit } } };
            tray.Clicked += (_, _) => RestoreWindow();
        }
        UpdateTray();
        tray.IsVisible = true;
        _timer.Interval = TimeSpan.FromSeconds(3);
    }

    internal Task StartInTrayAsync()
    {
        if (!IsVisible)
        {
            try { ShowTray(); }
            catch (Exception ex) { RestoreWindow(); Notify(Explain(ex), true); }
        }
        return InitializeSessionAsync();
    }

    internal void RestoreWindow()
    {
        if (_closed.IsCancellationRequested) return;
        _timer.Interval = TimeSpan.FromSeconds(1);
        if (!IsVisible) Show();
        WindowState = restoreState;
        Activate();
        if (tray != null) tray.IsVisible = false;
        _ = RefreshAsync();
    }

    internal static (string Text, string Color) ConnectionLabel(bool busy, bool stopping, bool unknown, bool online, bool switching)
    {
        if (busy) return (stopping ? Stopping : Connecting, "#FFC571");
        if (unknown) return (Unknown, "#F68B86");
        if (!online) return (Offline, "#A3BBD6");
        return switching ? (Transition, "#FFC571") : (Online, "#56E6B2");
    }

    private readonly Dictionary<string, WindowIcon> statusIcons = [];

    private WindowIcon StatusIcon()
    {
        string key = StatusText.Text ?? "";
        if (statusIcons.TryGetValue(key, out var icon)) return icon;
        using var bmp = new RenderTargetBitmap(new PixelSize(32, 32));
        using (var dc = bmp.CreateDrawingContext())
        {
            var ink = Brush.Parse("#101826");
            dc.DrawEllipse(StatusDot.Fill, null, new Point(16, 16), 15, 15);
            var pen = new Pen(ink, 3);
            if (key == Online)
            {
                dc.DrawLine(pen, new Point(7,16), new Point(14,23));
                dc.DrawLine(pen, new Point(14,23), new Point(25,10));
            }
            else if (key == Offline) dc.DrawLine(pen, new Point(7,16), new Point(25,16));
            else if (key == Unknown)
            {
                dc.DrawLine(pen, new Point(16,7), new Point(16,18));
                dc.DrawEllipse(ink,null,new Point(16,23),2,2);
            }
            else for (int x = 8; x <= 24; x += 8) dc.DrawEllipse(ink, null, new Point(x,16), 2.5, 2.5);
        }
        using var buffer = new MemoryStream();
        bmp.Save(buffer);
        buffer.Position = 0;
        return statusIcons[key] = new WindowIcon(buffer);
    }

    private void UpdateTray()
    {
        if (tray == null || trayStatus == null) return;
        string title = $"Rovia · {StatusText.Text}";
        if (_readOnly && !_unknown) title += $" · {ReadOnlyStatus}";
        if (tray.ToolTipText == title) return;
        try { tray.Icon = StatusIcon(); }
        catch (Exception) { tray.Icon = Icon; }
        tray.ToolTipText = title;
        trayStatus.Header = _readOnly && !_unknown ? $"{title} · {Pick("Run as administrator", "以管理员身份运行")}" : title;
    }
}
