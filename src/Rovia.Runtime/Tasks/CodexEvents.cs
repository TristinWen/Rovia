using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Rovia.Runtime.Tasks;

/// <summary>Forward unmodified child bytes to the caller and publish only a fixed vocabulary of JSONL events.</summary>
internal static class CodexEvents
{
    internal const int LineLimit = 64 * 1024;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetStdHandle(int handle);

    internal static Task Start(Stream input, Action<string> publish, CancellationToken token) => Task.Run(async () =>
    {
        try
        {
            // Console's Windows stream suppresses broken-pipe errors. Borrow the handle without owning it.
            using var output = OperatingSystem.IsWindows() && Console.IsOutputRedirected
                ? new FileStream(new SafeFileHandle(GetStdHandle(-11), ownsHandle: false), FileAccess.Write, 1)
                : Console.OpenStandardOutput();
            await RelayAsync(input, output, publish, token);
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception) { throw new TaskRouteException("output_failed"); }
    }, token);

    internal static async Task SettleAsync(Task output)
    {
        // Blocking OS writes cannot always be interrupted by cooperative cancellation.
        try { await output.WaitAsync(TimeSpan.FromMilliseconds(500)); }
        catch (TimeoutException)
        {
            _ = output.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (Exception) { /* Preserve the original cancellation or failure. */ }
    }

    internal static async Task RelayAsync(Stream input, Stream output, Action<string> publish, CancellationToken token)
    {
        var buffer = new byte[8192];
        var line = new byte[LineLimit];
        int length = 0;
        bool overflow = false;
        void FinishLine()
        {
            if (length > 0 && !overflow && Classify(line.AsMemory(0, length)) is { } code) publish(code);
            overflow = false;
            length = 0;
        }
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = await input.ReadAsync(buffer.AsMemory(), token).AsTask().WaitAsync(token);
            if (count == 0) break;
            await output.WriteAsync(buffer.AsMemory(0, count), token).AsTask().WaitAsync(token);
            await output.FlushAsync(token).WaitAsync(token);
            for (int i = 0; i < count; i++)
            {
                if (buffer[i] == 10) FinishLine();
                else if (length < LineLimit) line[length++] = buffer[i];
                else overflow = true;
            }
        }
        FinishLine();
    }

    private static string? Classify(ReadOnlyMemory<byte> line)
    {
        try
        {
            using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            return Text(root, "type") switch
            {
                "turn.started" => "turn-started",
                "turn.completed" => "turn-completed",
                "turn.failed" => "turn-failed",
                "error" => "client-error",
                "item.started" => ToolEvent(root, "tool-started"),
                "item.completed" => ToolEvent(root, "tool-completed"),
                "item.failed" => ToolEvent(root, "tool-failed"),
                _ => null
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private static string? Text(JsonElement data, string field) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? ToolEvent(JsonElement root, string code)
    {
        if (!root.TryGetProperty("item", out var item) || Text(item, "type") is not
            ("command_execution" or "mcp_tool_call" or "web_search" or "file_change" or "collab_tool_call"))
            return null;
        if (Text(item, "status") == "failed" || item.TryGetProperty("exit_code", out var exit) &&
            exit.ValueKind == JsonValueKind.Number && exit.TryGetInt32(out int status) && status != 0)
            return "tool-failed";
        return code;
    }
}
