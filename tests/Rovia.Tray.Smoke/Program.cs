using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Rovia.Desktop;

/// <summary>Opt-in integration test. Requires an interactive Windows shell. Never sends global mouse input.</summary>
internal static class Program
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    public static int Main()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return 77;
        var directory = Directory.CreateTempSubdirectory("rovia-tray-smoke-");
        Environment.SetEnvironmentVariable("ROVIA_DATA_DIR", directory.FullName);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "minimize-to-tray"), "1");
            AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
            var window = new MainWindow
            {
                ShowActivated = false, ShowInTaskbar = false, Opacity = 0,
                WindowStartupLocation = WindowStartupLocation.Manual, Position = new PixelPoint(-32000, -32000)
            };
            var check = Dispatcher.UIThread.InvokeAsync(() => ExerciseAsync(window));
            Dispatcher.UIThread.MainLoop(deadline.Token);
            if (!check.IsCompleted) throw new TimeoutException();
            check.GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { directory.Delete(true); }

        async Task ExerciseAsync(MainWindow window)
        {
            bool closed = false;
            int openings = 0;
            window.Opened += (_, _) => openings++;
            window.Closed += (_, _) => closed = true;
            try
            {
                window.Show();
                await Task.Delay(300);
                window.WindowState = WindowState.Minimized;
                await Until(() => !window.IsVisible && Icon(window)?.IsVisible == true, "hide on minimize");
                var icon = Icon(window)!;
                if (icon.Icon is null || icon.Icon == window.Icon || icon.ToolTipText != window.Title)
                    throw new InvalidOperationException("Missing status glyph or label");
                var impl = typeof(TrayIcon).GetField("_impl", Private)!.GetValue(icon)!;
                var id = Identify(impl);
                await Until(() => Registered(id), "Win32 shell registration");

                var idleIcon = icon.Icon;
                var idleLabel = icon.ToolTipText;
                void Transition(bool active)
                {
                    typeof(MainWindow).GetField("_transition", Private)!.SetValue(window, active);
                    typeof(MainWindow).GetMethod("RenderStatus", Private)!.Invoke(window, null);
                }
                Transition(true);
                await Until(() => icon.Icon != idleIcon && icon.ToolTipText != idleLabel &&
                    icon.ToolTipText == window.Title && Registered(id), "hidden status refresh");
                Transition(false);

                var settings = Path.Combine(directory.FullName, "settings.json");
                var sentinel = """{"LogLevel":"debug","Fixture":true}""";
                File.WriteAllText(settings, sentinel);

                // Avalonia.Win32 11.3.14 routes WM_USER + 1024 to this process's own tray callback.
                GetWindowThreadProcessId(id.Window, out var owner);
                if (owner != Environment.ProcessId || !PostMessageW(id.Window, 0x800, id.Number, 0x202))
                    throw new InvalidOperationException("Could not queue a synthetic left-button release");
                await Until(() => window.IsVisible && window.WindowState == WindowState.Normal &&
                    !icon.IsVisible && !Registered(id), "restore via Win32 callback");

                await Task.Delay(200);
                Console.WriteLine($"Window Opened events: {openings}");
                if (File.ReadAllText(settings) != sentinel)
                    throw new InvalidOperationException("Restoring the window rewrote settings");
                Console.WriteLine("PASS restore leaves settings unchanged");
                window.WindowState = WindowState.Minimized;
                await Until(() => !window.IsVisible && Registered(id), "repeated minimize");
                window.Close();
                await Until(() => closed && Icon(window) == null && !Registered(id), "dispose while hidden");
            }
            finally
            {
                if (!closed) window.Close();
                Dispatcher.UIThread.Post(() => deadline.Cancel());
            }
        }
    }

    private static TrayIcon? Icon(MainWindow window) =>
        (TrayIcon?)typeof(MainWindow).GetField("tray", Private)!.GetValue(window);

    private static async Task Until(Func<bool> reached, string phase)
    {
        for (int i = 0; i < 60 && !reached(); i++) await Task.Delay(35);
        if (!reached()) throw new TimeoutException(phase);
        Console.WriteLine($"PASS {phase}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconId
    {
        public int Size;
        public nint Window;
        public int Number;
        public Guid Guid;
    }

    private static IconId Identify(object impl)
    {
        var platform = impl.GetType().Assembly.GetType("Avalonia.Win32.Win32Platform", throwOnError: true)!;
        var instance = platform.GetProperty("Instance", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
        return new()
        {
            Size = Marshal.SizeOf<IconId>(),
            Window = (nint)platform.GetProperty("Handle", Private)!.GetValue(instance)!,
            Number = (int)impl.GetType().GetField("_uniqueId", Private)!.GetValue(impl)!
        };
    }

    private static bool Registered(IconId id) => Shell_NotifyIconGetRect(ref id, out _) == 0;

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref IconId id, out System.Drawing.Rectangle rect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint owner);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
}
