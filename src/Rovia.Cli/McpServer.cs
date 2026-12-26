using System.Text;
using System.Text.Json;

internal static partial class RoviaCli
{
    /// <summary>Maps an exact protocol tool name to a fixed, passive query.</summary>
    private sealed record McpTool(string Name, string Operation, string Description);

    private static readonly McpTool[] McpTools =
    [
        new("rovia_status", "status", "Read the global host status and the latest measurements without starting a test."),
        new("rovia_list", "list", "List opaque route handles, protocols and backend families."),
        new("rovia_history", "history", "Read up to twenty recent route changes and twenty saved health samples."),
        new("rovia_capabilities", "capabilities", "Describe CLI capabilities and the smaller read-only MCP tool set."),
        new("rovia_paths", "paths", "Read live TCP observations for local task sessions. Matching a listener is partial evidence."),
        new("rovia_incident", "incident", "Read the most recent recorded task timeline. No command or destination is included.")
    ];

    private static async Task<int> RunMcpAsync(string[] args)
    {
        if (args.Length > 2 || args.Length == 2 && args[1] != "--stdio")
        {
            Console.Error.WriteLine("Use rovia mcp [--stdio].");
            return 2;
        }

        McpConnection connection = new();
        using StreamReader input = new(Console.OpenStandardInput(), new UTF8Encoding(false));
        await using StreamWriter output = new(Console.OpenStandardOutput(), new UTF8Encoding(false))
        {
            AutoFlush = true,
            NewLine = "\n"
        };
        try
        {
            await foreach (string? line in ReadMcpLinesAsync(input))
            {
                string? reply = await connection.HandleAsync(line);
                if (reply is not null)
                    await output.WriteLineAsync(reply);
            }
        }
        catch (IOException) { /* The local client closed the pipe. */ }
        return 0;
    }

    // Drain oversized frames so the next request on the same connection is still usable.
    private static async IAsyncEnumerable<string?> ReadMcpLinesAsync(StreamReader input)
    {
        const int limit = 64 * 1024;
        StringBuilder line = new();
        char[] buffer = new char[4096];
        bool overflow = false;
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory())) > 0)
        {
            for (int index = 0; index < read; index++)
            {
                char value = buffer[index];
                if (value == '\n')
                {
                    yield return overflow ? null : line.ToString();
                    line.Clear();
                    overflow = false;
                }
                else if (line.Length < limit)
                    line.Append(value);
                else
                    overflow = true;
            }
        }
        if (line.Length > 0)
            yield return overflow ? null : line.ToString();
    }

    /// <summary>Tracks one local MCP handshake and dispatches read-only JSON-RPC requests.</summary>
    private sealed class McpConnection
    {
        private string? _version;
        private bool _ready;

        public async Task<string?> HandleAsync(string? line)
        {
            if (line is null)
                return Error(null, -32600, "Request exceeds the frame limit.");
            try
            {
                using JsonDocument request = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 24 });
                JsonElement root = request.RootElement;
                if (root.ValueKind != JsonValueKind.Object || Text(root, "jsonrpc") != "2.0" || Text(root, "method") is not { } method)
                    return Error(null, -32600, "Invalid request.");

                if (!root.TryGetProperty("id", out JsonElement id))
                {
                    if (method == "notifications/initialized" && _version is not null)
                        _ready = true;
                    return null;
                }
                if (id.ValueKind != JsonValueKind.String && (id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out _)))
                    return Error(null, -32600, "Invalid request ID.");

                if (root.TryGetProperty("params", out JsonElement parameters) && parameters.ValueKind != JsonValueKind.Object)
                    return Error(id, -32602, "Invalid parameters.");
                if (method == "ping")
                    return Result(id, new { });
                if (method == "initialize")
                {
                    if (_version is not null)
                        return Error(id, -32600, "Already initialized.");
                    if (Text(parameters, "protocolVersion") is not { } requested)
                        return Error(id, -32602, "Missing protocol version.");
                    _version = requested switch
                    {
                        "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25" => requested,
                        _ => "2025-06-18"
                    };
                    return Result(id, new
                    {
                        protocolVersion = _version,
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "rovia", version = typeof(RoviaCli).Assembly.GetName().Version?.ToString() ?? "1" }
                    });
                }
                if (!_ready)
                    return Error(id, -32002, "Initialization is incomplete.");
                if (method == "tools/list")
                    return Result(id, new
                    {
                        tools = McpTools.Select(tool => new
                        {
                            tool.Name,
                            tool.Description,
                            inputSchema = new { type = "object", properties = new { }, additionalProperties = false },
                            annotations = new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false }
                        })
                    });
                if (method != "tools/call")
                    return Error(id, -32601, "Method not found.");

                string? name = Text(parameters, "name");
                McpTool? tool = McpTools.FirstOrDefault(candidate => candidate.Name == name);
                if (tool is null || parameters.TryGetProperty("arguments", out JsonElement arguments) &&
                    (arguments.ValueKind != JsonValueKind.Object || arguments.EnumerateObject().Any()))
                    return Error(id, -32602, "Unknown tool or unexpected arguments.");

                AgentReply reply = await ExecuteAgentAsync(tool.Operation);
                var content = new[] { new { type = "text", text = JsonSerializer.Serialize(reply, AgentJson) } };
                bool isError = reply.Error is not null;
                return _version is "2024-11-05" or "2025-03-26"
                    ? Result(id, new { content, isError })
                    : Result(id, new { content, structuredContent = reply, isError });
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
            {
                // Invalid UTF-16 escapes can fail only when a lazily parsed string is read.
                return Error(null, -32700, "Parse error.");
            }
        }

        private static string? Text(JsonElement source, string key) =>
            source.ValueKind == JsonValueKind.Object && source.TryGetProperty(key, out JsonElement value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static string Result(JsonElement id, object result) =>
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, AgentJson);

        private static string Error(JsonElement? id, int code, string message) =>
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, AgentJson);
    }
}
