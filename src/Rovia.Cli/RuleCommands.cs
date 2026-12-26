using System.Text.Json;
using Rovia.Config.Storage;
using Rovia.Core.Policies;

internal static partial class RoviaCli
{
    private static async Task<int> RulesAsync(string[] args, string directory, string operationId)
    {
        var store = new RuleProfiles(directory);
        int Reply(object value) => WriteAgentResult("rules", value, operationId: operationId);
        var input = args.Skip(1).Where(x => x != "--json").ToArray();
        switch (input)
        {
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
                char[] buffer = new char[1024 * 1024 + 1];
                // PowerShell pipelines and agent clients send UTF-8 even when Windows uses an OEM code page.
                using var reader = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false, true),
                    detectEncodingFromByteOrderMarks: true);
                int count = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
                if (count == buffer.Length) throw new InvalidDataException();
                var config = RuleProfiles.Parse(new string(buffer, 0, count));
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
