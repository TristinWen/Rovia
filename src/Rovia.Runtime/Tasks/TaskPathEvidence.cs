namespace Rovia.Runtime.Tasks;

/// <summary>One TCP snapshot. Addresses, arguments, process names and socket IDs never leave the collector.</summary>
public sealed record TaskPathSample(bool Expected, bool OtherLoopback, bool OffLoopback, int Descendants,
    long WorkingSetBytes, long CpuMs);

/// <summary>Counts snapshots with each class of connection, not requests. Resources refer to the latest live tree.</summary>
public sealed record TaskPathEvidence(int Samples = 0, int Expected = 0, int OtherLoopback = 0,
    int OffLoopback = 0, int Descendants = 0, long WorkingSetBytes = 0, long PeakWorkingSetBytes = 0,
    long CpuMs = 0, DateTimeOffset? ObservedAt = null)
{
    // A different localhost socket might be IPC. An external TCP peer can be captured by a TUN.
    // Neither observation proves the public egress, and a matching port never verifies all traffic.
    public string Status => (Expected > 0, OffLoopback > 0) switch
    {
        (true, true) => "mixed",
        (false, true) => "mismatch",
        (true, false) => "partial",
        _ => "unknown"
    };

    internal TaskPathEvidence Add(TaskPathSample sample, DateTimeOffset at) =>
        new(Samples + 1, Expected + (sample.Expected ? 1 : 0), OtherLoopback + (sample.OtherLoopback ? 1 : 0),
            OffLoopback + (sample.OffLoopback ? 1 : 0), sample.Descendants, sample.WorkingSetBytes,
            Math.Max(PeakWorkingSetBytes, sample.WorkingSetBytes), sample.CpuMs, at);

    internal bool Valid() => Samples >= 0 && Expected >= 0 && Expected <= Samples &&
        OffLoopback >= 0 && OffLoopback <= Samples && OtherLoopback >= 0 && OtherLoopback <= Samples &&
        Descendants >= 0 && WorkingSetBytes >= 0 && PeakWorkingSetBytes >= WorkingSetBytes && CpuMs >= 0 &&
        (Samples == 0) == (ObservedAt is null);
}
