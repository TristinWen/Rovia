using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Rovia.Platform.Windows.Security;

/// <summary>Prevent hidden copies of an agent's original redirected handles from reaching detached descendants.</summary>
public static class DetachedHostHandles
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int kind);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(nint handle, uint mask, uint flags);

    public static void ProtectLauncherStreams()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Only the short-lived launcher calls this. The host has its own three pipes.
        if (Console.IsInputRedirected) Protect(-10);
        if (Console.IsOutputRedirected) Protect(-11);
        if (Console.IsErrorRedirected) Protect(-12);
    }

    private static void Protect(int kind)
    {
        nint handle = GetStdHandle(kind);
        if (handle == 0 || handle == -1) return;
        const uint inherit = 1;
        if (!SetHandleInformation(handle, inherit, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
