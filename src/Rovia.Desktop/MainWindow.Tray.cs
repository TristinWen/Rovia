using Avalonia.Controls;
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
                    Hide();
                }
                catch (Exception ex) { RestoreWindow(); Notify(Explain(ex), true); }
            });
        };
        Closed += (_, _) => { tray?.Dispose(); tray = null; };
    }

    private void RestoreWindow()
    {
        if (!IsVisible) Show();
        WindowState = restoreState;
        Activate();
        if (tray != null) tray.IsVisible = false;
        _ = RefreshAsync();
    }

    private void UpdateTray()
    {
        if (tray == null || trayStatus == null) return;
        string title = $"Rovia · {StatusText.Text}";
        if (tray.ToolTipText == title) return;
        tray.ToolTipText = title;
        trayStatus.Header = title;
    }
}
