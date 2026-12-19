using System.Text;
using System.Text.Json;
using Rovia.Config.Storage;
using Rovia.Config.Subscriptions;
using Rovia.Core.Abstractions;
using Rovia.Core.Models;

namespace Rovia.Config.Tests;

/// <summary>Validates durable JSON node storage.</summary>
public sealed class JsonNodeRepositoryTests
{
    [Fact]
    public void Constructor_LeavesProtectedPasswordOnlyCredentialsUntouched()
    {
        using TemporaryDirectory directory = new();
        string path = Path.Combine(directory.Path, "nodes.json");
        ProxyNode stored = new() { Protocol = ProxyProtocol.Trojan, Credentials = new("", "test:cHc=") };
        File.WriteAllText(path, JsonSerializer.Serialize(new[] { stored }));

        TestProtector protector = new();
        JsonNodeRepository repository = new(path, protector);

        Assert.Equal(0, protector.ProtectionCount);
        Assert.Equal("pw", Assert.Single(repository.GetAll()).Credentials.Password);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadForLaunch_OnlyRevealsSelectedCredentialsFromTheSameSnapshot(bool legacy)
    {
        using TemporaryDirectory directory = new();
        string path = Path.Combine(directory.Path, "nodes.json");
        ProxyNode selected = new()
        {
            Id = "good", Name = "selected", Host = "private.example", Port = 443, Transport = new("xhttp"),
            Credentials = new(legacy ? "uuid" : "test:dXVpZA==", "test:cHc="),
            Metadata = new Dictionary<string, string> { ["source"] = "confidential" }
        };
        ProxyNode inaccessible = new() { Id = "bad", Credentials = new("test:invalid!") };
        File.WriteAllText(path, JsonSerializer.Serialize(new[] { inaccessible, selected }));
        TestProtector protector = new();

        var routes = JsonNodeRepository.ReadForLaunch(path, protector, metadata =>
        {
            Assert.Equal(0, protector.DecryptionCount);
            var match = Assert.Single(metadata, node => node.Name == "selected");
            Assert.Equal("xhttp", match.Transport?.Type);
            Assert.Equal(string.Empty, match.Host);
            Assert.Equal(string.Empty, match.Credentials.Username);
            Assert.Null(match.Credentials.Password);
            Assert.Empty(match.Metadata);
            string migrated = File.ReadAllText(path);
            Assert.Contains("test:invalid!", migrated);
            Assert.DoesNotContain("\"uuid\"", migrated);
            // An external update must not swap credentials after selection.
            File.WriteAllText(path, "[]");
            return [match];
        });
        var route = Assert.Single(routes);
        Assert.Equal("private.example", route.Host);
        Assert.Equal("uuid", route.Credentials.Username);
        Assert.Equal("pw", route.Credentials.Password);
        Assert.Equal(2, protector.DecryptionCount);
        Assert.Equal(legacy ? 1 : 0, protector.ProtectionCount);
    }

    [Fact]
    public void ReadForLaunch_RejectsUnusableSelectedCredentials()
    {
        using TemporaryDirectory directory = new();
        string path = Path.Combine(directory.Path, "nodes.json");
        ProxyNode inaccessible = new() { Id = "bad", Credentials = new("test:invalid!") };
        File.WriteAllText(path, JsonSerializer.Serialize(new[] { inaccessible }));
        TestProtector protector = new();
        Assert.Throws<FormatException>(() => JsonNodeRepository.ReadForLaunch(path, protector, rows => [rows[0]]));
        Assert.Equal(1, protector.DecryptionCount);
    }

    [Fact]
    public void AddRange_ProtectFailureLeavesNoPartialWriteOrTemporaryFile()
    {
        using TemporaryDirectory directory = new();
        string path = Path.Combine(directory.Path, "nodes.json");
        TestProtector protector = new();
        JsonNodeRepository repository = new(path, protector);
        repository.Add(new() { Id = "existing" });
        string previous = File.ReadAllText(path);
        protector.FailAfter = 2;

        Assert.Throws<IOException>(() => repository.AddRange([new() { Id = "new" }]));

        Assert.Equal(previous, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
    }

    [Fact]
    public void SubscriptionStore_CorruptProtectedSourcesFailWithoutRewritingOrLeaking()
    {
        using TemporaryDirectory directory = new();
        string path = Path.Combine(directory.Path, "subscriptions.json");
        const string broken = """[{"Source":"test:invalid-value"}]""";
        File.WriteAllText(path, broken);
        JsonSubscriptionStore store = new(path, new TestProtector());

        IOException error = Assert.Throws<IOException>(() => store.GetAll());

        Assert.DoesNotContain("invalid-value", error.Message);
        Assert.Equal(broken, File.ReadAllText(path));
    }

    [Fact]
    public void AddRange_UpsertsOncePerUniqueNodeAndKeepsOtherEntries()
    {
        using TemporaryDirectory directory = new();
        string path = Path.Combine(directory.Path, "nodes.json");
        TestProtector protector = new();
        JsonNodeRepository repository = new(path, protector);
        repository.Add(new() { Id = "unrelated", Host = "manual.example" });
        int previous = protector.ProtectionCount;
        repository.AddRange([
            new() { Id = "a", Host = "one.example" },
            new() { Id = "b", Host = "two.example" },
            new() { Id = "a", Host = "updated.example" }
        ]);

        Assert.Equal(3, protector.ProtectionCount - previous);
        Assert.Equal(3, repository.GetAll().Count);
        Assert.Equal("updated.example", repository.Get("a")?.Host);
        Assert.Equal("manual.example", repository.Get("unrelated")?.Host);
    }

    [Fact]
    public void Sources_LegacyUrlsMigrateAndStillMatchForReplacementAndRemoval()
    {
        using TemporaryDirectory directory = new();
        string path = Path.Combine(directory.Path, "nodes.json");
        Uri source = new("https://example.com/sub?token=private-value");
        ProxyNode legacy = new()
        {
            Id = "saved", Name = "My label",
            Metadata = new Dictionary<string, string> { ["subscriptionSource"] = source.ToString() }
        };
        File.WriteAllText(path, JsonSerializer.Serialize(new[] { legacy }));

        JsonNodeRepository repository = new(path);
        Assert.DoesNotContain("private-value", File.ReadAllText(path));
        Assert.Equal(SubscriptionDefinition.SourceId(source), repository.Get("saved")!.Metadata["subscriptionSource"]);
        repository.ReplaceSubscription(source.ToString(), [legacy with { Name = "Incoming label" }]);
        Assert.Equal("My label", repository.Get("saved")!.Name);
        Assert.DoesNotContain("private-value", File.ReadAllText(path));
        repository.ReplaceSubscription(source.ToString(), []);
        Assert.Empty(repository.GetAll());
    }

    [Fact]
    public void SubscriptionStore_MigratesPlaintextSourcesAndRemovesLegacyUrlErrors()
    {
        using TemporaryDirectory directory = new();
        string path = Path.Combine(directory.Path, "subscriptions.json");
        Uri source = new("https://example.com/private-value?token=URL%2Fencoded");
        SubscriptionDefinition legacy = new() { Source = source, LastError = $"Error contacting {source}" };
        File.WriteAllText(path, JsonSerializer.Serialize(new[] { legacy }));

        JsonSubscriptionStore store = new(path, new TestProtector());
        SubscriptionDefinition restored = Assert.Single(store.GetAll());
        Assert.Equal(source.OriginalString, restored.Source.OriginalString);
        Assert.DoesNotContain("private-value", restored.ToString());
        Assert.Equal("Subscription refresh failed.", restored.LastError);
        Assert.DoesNotContain("private-value", File.ReadAllText(path));
        store.Upsert(restored with { Name = "Primary", LastError = $"Error contacting {source}" });
        Assert.DoesNotContain("private-value", File.ReadAllText(path));
        Assert.Equal(source.OriginalString, Assert.Single(new JsonSubscriptionStore(path, new TestProtector()).GetAll()).Source.OriginalString);
        Assert.Throws<IOException>(() => new JsonSubscriptionStore(path).GetAll());
    }

    [Fact]
    public void GetAll_ReloadsChangesWrittenByAnotherProcessInstance()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path      = Path.Combine(directory, "nodes.json");
        try
        {
            JsonNodeRepository host    = new(path);
            JsonNodeRepository desktop = new(path);

            desktop.Add(new() { Id = "external", Host = "example.com", Port = 443 });

            Assert.Equal("external", Assert.Single(host.GetAll()).Id);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Add_SerializesConcurrentRepositoryWriters()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path      = Path.Combine(directory, "nodes.json");
        try
        {
            JsonNodeRepository first  = new(path);
            JsonNodeRepository second = new(path);

            await Task.WhenAll(
                Task.Run(() => first.Add(new() { Id = "first", Host = "one.example", Port = 443 })),
                Task.Run(() => second.Add(new() { Id = "second", Host = "two.example", Port = 443 })));

            Assert.Equal(2, new JsonNodeRepository(path).GetAll().Count);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void Add_PersistsNodeAcrossInstances()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rovia-{Guid.NewGuid():N}", "nodes.json");
        try
        {
            JsonNodeRepository repository = new(path);
            repository.Add(new ProxyNode { Id = "saved", Host = "example.com", Port = 443 });

            Assert.Equal("example.com", new JsonNodeRepository(path).Get("saved")?.Host);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path)))
                Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void Constructor_MigratesPlainCredentialsAndReturnsClearValues()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"rovia-{Guid.NewGuid():N}");
        string path      = Path.Combine(directory, "nodes.json");
        try
        {
            JsonNodeRepository clearRepository = new(path);
            clearRepository.Add(new ProxyNode
            {
                Id          = "secret",
                Host        = "example.com",
                Port        = 443,
                Credentials = new ProxyCredentials("uuid", "password")
            });
            JsonNodeRepository protectedRepository = new(path, new TestProtector());

            Assert.Equal("uuid", protectedRepository.Get("secret")?.Credentials?.Username);
            Assert.DoesNotContain("\"uuid\"", File.ReadAllText(path));
            Assert.Contains("test:dXVpZA==", File.ReadAllText(path));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    /// <summary>Uses a reversible marker to exercise storage transformations without OS APIs.</summary>
    private sealed class TestProtector : ICredentialProtector
    {
        public int ProtectionCount { get; private set; }
        public int FailAfter { get; set; } = int.MaxValue;
        public string Protect(string value)
        {
            if (++ProtectionCount > FailAfter)
                throw new IOException("Simulated write failure.");
            return IsProtected(value) ? value : "test:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        }
        public int DecryptionCount { get; private set; }
        public string Unprotect(string value)
        {
            DecryptionCount++;
            return IsProtected(value) ? Encoding.UTF8.GetString(Convert.FromBase64String(value[5..])) : value;
        }
        public bool IsProtected(string value) => value.StartsWith("test:", StringComparison.Ordinal);
    }
}
