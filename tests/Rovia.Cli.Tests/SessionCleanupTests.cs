using System.Diagnostics;
using System.Text.Json;
using Rovia.Runtime.Tasks;

namespace Rovia.Cli.Tests;

/// <summary>Only an explicit sweep can remove identifiable orphan files from a local task directory.</summary>
public sealed class SessionCleanupTests
{
    private static string Seed(CliFixture cli, TaskProcess owner, TaskRoute? route = null)
    {
        string id = Guid.NewGuid().ToString("N");
        string dir = Directory.CreateDirectory(Path.Combine(cli.DirectoryPath, "sessions", id)).FullName;
        TaskSessionInfo info = new(id, owner, DateTimeOffset.UtcNow, false, route);
        File.WriteAllText(Path.Combine(dir, "session.json"), JsonSerializer.Serialize(info));
        File.WriteAllText(Path.Combine(dir, "sing-box.json"), CliFixture.Secret);
        File.WriteAllText(Path.Combine(dir, "xray.json"), CliFixture.Secret);
        return dir;
    }

    [Fact]
    public async Task RecoversUnknownSessionIdsWithoutTouchingLiveProcessesOrUnrelatedFiles()
    {
        using CliFixture cli = new();
        using Process process = Process.GetCurrentProcess();
        TaskProcess current = TaskProcess.Capture(process);
        TaskProcess stale = current with { StartedUtcTicks = 1 };
        string abandoned = Seed(cli, stale);
        string keep = Path.Combine(abandoned, "keep.txt");
        File.WriteAllText(keep, CliFixture.Secret);
        string active = Seed(cli, current);
        string child = Seed(cli, stale, new("fixture", 1234, DateTimeOffset.UtcNow, 1, Child: current));
        string transport = Seed(cli, stale, new("fixture", 1234, DateTimeOffset.UtcNow, 1, Transport: current));
        await cli.JsonAsync(0, "sessions");
        await cli.JsonAsync(2, "sessions", "--cleanup", "--cleanup");
        await cli.JsonAsync(2, "sessions", "--cleanup", "--wait");
        Assert.True(File.Exists(Path.Combine(abandoned, "sing-box.json")));
        var result = (await cli.JsonAsync(0, "sessions", "--cleanup")).GetProperty("result");
        Assert.Equal(1, result.GetProperty("removed").GetInt32());
        Assert.Equal(3, result.GetProperty("live").GetInt32());
        Assert.Equal(keep, Assert.Single(Directory.GetFiles(abandoned)));
        foreach (string dir in new[] { active, child, transport })
            Assert.Equal(3, Directory.GetFiles(dir).Length);
        var again = (await cli.JsonAsync(0, "sessions", "--cleanup")).GetProperty("result");
        Assert.Equal(0, again.GetProperty("removed").GetInt32());
    }

    [Fact]
    public async Task PreservesUnknownMalformedOrIncompleteEvidence()
    {
        using CliFixture cli = new();
        foreach (string text in new[] { "{", "null", "{}", new string('a', 17000), "" })
        {
            string dir = Seed(cli, new(int.MaxValue, 1));
            File.WriteAllText(Path.Combine(dir, "session.json"), text);
        }
        Seed(cli, new(int.MaxValue, DateTimeOffset.MaxValue.UtcTicks));
        string changed = Seed(cli, new(int.MaxValue, 1));
        string marker = Path.Combine(changed, "session.json");
        File.WriteAllText(marker, File.ReadAllText(marker).Insert(1, "\"future\":1,"));
        string missing = Seed(cli, new(int.MaxValue, 1));
        File.Delete(Path.Combine(missing, "session.json"));
        var before = Directory.GetFiles(cli.DirectoryPath, "*", SearchOption.AllDirectories);
        var result = (await cli.JsonAsync(0, "sessions", "--cleanup")).GetProperty("result");
        Assert.Equal(8, result.GetProperty("skipped").GetInt32());
        Assert.Equal(before, Directory.GetFiles(cli.DirectoryPath, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task RetainsRecoveryEvidenceWhenCleanupFailsAndRetriesAfterUnlock()
    {
        using CliFixture cli = new();
        string dir = Seed(cli, new(int.MaxValue, 1));
        string path = Path.Combine(dir, "sing-box.json");
        File.Delete(path);
        Directory.CreateDirectory(path);
        var reply = await cli.JsonAsync(2, "sessions", "--cleanup");
        Assert.Equal("session_cleanup_failed", reply.GetProperty("error").GetProperty("code").GetString());
        var result = reply.GetProperty("result");
        Assert.Equal(1, result.GetProperty("failed").GetInt32());
        Assert.True(File.Exists(Path.Combine(dir, "session.json")));
        Directory.Delete(path);
        await cli.JsonAsync(0, "sessions", "--cleanup");
        Assert.False(Directory.Exists(dir));
    }
}
