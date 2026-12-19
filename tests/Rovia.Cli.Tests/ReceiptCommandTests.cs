using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Tasks;

namespace Rovia.Cli.Tests;

/// <summary>Local history must be usable without any route, endpoint address or child process.</summary>
public sealed class ReceiptCommandTests
{
    [Fact]
    public async Task SimulatesOfflineAndRequiresExplicitClear()
    {
        using CliFixture cli = new();
        WorkloadCliTests.Prepare(cli);
        string dir = cli.DirectoryPath;
        var plan = WorkloadPlan.Load(dir, "code");
        WorkloadGate gate = new(plan, new ServiceTargets
        {
            Targets = { ["model"] = new("https://model.example.org/check"), ["git"] = new("https://git.example.org/") }
        });
        var row = new WorkloadHistory(dir).Record(plan, gate, "unavailable");
        var response = await cli.JsonAsync(0, "receipts");
        Assert.DoesNotContain(row.TargetKey, response.GetRawText());
        Assert.DoesNotContain("model", response.GetRawText());
        var replay = await cli.JsonAsync(0, "receipts", "--replay", row.Id, "--workload", "code");
        Assert.Equal("simulated", replay.GetProperty("state").GetString());
        Assert.False(replay.GetProperty("result").GetProperty("authorizesLaunch").GetBoolean());
        var preview = await cli.JsonAsync(0, "preflight", "--profile", "auto", "--workload", "code", "--dry-run", "--no-receipt");
        Assert.False(preview.GetProperty("result").GetProperty("savesReceipt").GetBoolean());
        await cli.JsonAsync(2, "receipts", "--clear");
        Assert.Single(new WorkloadHistory(dir).Read());
        await cli.JsonAsync(0, "receipts", "--clear", "--confirm");
        Assert.Empty(new WorkloadHistory(dir).Read());
    }
}
