using System.Text.Json;
using Rovia.Config.Parsing;
using Rovia.Config.Storage;
using Rovia.Config.Subscriptions;
using Rovia.Platform.Windows.Security;

/// <summary>Routes extended commands before opening credential stores and keeps child arguments opaque.</summary>
internal static partial class RoviaCli
{
    private static async Task<int?> TryExtensionAsync(string[] args)
    {
        if (args.Length == 0) return null;
        string operation = args[0].ToLowerInvariant();
        int split = Array.IndexOf(args, "--");
        if (split < 0) split = args.Length;
        var prefix = args[..split];
        bool machine = prefix.Contains("--json") || prefix.Contains("--dry-run") || prefix.Contains("--operation-id");
        bool handled = operation switch
        {
            "import" or "subscription-add" => machine,
            "run" or "preflight" => true,
            "sessions" or "status" or "disconnect" when operation == "sessions" || prefix.Contains("--session") => true,
            "diagnose" when prefix.Contains("--target") => true,
            "privacy" => true,
            "doctor" or "memory" or "check" or "paths" or "incident" or "rules" or "apps" or "guard" or "receipts" or "workloads" => true,
            _ => false
        };
        if (!handled) return null;
        if (!TryReadAgentOperationId(prefix, out string[] options, out string? id))
            return WriteAgentResult(operation, errorCode: "invalid_arguments");
        string operationId = id ?? Guid.NewGuid().ToString("N");
        string directory = Environment.GetEnvironmentVariable("ROVIA_DATA_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rovia");
        string[] command = [.. options, .. args[split..]];
        try
        {
            return operation switch
            {
                "import" or "subscription-add" => await ProtectedImportAsync(command, directory, operationId),
                "run" or "preflight" => await RunTaskAsync(command, directory, operationId),
                "sessions" or "status" or "disconnect" when operation == "sessions" || prefix.Contains("--session") => await SessionCommandAsync(command, directory, operationId),
                "diagnose" when prefix.Contains("--target") => await TargetCommandAsync(command, directory, operationId),
                "privacy" => await PrivacyCommandAsync(command, directory, operationId),
                "doctor" => Doctor(command, directory, operationId),
                "memory" => MemoryCommand(command, directory, operationId),
                "check" => CheckWorkspace(command, directory, operationId),
                "paths" => PathCommand(command, directory, operationId),
                "incident" => IncidentCommand(command, directory, operationId),
                "rules" => await RulesAsync(command, directory, operationId),
                "apps" => AppRules(command, directory, operationId),
                "guard" => Guard(command, operationId),
                "workloads" => Workloads(command, directory, operationId),
                "receipts" => Receipts(command, directory, operationId),
                _ => WriteAgentResult(operation, errorCode: "unsupported_operation", operationId: operationId)
            };
        }
        catch (Exception error)
        {
            string code = error switch
            {
                UnauthorizedAccessException => "access_denied",
                TimeoutException or OperationCanceledException => "timeout",
                ArgumentException or FormatException => "invalid_arguments",
                InvalidOperationException or InvalidDataException or JsonException => "invalid_configuration",
                IOException => "unavailable",
                _ => "operation_failed"
            };
            return WriteAgentResult(operation, errorCode: code, operationId: operationId);
        }
    }

    private static async Task<int> ProtectedImportAsync(string[] args, string directory, string id)
    {
        string operation = args[0].ToLowerInvariant();
        bool preview = args.Contains("--dry-run");
        string[] operands = args.Skip(1).Where(a => a is not ("--json" or "--dry-run")).ToArray();
        if (operands is not ["--stdin"])
            return WriteAgentResult(operation, errorCode: "invalid_arguments", operationId: id);
        string input = ReadSecret("--stdin");
        WindowsCredentialProtector protector = new();
        string path = Path.Combine(directory, "nodes.json");
        if (operation == "import")
        {
            var node = ProxyLinkParsers.Parse(input);
            if (!preview) new JsonNodeRepository(path, protector).Add(node);
            return WriteAgentResult(operation, new
            {
                nodeId = preview ? null : AgentNodeId(node.Id),
                protocol = node.Protocol.ToString().ToLowerInvariant(), persisted = !preview,
                tlsVerification = node.Quic is null ? null : node.Quic.CertificateHash != null ? "pinned" : node.Quic.Insecure ? "disabled" : "system"
            }, operationId: id, state: preview ? "planned" : "ok");
        }
        if (!Uri.TryCreate(input, UriKind.Absolute, out Uri? source) || source.Scheme != "https")
            return WriteAgentResult(operation, errorCode: "invalid_arguments", operationId: id);
        if (preview)
            return WriteAgentResult(operation, new { wouldDownload = true, wouldSaveProvider = true }, operationId: id, state: "planned");
        var service = CreateSubscriptionService(new(path, protector), new(Path.Combine(directory, "subscriptions.json"), protector));
        var feed = await service.RefreshAsync(new() { Id = SubscriptionDefinition.SourceId(source), Source = source, Name = source.Host });
        return WriteAgentResult(operation, new { count = feed.Nodes.Count, duplicates = feed.DuplicateCount, invalid = feed.Warnings.Count },
            operationId: id);
    }
}
