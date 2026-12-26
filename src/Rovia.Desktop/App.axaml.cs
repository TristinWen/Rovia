using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace Rovia.Desktop;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(DesktopRuntime.DataDirectory, launch: Program.Launch);
            if (Program.Launch.Tray && OperatingSystem.IsWindows())
            {
                // Classic lifetime calls Show on its initial main window. Attach only
                // after that step so sign-in does not flash a window or steal focus.
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                window.Closed += (_, _) => Dispatcher.UIThread.Post(() => desktop.Shutdown());
                Dispatcher.UIThread.Post(async () =>
                {
                    desktop.MainWindow = window;
                    await window.StartInTrayAsync();
                });
            }
            else desktop.MainWindow = window;

            if (Program.Activation is { } activation)
            {
                var registration = ThreadPool.RegisterWaitForSingleObject(activation,
                    (_, _) => Dispatcher.UIThread.Post(window.RestoreWindow), null, Timeout.Infinite, false);
                desktop.Exit += (_, _) => registration.Unregister(null);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
