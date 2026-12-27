using System.Diagnostics;

namespace Rovia.Desktop;

internal enum ManagedSignInState { Unavailable, Disabled, Enabled, Inconsistent }

/// <summary>Read actual Windows state. Writes require the protected installer's explicit consent flow.</summary>
internal static class ManagedSignIn
{
    public static Task<ManagedSignInState> ReadAsync() => InvokeAsync("Status");

    public static async Task<ManagedSignInState> SetAsync(bool enabled)
    {
        await InvokeAsync(enabled ? "Enable" : "Disable");
        return await ReadAsync();
    }

    private static async Task<ManagedSignInState> InvokeAsync(string action)
    {
        if (!OperatingSystem.IsWindows()) return ManagedSignInState.Unavailable;
        string app = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Rovia", "R15.3", "15.3.1");
        string policy = Path.Combine(app, "scripts", "Set-RoviaAutoConnect.ps1");
        if (!File.Exists(policy)) return ManagedSignInState.Unavailable;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
            "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            WorkingDirectory = app, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", policy, "-Action", action }
        };
        using var child = Process.Start(start) ?? throw new IOException("Cannot check Windows sign-in.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(action == "Status" ? 20 : 180));
        await child.WaitForExitAsync(timeout.Token);
        // Only Status supplies evidence. An error or cancelled prompt never means "off".
        return (action, child.ExitCode) switch
        {
            ("Status", 20) => ManagedSignInState.Disabled,
            ("Status", 21) => ManagedSignInState.Enabled,
            ("Status", 22) => ManagedSignInState.Inconsistent,
            _ => ManagedSignInState.Unavailable
        };
    }
}
