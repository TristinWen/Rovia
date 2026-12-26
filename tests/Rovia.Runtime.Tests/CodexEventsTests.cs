using System.Text;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>The child's output is opaque to the caller-facing relay, including invalid and oversized records.</summary>
public sealed class CodexEventsTests
{
    [Fact]
    public async Task FragmentedJsonlKeepsRawBytesAndExportsOnlyToolAndTurnCodes()
    {
        string lines = """
            {"type":"turn.started","input":"PRIVATE"}
            {"type":"item.started","item":{"type":"command_execution","command":"PRIVATE"}}
            {"type":"item.completed","item":{"type":"command_execution","aggregated_output":"PRIVATE","exit_code":7}}
            {"type":"item.completed","item":{"type":"mcp_tool_call","status":"completed"}}
            {"type":"item.completed","item":{"type":"agent_message","text":"PRIVATE"}}
            {"type":"error","message":"PRIVATE"}
            {"type":"turn.failed","error":{"message":"PRIVATE"}}
            {"type":"PRIVATE"}
            {"type":42}
            BAD JSON
            {"type":"turn.completed"}
            """.Replace("\n", "\r\n");
        byte[] payload = Encoding.UTF8.GetBytes(lines);
        using var input = new Fragmented(payload);
        using var output = new MemoryStream();
        List<string> events = [];
        await CodexEvents.RelayAsync(input, output, events.Add, CancellationToken.None);
        Assert.Equal(payload, output.ToArray());
        Assert.Equal(new[] { "turn-started", "tool-started", "tool-failed", "tool-completed", "client-error",
            "turn-failed", "turn-completed" }, events);
    }

    [Fact]
    public async Task OversizedAndNonUtf8DataDoesNotPoisonLaterRecords()
    {
        byte[] payload = [255, 10, .. Encoding.UTF8.GetBytes(
            "{\"type\":\"turn.started\",\"field\":\"" + new string('x', CodexEvents.LineLimit) +
            "\"}\n{\"type\":\"turn.completed\"}\n")];
        using var input = new MemoryStream(payload);
        using var output = new MemoryStream();
        List<string> events = [];
        await CodexEvents.RelayAsync(input, output, events.Add, CancellationToken.None);
        Assert.Equal(payload, output.ToArray());
        Assert.Equal("turn-completed", Assert.Single(events));
    }

    [Fact]
    public async Task BrokenPipeAndCancellationTerminateTheRelay()
    {
        using var failed = new FailedOutput();
        using var pending = new PendingInput();
        using var data = new MemoryStream(new byte[] { 1, 2 });
        await Assert.ThrowsAsync<IOException>(() => CodexEvents.RelayAsync(data, failed,
            _ => throw new InvalidOperationException(), CancellationToken.None));
        using var lifetime = new CancellationTokenSource();
        var relay = CodexEvents.RelayAsync(pending, Stream.Null, _ => { }, lifetime.Token);
        lifetime.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => relay.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    private sealed class Fragmented(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..3], cancellationToken);
    }

    private sealed class FailedOutput : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException());
    }

    private sealed class PendingInput : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(new TaskCompletionSource<int>().Task);
    }
}
