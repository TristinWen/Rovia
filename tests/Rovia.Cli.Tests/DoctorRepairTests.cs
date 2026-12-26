namespace Rovia.Cli.Tests;

/// <summary>Repair tests use a disposable CODEX_HOME with no credentials or real application settings.</summary>
public sealed class DoctorRepairTests
{
    [Fact]
    public async Task ExplicitRepairProtectsRollbackDataAndGuardsAgainstNewEdits()
    {
        if (!OperatingSystem.IsWindows()) return;
        using CliFixture cli = new();
        const string contents = "export http_proxy='http://127.0.0.1:7401'\r\nHTTPS_PROXY=http://127.0.0.1:7401/\r\n";
        string file = cli.Write(".env", contents);
        var preview = await cli.JsonAsync(0, "doctor", "--fix", "--dry-run");
        Assert.Equal("planned", preview.GetProperty("state").GetString());
        Assert.Equal(2, preview.GetProperty("result").GetProperty("count").GetInt32());
        Assert.Equal(contents, File.ReadAllText(file));
        Assert.Single(Directory.GetFiles(cli.DirectoryPath));
        await cli.JsonAsync(2, "doctor", "--fix");
        await cli.JsonAsync(2, "doctor", "--fix", "--apply", "--dry-run");
        await cli.JsonAsync(0, "doctor", "--fix", "--apply");
        string backup = Path.Combine(cli.DirectoryPath, "doctor-codex.dpapi");
        Assert.StartsWith("dpapi:v1:", File.ReadAllText(backup));
        Assert.DoesNotContain("http://127.0.0.1:7401", File.ReadAllText(backup));
        Assert.Empty(File.ReadAllBytes(file));
        await cli.JsonAsync(2, "doctor", "--fix", "--apply");
        File.WriteAllText(file, CliFixture.Secret);
        await cli.JsonAsync(2, "doctor", "--restore", "--apply");
        Assert.Equal(CliFixture.Secret, File.ReadAllText(file));
        File.WriteAllText(file, "");
        await cli.JsonAsync(0, "doctor", "--restore", "--dry-run");
        Assert.Empty(File.ReadAllBytes(file));
        await cli.JsonAsync(0, "doctor", "--restore", "--apply");
        Assert.Equal(contents, File.ReadAllText(file));
        Assert.False(File.Exists(backup));
    }

    [Theory]
    [InlineData("TOKEN=secret\nHTTP_PROXY=http://127.0.0.1:7080")]
    [InlineData("HTTP_PROXY=http://proxy.invalid:123")]
    [InlineData("HTTP_PROXY=http://127.0.0.1:99999")]
    [InlineData("HTTP_PROXY=http://secret@127.0.0.1:2080")]
    [InlineData("NO_PROXY=*")]
    public async Task RepairRefusesNonLiteralOrMixedData(string text)
    {
        using CliFixture cli = new();
        string file = cli.Write(".env", text);
        var preview = await cli.JsonAsync(0, "doctor", "--fix", "--dry-run");
        Assert.False(preview.GetProperty("result").GetProperty("eligible").GetBoolean());
        await cli.JsonAsync(2, "doctor", "--fix", "--apply");
        Assert.Single(Directory.GetFiles(cli.DirectoryPath));
        Assert.Equal(text, File.ReadAllText(file));
    }
}
