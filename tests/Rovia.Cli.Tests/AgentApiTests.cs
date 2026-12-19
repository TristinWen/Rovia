using System.Text.Json;

namespace Rovia.Cli.Tests;

/// <summary>Validates the JSON wire contract with no network requests or platform changes.</summary>
public sealed class AgentApiTests
{
    [Theory]
    [InlineData("status", "stopped")]
    [InlineData("history", "ok")]
    [InlineData("list", "ok")]
    [InlineData("rank", "ok")]
    [InlineData("probe", "ok")]
    public async Task EmptyData_UsesStableSchema(string operation, string state)
    {
        using CliFixture fixture = new();
        JsonElement response = await fixture.JsonAsync(0, operation);
        Assert.Equal(operation, response.GetProperty("operation").GetString());
        Assert.Equal(state, response.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Capabilities_AdvertiseOperationsWithoutOpeningTheDataStores()
    {
        using CliFixture fixture = new();
        fixture.Write("nodes.json", CliFixture.Secret);
        fixture.Write("subscriptions.json", CliFixture.Secret);
        Guid correlation = Guid.NewGuid();
        JsonElement response = await fixture.JsonAsync(0, "capabilities", "--operation-id", correlation.ToString("D"));
        Assert.Equal(correlation.ToString("N"), response.GetProperty("operationId").GetString());
        JsonElement capabilities = response.GetProperty("result");
        Assert.Contains("status", capabilities.GetProperty("operations").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("connect", capabilities.GetProperty("dryRun").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain(capabilities.GetProperty("modes").EnumerateArray(), mode =>
            mode.GetProperty("backend").GetString() == "xray" && mode.GetProperty("customRouting").GetBoolean());
        await fixture.JsonAsync(0, "status");
        JsonElement invalid = await fixture.JsonAsync(2, "list");
        Assert.Equal("invalid_configuration", invalid.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ListAndPreviews_RoundTripOpaqueHandlesWithoutMigrationOrLaunch()
    {
        using CliFixture fixture = new();
        string path = fixture.SeedNode();
        string before = File.ReadAllText(path);
        JsonElement list = await fixture.JsonAsync(0, "list");
        string handle = list.GetProperty("result").GetProperty("nodes")[0].GetProperty("nodeId").GetString()!;
        Assert.Matches("^route_[a-f0-9]{24}$", handle);
        JsonElement preview = await fixture.JsonAsync(0, "connect", handle, "--dry-run");
        Assert.Equal("planned", preview.GetProperty("state").GetString());
        Assert.Equal(handle, preview.GetProperty("result").GetProperty("nodeId").GetString());
        Assert.False(preview.GetProperty("result").GetProperty("egressChecked").GetBoolean());
        await fixture.JsonAsync(0, "connect-auto", "--dry-run");
        await fixture.JsonAsync(0, "disconnect", "--wait", "--dry-run");
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(fixture.DirectoryPath));
    }

    [Fact]
    public async Task History_RedactsFreeTextAndResolvedAddressesAndUsesNumericMetrics()
    {
        using CliFixture fixture = new();
        string address = CliFixture.RawId + "@203.0.113.5";
        fixture.Write("route-history.json", JsonSerializer.Serialize(new[]
        {
            new { At = DateTimeOffset.UtcNow, PreviousNodeId = CliFixture.Secret, CurrentNodeId = address, Reason = CliFixture.Secret }
        }));
        fixture.Write("health-history.json", JsonSerializer.Serialize(new[]
        {
            new { NodeId = CliFixture.RawId, LastCheckedAt = DateTimeOffset.UtcNow, LatencyMs = 17.25, SuccessRate = 0.5 }
        }));

        JsonElement response = await fixture.JsonAsync(0, "history");
        Assert.DoesNotContain("203.0.113.5", response.GetRawText());
        JsonElement history = response.GetProperty("result");
        JsonElement sample = history.GetProperty("health")[0];
        Assert.Equal(17.25, sample.GetProperty("latencyMs").GetDouble());
        Assert.Equal(sample.GetProperty("nodeId").GetString(), history.GetProperty("routes")[0].GetProperty("currentNodeId").GetString());
    }

    [Theory]
    [InlineData("speed-test", "not_connected")]
    [InlineData("diagnose", "not_connected")]
    [InlineData("connect-auto --dry-run", "no_nodes")]
    [InlineData("connect --dry-run", "invalid_arguments")]
    [InlineData("status --wait", "invalid_arguments")]
    [InlineData("history --json", "invalid_arguments")]
    [InlineData("status --operation-id " + CliFixture.Secret, "invalid_arguments")]
    [InlineData(CliFixture.Secret, "unsupported_operation")]
    public async Task Errors_AreSafeAndMachineReadable(string command, string expected)
    {
        using CliFixture fixture = new();
        JsonElement response = await fixture.JsonAsync(2, command.Split(' '));
        JsonElement error = response.GetProperty("error");
        Assert.Equal(expected, error.GetProperty("code").GetString());
        Assert.False(error.GetProperty("retryable").GetBoolean());
    }

    [Fact]
    public async Task DisconnectWait_IsIdempotentWhenStopped()
    {
        using CliFixture fixture = new();
        JsonElement response = await fixture.JsonAsync(0, "disconnect", "--wait");
        Assert.Equal("stopped", response.GetProperty("state").GetString());
    }
}
