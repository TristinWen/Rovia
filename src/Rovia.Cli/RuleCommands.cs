using System.Text.Json;
using Rovia.Config.Storage;
using Rovia.Core.Policies;

internal static partial class RoviaCli
{
    private static async Task<string> ReadRoutingInputAsync()
    {
        char[] buffer = new char[1024 * 1024 + 1];
        // PowerShell pipelines and agent clients send UTF-8 even when Windows uses an OEM code page.
        using var reader = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false, true),
            detectEncodingFromByteOrderMarks: true);
        int count = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
        if (count == buffer.Length) throw new InvalidDataException();
        return new string(buffer, 0, count);
    }

    private static async Task<int> RouteAnalysisAsync(string[] args, RuleProfiles store, string directory, string operationId)
    {
        int Reply(object result) => WriteAgentResult("rules", result, operationId: operationId);
        Dictionary<string, string> fields = [];
        bool stdin = false;
        for (int i = 1; i < args.Length; i++)
        {
            var key = args[i];
            if (key == "--stdin" && !stdin && args[0] is "test" or "diff") { stdin = true; continue; }
            if (key != "--profile" && (args[0] != "explain" ||
                key is not ("--domain" or "--ip" or "--port" or "--network" or "--process" or "--protocol" or "--inbound")))
                throw new ArgumentException();
            if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal) || !fields.TryAdd(key, args[i]))
                throw new ArgumentException();
        }

        var name = fields.GetValueOrDefault("--profile");
        var proposed = store.AnalysisPolicy(store.Read(name));
        if (args[0] == "lint") return Reply(new { findings = RouteLab.Lint(proposed) });
        if (args[0] == "explain")
        {
            var query = new RouteQuery(fields.GetValueOrDefault("--domain"), fields.GetValueOrDefault("--ip"),
                fields.TryGetValue("--port", out var port) ? ushort.TryParse(port, out var value) ? value : throw new ArgumentException() : null, fields.GetValueOrDefault("--network"),
                fields.GetValueOrDefault("--process"), fields.GetValueOrDefault("--protocol"), fields.GetValueOrDefault("--inbound"));
            return Reply(RouteLab.Explain(proposed, query));
        }
        bool test = args[0] == "test";
        if (test && !stdin || !test && name == null) throw new ArgumentException();
        RouteQuery[] tests = stdin ? RouteLab.ParseTests(await ReadRoutingInputAsync(), test) : [];
        var current = name == null ? proposed : store.AnalysisPolicy(store.Read());
        var comparison = RouteLab.Compare(current, proposed, tests);
        if (test && comparison.Tests.Any(t => t.Passed != true))
            return WriteAgentReply(new AgentReply(AgentSchemaVersion, "rules", operationId, null, "error", comparison,
                new("rule_test_failed", "Inspect failed or indeterminate tests before applying the profile.", false)));
        return Reply(comparison);
    }

    private static async Task<int> RulesAsync(string[] args, string directory, string operationId)
    {
        var store = new RuleProfiles(directory);
        int Reply(object value) => WriteAgentResult("rules", value, operationId: operationId);
        var input = args.Skip(1).Where(x => x != "--json").ToArray();
        switch (input)
        {
            case ["explain" or "lint" or "diff" or "test", ..]:
                return await RouteAnalysisAsync(input, store, directory, operationId);
            case ["list"]: return Reply(new { profiles = store.Names(), active = File.Exists(Path.Combine(directory, "routing.json")) ? store.Read().Name : null });
            case ["show"]: return Reply(JsonSerializer.Deserialize<JsonElement>(RuleProfiles.Format(store.Read())));
            case ["show", var name]: return Reply(JsonSerializer.Deserialize<JsonElement>(RuleProfiles.Format(store.Read(name))));
            case ["preset", "global" or "bypass-cn"]:
                return Reply(JsonSerializer.Deserialize<JsonElement>(RuleProfiles.Format(RuleProfiles.Preset(input[1] == "bypass-cn"))));
            case ["use", var selected]:
                store.Save(store.Read(selected), true);
                return Reply(new { reconnectRequired = true });
            case ["snapshot"]:
                return Reply(new { snapshotId = new RuleSnapshots(directory).Capture() });
            case ["snapshots"]:
                return Reply(new { snapshots = new RuleSnapshots(directory).List() });
            case ["restore", var snapshotId]:
                new RuleSnapshots(directory).Restore(snapshotId);
                return Reply(new { reconnectRequired = true });
            case ["reset"]:
                store.Reset();
                return Reply(new { reconnectRequired = true });
            case ["delete", var removed]:
                store.Remove(removed);
                return Reply(new { activeUnchanged = true });
            case ["convert" or "check" or "save" or "apply", "--stdin"]:
            {
                var config = RuleProfiles.Parse(await ReadRoutingInputAsync());
                if (input[0] == "convert") return Reply(JsonSerializer.Deserialize<JsonElement>(RuleProfiles.Format(config)));
                bool apply = input[0] == "apply";
                if (input[0] != "check") store.Save(config, apply);
                return Reply(new { enabled = config.Rules.Count(r => r.Enabled),
                    direct = config.Rules.Any(r => r.Enabled && r.Action == RouteAction.Direct),
                    reconnectRequired = apply, saved = input[0] != "check" });
            }
            default: return WriteAgentResult("rules", errorCode: "invalid_arguments", operationId: operationId);
        }
    }
}
