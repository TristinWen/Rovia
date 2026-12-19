using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

public sealed class CodexProxySettingsTests
{
    [Theory]
    [InlineData("export https_proxy = 'http://127.0.0.1:3456'", 3456, true)]
    [InlineData("ALL_PROXY=http://127.0.0.1:3456", null, false)]
    [InlineData("Http_Proxy=http://127.0.0.1:3456", 3457, false)]
    [InlineData("HTTPS_PROXY=http://127.0.0.1:3456@example.org", 3456, false)]
    [InlineData("HTTPS_PROXY=$OTHER", 3456, false)]
    [InlineData("NO_PROXY=localhost,127.0.0.1,::1", null, true)]
    [InlineData("NO_PROXY=*", 3456, false)]
    [InlineData("NO_PROXY=localhost,example.org", 3456, false)]
    [InlineData("OTHER=HTTP_PROXY=value", 3456, true)]
    [InlineData("# ALL_PROXY=http://other", null, true)]
    public void OnlyMatchingLiteralProxySettingsAreCompatible(string line, int? port, bool expected) =>
        Assert.Equal(expected, CodexProxySettings.Compatible(line, port));
}
