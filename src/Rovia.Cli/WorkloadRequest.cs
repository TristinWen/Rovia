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
    private sealed record WorkloadRequest(TaskLaunch Launch, WorkloadPlan? Plan, WorkloadGate? Gate, bool SkipHistory = false, bool Active = false, bool SystemProxy = false, bool DenyDirect = false,
        string? Policy = null, int? DurationMs = null, bool AcceptSystemConflict = false, string? Standby = null,
        bool CodexEvents = false, bool LowTrafficStandby = false, string? Access = null)
    {
        // Codex parses its approval policy before the exec subcommand. Recognize
        // only that prefix, never a later "exec" in a prompt or another command.
        private static bool IsEventStream(string[] arguments)
        {
            bool exec = arguments is ["exec", ..] or
                ["-a" or "--ask-for-approval", "never" or "on-request", "exec", ..] or
                ["--ask-for-approval=never" or "--ask-for-approval=on-request", "exec", ..];
            return exec && arguments.TakeWhile(arg => arg != "--").Contains("--json");
        }

        public static WorkloadRequest Parse(string[] args, string directory, bool checkOnly)
        {
            int split = Array.IndexOf(args, "--");
            if (checkOnly && split >= 0) throw new TaskRouteException("invalid_arguments");
            if (split < 0) split = args.Length;
            string? name = null;
            bool project = false, acceptSystem = false, events = false, lowTraffic = false;
            string? policy = null, standby = null;
            int? duration = null;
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
                else if (args[i] == "--codex-events" && !checkOnly && !events)
                    events = true;
                else if (args[i] == "--standby-low-traffic")
                {
                    if (checkOnly || lowTraffic) throw new TaskRouteException("invalid_arguments");
                    lowTraffic = true;
                }
                else if (args[i] == "--standby" && standby == null && i + 1 < split && !checkOnly)
                {
                    standby = args[++i];
                    if (standby.StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(standby) ||
                        standby.Equals("auto", StringComparison.OrdinalIgnoreCase)) throw new TaskRouteException("invalid_arguments");
                }
                else if (args[i] == "--policy" && policy == null && i + 1 < split)
                {
                    policy = args[++i];
                    if (policy.StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(policy))
                        throw new TaskRouteException("invalid_arguments");
                }
                else if (args[i] == "--duration-ms" && !checkOnly && duration == null && i + 1 < split)
                {
                    if (!int.TryParse(args[++i], out var ms) || ms < 1000 || ms > 86_400_000)
                        throw new TaskRouteException("invalid_arguments");
                    duration = ms;
                }
                else if (args[i] == "--accept-system-conflict" && !acceptSystem && !checkOnly)
                    acceptSystem = true;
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
            if (standby != null && (active || launch.Automatic)) throw new TaskRouteException("invalid_arguments");
            if (lowTraffic && standby == null) throw new TaskRouteException("invalid_arguments");
            if (denyDirect && name is null || active && (policy != null || denyDirect || acceptSystem) ||
                acceptSystem && !TaskLaunch.IsCodex(launch.Executable)) throw new TaskRouteException("invalid_arguments");
            skip |= Environment.GetEnvironmentVariable("ROVIA_NO_RECORD") == "1";
            if (events && (active || skip || !TaskLaunch.IsCodex(launch.Executable) ||
                !IsEventStream(launch.Arguments)))
                throw new TaskRouteException("invalid_arguments");
            if (name is null) return new(launch, null, null, skip, active, system, false, policy, duration, acceptSystem, standby, events, lowTraffic);
            WorkloadPlan plan;
            try { plan = project ? ProjectNetwork.Read(name) : WorkloadPlan.Load(directory, name); }
            catch (Exception ex) when (IsDiagnosticConfigFailure(ex) || ex is InvalidDataException)
            { throw new TaskRouteException("invalid_workload"); }
            return new(launch, plan, ResolveWorkload(directory, plan), skip, active, system, denyDirect, policy, duration, acceptSystem, standby, events, lowTraffic);
        }
    }

    private static WorkloadGate ResolveWorkload(string directory, WorkloadPlan plan)
    {
        try { return new(plan, ReadDiagnosticSettings<ServiceTargets>(directory, "service-targets.json")); }
        catch (Exception ex) when (IsDiagnosticConfigFailure(ex))
        { throw new TaskRouteException("target_not_configured"); }
    }
}
