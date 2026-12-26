using Rovia.Backends;

namespace Rovia.Backends.Tests;

/// <summary>Validates severity detection for cores that emit informational logs on stderr.</summary>
public sealed class BackendLogLevelTests
{
    [Fact]
    public void ColoredSingBoxErrorKeepsTheDiagnosticAndConnectionId()
    {
        var result = BackendLogLevel.Normalize("WARN",
            "+0800 2026-12-26 19:06:50 \x1b[31mERROR\x1b[0m [\x1b[38;5;76m1234\x1b[0m 0ms] router: bad header bits");
        Assert.Equal("ERROR", result.Level);
        Assert.Equal("+0800 2026-12-26 19:06:50 ERROR [1234 0ms] router: bad header bits", result.Text);
    }

    [Theory]
    [InlineData("\u009b31mERROR\u009b0m 中文 [::1]:443", "ERROR 中文 [::1]:443")]
    [InlineData("\x1b[0m", "")]
    [InlineData("plain [31m [::1]:443", "plain [31m [::1]:443")]
    public void TerminalCleanupPreservesOrdinaryBrackets(string raw, string expected) =>
        Assert.Equal(expected, BackendLogLevel.Normalize("WARN", raw).Text);

    [Theory]
    [InlineData("WARN", "+0800 2026-08-27 INFO inbound connection", "INFO")]
    [InlineData("INFO", "2026/08/27 [Warning] connection closed", "WARN")]
    [InlineData("INFO", "plain message", "INFO")]
    public void Classify_UsesMessageSeverityWhenPresent(string fallback, string message, string expected) =>
        Assert.Equal(expected, BackendLogLevel.Classify(fallback, message));
}
