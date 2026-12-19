using System.Globalization;

namespace Rovia.Runtime.Runtime;

/// <summary>Coordinates one launcher and its own child over their private redirected standard streams.</summary>
public sealed class StartupHandoff : IDisposable
{
    public static readonly TimeSpan MaximumDuration = TimeSpan.FromMinutes(2);
    private readonly CancellationTokenSource _stop;
    private readonly TaskCompletionSource _activate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _commit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TextWriter _output;
    private readonly DateTimeOffset _deadline;
    public CancellationToken Token => _stop.Token;

    private StartupHandoff(TextReader input, TextWriter output, DateTimeOffset deadline)
    {
        _deadline = deadline;
        _output = output;
        TimeSpan remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero || remaining > MaximumDuration)
            throw new TimeoutException("The launch deadline is invalid or expired.");
        _stop = new(remaining);
        // Console.In is synchronous even for ReadLineAsync. Keep its blocking read off the setup path.
        _ = Task.Run(() => WatchLauncher(input));
    }

    /// <summary>Reads the launch deadline before recovery, provisioning or platform activation.</summary>
    public static async Task<StartupHandoff> BeginAsync(TextReader input, TextWriter output)
    {
        string? line = await Task.Run(input.ReadLine).WaitAsync(MaximumDuration);
        if (!long.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
            ticks <= 0 || ticks > DateTimeOffset.MaxValue.UtcTicks)
            throw new InvalidOperationException("A background host requires a live Rovia launcher.");
        return new(input, output, new DateTimeOffset(ticks, TimeSpan.Zero));
    }

    private void WatchLauncher(TextReader input)
    {
        try
        {
            if (input.ReadLine() != "activate")
                return;
            _activate.TrySetResult();
            if (input.ReadLine() == "commit")
                _commit.TrySetResult();
        }
        catch (IOException) { /* Loss of the input pipe cancels any uncommitted startup. */ }
        finally
        {
            if (!_commit.Task.IsCompleted)
            {
                try { _stop.Cancel(); }
                catch (ObjectDisposedException) { /* Setup already failed and unwound. */ }
            }
        }
    }

    public void CheckDeadline()
    {
        if (DateTimeOffset.UtcNow >= _deadline)
            throw new TimeoutException("The background host startup deadline expired.");
        Token.ThrowIfCancellationRequested();
    }

    /// <summary>Obtains permission immediately before a system proxy or TUN can be installed.</summary>
    public async Task RequestActivationAsync()
    {
        CheckDeadline();
        await _output.WriteLineAsync("ready");
        await _output.FlushAsync();
        await _activate.Task.WaitAsync(Token);
        CheckDeadline();
    }

    /// <summary>Keep the platform lease provisional until the launcher confirms this host's published state.</summary>
    public async Task CommitAsync()
    {
        CheckDeadline();
        await _output.WriteLineAsync("active");
        await _output.FlushAsync();
        await _commit.Task.WaitAsync(Token);
        CheckDeadline();
        _stop.CancelAfter(Timeout.InfiniteTimeSpan);
    }

    /// <summary>The launcher authorizes activation and only detaches once its child's state is visible.</summary>
    public static async Task<RuntimeState> AuthorizeAsync(TextReader child, TextWriter launcher, int childId,
        Func<RuntimeState?> readState, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        async Task SendAsync(string message)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("The background host startup deadline expired.");
            await launcher.WriteLineAsync(message.AsMemory(), cancellationToken);
            await launcher.FlushAsync(cancellationToken);
        }

        await SendAsync(deadline.UtcTicks.ToString(CultureInfo.InvariantCulture));
        if (await child.ReadLineAsync().WaitAsync(cancellationToken) != "ready")
            throw new EndOfStreamException();
        await SendAsync("activate");
        if (await child.ReadLineAsync().WaitAsync(cancellationToken) != "active")
            throw new EndOfStreamException();
        if (readState() is not { IsRunning: true } state || state.ProcessId != childId)
            throw new InvalidOperationException("The launched host did not publish its own running state.");
        await SendAsync("commit");
        return state;
    }

    public void Dispose() => _stop.Dispose();
}
