using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Tasks;

internal static partial class RoviaCli
{
    // Desktop owns one redirected pipe per preflight. Losing the owner cancels setup and all probes.
    private static Task WatchPreflightOwnerAsync(TextReader input, CancellationTokenSource lifetime) => Task.Run(() =>
    {
        try { input.Read(); }
        catch (IOException) { }
        finally
        {
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    });

    /// <summary>Only consume flags before the separator. Check-only mode never accepts a child.</summary>
    private sealed record WorkloadRequest(TaskLaunch Launch, WorkloadPlan? Plan, WorkloadGate? Gate, bool SkipHistory = false, bool Active = false, bool SystemProxy = false, bool DenyDirect = false)
    {
        public static WorkloadRequest Parse(string[] args, string directory, bool checkOnly)
        {
            int split = Array.IndexOf(args, "--");
            if (checkOnly && split >= 0) throw new TaskRouteException("invalid_arguments");
            if (split < 0) split = args.Length;
            string? name = null;
            bool project = false;
            bool skip = false, active = false, system = false, denyDirect = false;
            List<string> flags = [args[0]];
            for (int i = 1; i < split; i++)
            {
                if (args[i] is "--active" or "--system")
                {
                    active = true;
                    system = args[i] == "--system";
                    flags.AddRange(["--profile", "auto"]); // TaskLaunch rejects duplicates and --profile conflicts.
                }
                else if (args[i] == "--deny-direct")
                {
                    if (denyDirect) throw new TaskRouteException("invalid_arguments");
                    denyDirect = true;
                }
                else if (args[i] == "--no-receipt")
                {
                    if (skip) throw new TaskRouteException("invalid_arguments");
                    skip = true;
                }
                else if (args[i] is "--workload" or "--workspace")
                {
                    project = args[i] == "--workspace";
                    if (name != null || ++i >= split || args[i].StartsWith("--", StringComparison.Ordinal))
                        throw new TaskRouteException("invalid_arguments");
                    name = args[i];
                }
                else if (!checkOnly || args[i] != "--json") flags.Add(args[i]);
            }
            if (checkOnly && (name is null || args.Count(arg => arg == "--json") > 1))
                throw new TaskRouteException("invalid_arguments");
            // The placeholder is never a command. TaskRouteRunner returns before creating a process.
            TaskLaunch launch = TaskLaunch.Parse(checkOnly ? [.. flags, "--", "<check-only>"] : [.. flags, .. args[split..]]);
            if ((skip || denyDirect) && name is null || denyDirect && active) throw new TaskRouteException("invalid_arguments");
            if (name is null) return new(launch, null, null, false, active, system);
            WorkloadPlan plan;
            try { plan = project ? ProjectNetwork.Read(name) : WorkloadPlan.Load(directory, name); }
            catch (Exception ex) when (IsDiagnosticConfigFailure(ex) || ex is InvalidDataException)
            { throw new TaskRouteException("invalid_workload"); }
            return new(launch, plan, ResolveWorkload(directory, plan), skip, active, system, denyDirect);
        }
    }

    private static WorkloadGate ResolveWorkload(string directory, WorkloadPlan plan)
    {
        try { return new(plan, ReadDiagnosticSettings<ServiceTargets>(directory, "service-targets.json")); }
        catch (Exception ex) when (IsDiagnosticConfigFailure(ex))
        { throw new TaskRouteException("target_not_configured"); }
    }
}
