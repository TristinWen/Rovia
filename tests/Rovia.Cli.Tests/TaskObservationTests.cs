using System.Diagnostics;
using Rovia.Runtime.Tasks;

namespace Rovia.Cli.Tests;

/// <summary>Exercise real CLI processes against concurrent task hosts with synthetic, redacted TCP evidence.</summary>
public sealed class TaskObservationTests
{
    [Fact]
    public async Task PathsFilterActiveSessionsAndIncidentCommandsOnlyExposeBoundedEvidence()
    {
        using var cli = new CliFixture();
        var store = new TaskSessionStore(cli.DirectoryPath);
        using var lifetime = new CancellationTokenSource();
        using var process = Process.GetCurrentProcess();
        string id = Guid.NewGuid().ToString("N");
        string other = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(store.SessionDirectory(id));
        Directory.CreateDirectory(store.SessionDirectory(other));

        await using (var running = new TaskSessionHost(store, id, true, lifetime,
            _ => new(true, false, false, 1, 2048, 32), recordHistory: true))
        await using (var pending = new TaskSessionHost(store, other, false, lifetime))
        {
            running.Ready(new(CliFixture.Secret, 32044, DateTimeOffset.UtcNow, 10,
                Child: TaskProcess.Capture(process)));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (store.Find(id)?.Path == null) await Task.Delay(50, timeout.Token);
            var all = (await cli.JsonAsync(0, "paths")).GetProperty("result");
            Assert.Equal(2, all.GetProperty("sessions").GetArrayLength());
            var selected = (await cli.JsonAsync(0, "paths", "--session", id)).GetProperty("result");
            var session = Assert.Single(selected.GetProperty("sessions").EnumerateArray());
            Assert.Equal(id, session.GetProperty("sessionId").GetString());
            Assert.Equal("partial", session.GetProperty("path").GetProperty("status").GetString());
            Assert.False(session.TryGetProperty("port", out _));
            Assert.False(session.TryGetProperty("child", out _));
            running.Finish(1);
        }

        var closed = (await cli.JsonAsync(0, "paths")).GetProperty("result");
        Assert.Equal(0, closed.GetProperty("sessions").GetArrayLength());
        await cli.JsonAsync(2, "paths", "--session", id);
        var result = (await cli.JsonAsync(0, "incident", "last")).GetProperty("result");
        var incident = Assert.Single(result.GetProperty("incidents").EnumerateArray());
        Assert.Equal(id, incident.GetProperty("sessionId").GetString());
        Assert.Equal("exit-error", incident.GetProperty("outcome").GetString());
        var detail = (await cli.JsonAsync(0, "incident", "show", id)).GetProperty("result");
        Assert.Equal(result.GetRawText(), detail.GetRawText());
        await cli.JsonAsync(2, "incident", "clear", "--unknown");
        var clear = (await cli.JsonAsync(0, "incident", "clear")).GetProperty("result");
        Assert.True(clear.GetProperty("cleared").GetBoolean());
        var empty = (await cli.JsonAsync(0, "incident", "list")).GetProperty("result");
        Assert.Equal(0, empty.GetProperty("incidents").GetArrayLength());
    }

    [Fact]
    public async Task CorruptHistoryCannotEchoLabelsOrBecomeAWrite()
    {
        using var cli = new CliFixture();
        var filename = cli.Write("task-incidents.json", "[{\"label\":\"" + CliFixture.Secret + "\"}]");
        await cli.JsonAsync(2, "incident", "list");
        await cli.JsonAsync(2, "incident", "clear", "--json");
        await cli.JsonAsync(2, "paths", "--session", "../" + CliFixture.Secret);
        Assert.True(File.Exists(filename));
    }

    [Fact]
    public async Task DryRunWithoutWorkloadCanOptOutOfIncidentCapture()
    {
        using var cli = new CliFixture();
        cli.SeedNode();
        var (exit, output) = await cli.RunAsync(["run", "--profile", "auto", "--no-receipt", "--dry-run",
            "--json", "--", "child.exe"]);
        Assert.Equal(0, exit);
        using var plan = System.Text.Json.JsonDocument.Parse(output);
        Assert.False(plan.RootElement.GetProperty("result").GetProperty("savesIncident").GetBoolean());
        Assert.False(File.Exists(Path.Combine(cli.DirectoryPath, "task-incidents.json")));
    }
}
