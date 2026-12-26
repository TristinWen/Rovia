using System.Text.Json;

namespace Rovia.Platform.Windows.Proxy;

/// <summary>Activates the Rovia system proxy and restores the exact previous settings when disposed.</summary>
public sealed class SystemProxyLease : IDisposable
{
    private readonly ISystemProxySettings _settings;
    private readonly string _snapshotPath;
    private bool _restored;

    /// <summary>Retains both sides to recognize a proxy changed by the user during a session.</summary>
    private sealed record Pending(SystemProxySnapshot Previous, SystemProxySnapshot Applied);

    private SystemProxyLease(ISystemProxySettings settings, string snapshotPath)
    {
        _settings     = settings;
        _snapshotPath = snapshotPath;
    }

    public static SystemProxyLease Activate(ISystemProxySettings settings, string snapshotPath, string proxyServer, bool adoptListener = false)
    {
        SystemProxySnapshot previous = settings.Read();
        // A retiring client can leave the same endpoint enabled until our verified listener
        // takes over. Do not restore a dead port on shutdown. Never adopt PAC or another port.
        if (adoptListener && previous.GetLoopbackPort().HasValue && previous.Server == proxyServer)
            previous = previous with { Enabled = false };
        string fullPath              = Path.GetFullPath(snapshotPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        SystemProxySnapshot applied = new(true, proxyServer, "<local>", null);
        string temporary = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Pending(previous, applied)));
            File.Move(temporary, fullPath, false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        try { settings.Apply(applied); }
        catch
        {
            settings.Apply(previous);
            File.Delete(fullPath);
            throw;
        }
        return new(settings, fullPath);
    }

    public static bool RestorePending(ISystemProxySettings settings, string snapshotPath)
    {
        if (!File.Exists(snapshotPath))
            return false;
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(snapshotPath));
        SystemProxySnapshot current = settings.Read();
        var root = document.RootElement;
        bool applied;
        if (root.TryGetProperty("Applied", out _))
        {
            Pending pending = root.Deserialize<Pending>() ?? throw new IOException("Invalid proxy snapshot.");
            applied = current == pending.Applied;
            if (applied) settings.Apply(pending.Previous ?? throw new IOException("Missing previous settings."));
        }
        else
        {
            // Older builds saved only the previous settings. Limit restoration to their loopback proxy shape.
            SystemProxySnapshot previous = root.Deserialize<SystemProxySnapshot>() ?? throw new IOException("Invalid proxy snapshot.");
            applied = current is { Enabled: true, Override: "<local>", AutoConfigUrl: null } &&
                current.Server?.StartsWith("127.0.0.1:", StringComparison.Ordinal) == true;
            if (applied) settings.Apply(previous);
        }
        File.Delete(snapshotPath);
        return applied;
    }

    public void Dispose()
    {
        if (_restored)
            return;
        RestorePending(_settings, _snapshotPath);
        _restored = true;
    }
}
