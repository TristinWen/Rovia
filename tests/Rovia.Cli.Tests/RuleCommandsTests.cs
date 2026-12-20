using System.Text.Json;
using Rovia.Config.Storage;

namespace Rovia.Cli.Tests;

public class RuleCommandsTests
{
    [Fact]
    public async Task ConversionPreservesUtf8AliasesAndDoesNotWriteFiles()
    {
        using CliFixture cli = new();
        const string source = """[{"remarks":"最终代理","port":"0-65535","outboundTag":"proxy"}]""";
        var (code, output) = await cli.RunAsync(["rules","convert","--stdin","--json"], source);
        Assert.Equal(0, code);
        using var response = JsonDocument.Parse(output);
        Assert.Equal("最终代理", response.RootElement.GetProperty("result").GetProperty("Rules")[0].GetProperty("Name").GetString());
        Assert.Empty(Directory.EnumerateFileSystemEntries(cli.DirectoryPath));
    }

    [Fact]
    public async Task PreviewSaveAndActivateAreSeparate()
    {
        using CliFixture cli = new();
        var result = await cli.JsonAsync(0, "rules", "preset", "bypass-cn");
        var json = result.GetProperty("result").GetRawText();
        var store = new RuleProfiles(cli.DirectoryPath);
        Assert.Equal(0, (await cli.RunAsync(["rules","check","--stdin","--json"], json)).ExitCode);
        Assert.Empty(store.Names());
        Assert.Equal(0, (await cli.RunAsync(["rules","save","--stdin","--json"], json)).ExitCode);
        Assert.Empty(store.Read().Rules);
        await cli.JsonAsync(0, "rules", "use", "Bypass CN");
        Assert.Equal(6, store.Read().Rules.Count);
        const string bad = """{"rules":[{"port":["443"],"action":"Block"}]}""";
        Assert.Equal(2, (await cli.RunAsync(["rules","apply","--stdin","--json"], bad)).ExitCode);
        Assert.Equal(6, store.Read().Rules.Count);
        await cli.JsonAsync(0, "rules", "reset");
        Assert.Empty(store.Read().Rules);
        Assert.Single(store.Names());
    }
}
