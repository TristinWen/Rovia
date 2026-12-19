using Rovia.Runtime.Tasks;

internal static partial class RoviaCli
{
    /// <summary>Opt-in discovery of public workload names and slot aliases. Never expands service URLs.</summary>
    private static int Workloads(string[] args, string directory, string id)
    {
        string[] words = args.Skip(1).Where(a => a != "--json").ToArray();
        if (args.Count(arg => arg == "--json") > 1) throw new ArgumentException();
        if (words.Length == 0)
            return WriteAgentResult("workloads", new { names = WorkloadPlan.List(directory) }, operationId: id);
        if (words is not ["show", _]) throw new ArgumentException();
        try
        {
            var plan = WorkloadPlan.Load(directory, words[1]);
            bool configured;
            try { _ = ResolveWorkload(directory, plan); configured = true; }
            catch (TaskRouteException) { configured = false; }
            return WriteAgentResult("workloads", new
            {
                plan.Version, targetsConfigured = configured,
                needs = plan.Needs.Select((n, slot) => new { slot, n.Target, n.FirstByteMs, n.MaxGapMs })
            }, operationId: id);
        }
        catch (Exception ex) when (IsDiagnosticConfigFailure(ex) || ex is InvalidDataException)
        { return WriteAgentResult("workloads", errorCode: "invalid_workload", operationId: id); }
    }
}
