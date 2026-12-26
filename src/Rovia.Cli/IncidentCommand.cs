using Rovia.Runtime.Tasks;

/// <summary>Inspect recorded task events without replaying commands or probing destinations.</summary>
internal static partial class RoviaCli
{
    private static int IncidentCommand(string[] args, string dataDirectory, string operationId)
    {
        bool json = args.Contains("--json");
        try
        {
            string[] input = args.Skip(1).Where(a => a != "--json").ToArray();
            if (args.Count(a => a == "--json") > 1)
                throw new TaskRouteException("invalid_arguments");
            var history = new TaskIncidentHistory(dataDirectory);
            bool cleared = input is ["clear"];
            if (cleared) history.Clear();
            TaskIncident[] incidents = input switch
            {
                ["clear"] => [],
                ["last"] => history.Read().Take(1).ToArray(),
                ["list"] => history.Read(),
                ["show", var id] when TaskSessionStore.ValidId(id) =>
                    [history.Read().FirstOrDefault(i => i.SessionId == id) ?? throw new TaskRouteException("session_not_found")],
                _ => throw new TaskRouteException("invalid_arguments")
            };
            if (json) return WriteAgentResult("incident", new { incidents, cleared, coverage = PathCoverage },
                operationId: operationId);
            if (cleared) Console.WriteLine("Incident history cleared.");
            foreach (var incident in incidents)
            {
                Console.WriteLine($"{incident.SessionId}\t{incident.Mode}\t{incident.Outcome}\t{incident.Path.Status}");
                foreach (var item in incident.Events)
                    Console.WriteLine($"  {item.At:O}\t{item.Code}");
            }
            return 0;
        }
        catch (Exception error)
        {
            string code = error is TaskRouteException task ? task.Code : "unavailable";
            if (json) return WriteAgentResult("incident", operationId: operationId, errorCode: code);
            Console.Error.WriteLine($"Incident history: {code}.");
            return 2;
        }
    }
}
