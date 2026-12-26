using Rovia.Runtime.Tasks;

internal static partial class RoviaCli
{
    /// <summary>Offline only. Re-evaluated results never substitute for a fresh launch check.</summary>
    private static int Receipts(string[] args, string directory, string id)
    {
        string? name = null, replay = null;
        HashSet<string> flags = [];
        for (int i = 1; i < args.Length; i++)
        {
            if (!flags.Add(args[i])) throw new ArgumentException();
            switch (args[i])
            {
                case "--json": case "--clear": case "--confirm": break;
                case "--workload" when i + 1 < args.Length: name = args[++i]; break;
                case "--replay" when i + 1 < args.Length: replay = args[++i]; break;
                default: throw new ArgumentException();
            }
        }
        WorkloadHistory store = new(directory);
        int Fail(string code) => WriteAgentResult("receipts", errorCode: code, operationId: id);
        if (flags.Contains("--clear") || flags.Contains("--confirm"))
        {
            if (!flags.Contains("--clear") || !flags.Contains("--confirm") || name != null || replay != null)
                return Fail("invalid_arguments");
            store.Clear();
            return WriteAgentResult("receipts", new { cleared = true }, operationId: id);
        }
        var rows = store.Read();
        if (name is null && replay is null)
            return WriteAgentResult("receipts", new
            {
                receipts = rows.Select(r => new { r.Id, r.RecordedAt, r.Outcome, r.Limits, r.Trials })
            }, operationId: id);

        if (name is null || !Guid.TryParseExact(replay, "N", out _)) return Fail("invalid_arguments");
        var row = rows.FirstOrDefault(r => r.Id == replay);
        if (row == null) return Fail("receipt_not_found");
        try
        {
            var plan = WorkloadPlan.Load(directory, name);
            var gate = ResolveWorkload(directory, plan);
            var revised = row.Replay(plan, gate.TargetKey);
            return WriteAgentResult("receipts", new
            {
                row.Id, row.RecordedAt, row.Outcome, offline = true, authorizesLaunch = false,
                comparison = revised.Select((t, i) => new
                {
                    trial = i + 1, previouslyPassed = row.Trials[i].Passed, wouldPass = t.Passed, t.Checks
                })
            }, operationId: id, state: "simulated");
        }
        catch (TaskRouteException ex) { return Fail(ex.Code); }
        catch (Exception ex) when (IsDiagnosticConfigFailure(ex)) { return Fail("invalid_workload"); }
    }

    private static (string? Id, string Storage) SaveReceipt(WorkloadRequest request, string directory, string outcome)
    {
        if (request.SkipHistory || request.Gate == null) return (null, "off");
        try
        {
            var record = new WorkloadHistory(directory).Record(request.Plan!, request.Gate, outcome,
                request.Access == null || request.Access != RouteMemory.AccessClass() ||
                MemoryMode(directory) == "off" ? null : AgentNodeId, request.Access);
            return (record.Id, "saved");
        }
        catch (Exception ex) when (IsDiagnosticConfigFailure(ex) || ex is InvalidDataException or InvalidOperationException)
        {
            // Never make a storage failure look like an invitation to re-run a child.
            return (null, "unavailable");
        }
    }
}
