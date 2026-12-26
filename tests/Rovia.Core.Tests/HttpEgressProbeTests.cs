using System.Net;
using Rovia.Core.Health;
using Rovia.Core.Models;

namespace Rovia.Core.Tests;

/// <summary>Validates end-to-end probe result classification.</summary>
public sealed class HttpEgressProbeTests
{
    [Fact]
    public async Task ProbeAsync_AcceptsSuccessfulTargetResponse()
    {
        HttpEgressProbe probe = new(TimeSpan.FromSeconds(1), _ => new StubHandler(new HttpResponseMessage(HttpStatusCode.NoContent)));

        EgressProbeResult result = await probe.ProbeAsync(new("http://127.0.0.1:2080"), new("https://example.com/generate_204"));

        Assert.True(result.Success);
        Assert.Equal(204, result.StatusCode);
        Assert.Equal(EgressFailureKind.None, result.FailureKind);
    }

    [Fact]
    public async Task ProbeAsync_ClassifiesAuthenticationResponse()
    {
        HttpEgressProbe probe = new(TimeSpan.FromSeconds(1), _ => new StubHandler(new HttpResponseMessage(HttpStatusCode.ProxyAuthenticationRequired)));

        EgressProbeResult result = await probe.ProbeAsync(new("http://127.0.0.1:2080"), new("https://example.com"));

        Assert.False(result.Success);
        Assert.Equal(EgressFailureKind.Authentication, result.FailureKind);
    }

    [Fact]
    public async Task ProbeAsync_DoesNotAcceptSuccessAfterCallerCancellation()
    {
        using var stop = new CancellationTokenSource();
        HttpEgressProbe probe = new(TimeSpan.FromSeconds(1), _ =>
            new StubHandler(new(HttpStatusCode.NoContent), stop.Cancel));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            probe.ProbeAsync(new("http://127.0.0.1:2080"), new("https://example.com"), stop.Token));
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, EgressFailureKind.Timeout)]
    [InlineData(HttpStatusCode.ProxyAuthenticationRequired, EgressFailureKind.Authentication)]
    [InlineData(HttpStatusCode.BadGateway, EgressFailureKind.Http)]
    public async Task ProbeAsync_RejectsExpiredSuccessButPreservesHttpFailures(HttpStatusCode status, EgressFailureKind kind)
    {
        HttpEgressProbe probe = new(TimeSpan.FromMilliseconds(5), _ =>
            new StubHandler(new(status), () => Thread.Sleep(25)));
        var result = await probe.ProbeAsync(new("http://127.0.0.1:2080"), new("https://example.com"));

        Assert.False(result.Success);
        Assert.Equal(kind, result.FailureKind);
        Assert.Equal(kind == EgressFailureKind.Timeout ? null : (int?)status, result.StatusCode);
    }

    [Fact]
    public async Task ProbeAsync_PreservesHttpFailureWhenCallerCancelsAtResponse()
    {
        using var stop = new CancellationTokenSource();
        HttpEgressProbe probe = new(TimeSpan.FromSeconds(1), _ =>
            new StubHandler(new(HttpStatusCode.ProxyAuthenticationRequired), stop.Cancel));
        var result = await probe.ProbeAsync(new("http://127.0.0.1:2080"), new("https://example.com"), stop.Token);
        Assert.False(result.Success);
        Assert.Equal(EgressFailureKind.Authentication, result.FailureKind);
    }

    [Fact]
    public async Task ProbeAsync_InfiniteTimeoutDoesNotRejectTimelySuccess()
    {
        HttpEgressProbe probe = new(Timeout.InfiniteTimeSpan, _ => new StubHandler(new(HttpStatusCode.NoContent)));
        var result = await probe.ProbeAsync(new("http://127.0.0.1:2080"), new("https://example.com"));
        Assert.True(result.Success);
    }

    private sealed class StubHandler(HttpResponseMessage response, Action? beforeResponse = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Deliberately ignore cancellation, as when a response is queued before the timeout callback.
            beforeResponse?.Invoke();
            return Task.FromResult(response);
        }
    }
}
