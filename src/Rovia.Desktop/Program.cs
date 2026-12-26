using Avalonia;
using System;
using Rovia.Platform.Windows.Security;

namespace Rovia.Desktop;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    internal static DesktopLaunch Launch { get; private set; } = new();
    internal static EventWaitHandle? Activation { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (DesktopLaunch.Parse(args, Environment.GetEnvironmentVariable("ROVIA_MODE")) is not { } options)
            return 2;
        Launch = options;
        if (!OperatingSystem.IsWindows())
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

        // Secondary processes can request the existing UI, never issue a connection command.
        EventWaitHandle signal;
        bool first;
        try
        {
            signal = new EventWaitHandle(false, EventResetMode.AutoReset,
                DesktopLaunch.ActivationName(DesktopRuntime.DataDirectory, WindowsPrivileges.IsAdministrator), out first);
        }
        catch (UnauthorizedAccessException) { return 3; }
        using (signal)
        {
            if (!first)
            {
                if (!options.Tray) signal.Set();
                return 0;
            }
            Activation = signal;
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
