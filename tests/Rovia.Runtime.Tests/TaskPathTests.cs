using System.Diagnostics;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>Evidence stays partial even when all sampled peer ports agree.</summary>
public sealed class TaskPathTests
{
    [Fact]
    public void EvidenceSeparatesUnrelatedLoopbackFromNonLocalAndMatchingPeers()
    {
        var start = new TaskPathEvidence();
        var now = DateTimeOffset.UtcNow;
        var local = start.Add(new(false, true, false, 1, 1024, 2), now);
        Assert.Equal("unknown", local.Status);
        Assert.Equal("mismatch", local.Add(new(false, false, true, 0, 5, 1), now).Status);
        var matched = local.Add(new(true, false, false, 1, 512, 5), now);
        Assert.Equal("partial", matched.Status);
        var mixed = matched.Add(new(true, false, true, 0, 600, 7), now);
        Assert.Equal("mixed", mixed.Status);
        Assert.Equal(1024, mixed.PeakWorkingSetBytes);
        Assert.Equal(600, mixed.WorkingSetBytes);
        Assert.Equal(2, mixed.Expected);
        Assert.Equal(3, mixed.Samples);
        Assert.True(mixed.Valid());
        Assert.False((mixed with { Expected = 4 }).Valid());
    }

    [Fact]
    public async Task PublishedSampleDoesNotReplaceControlOrExtendSessionLifetime()
    {
        var root = Directory.CreateTempSubdirectory();
        string id = Guid.NewGuid().ToString("N");
        try
        {
            var store = new TaskSessionStore(root.FullName);
            Directory.CreateDirectory(store.SessionDirectory(id));
            using var lifetime = new CancellationTokenSource();
            using var process = Process.GetCurrentProcess();
            await using (var host = new TaskSessionHost(store, id, false, lifetime,
                _ => new(true, false, false, 0, 32, 1)))
            {
                host.Ready(new("test", 1234, DateTimeOffset.UtcNow, 1, Child: TaskProcess.Capture(process)));
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (store.Find(id)?.Path == null) await Task.Delay(20, stop.Token);
                var session = Assert.Single(store.Active());
                Assert.Equal("partial", session.Path!.Status);
                Assert.Equal(32, session.Path.WorkingSetBytes);
                Assert.Equal("running", session.State);
                Assert.False(lifetime.IsCancellationRequested);
            }
            Assert.Null(store.Find(id));
        }
        finally { root.Delete(true); }
    }
}
