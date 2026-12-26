using Rovia.Config.Storage;

namespace Rovia.Config.Tests;

/// <summary>Undo routing changes without touching subscriptions, named profiles or application rules.</summary>
public sealed class RuleSnapshotTests
{
    [Fact]
    public void SnapshotRoundTripsActiveAndAbsentConfiguration()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new RuleProfiles(dir.FullName);
            var snapshots = new RuleSnapshots(dir.FullName);
            string absent = snapshots.Capture();
            store.Save(RuleProfiles.Preset(true), true);
            string bypass = snapshots.Capture();
            store.Save(RuleProfiles.Preset(false), true);
            Assert.Throws<ArgumentException>(() => snapshots.Restore("../escape"));
            Assert.Equal("Global", store.Read().Name);
            snapshots.Restore(bypass);
            Assert.Equal("Bypass CN", store.Read().Name);
            snapshots.Restore(absent);
            Assert.False(File.Exists(Path.Combine(dir.FullName, "routing.json")));
            Assert.Equal(2, store.Names().Length);
            for (int i = 0; i < 13; i++) snapshots.Capture();
            Assert.Equal(12, snapshots.List().Length);
        }
        finally { dir.Delete(true); }
    }
}
