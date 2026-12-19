using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using System.Text;
using Rovia.Runtime.Runtime;

namespace Rovia.Cli.Tests;

/// <summary>Exercises provisional activation over isolated pipes without touching proxy settings.</summary>
public sealed class StartupHandoffTests
{
    private static DateTimeOffset Deadline => DateTimeOffset.UtcNow.AddSeconds(30);

    [Fact]
    public async Task VerifiedHost_DetachesOnlyAfterCommit()
    {
        using Channel channel = await Channel.OpenAsync();
        RuntimeState state = new() { ProcessId = 123, IsRunning = true };
        Task<RuntimeState> parent = StartupHandoff.AuthorizeAsync(channel.ParentReader, channel.ParentWriter, 123,
            () => state, Deadline, channel.Timeout);
        using StartupHandoff host = await channel.BeginAsync();
        await host.RequestActivationAsync();
        Assert.False(parent.IsCompleted);
        await host.CommitAsync();
        Assert.Same(state, await parent);
        channel.CloseLauncher();
        Assert.False(host.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task ParentDisappearsDuringSetup_CancelsBeforeActivation()
    {
        using Channel channel = await Channel.OpenAsync();
        await channel.SendDeadlineAsync();
        using StartupHandoff host = await channel.BeginAsync();
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = host.Token.Register(() => cancelled.TrySetResult());
        channel.CloseLauncher();
        await cancelled.Task.WaitAsync(channel.Timeout);
        Assert.True(host.Token.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(host.RequestActivationAsync);
    }

    [Fact]
    public async Task ParentTimesOutBeforeAuthorization_RevokesPendingActivation()
    {
        using Channel channel = await Channel.OpenAsync();
        await channel.SendDeadlineAsync();
        using StartupHandoff host = await channel.BeginAsync();
        Task activation = host.RequestActivationAsync();
        Assert.Equal("ready", await channel.ParentReader.ReadLineAsync(channel.Timeout));
        channel.CloseLauncher();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activation.WaitAsync(channel.Timeout));
    }

    [Fact]
    public async Task DifferentHostPublished_UnacknowledgedActivationRollsBack()
    {
        using Channel channel = await Channel.OpenAsync();
        Task<RuntimeState> parent = StartupHandoff.AuthorizeAsync(channel.ParentReader, channel.ParentWriter, 123,
            () => new() { IsRunning = true, ProcessId = 456 }, Deadline, channel.Timeout);
        using StartupHandoff host = await channel.BeginAsync();
        await host.RequestActivationAsync();

        bool restored = false;
        async Task ProvisionalActivationAsync()
        {
            try { await host.CommitAsync(); }
            finally { restored = true; }
        }

        Task committed = ProvisionalActivationAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => parent);
        Assert.False(committed.IsCompleted);
        channel.CloseLauncher();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => committed.WaitAsync(channel.Timeout));
        Assert.True(restored);
    }

    [Fact]
    public async Task ExpiredHostCommand_ExitsBeforeOpeningAPlatformSession()
    {
        using CliFixture fixture = new();
        using Process child = fixture.Start(["host-auto"]);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        await child.StandardInput.WriteLineAsync(DateTimeOffset.UtcNow.AddSeconds(-1).UtcTicks.ToString(CultureInfo.InvariantCulture));
        child.StandardInput.Close();
        await child.WaitForExitAsync(deadline.Token);
        Assert.NotEqual(0, child.ExitCode);
        Assert.Empty(await child.StandardOutput.ReadToEndAsync());
        Assert.Empty(Directory.GetFileSystemEntries(fixture.DirectoryPath));
    }

    /// <summary>Models two independent redirected pipes with a deadlock guard.</summary>
    private sealed class Channel : IDisposable
    {
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(15));
        private readonly Channel<string> _toParent = System.Threading.Channels.Channel.CreateUnbounded<string>();
        private readonly Channel<string> _toChild = System.Threading.Channels.Channel.CreateUnbounded<string>();
        public TextReader ParentReader => new Reader(_toParent.Reader);
        public TextWriter ParentWriter => new Writer(_toChild.Writer);
        public CancellationToken Timeout => _stop.Token;
        public static Task<Channel> OpenAsync() => Task.FromResult(new Channel());
        public Task SendDeadlineAsync() => ParentWriter.WriteLineAsync(Deadline.UtcTicks.ToString(CultureInfo.InvariantCulture));
        public Task<StartupHandoff> BeginAsync() => StartupHandoff.BeginAsync(new Reader(_toChild.Reader),
            new Writer(_toParent.Writer)).WaitAsync(Timeout);
        public void CloseLauncher() => _toChild.Writer.TryComplete();
        public void Dispose()
        {
            CloseLauncher();
            _toParent.Writer.TryComplete();
            _stop.Dispose();
        }

        /// <summary>Exposes both synchronous console reads and asynchronous process reads.</summary>
        private sealed class Reader(ChannelReader<string> reader) : TextReader
        {
            public override string? ReadLine() => ReadLineAsync().GetAwaiter().GetResult();
            public override Task<string?> ReadLineAsync() => ReadLineAsync(CancellationToken.None).AsTask();
            public override async ValueTask<string?> ReadLineAsync(CancellationToken token)
            {
                try { return await reader.ReadAsync(token).ConfigureAwait(false); }
                catch (ChannelClosedException) { return null; }
            }
        }

        /// <summary>Writes complete lines to the peer.</summary>
        private sealed class Writer(ChannelWriter<string> writer) : TextWriter
        {
            public override Encoding Encoding => Encoding.UTF8;
            public override Task WriteLineAsync(string? value) => writer.WriteAsync(value ?? "").AsTask();
            public override Task WriteLineAsync(ReadOnlyMemory<char> value, CancellationToken token = default) =>
                writer.WriteAsync(value.ToString(), token).AsTask();
        }
    }
}
