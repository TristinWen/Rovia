using System.IO.Compression;
using System.Text.Json;
using Rovia.Runtime.Runtime;

namespace Rovia.Runtime.Diagnostics;

/// <summary>Exports redacted runtime state and logs without node configuration or credentials.</summary>
public static class DiagnosticExporter
{
    public static string Export(string dataDirectory, string destinationPath)
    {
        string fullDestination = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullDestination)!);
        using FileStream stream = new(fullDestination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        AddEnvironment(archive);
        AddState(archive, Path.Combine(dataDirectory, "runtime-state.json"));
        AddLogs(archive, Path.Combine(dataDirectory, "logs"));
        return fullDestination;
    }

    private static void AddEnvironment(ZipArchive archive)
    {
        ZipArchiveEntry entry = archive.CreateEntry("environment.json");
        using StreamWriter writer = new(entry.Open());
        writer.Write(JsonSerializer.Serialize(new
        {
            ExportedAt = DateTimeOffset.UtcNow,
            OS         = Environment.OSVersion.VersionString,
            Runtime    = Environment.Version.ToString(),
            Architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString()
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void AddState(ZipArchive archive, string statePath)
    {
        RuntimeState? state = new RuntimeStateStore(statePath).Read();
        if (state is null)
            return;
        ZipArchiveEntry entry = archive.CreateEntry("runtime-state.json");
        using StreamWriter writer = new(entry.Open());
        writer.Write(JsonSerializer.Serialize(new
        {
            state.IsRunning, state.StartedAt, state.UpdatedAt, state.FailoverState,
            state.ProxyLatencyMs, state.DownloadMbps, state.PerformanceAt,
            Mode = state.TrafficMode is "system-proxy" or "tun" or "tun-proxy" ? state.TrafficMode : "unknown",
            Backend = state.BackendName is "sing-box" or "Xray" ? state.BackendName : "unknown"
        }));
    }

    private static void AddLogs(ZipArchive archive, string logDirectory)
    {
        if (!Directory.Exists(logDirectory))
            return;
        // Older logs include free-form messages. Aggregate only known event names.
        Dictionary<string, int> counts = new(StringComparer.Ordinal);
        foreach (string path in Directory.EnumerateFiles(logDirectory, "rovia.jsonl*").Take(8))
        {
            if (new FileInfo(path).Length > 2_097_152)
                continue;
            using StreamReader lines = new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            while (lines.ReadLine() is { } line)
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                        !doc.RootElement.TryGetProperty("Event", out var item) || item.ValueKind != JsonValueKind.String)
                        continue;
                    string key = RuntimeLog.SafeEvent(item.GetString());
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
                catch (JsonException) { /* Ignore incomplete entries during rotation. */ }
            }
        }
        using StreamWriter writer = new(archive.CreateEntry("logs/event-counts.json").Open());
        writer.Write(JsonSerializer.Serialize(counts));
    }
}
