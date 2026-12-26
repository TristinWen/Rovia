using Rovia.Runtime.Tasks;

/// <summary>Read-only path evidence across independent sessions. No remote probes or process labels.</summary>
internal static partial class RoviaCli
{
    private const string PathCoverage = "TCP snapshots only. Matching the loopback endpoint is partial evidence. " +
        "Other local sockets may be IPC. Off-loopback peers can still traverse a TUN. " +
        "Short connections, DNS, UDP, QUIC and upstream egress are not verified.";

    private static int PathCommand(string[] args, string dataDirectory, string operationId)
    {
        bool json = args.Contains("--json");
        try
        {
            string[] input = args.Skip(1).Where(a => a != "--json").ToArray();
            if (args.Count(a => a == "--json") > 1)
                throw new TaskRouteException("invalid_arguments");
            var store = new TaskSessionStore(dataDirectory);
            TaskSessionInfo[] sessions = input switch
            {
                [] => store.Active().OrderByDescending(s => s.CreatedAt).ToArray(),
                ["--session", var id] when TaskSessionStore.ValidId(id) =>
                    [store.Find(id) ?? throw new TaskRouteException("session_not_found")],
                _ => throw new TaskRouteException("invalid_arguments")
            };
            if (json) return WriteAgentResult("paths", new
            {
                sessions = sessions.Select(SessionView).ToArray(),
                coverage = PathCoverage
            }, operationId: operationId);
            foreach (var session in sessions)
            {
                var path = session.Path ?? new TaskPathEvidence();
                Console.WriteLine($"{session.Id}\t{session.State}\t{path.Status}\tmatched {path.Expected}/{path.Samples}");
            }
            Console.WriteLine(PathCoverage);
            return 0;
        }
        catch (Exception error)
        {
            string code = error is TaskRouteException task ? task.Code : "session_unavailable";
            if (json) return WriteAgentResult("paths", operationId: operationId, errorCode: code);
            Console.Error.WriteLine($"Path inspection: {code}.");
            return 2;
        }
    }
}
