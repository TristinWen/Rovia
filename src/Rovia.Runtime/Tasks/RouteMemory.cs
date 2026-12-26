using System.Net.NetworkInformation;

namespace Rovia.Runtime.Tasks;

/// <summary>Compare trials for one service set. A child exit is never a network verdict.</summary>
public sealed record RouteEvidence(string Route, int Samples, int Passed, int Interrupted, int ZeroExits,
    int? P95FirstByteMs, int? MaxGapMs, double Score, bool Qualified)
{
    public int RecentSamples { get; init; }
    public double EffectiveWeight { get; init; }
    public int? RecentP95SlowestMs { get; init; }
    public bool LatencyQualified => Qualified && Samples == Passed && Interrupted == 0 &&
        RecentSamples >= 3 && RecentP95SlowestMs.HasValue;
}

public static class RouteMemory
{
    public const int HalfLifeDays = 7;

    // Only a coarse access class is retained. Never store interface names, SSIDs, MACs or IPs.
    public static string AccessClass()
    {
        try
        {
            var types = NetworkInterface.GetAllNetworkInterfaces().Where(n =>
                n.OperationalStatus == OperationalStatus.Up &&
                n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) &&
                n.GetIPProperties().GatewayAddresses.Count != 0).Select(n => n.NetworkInterfaceType switch
                {
                    NetworkInterfaceType.Wireless80211 => "wifi",
                    NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet => "ethernet",
                    _ => "other"
                }).Distinct().ToArray();
            return types.Length switch { 0 => "unknown", 1 => types[0], _ => "mixed" };
        }
        catch (Exception e) when (e is NetworkInformationException or NotSupportedException or IOException or UnauthorizedAccessException)
        { return "unknown"; }
    }

    public static RouteEvidence[] Summarize(IEnumerable<WorkloadReceipt> history, WorkloadPlan plan,
        string key, DateTimeOffset now, string? access = null)
    {
        // Thresholds may change, but the sampler requests a different response for stream checks.
        var streams = plan.Needs.Select(n => n.MaxGapMs.HasValue).ToArray();
        var rows = history.Where(r => r.Outcome is not ("cancelled" or "unavailable") &&
            r.TargetKey == key && r.Access == access && r.Routes != null && r.RecordedAt <= now &&
            now - r.RecordedAt <= TimeSpan.FromDays(30) &&
            r.Limits.Select(l => l.MaxGapMs.HasValue).SequenceEqual(streams))
            .SelectMany(r => r.Replay(plan, key).Select((trial, i) =>
                new { Route = r.Routes![i], Trial = trial, Weight = Math.Pow(.5, (now - r.RecordedAt).TotalDays / HalfLifeDays),
                    Recent = now - r.RecordedAt <= TimeSpan.FromDays(HalfLifeDays),
                    Outcome = r.Trials[i].Passed ? r.Outcome : "rejected" }));
        return rows.GroupBy(x => x.Route).Select(g =>
        {
            var samples = g.SelectMany(row => row.Trial.Checks.Select(c => c.Sample))
                .Where(s => s.Status is "ok" or "sample-limit").ToArray();
            var recentTimes = g.Where(row => row.Recent && row.Trial.Checks.All(c => c.Sample.Status is "ok" or "sample-limit"))
                .Select(row => row.Trial.Checks.Max(c => c.Sample.FirstByteMs));
            double weight = g.Sum(row => row.Weight);
            int recent = g.Count(row => row.Recent);
            double good = g.Where(row => row.Trial.Passed && row.Outcome != "interrupted").Sum(row => row.Weight);
            return new RouteEvidence(g.Key, g.Count(), g.Count(x => x.Trial.Passed),
                g.Count(x => x.Outcome == "interrupted"), g.Count(x => x.Outcome == "completed"),
                P95(samples.Select(s => s.FirstByteMs)),
                samples.Max(s => s.MaxGapMs), Math.Round((good + 2) / (weight + 4), 3), weight >= 2 && g.Count() >= 3 && recent > 0)
            {
                RecentSamples = recent,
                RecentP95SlowestMs = P95(recentTimes),
                EffectiveWeight = weight
            };
        }).OrderByDescending(x => x.Qualified).ThenByDescending(x => x.Score).ToArray();
    }

    private static int? P95(IEnumerable<int?> times)
    {
        var sorted = times.OfType<int>().Order().ToArray();
        return sorted.Length == 0 ? null : sorted[(int)Math.Ceiling(sorted.Length * .95) - 1];
    }

    /// <summary>Reorder measured slots only. Never add a candidate or authorize a launch.</summary>
    public static T[] Prefer<T>(T[] candidates, IEnumerable<RouteEvidence> evidence, Func<T, string?> handle)
    {
        var byRoute = evidence.Where(x => x.Qualified).ToDictionary(x => x.Route);
        var known = candidates.Select((node, index) => (Node: node, Index: index, Id: handle(node)))
            .Where(x => x.Id != null && byRoute.ContainsKey(x.Id))
            .Select(x => (x.Node, x.Index, Evidence: byRoute[x.Id!])).ToArray();
        var ranked = known.OrderByDescending(x => x.Evidence.Score).ToArray();
        // More observations alone raise the smoothed score of a perfect route. Keep the
        // score positions of other routes, but seed perfect ones in original shortlist order.
        // Use adjacent promotions because "close enough" is not a transitive sort comparison.
        var clean = known.Where(x => x.Evidence.LatencyQualified).ToArray();
        for (int i = 1; i < clean.Length; i++)
        {
            for (int j = i; j > 0; j--)
            {
                int before = clean[j - 1].Evidence.RecentP95SlowestMs!.Value;
                int after = clean[j].Evidence.RecentP95SlowestMs!.Value;
                if (before - after < 100 || 100L * after > 85L * before) break;
                (clean[j - 1], clean[j]) = (clean[j], clean[j - 1]);
            }
        }
        var result = candidates.ToArray();
        int next = 0;
        for (int i = 0; i < ranked.Length; i++)
            result[known[i].Index] = ranked[i].Evidence.LatencyQualified ? clean[next++].Node : ranked[i].Node;
        return result;
    }
}
