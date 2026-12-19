using System.Text.Json;
using Rovia.Runtime.Tasks;

namespace Rovia.Runtime.Tests;

/// <summary>Exercises offline validation, strict workload documents and bounded atomic storage.</summary>
public sealed class WorkloadPlanTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rovia-workload-");
    private string Root => _directory.FullName;
    private string Folder => Path.Combine(Root, "workloads");
    private static WorkloadPlan Plan => new(1, [new("Chat", 1), new("chat", 30000, 5000)]);
    public void Dispose() => _directory.Delete(true);

    [Fact]
    public void SaveAndLoadPreserveAliasCaseAndResolvePlansCaseInsensitively()
    {
        Assert.Empty(WorkloadPlan.List(Root));
        Assert.Throws<FileNotFoundException>(() => WorkloadPlan.Load(Root, "missing"));
        Assert.False(Directory.Exists(Folder));
        Plan.Save(Root, "Zeta");
        Plan.Save(Root, "a-1_B");
        string json = File.ReadAllText(Path.Combine(Folder, "Zeta.json"));
        Assert.Contains("\"firstByteMs\"", json);
        Assert.Contains("\"maxGapMs\"", json);
        Assert.DoesNotContain("\"Version\"", json);
        Assert.Equal(Plan.Needs, WorkloadPlan.Load(Root, "ZETA").Needs);
        WorkloadPlan changed = new(1, [new("new", 120, 1)]);
        changed.Save(Root, "zeta");
        Assert.Equal(changed.Needs, WorkloadPlan.Load(Root, "Zeta").Needs);
        Assert.Equal(new[] { "a-1_B", "Zeta" }, WorkloadPlan.List(Root));
        Assert.Empty(Directory.GetFiles(Folder, "*.tmp"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".hidden")]
    [InlineData("--")]
    [InlineData("--active")]
    [InlineData("../outside")]
    [InlineData("drive:stream")]
    [InlineData("NUL")]
    [InlineData("cOn")]
    [InlineData("prn")]
    [InlineData("aux")]
    [InlineData("Lpt9")]
    [InlineData("com1")]
    [InlineData("a.json")]
    [InlineData("alias ")]
    [InlineData("中文")]
    public void RejectsUnsafeNamesBeforeCreatingFiles(string name)
    {
        Assert.Throws<ArgumentException>(() => Plan.Save(Root, name));
        Assert.Throws<ArgumentException>(() => WorkloadPlan.Load(Root, name));
        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public void EnforcesCountsBudgetsAndAliasSyntaxWithoutResolvingTargets()
    {
        WorkloadPlan valid = new(1, Enumerable.Range(0, 6).Select(i => new WorkloadNeed($"{i}" + new string('_', 47), 30000, 1)).ToArray());
        valid.Save(Root, new string('a', 40));
        Assert.Throws<ArgumentException>(() => valid.Save(Root, new string('a', 41)));
        WorkloadPlan[] invalid =
        [
            new(2, Plan.Needs), new(1, null!), new(1, []), new(1, [null!]),
            new(1, [.. valid.Needs, new("extra", 600)]),
            new(1, [new("same", 1), new("same", 2)]), new(1, [new("", 1)]),
            new(1, [new("https://example.org/", 1)]), new(1, [new(new string('u', 49), 1)]),
            new(1, [new("a", 0)]), new(1, [new("a", 30001)]), new(1, [new("a", 2, 0)]), new(1, [new("a", 2, 5001)])
        ];
        foreach (WorkloadPlan bad in invalid)
            Assert.Throws<ArgumentException>(() => bad.Validate());
        Plan.Save(Root, "existing");
        Assert.Throws<ArgumentException>(() => invalid[0].Save(Root, "existing"));
        Assert.Equal(Plan.Needs, WorkloadPlan.Load(Root, "existing").Needs);
    }

    [Fact]
    public void RejectsUnknownDuplicateWrongCaseAndOversizeDocuments()
    {
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(Folder, "sample.json");
        string[] invalid =
        [
            """{"version":1,"needs":[{"target":"a","firstByteMs":2}],"extra":"private"}""",
            """{"Version":1,"needs":[{"target":"a","firstByteMs":2}]}""",
            """{"version":1,"version":1,"needs":[{"target":"a","firstByteMs":2}]}""",
            """{"version":1,"needs":[{"target":"a","\u0074arget":"b","firstByteMs":2}]}""",
            """{"version":1,"needs":[{"target":"a","firstByteMs":"2"}]}""",
            """{"version":1,"needs":[{"target":"a","firstByteMs":1,"prompt":"private"}]}""",
            """{"version":1,"needs":[{"target":"a"}]}""",
            """{"version":1,"needs":[{"target":"a","firstByteMs":1},{"target":"a","firstByteMs":1}]}""",
            new string(' ', 16385)
        ];
        foreach (string body in invalid)
        {
            File.WriteAllText(path, body);
            JsonException error = Assert.Throws<JsonException>(() => WorkloadPlan.Load(Root, "sample"));
            Assert.DoesNotContain("private", error.Message);
        }
        File.WriteAllText(Path.Combine(Folder, ".hidden.json"), "{}");
        File.WriteAllText(Path.Combine(Folder, "scratch.tmp"), "");
        Assert.Equal("sample", Assert.Single(WorkloadPlan.List(Root)));
    }
}
