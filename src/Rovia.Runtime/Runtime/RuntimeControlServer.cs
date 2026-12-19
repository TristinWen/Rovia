using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Rovia.Runtime.Diagnostics;

namespace Rovia.Runtime.Runtime;

/// <summary>Accepts status and disconnect requests for a long-running Rovia host.</summary>
public sealed class RuntimeControlServer(
    string pipeName,
    Func<RuntimeState> stateProvider,
    Action stopRequested,
    Func<CancellationToken, Task>? speedTestRequested = null,
    Func<long, IReadOnlyList<RuntimeLiveLogEntry>>? liveLogProvider = null)
{
    // Reserve capacity for status, logs and disconnect while a measurement occupies one pipe.
    private const int ListenerCount = 4;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(3);
    private int _measuring;

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int stopping = 0;
        void RequestStop()
        {
            if (Interlocked.Exchange(ref stopping, 1) != 0)
                return;
            lifetime.Cancel();
            stopRequested();
        }

        Task[] listeners = Enumerable.Range(0, ListenerCount)
            .Select(_ => ListenAsync(RequestStop, lifetime.Token)).ToArray();
        // If a listener exits unexpectedly, drain the others before surfacing its failure.
        await Task.WhenAny(listeners);
        lifetime.Cancel();
        await Task.WhenAll(listeners);
    }

    private async Task ListenAsync(Action requestStop, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await using NamedPipeServerStream pipe = new(pipeName, PipeDirection.InOut, ListenerCount,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(cancellationToken);
                using CancellationTokenSource io = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                io.CancelAfter(IoTimeout);
                using StreamReader reader = new(pipe, leaveOpen: true);
                string? line = await reader.ReadLineAsync(io.Token);
                if (line is null)
                    continue;
                io.CancelAfter(Timeout.InfiniteTimeSpan);

                string command = line.Trim().ToLowerInvariant();
                string response = await RespondAsync(command, cancellationToken);
                io.CancelAfter(IoTimeout);
                try { await pipe.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), io.Token); }
                finally
                {
                    // Honor a received disconnect even if the client closes before the acknowledgement.
                    if (command == "disconnect")
                        requestStop();
                }
            }
            catch (IOException) { /* A closed client must not stop the other listeners. */ }
            catch (OperationCanceledException) { /* Client I/O deadline or host shutdown. */ }
        }
    }

    private async Task<string> RespondAsync(string command, CancellationToken cancellationToken)
    {
        if (command.StartsWith("live-logs ", StringComparison.Ordinal) && liveLogProvider is not null)
        {
            long.TryParse(command[10..], out long sequence);
            return JsonSerializer.Serialize(liveLogProvider(sequence));
        }

        RuntimeState state = command switch
        {
            "speed-test" when speedTestRequested is not null => await MeasureAsync(cancellationToken),
            "status" or "disconnect" or "speed-test" => stateProvider(),
            _ => stateProvider() with { LastMessage = "Unknown runtime command." }
        };
        return JsonSerializer.Serialize(state);
    }

    private async Task<RuntimeState> MeasureAsync(CancellationToken cancellationToken)
    {
        RuntimeState Unavailable(string message) => stateProvider() with
        {
            LastMessage = message, ProxyLatencyMs = null, DownloadMbps = null, PerformanceAt = null
        };

        if (Interlocked.Exchange(ref _measuring, 1) != 0)
            return Unavailable("A speed test is already in progress.");
        try
        {
            await speedTestRequested!(cancellationToken);
            return stateProvider();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unavailable("Speed test timed out.");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException or UnauthorizedAccessException)
        {
            return Unavailable("Speed test failed.");
        }
        finally { Volatile.Write(ref _measuring, 0); }
    }
}
