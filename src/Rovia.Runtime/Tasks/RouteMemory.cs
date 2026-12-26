using System.Net.NetworkInformation;

namespace Rovia.Runtime.Tasks;

/// <summary>Compare trials for one service set. A child exit is never a network verdict.</summary>
public sealed record RouteEvidence(string Route, int Samples, int Passed, int Interrupted, int ZeroExits,
    int? P95FirstByteMs, int? MaxGapMs, double Score, bool Qualified)
{
    public int RecentSamples { get; init; }
    public double EffectiveWeight { get; init; }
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
        var rows = history.Where(r => r.Outcome != "cancelled" &&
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
            var times = samples.Select(s => s.FirstByteMs).OfType<int>().Order().ToArray();
            double weight = g.Sum(row => row.Weight);
            int recent = g.Count(row => row.Recent);
            double good = g.Where(row => row.Trial.Passed && row.Outcome != "interrupted").Sum(row => row.Weight);
            return new RouteEvidence(g.Key, g.Count(), g.Count(x => x.Trial.Passed),
                g.Count(x => x.Outcome == "interrupted"), g.Count(x => x.Outcome == "completed"),
                times.Length == 0 ? null : times[(int)Math.Ceiling(times.Length * .95) - 1],
                samples.Max(s => s.MaxGapMs), Math.Round((good + 2) / (weight + 4), 3), weight >= 2 && g.Count() >= 3 && recent > 0)
            {
                RecentSamples = recent,
                EffectiveWeight = weight
            };
        }).OrderByDescending(x => x.Qualified).ThenByDescending(x => x.Score).ToArray();
    }
}
