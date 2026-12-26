using Rovia.Runtime.Tasks;

internal static partial class RoviaCli
{
    private static int CheckWorkspace(string[] args, string directory, string id)
    {
        var words = args.Skip(1).Where(x => x != "--json").ToArray();
        if (words is ["--template"])
            return WriteAgentResult("check", new { template = ProjectNetwork.Template }, operationId: id);
        if (words is not ["--workspace", var folder]) throw new ArgumentException();
        var plan = ProjectNetwork.Read(folder);
        bool configured;
        try { _ = ResolveWorkload(directory, plan); configured = true; }
        catch (TaskRouteException) { configured = false; }
        return WriteAgentResult("check", new { offline = true, plan.Needs, targetsConfigured = configured,
            launchesChild = false, sendsProbes = false, authorizesLaunch = false }, operationId: id,
            errorCode: configured ? null : "target_not_configured");
    }
}
