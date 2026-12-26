using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rovia.Runtime.Tasks;

/// <summary>A timestamped, closed vocabulary observation. No server or client messages.</summary>
public sealed record TaskEvent(DateTimeOffset At, string Code);

/// <summary>One launched session's process outcome and sampled path evidence. Never a task success verdict.</summary>
public sealed record TaskIncident(string SessionId, DateTimeOffset StartedAt, DateTimeOffset EndedAt, string Mode,
    string Outcome, TaskPathEvidence Path, TaskEvent[] Events)
{
    internal static bool AgentCode(string code) => code is "turn-started" or "turn-completed" or "turn-failed" or
        "tool-started" or "tool-completed" or "tool-failed" or "client-error";

    internal static bool Valid(TaskIncident? row) =>
        row is { SessionId: not null, Mode: "system" or "shared" or "task", Path: not null,
            Outcome: "exit-zero" or "exit-error" or "cancelled" or "route-lost" or "interrupted",
            Events.Length: >= 2 and <= 48 } &&
        TaskSessionStore.ValidId(row.SessionId) && row.StartedAt != default && row.EndedAt != default &&
        row.Path.Valid() && row.Events.All(e => e != null && e.At != default &&
            (AgentCode(e.Code) || TaskSessionInfo.ValidStandby(e.Code) || e.Code is "route-ready" or "child-started" or "expected-peer" or "other-loopback" or "off-loopback" or
                "network-changed" or "sampling-gap" or "sampling-stopped" or "exit-zero" or "exit-error" or
                "cancelled" or "route-lost" or "interrupted")) &&
        row.Events[0].Code == "route-ready" && row.Events[^1].Code == row.Outcome;
}

/// <summary>Bounded, local, redacted session reports, shared by foreground launchers and read-only tools.</summary>
public sealed class TaskIncidentHistory(string directory)
{
    public const int Limit = 32;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };
    private readonly string _path = Path.Combine(Path.GetFullPath(directory), "task-incidents.json");

    public TaskIncident[] Read()
    {
        if (!File.Exists(_path)) return [];
        if ((File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > 256 * 1024) throw new InvalidDataException();
        var entries = JsonSerializer.Deserialize<TaskIncident[]>(stream, Json);
        if (entries == null || entries.Length > Limit || !entries.All(TaskIncident.Valid))
            throw new InvalidDataException();
        return entries;
    }

    internal void Record(TaskIncident entry)
    {
        if (!TaskIncident.Valid(entry)) throw new InvalidDataException();
        Change(() =>
        {
            var entries = Read().Prepend(entry).Take(Limit).ToArray();
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(file, entries, Json);
                TaskSessionStore.ReplaceMarker(temp, _path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        });
    }

    public void Clear() => Change(() =>
    {
        if (File.Exists(_path) && (File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException();
        if (File.Exists(_path)) File.Delete(_path);
    });

    private void Change(Action action)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
        using Mutex mutex = new(false, "Rovia.Incidents." + key);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(1))) throw new IOException("History busy."); }
        catch (AbandonedMutexException) { }
        try { action(); }
        finally { mutex.ReleaseMutex(); }
    }
}
