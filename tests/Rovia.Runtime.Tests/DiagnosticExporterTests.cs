using System.IO.Compression;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Runtime;

namespace Rovia.Runtime.Tests;

/// <summary>Validates bounded logs and credential-free diagnostic exports.</summary>
public sealed class DiagnosticExporterTests
{
    [Fact]
    public void Export_OmitsNodeIdentityAndConfiguration()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"rovia-diagnostics-{Guid.NewGuid():N}");
        string output    = Path.Combine(directory, "export.zip");
        try
        {
            new RuntimeStateStore(Path.Combine(directory, "runtime-state.json")).Write(new RuntimeState
            {
                NodeId = "private-id", NodeName = "private-name", LastMessage = "canary-token", LocalEndpoint = "canary-token", BackendName = "canary-token"
            });
            string logs = Path.Combine(directory, "logs");
            new RuntimeLog(logs).Write("canary-token", "runtime.connected", "canary-token");
            Assert.DoesNotContain("canary-token", File.ReadAllText(Path.Combine(logs, "rovia.jsonl")));
            File.WriteAllText(Path.Combine(logs, "rovia.jsonl.1"), """{"Event":"canary-token","Message":"canary-token"}""");

            DiagnosticExporter.Export(directory, output);

            using ZipArchive archive = ZipFile.OpenRead(output);
            Assert.DoesNotContain(archive.Entries, entry => entry.Name.Equals("nodes.json", StringComparison.OrdinalIgnoreCase));
            using StreamReader reader = new(archive.GetEntry("runtime-state.json")!.Open());
            string state = reader.ReadToEnd();
            Assert.DoesNotContain("private-id", state);
            Assert.DoesNotContain("private-name", state);
            foreach (var entry in archive.Entries)
            {
                using StreamReader content = new(entry.Open());
                Assert.DoesNotContain("canary-token", content.ReadToEnd());
            }
            Assert.Throws<IOException>(() => DiagnosticExporter.Export(directory, output));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }
}
