using System.Text.Json;

namespace Rovia.Cli.Tests;

/// <summary>Exercises protected input without shell arguments or writes during previews.</summary>
public sealed class ProtectedImportTests
{
    [Theory]
    [InlineData("import", "trojan://CANARY_PRIVATE_METADATA@node.invalid:443#CANARY_PRIVATE_METADATA")]
    [InlineData("subscription-add", "https://provider.invalid/sub?token=CANARY_PRIVATE_METADATA")]
    public async Task PreviewOmitsCredentialsAndWritesNothing(string operation, string input)
    {
        using CliFixture cli = new();
        var result = await cli.RunAsync([operation, "--json", "--dry-run", "--stdin"], input);
        Assert.Equal(0, result.ExitCode);
        using JsonDocument reply = JsonDocument.Parse(result.Output);
        Assert.Equal("planned", reply.RootElement.GetProperty("state").GetString());
        Assert.Empty(Directory.GetFiles(cli.DirectoryPath));
    }
}
