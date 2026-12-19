using Rovia.Platform.Windows.Proxy;

namespace Rovia.Platform.Windows.Tests;

public sealed class SystemProxySnapshotTests
{
    [Theory]
    [InlineData("127.0.0.1:8888", 8888)]
    [InlineData("localhost:5555", null)]
    [InlineData("127.0.0.1:0", null)]
    [InlineData("127.0.0.1:65536", null)]
    [InlineData("127.0.0.1:8080@remote.example", null)]
    [InlineData("http=127.0.0.1:1;https=127.0.0.1:2", null)]
    [InlineData("127.0.0.1:80/path", null)]
    [InlineData("127.0.0.1:0080", null)]
    [InlineData("192.0.2.1:8888", null)]
    public void OnlyExplicitSingleLoopbackEndpointsAreShareable(string server, int? expected)
    {
        var settings = new SystemProxySnapshot(true, server, null, null);
        Assert.Equal(expected, settings.GetLoopbackPort());
        Assert.Null((settings with { Enabled = false }).GetLoopbackPort());
        Assert.Null((settings with { AutoConfigUrl = "https://example.invalid/pac" }).GetLoopbackPort());
    }
}
