using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Rovia.Runtime.Runtime;

/// <summary>Validates local runtime prerequisites before starting a proxy backend.</summary>
public static class RuntimePreflight
{
    private static readonly string[] GeneratedConfigNames = ["sing-box.json", "xray.json"];

    public static void EnsurePortAvailable(int port)
    {
        if (port is < 1 or > 65535)
            throw new InvalidOperationException($"Proxy listen port {port} is outside the valid range.");
        TcpListener listener = new(IPAddress.Loopback, port);
        try { listener.Start(); }
        catch (SocketException exception)
        {
            throw new InvalidOperationException($"Proxy listen port {port} is already in use. Close the conflicting application or select another port.", exception);
        }
        finally { listener.Stop(); }
    }

    public static bool StopOrphanedBackend(RuntimeState? state)
    {
        if (state is not { IsRunning: false, BackendProcessId: int processId, BackendStartedUtcTicks: > 0 } ||
            processId <= 0 || processId == Environment.ProcessId || processId == state.ProcessId)
            return false;
        try
        {
            using Process process = Process.GetProcessById(processId);
            // Retain the native Windows handle across identity validation and termination.
            if (OperatingSystem.IsWindows())
                _ = process.SafeHandle;
            if (process.HasExited || !state.MatchesBackend(process.Id, process.ProcessName, process.StartTime.ToUniversalTime().Ticks))
                return false;
            process.Kill();
            return process.WaitForExit(5000);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or
                                      UnauthorizedAccessException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    public static int DeleteGeneratedConfigs(string runtimeDirectory)
    {
        int deleted = 0;
        foreach (string name in GeneratedConfigNames)
        {
            string path = Path.Combine(runtimeDirectory, name);
            try
            {
                if (!File.Exists(path))
                    continue;
                File.Delete(path);
                deleted++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return deleted;
    }
}
