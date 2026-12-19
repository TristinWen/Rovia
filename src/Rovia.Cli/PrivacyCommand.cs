using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Runtime;

/// <summary>Reports the local readiness of each path and runs configured observations on explicit request.</summary>
internal static partial class RoviaCli
{
    private static async Task<int> PrivacyCommandAsync(string[] args, string dataDirectory, string operationId)
    {
        const string operation = "privacy";
        int Fail(string code) => WriteAgentResult(operation, errorCode: code, operationId: operationId);
        bool test = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json": break;
                case "--test": test = true; break;
                case "--operation-id" when i + 1 < args.Length: i++; break;
                default: return Fail("invalid_arguments");
            }
        }

        PrivacyCheckSettings settings;
        try { settings = ReadDiagnosticSettings<PrivacyCheckSettings>(dataDirectory, "privacy-checks.json"); }
        catch (Exception error) when (IsDiagnosticConfigFailure(error))
        {
            return Fail("privacy_settings_invalid");
        }

        RuntimeState? active = await DiagnosticStateAsync(dataDirectory);
        Uri? proxy = active is null ? null : new(active.LocalEndpoint!);
        PrivacyReport result = await new PrivacyDiagnostic(settings).RunAsync(proxy, active?.TrafficMode, test);
        if (result.Tested && active is not null && !SameDiagnosticRoute(active, await DiagnosticStateAsync(dataDirectory)))
            return Fail("route_changed");
        return WriteAgentResult(operation, result, operationId: operationId);
    }
}
