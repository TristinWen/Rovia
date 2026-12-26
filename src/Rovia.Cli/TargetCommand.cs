using System.Text.Json;
using System.Text.Json.Serialization;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Runtime;

/// <summary>Resolves named health targets and verifies that diagnostics observe one active session.</summary>
internal static partial class RoviaCli
{
    private static async Task<int> TargetCommandAsync(string[] args, string dataDirectory, string operationId)
    {
        const string operation = "diagnose";
        int Fail(string code) => WriteAgentResult(operation, errorCode: code, operationId: operationId);
        string? alias = null, profile = null;
        bool stream = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json": break;
                case "--stream": stream = true; break;
                case "--operation-id" when i + 1 < args.Length: i++; break;
                case "--target" when i + 1 < args.Length && alias is null: alias = args[++i]; break;
                case "--profile" when i + 1 < args.Length && profile is null: profile = args[++i]; break;
                default: return Fail("invalid_arguments");
            }
        }
        if (string.IsNullOrWhiteSpace(alias) || profile is { Length: 0 })
            return Fail("invalid_arguments");

        ServiceTargets targets;
        try
        {
            targets = ReadDiagnosticSettings<ServiceTargets>(dataDirectory, "service-targets.json");
            _ = targets.Resolve(alias);
        }
        catch (Exception error) when (IsDiagnosticConfigFailure(error))
        {
            return Fail("target_not_configured");
        }

        RuntimeState? active = await DiagnosticStateAsync(dataDirectory);
        if (active is null)
            return Fail("not_connected");
        if (profile is not null && !profile.Equals("auto", StringComparison.OrdinalIgnoreCase) &&
            !profile.Equals(AgentNodeId(active.NodeId), StringComparison.Ordinal) &&
            !profile.Equals(active.NodeName, StringComparison.OrdinalIgnoreCase) &&
            !profile.Equals(active.NodeId, StringComparison.Ordinal) &&
            active.NodeId?.StartsWith(profile + "@", StringComparison.Ordinal) != true)
            return Fail("profile_not_active");

        ServiceDiagnosticResult result = await new ServiceDiagnostic(targets).RunAsync(new(active.LocalEndpoint!), alias, stream);
        if (!SameDiagnosticRoute(active, await DiagnosticStateAsync(dataDirectory)))
            return Fail("route_changed");
        return WriteAgentResult(operation, result, operationId: operationId);
    }

    private static T ReadDiagnosticSettings<T>(string directory, string fileName) where T : new()
    {
        string path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
            return new();
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > 64 * 1024)
            throw new IOException("Diagnostic configuration exceeds 64 KiB.");
        return JsonSerializer.Deserialize<T>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw new JsonException();
    }

    private static bool IsDiagnosticConfigFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or FormatException;

    private static async Task<(RuntimeState State, bool ReadOnly)> ReadHostStatusAsync(string directory, RuntimeState saved)
    {
        try
        {
            return (await new RuntimeControlClient($"rovia-{Environment.UserName}").SendAsync("status"), false);
        }
        catch (UnauthorizedAccessException)
        {
            var verified = Rovia.Platform.Windows.Proxy.VerifiedProxySnapshot.Read(directory, saved);
            if (verified == null) throw;
            return (verified, true);
        }
    }

    private static async Task<RuntimeState?> DiagnosticStateAsync(string directory)
    {
        try
        {
            RuntimeState? saved = new RuntimeStateStore(Path.Combine(directory, "runtime-state.json")).Read();
            if (saved is not { IsRunning: true })
                return null;
            RuntimeState live = (await ReadHostStatusAsync(directory, saved)).State;
            return SameDiagnosticRoute(saved, live) &&
                   Uri.TryCreate(live.LocalEndpoint, UriKind.Absolute, out Uri? proxy) &&
                   DiagnosticHttp.IsProxy(proxy)
                ? live : null;
        }
        catch (Exception error) when (IsDiagnosticConfigFailure(error) || error is OperationCanceledException or TimeoutException)
        {
            return null;
        }
    }

    private static bool SameDiagnosticRoute(RuntimeState saved, RuntimeState? live) =>
        saved.SameMeasurementRoute(live);
}
