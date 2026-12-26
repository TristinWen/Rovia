using System.Diagnostics;
using System.Text.Json;

namespace Rovia.Cli.Tests;

/// <summary>Exercises the real stdio transport with local fixtures and no service listeners.</summary>
public sealed class McpServerTests
{
    private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"fixture","version":"1"}}}""";
    private const string Ready = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";

    [Fact]
    public async Task Handshake_RespondsBeforeInputClosesAndLeavesNotificationsSilent()
    {
        using CliFixture fixture = new();
        using Process server = fixture.Start(["mcp", "--stdio"]);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        try
        {
            server.StandardInput.AutoFlush = true;
            await server.StandardInput.WriteLineAsync(Initialize);
            string? reply = await server.StandardOutput.ReadLineAsync(deadline.Token);
            using JsonDocument response = JsonDocument.Parse(Assert.IsType<string>(reply));
            JsonElement result = response.RootElement.GetProperty("result");
            Assert.Equal("2025-06-18", result.GetProperty("protocolVersion").GetString());
            Assert.False(result.GetProperty("capabilities").GetProperty("tools").GetProperty("listChanged").GetBoolean());
            await server.StandardInput.WriteLineAsync(Ready);
            await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":"ping-id","method":"ping"}""");
            string? pong = await server.StandardOutput.ReadLineAsync(deadline.Token);
            using JsonDocument message = JsonDocument.Parse(Assert.IsType<string>(pong));
            Assert.Equal("ping-id", message.RootElement.GetProperty("id").GetString());
            server.StandardInput.Close();
            await server.WaitForExitAsync(deadline.Token);
            Assert.Equal(0, server.ExitCode);
            Assert.Empty(await server.StandardError.ReadToEndAsync());
        }
        finally
        {
            if (!server.HasExited)
                server.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task DiscoveryAndCalls_ExposeOnlyPassiveQueriesWithOpaqueHandles()
    {
        using CliFixture fixture = new();
        string path = fixture.SeedNode();
        string before = File.ReadAllText(path);
        string[] names = ["rovia_status", "rovia_list", "rovia_history", "rovia_capabilities", "rovia_paths", "rovia_incident"];
        string[] calls = names.Select((name, index) => JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = index + 3, method = "tools/call", @params = new { name, arguments = new { } }
        })).ToArray();
        JsonElement[] replies = await ExchangeAsync(fixture, Initialize, Ready,
            """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""", calls[0], calls[1], calls[2], calls[3], calls[4], calls[5]);
        Assert.Equal(8, replies.Length);
        JsonElement tools = replies[1].GetProperty("result").GetProperty("tools");
        Assert.Equal(names, tools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()));
        foreach (JsonElement tool in tools.EnumerateArray())
        {
            Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            Assert.False(tool.GetProperty("inputSchema").GetProperty("additionalProperties").GetBoolean());
        }
        foreach (JsonElement reply in replies.Skip(2))
        {
            JsonElement result = reply.GetProperty("result");
            Assert.False(result.GetProperty("isError").GetBoolean());
            JsonElement structured = result.GetProperty("structuredContent");
            Assert.Equal(1, structured.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(structured.GetRawText(), result.GetProperty("content")[0].GetProperty("text").GetString());
        }
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(fixture.DirectoryPath));
    }

    [Fact]
    public async Task InvalidRequests_CannotExecuteCommandsAndDoNotEndTheSession()
    {
        using CliFixture fixture = new();
        JsonElement[] replies = await ExchangeAsync(fixture,
            """{"jsonrpc":"2.0","id":0,"method":"tools/list"}""", Initialize, Ready,
            "not-json", new string('x', 70_000),
            """{"jsonrpc":"2.0","id":1,"method":"\uD800"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"rovia_connect"}}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"rovia_status","arguments":{"command":"CANARY_PRIVATE_METADATA"}}}""",
            """{"jsonrpc":"2.0","id":4,"method":"execute"}""",
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"rovia_status"}}""");
        Assert.Equal(9, replies.Length);
        int[] errors = replies.Where(r => r.TryGetProperty("error", out _))
            .Select(r => r.GetProperty("error").GetProperty("code").GetInt32()).ToArray();
        Assert.Equal([-32002, -32700, -32600, -32700, -32602, -32602, -32601], errors);
        Assert.Equal("stopped", replies[^1].GetProperty("result").GetProperty("structuredContent").GetProperty("state").GetString());
        Assert.Empty(Directory.GetFileSystemEntries(fixture.DirectoryPath));
    }

    [Fact]
    public async Task LegacyProtocol_ReturnsSanitizedToolErrorsAsText()
    {
        using CliFixture fixture = new();
        fixture.Write("nodes.json", CliFixture.Secret);
        JsonElement[] replies = await ExchangeAsync(fixture, Initialize.Replace("2025-06-18", "2024-11-05"), Ready,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"rovia_list"}}""");
        JsonElement result = replies[1].GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.False(result.TryGetProperty("structuredContent", out _));
        Assert.Contains("invalid_configuration", result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    private static async Task<JsonElement[]> ExchangeAsync(CliFixture fixture, params string[] requests)
    {
        var (code, output) = await fixture.RunAsync(["mcp"], string.Join('\n', requests) + "\n");
        Assert.Equal(0, code);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
    }
}
