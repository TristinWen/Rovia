using System.Net;
using Rovia.Core.Abstractions;
using Rovia.Runtime.Runtime;

namespace Rovia.Desktop.Tests;

/// <summary>Exercises desktop data and control contracts without proxying live traffic.</summary>
public sealed class DesktopServicesTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rovia-desktop-");

    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public void MatchUsesDisplayFieldsAndProtectsResolvedActiveRoutes()
    {
        RouteItem node = new("abc", "Singapore", "node.example", 443, "VLESS");
        Assert.True(node.Matches("pore"));
        Assert.True(node.Matches("EXAMPLE:44"));
        Assert.True(node.Matches("vless"));
        Assert.False(node.Matches("abc"));
        Assert.True(node.IsActive("abc@192.0.2.1"));
        Assert.False(node.IsActive("abc2"));
        Assert.False(node.IsActive(null));
    }

    [Fact]
    public void ProbeRowsKeepLocalDecimalsAndDoNotTreatFailuresAsSuccess()
    {
        CommandResult result = new(0, "id1\thealthy\t12,3 ms\r\nid2\toffline\tunreachable\n", "");
        Assert.Equal("12,3 ms", result.ProbeResults()["id1"]);
        Assert.Equal("unreachable", result.ProbeResults()["id2"]);
        Assert.Throws<InvalidOperationException>(() => (result with { ExitCode = 2 }).ProbeResults());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportsWithoutPassingSecretsToDisplayOrPersistingUnrequestedProviders(bool schedule)
    {
        using HttpClient http = new(new Feed());
        RouteLibrary library = new(_directory.FullName, new TestProtector(), http);
        RouteItem manual = await library.ImportLinkAsync("trojan://sample-password@manual.example:443#Manual");
        Assert.DoesNotContain("sample-password", manual.ToString());
        Uri uri = new("https://feed.example/sub?key=private");
        Assert.Equal((2, 1), await library.ImportSubscriptionAsync(uri, schedule, default));
        Assert.Equal((2, 1), await library.ImportSubscriptionAsync(uri, schedule, default));
        Assert.Equal(3, (await library.LoadAsync()).Length);
        Assert.Equal(schedule, File.Exists(Path.Combine(_directory.FullName, "subscriptions.json")));
        foreach (FileInfo file in _directory.GetFiles())
            Assert.DoesNotContain("key=private", await File.ReadAllTextAsync(file.FullName));
        Assert.True(await library.RemoveAsync(manual.Id));
        Assert.Equal(2, (await library.LoadAsync()).Length);
    }

    [Fact]
    public async Task DoesNotTrustAStateFilePointingAtAnotherSession()
    {
        string pipe = $"rovia-test-{Guid.NewGuid():N}";
        RuntimeState state = new() { IsRunning = true, ProcessId = Environment.ProcessId, StartedAt = DateTimeOffset.UtcNow };
        RuntimeStateStore store = new(Path.Combine(_directory.FullName, "runtime-state.json"));
        store.Write(state);
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(8));
        RuntimeControlServer server = new(pipe, () => state, stop.Cancel);
        Task serve = server.RunAsync(stop.Token);
        try
        {
            DesktopRuntime client = new(_directory.FullName, pipe);
            Assert.True((await client.StatusAsync(stop.Token))?.IsRunning);
            store.Write(state with { StartedAt = state.StartedAt.AddMinutes(-1) });
            await Assert.ThrowsAsync<IOException>(() => client.StatusAsync(stop.Token));
        }
        finally
        {
            stop.Cancel();
            await serve;
        }
    }

    /// <summary>Provides a synthetic two-route feed with a duplicate.</summary>
    private sealed class Feed : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("trojan://sample@a.example:443#A\ntrojan://sample@b.example:443#B\ntrojan://sample@a.example:443#A")
            });
    }

    /// <summary>Reversible fixture only, so storage tests also run on non-Windows systems.</summary>
    private sealed class TestProtector : ICredentialProtector
    {
        public bool IsProtected(string value) => value.StartsWith("test:", StringComparison.Ordinal);
        public string Protect(string value) => "test:" + new string(value.Reverse().ToArray());
        public string Unprotect(string value) => IsProtected(value) ? new string(value[5..].Reverse().ToArray()) : value;
    }
}
