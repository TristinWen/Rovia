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
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TaskPathEvidence? Path { get; init; }
    public string? Standby { get; init; }
    internal static bool ValidStandby(string code) => code is "standby-ready" or "standby-unavailable" or
        "primary-unhealthy" or "standby-promoted" or "standby-lost";

    public string State => Stopping ? "stopping" : Route is null ? "starting" : "running";
}

/// <summary>Session counts only. Private paths and process details stay local.</summary>
public sealed record TaskCleanupResult(int Removed, int Live, int Skipped, int Failed);

/// <summary>Discovers user-owned task launchers and stops them through their own local control pipes.</summary>
public sealed class TaskSessionStore(string dataDirectory)
{
    internal string DataDirectory { get; } = Path.GetFullPath(dataDirectory);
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
            ReplaceMarker(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    // Windows may return ACCESS_DENIED during replacement even when the reader shares deletion.
    // A concurrent status query must not interrupt startup or cancellation of a live client.
    internal static void ReplaceMarker(string source, string target)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { File.Move(source, target, true); return; }
            catch (Exception ex) when (OperatingSystem.IsWindows() && attempt < 4 &&
                ex is UnauthorizedAccessException or IOException && File.Exists(target))
            {
                Thread.Sleep(5 << attempt);
            }
        }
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

    private TaskSessionInfo? Read(string id, bool requireCanonical = false)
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
                info.Route is { Port: < 1 or > 65535 } || info.Path?.Valid() == false ||
                info.Standby != null && !TaskSessionInfo.ValidStandby(info.Standby))
                throw new TaskRouteException("session_unavailable");
            if (requireCanonical)
            {
                // Only the exact format written by Save is eligible for bulk removal.
                // Preserve unknown fields, duplicate keys and markers from other versions.
                byte[] expected = JsonSerializer.SerializeToUtf8Bytes(info);
                if (stream.Length != expected.Length) return null;
                stream.Position = 0;
                byte[] actual = new byte[expected.Length];
                stream.ReadExactly(actual);
                if (!expected.AsSpan().SequenceEqual(actual)) return null;
            }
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

    /// <summary>Explicit orphan sweep. Never signals a process, contacts a listener or deletes recursively.</summary>
    public TaskCleanupResult CleanupStale(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RejectLinkedAncestors(_root);
        if (!Directory.Exists(_root))
            return new(0, 0, 0, 0);

        int removed = 0, live = 0, skipped = 0, failed = 0;
        foreach (string directory in Directory.EnumerateDirectories(_root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string id = Path.GetFileName(directory);
            if (!ValidId(id)) continue;
            try
            {
                TaskSessionInfo? info = Read(id, requireCanonical: true);
                if (info is null || info.CreatedAt == default || info.Owner.StartedUtcTicks > info.CreatedAt.UtcTicks ||
                    info.CreatedAt > DateTimeOffset.UtcNow)
                {
                    skipped++;
                    continue;
                }
                if (IsLive(info.Owner) || IsLive(info.Route?.Transport) || IsLive(info.Route?.Child))
                {
                    live++;
                    continue;
                }

                RejectLinkedAncestors(directory);
                RejectLink(Path.Combine(directory, "sing-box.json"));
                RejectLink(Path.Combine(directory, "xray.json"));
                if (Read(id, requireCanonical: true) != info)
                {
                    skipped++;
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                Remove(id);
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
                removed++;
            }
            catch (TaskRouteException ex) when (ex.Code == "cleanup_failed") { failed++; }
            catch (Exception ex) when (ex is JsonException or TaskRouteException or System.ComponentModel.Win32Exception
                or InvalidOperationException or NotSupportedException)
            {
                // Incomplete markers, links and unverifiable process identities must survive the sweep.
                skipped++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed++; }
        }
        return new(removed, live, skipped, failed);
    }

    private static bool IsLive(TaskProcess? identity)
    {
        if (identity is null) return false;
        if (identity.Id < 1 || identity.StartedUtcTicks < 1 || identity.StartedUtcTicks > DateTimeOffset.UtcNow.UtcTicks)
            throw new TaskRouteException("session_unavailable");
        Process process;
        try { process = Process.GetProcessById(identity.Id); }
        catch (ArgumentException) { return false; }
        using (process)
        {
            if (process.HasExited) return false;
            // Subsecond precision varies by platform. Prefer retaining a questionable match.
            long delta = TaskProcess.Capture(process).StartedUtcTicks - identity.StartedUtcTicks;
            return delta < TimeSpan.TicksPerSecond;
        }
    }

    private static void RejectLinkedAncestors(string path)
    {
        string? parent = Path.GetDirectoryName(path);
        if (parent is not null) RejectLinkedAncestors(parent);
        RejectLink(path);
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
            while (!route.Shared && IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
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
