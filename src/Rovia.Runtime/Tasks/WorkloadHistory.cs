using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rovia.Runtime.Tasks;

/// <summary>A redacted local measurement, never authorization for a future task.</summary>
public sealed record WorkloadLimit(int FirstByteMs, int? MaxGapMs);
public sealed record WorkloadReceipt(string Id, DateTimeOffset RecordedAt, string TargetKey, string Outcome,
    WorkloadLimit[] Limits, WorkloadTrial[] Trials)
{
    public WorkloadTrial[] Replay(WorkloadPlan plan, string targetKey)
    {
        if (targetKey != TargetKey || plan.Needs.Length != Limits.Length)
            throw new TaskRouteException("workload_mismatch");
        return Trials.Select(t => new WorkloadTrial(WorkloadEvaluator.Evaluate(plan,
            t.Checks.Select(row => row.Sample).ToArray()))).ToArray();
    }
}

/// <summary>Serialized, bounded history shared by desktop and CLI. No raw target or process data.</summary>
public sealed class WorkloadHistory(string directory)
{
    public const int Limit = 32;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12
    };
    private readonly string _path = Path.GetFullPath(Path.Combine(directory, "workload-history.json"));

    public WorkloadReceipt[] Read()
    {
        if (!File.Exists(_path)) return [];
        if (File.GetAttributes(_path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        using FileStream file = new(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length > 512 * 1024) throw new InvalidDataException();
        var rows = JsonSerializer.Deserialize<WorkloadReceipt[]>(file, Json);
        if (rows is null || rows.Length > Limit || !rows.All(Valid) || rows.DistinctBy(r => r.Id).Count() != rows.Length)
            throw new InvalidDataException();
        return rows;
    }

    // Treat stored rows as untrusted. Do not let extra fields or arbitrary labels reach agents or the UI.
    private static bool Valid(WorkloadReceipt? r)
    {
        if (r is null || !Guid.TryParseExact(r.Id, "N", out _) ||
            r.TargetKey is not { Length: 64 } || !r.TargetKey.All(char.IsAsciiHexDigit) ||
            r.Outcome is not ("passed" or "rejected" or "completed" or "child-error" or "interrupted" or "unavailable") ||
            r.Trials is not { Length: <= WorkloadGate.CandidateLimit } ||
            r.Limits is not { Length: >= 1 and <= 6 } ||
            r.Limits.Any(b => b is null || b.FirstByteMs is < 1 or > 30000 || b.MaxGapMs is < 1 or > 5000))
            return false;
        WorkloadPlan original = new(1, r.Limits.Select((b, i) =>
            new WorkloadNeed($"slot{i}", b.FirstByteMs, b.MaxGapMs)).ToArray());
        foreach (var trial in r.Trials)
        {
            if (trial?.Checks is null || trial.Checks.Length != r.Limits.Length) return false;
            for (int i = 0; i < trial.Checks.Length; i++)
            {
                if (trial.Checks[i]?.Sample is not WorkloadSample s || s.Slot != i ||
                    s.FirstByteMs is < 0 || s.MaxGapMs is < 0 ||
                    s.Status is not ("ok" or "sample-limit" or "insufficient" or "service-error")) return false;
            }
            if (!trial.Checks.SequenceEqual(WorkloadEvaluator.Evaluate(original, trial.Checks.Select(c => c.Sample).ToArray())))
                return false;
        }
        return true;
    }

    public WorkloadReceipt Record(WorkloadPlan plan, WorkloadGate gate, string outcome)
    {
        WorkloadReceipt entry = new(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, gate.TargetKey, outcome,
            plan.Needs.Select(n => new WorkloadLimit(n.FirstByteMs, n.MaxGapMs)).ToArray(), [.. gate.Trials]);
        if (!Valid(entry)) throw new InvalidDataException();
        Write(() =>
        {
            var rows = Read().Prepend(entry).Take(Limit).ToArray();
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + "." + entry.Id + ".tmp";
            try
            {
                using (FileStream file = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(file, rows, Json);
                File.Move(temp, _path, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        });
        return entry;
    }

    public void Clear() => Write(() => File.Delete(_path));

    private void Write(Action action)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
        using Mutex mutex = new(false, "Rovia.WorkloadHistory." + key);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException("History busy."); }
        catch (AbandonedMutexException) { }
        try { action(); }
        finally { mutex.ReleaseMutex(); }
    }
}
