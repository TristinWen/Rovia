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
        if (state is { IsRunning: true } && !IsProcessAlive(state.ProcessId))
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

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
    }
}
