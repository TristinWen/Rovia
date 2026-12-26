using Rovia.Runtime.Tasks;
using Rovia.Core.Models;

internal static partial class RoviaCli
{
    private static string MemoryMode(string directory) =>
        File.Exists(Path.Combine(directory, "memory-prefer")) ? "prefer" :
        File.Exists(Path.Combine(directory, "memory-observe")) ? "observe" : "off";

    private static int MemoryCommand(string[] args, string directory, string id)
    {
        var words = args.Skip(1).Where(x => x != "--json").ToArray();
        string access = RouteMemory.AccessClass();
        RouteEvidence[] evidence = [];
        if (words is ["off" or "observe" or "prefer"])
        {
            Directory.CreateDirectory(directory);
            foreach (var mode in new[] { "prefer", "observe" })
            {
                var path = Path.Combine(directory, "memory-" + mode);
                if (mode != words[0]) File.Delete(path);
                else if (!File.Exists(path)) File.Open(path, FileMode.CreateNew).Dispose();
            }
        }
        else if (words is ["--workload", var name])
        {
            var plan = WorkloadPlan.Load(directory, name);
            try
            {
                evidence = RouteMemory.Summarize(new WorkloadHistory(directory).Read(), plan,
                    ResolveWorkload(directory, plan).TargetKey, DateTimeOffset.UtcNow, access);
            }
            catch (TaskRouteException e) { return WriteAgentResult("memory", errorCode: e.Code, operationId: id); }
        }
        else if (words.Length != 0) throw new ArgumentException();
        return WriteAgentResult("memory", new { mode = MemoryMode(directory), access, evidence,
            maxReceipts = WorkloadHistory.Limit, halfLifeDays = RouteMemory.HalfLifeDays, authorizesLaunch = false }, operationId: id);
    }

    private static ProxyNode[] PreferMeasured(ProxyNode[] nodes, WorkloadRequest request, string directory)
    {
        if (request.Access == null || request.SkipHistory || !request.Launch.Automatic || MemoryMode(directory) != "prefer" ||
            request.Gate == null || nodes.Length < 2) return nodes;
        try
        {
            var scores = RouteMemory.Summarize(new WorkloadHistory(directory).Read(), request.Plan!,
                request.Gate.TargetKey, DateTimeOffset.UtcNow, request.Access).Where(x => x.Qualified).ToDictionary(x => x.Route, x => x.Score);
            // Reorder measured slots only. Preserve the online shortlist and positions of unmeasured routes.
            var known = nodes.Where(n => scores.ContainsKey(AgentNodeId(n.Id)!)).ToArray();
            var ordered = new Queue<ProxyNode>(known.OrderByDescending(n => scores[AgentNodeId(n.Id)!]));
            return nodes.Select(n => scores.ContainsKey(AgentNodeId(n.Id)!) ? ordered.Dequeue() : n).ToArray();
        }
        catch (Exception ex) when (IsDiagnosticConfigFailure(ex) || ex is InvalidDataException)
        { return nodes; }
    }
}
