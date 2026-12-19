namespace Rovia.Cli.Tests;

public sealed class CodexProxyTests
{
    [Fact]
    public async Task PinnedProxyIsReportedWithoutOpeningARouteOrEchoingSettings()
    {
        using CliFixture cli = new();
        cli.SeedNode();
        string text = $"OTHER={CliFixture.Secret}\nexport HTTPS_PROXY=http://{CliFixture.Secret}:1234";
        string path = cli.Write(".env", text);
        var (code, output) = await cli.RunAsync(["run", "--profile", "auto", "--dry-run", "--json", "--", "codex.exe"]);
        Assert.Equal(0, code);
        Assert.Contains("\"codexProxyConflict\":true", output);
        Assert.Contains("\"launchAllowed\":false", output);
        Assert.Contains("\"launchesChild\":false", output);
        using var process = cli.Start(["run", "--profile", "auto", "--", "codex.exe"]);
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(2, process.ExitCode);
        Assert.DoesNotContain(CliFixture.Secret, error);
        Assert.Contains("codex_proxy_mismatch", error);
        Assert.Equal(text, File.ReadAllText(path));
        Assert.False(Directory.Exists(Path.Combine(cli.DirectoryPath, "sessions")));
    }
}
