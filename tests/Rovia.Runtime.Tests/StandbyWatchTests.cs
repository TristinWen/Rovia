using System.Net;
using System.Net.Sockets;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

public class StandbyWatchTests
{
    private sealed class SelectiveHandler(Action<Uri> record) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var target = request.RequestUri!;
            if (request.Method == HttpMethod.Head) record(target);
            if (target.Host != "cp.cloudflare.com") throw new HttpRequestException();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }

    [Fact]
    public async Task SubsequentHeartbeatUsesRespondingEndpointInThisSessionOnly()
    {
        List<Uri> heads = [];
        StandbyHeartbeat Create() => new(new Uri("http://127.0.0.1:2080"), () => new SelectiveHandler(heads.Add));
        using var pulse = Create();
        Assert.False(await pulse.ReachableAsync(false, default));
        Assert.True(await pulse.ReachableAsync(true, default));
        Assert.True(await pulse.ReachableAsync(false, default));
        using var other = Create();
        Assert.False(await other.ReachableAsync(false, default));
        Assert.Equal(new[] { "www.google.com", "cp.cloudflare.com", "www.google.com" }, heads.Select(x => x.Host));
    }

    [Fact]
    public async Task ARejectedLoopbackOwnerReceivesNoRequestBytes()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        int observed = 0;
        using var pulse = new StandbyHeartbeat(new Uri($"http://127.0.0.1:{port}"),
            source => { observed = source; return false; });
        var reading = pulse.ReachableAsync(false, deadline.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        Assert.False(await reading);
        Assert.Equal(((IPEndPoint)peer.Client.RemoteEndPoint!).Port, observed);
        Assert.Equal(0, await peer.GetStream().ReadAsync(new byte[1], deadline.Token));
    }

    [Fact]
    public async Task OneSlowTargetCannotCausePromotionOrLeaveVerificationRunning()
    {
        long now = 0;
        bool stopped = false;
        int attempts = 0;
        async Task<bool> Backup(CancellationToken token)
        {
            attempts++;
            try { await Task.Delay(Timeout.Infinite, token); return true; }
            finally { stopped = true; }
        }
        await using var watch = new StandbyWatch((confirm, _) => Task.FromResult(confirm), Backup, () => now);
        now = 1_999;
        Assert.False(await watch.PollAsync());
        Assert.Equal(0, attempts);
        now++;
        Assert.False(await watch.PollAsync());
        await watch.DisposeAsync();
        Assert.Equal(1, attempts);
        Assert.True(stopped);
    }

    [Fact]
    public async Task StandbyAcceptanceOverlapsConfirmationAndExpiresIfPollingStalls()
    {
        long now = 0;
        TaskCompletionSource<bool> confirm = new(), verify = new();
        int backupCalls = 0;
        await using var watch = new StandbyWatch((again, _) => again ? confirm.Task : Task.FromResult(false),
            _ => { backupCalls++; return verify.Task; }, () => now);
        now = 2_000;
        Assert.False(await watch.PollAsync());
        Assert.Equal(1, backupCalls);
        verify.SetResult(true);
        Assert.False(await watch.PollAsync());
        confirm.SetResult(false);
        now += 2_000;
        Assert.False(await watch.PollAsync());
        Assert.Equal(1, backupCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedVerificationRechecksForPrimaryRecovery(bool recovered)
    {
        long now = 0;
        int confirmations = 0;
        TaskCompletionSource<bool> backup = new();
        await using var watch = new StandbyWatch((again, _) =>
            Task.FromResult(again && ++confirmations == 2 && recovered), _ => backup.Task, () => now);
        now = 2_000;
        Assert.False(await watch.PollAsync());
        now += 3_000;
        backup.SetResult(true);
        bool switched = false;
        for (int i = 0; i < 50 && !switched; i++)
        {
            switched = await watch.PollAsync();
            if (confirmations == 2 && recovered) break;
            await Task.Delay(10);
        }
        Assert.Equal(2, confirmations);
        Assert.Equal(!recovered, switched);
    }

    [Fact]
    public async Task DeniedStandbyAndLongSleepNeverAuthorizeACutover()
    {
        long now = 0;
        int count = 0;
        await using var watch = new StandbyWatch((_, _) => Task.FromResult(false),
            _ => { if (++count == 2) now += 60_000; return Task.FromResult(count == 2); }, () => now);
        now = 2_000;
        Assert.False(await watch.PollAsync());
        now += 2_000;
        Assert.False(await watch.PollAsync());
        Assert.Equal(2, count);
    }
}
