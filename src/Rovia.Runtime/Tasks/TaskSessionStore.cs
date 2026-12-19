using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using Rovia.Runtime.Runtime;

namespace Rovia.Runtime.Tasks;

/// <summary>Identifies a process without trusting a recycled process ID or authorizing termination.</summary>
public sealed record TaskProcess(int Id, long StartedUtcTicks)
{
    public static TaskProcess Capture(Process process) => new(process.Id, process.StartTime.ToUniversalTime().Ticks);

    public static TaskProcess? Capture(int? id)
    {
        if (id is null)
            return null;
        try
        {
            using Process process = Process.GetProcessById(id.Value);
            return Capture(process);
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    public Process? Open()
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(Id);
            if (!process.HasExited && Capture(process) == this)
                return process;
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        process?.Dispose();
        return null;
    }
}

/// <summary>Holds only non-secret lifetime evidence. Session data never includes executable names or arguments.</summary>
public sealed record TaskSessionInfo(string Id, TaskProcess Owner, DateTimeOffset CreatedAt, bool ProxyDns,
    TaskRoute? Route = null, bool Stopping = false)
{
    public string State => Stopping ? "stopping" : Route is null ? "starting" : "running";
}

/// <summary>Discovers user-owned task launchers and stops them through their own local control pipes.</summary>
public sealed class TaskSessionStore(string dataDirectory)
{
    private readonly string _root = Path.Combine(Path.GetFullPath(dataDirectory), "sessions");

    public static bool ValidId(string id) => Guid.TryParseExact(id, "N", out Guid parsed) && parsed.ToString("N") == id;
    internal static string PipeName(string id) => $"rovia-task-{id}";

    public string SessionDirectory(string id)
    {
        if (!ValidId(id))
            throw new TaskRouteException("invalid_arguments");
        string path = Path.Combine(_root, id);
        RejectLink(_root);
        RejectLink(path);
        return path;
    }

    private static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new TaskRouteException("session_unavailable");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private string StatePath(string id) => Path.Combine(SessionDirectory(id), "session.json");

    internal void Save(TaskSessionInfo info)
    {
        string path = StatePath(info.Id);
        string temporary = path + ".tmp";
        try
        {
            using (FileStream file = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, info);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    internal void ClearBackendConfigs(string id)
    {
        try
        {
            string directory = SessionDirectory(id);
            // File.Exists can also return false on access errors. Delete directly and fail closed.
            File.Delete(Path.Combine(directory, "sing-box.json"));
            File.Delete(Path.Combine(directory, "xray.json"));
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new TaskRouteException("cleanup_failed");
        }
    }

    internal void Remove(string id)
    {
        // Retain the non-secret marker whenever cleanup fails, including on normal host disposal.
        ClearBackendConfigs(id);
        try { File.Delete(StatePath(id)); }
        catch (DirectoryNotFoundException) { }
    }

    private TaskSessionInfo? Read(string id)
    {
        string path = StatePath(id);
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new TaskRouteException("session_unavailable");
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 16_384)
                throw new TaskRouteException("session_unavailable");
            TaskSessionInfo? info = JsonSerializer.Deserialize<TaskSessionInfo>(stream);
            if (info is null || info.Id != id || info.Owner is null || info.Owner.Id <= 0 || info.Owner.StartedUtcTicks <= 0 ||
                info.Route is { Port: < 1 or > 65535 })
                throw new TaskRouteException("session_unavailable");
            return info;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public TaskSessionInfo? Find(string id)
    {
        TaskSessionInfo? info = Read(id);
        using Process? owner = info?.Owner.Open();
        return owner is null ? null : info;
    }

    public IEnumerable<TaskSessionInfo> Active(CancellationToken cancellationToken = default)
    {
        RejectLink(_root);
        if (!Directory.Exists(_root))
            yield break;
        foreach (string directory in Directory.EnumerateDirectories(_root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string id = Path.GetFileName(directory);
            if (!ValidId(id))
                continue;
            TaskSessionInfo? info;
            try { info = Find(id); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or TaskRouteException)
            {
                continue;
            }
            if (info is not null)
                yield return info;
        }
    }

    public async Task<bool> DisconnectAsync(string id, bool wait, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskSessionInfo? info = Read(id);
        if (info is null)
            return true;
        using Process? owner = info.Owner.Open();
        // Never kill a process by persisted ID. Only the per-user session pipe can initiate a stop.
        if (owner is not null)
        {
            RuntimeControlClient client = new(PipeName(id));
            while (!owner.HasExited && Read(id) is { Stopping: false })
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await client.SendAsync("disconnect", TimeSpan.FromMilliseconds(500), cancellationToken);
                    break;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                catch (IOException) { await Task.Delay(50, cancellationToken); }
            }
            if (!wait)
                return owner.HasExited;
            await owner.WaitForExitAsync(cancellationToken);
        }
        if (wait && (Read(id) ?? info).Route is { } route)
        {
            foreach (TaskProcess? process in new[] { route.Child, route.Transport })
            {
                using Process? active = process?.Open();
                if (active is not null)
                    await active.WaitForExitAsync(cancellationToken);
            }
            while (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                       .Any(listener => listener.Port == route.Port && listener.Address.Equals(IPAddress.Loopback)))
                await Task.Delay(50, cancellationToken);
        }
        if (wait && Read(id) is { } stale && stale.Owner == info.Owner)
        {
            // A crashed launcher cannot unlink its files. Never recursively delete user-supplied paths.
            string directory = SessionDirectory(id);
            Remove(id);
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        return true;
    }
}
