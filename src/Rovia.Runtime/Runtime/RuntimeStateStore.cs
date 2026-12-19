using System.Text.Json;

namespace Rovia.Runtime.Runtime;

/// <summary>Persists runtime state atomically for cross-process inspection.</summary>
public sealed class RuntimeStateStore(string path)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public RuntimeState? Read()
    {
        if (!File.Exists(path))
            return null;
        // Desktop polling must not block the host's atomic file replacement on Windows.
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        RuntimeState? state = JsonSerializer.Deserialize<RuntimeState>(stream, JsonOptions);
        if (state is { IsRunning: true } && !IsProcessAlive(state.ProcessId, state.HostStartedUtcTicks))
            return state with { IsRunning = false, UpdatedAt = DateTimeOffset.UtcNow, LastMessage = "Runtime process is no longer running." };
        return state;
    }

    public void Write(RuntimeState state)
    {
        string fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        string temporaryPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(temporaryPath, fullPath, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    /// <summary>Confirm backend identity independently of the host's last status publication.</summary>
    public static bool HasLiveBackend(RuntimeState state)
    {
        if (state is not { IsRunning: true, BackendProcessId: > 0, BackendStartedUtcTicks: > 0 } ||
            state.BackendProcessId == state.ProcessId)
            return false;
        try { return IsProcessAlive(state.BackendProcessId.Value, state.BackendStartedUtcTicks); }
        catch (IOException) { return false; } // An unverifiable backend cannot be shared.
    }

    private static bool IsProcessAlive(int processId, long? startedUtcTicks)
    {
        try
        {
            using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(processId);
            // A different process may occupy a dead host's PID. Legacy snapshots have no creation time.
            return !process.HasExited &&
                   (startedUtcTicks is null || process.StartTime.ToUniversalTime().Ticks == startedUtcTicks);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            // Access denial does not prove a host exited. Refuse recovery if ownership is uncertain.
            throw new IOException("Unable to verify the runtime process.", error);
        }
    }
}
