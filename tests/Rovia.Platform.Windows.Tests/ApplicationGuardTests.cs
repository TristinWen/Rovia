using Rovia.Platform.Windows.Security;

namespace Rovia.Platform.Windows.Tests;

/// <summary>Exercises the guard lifecycle using an in-memory firewall only.</summary>
public sealed class ApplicationGuardTests
{
    private static GuardRule Plan => ApplicationGuard.Plan(Path.GetFullPath("test-client.exe"));

    [Fact]
    public void RulePersistsAcrossClientRestartsUntilExplicitlyRemoved()
    {
        Firewall firewall = new();
        ApplicationGuard guard = new(firewall);
        Assert.Equal("configured", guard.Set(Plan, true));
        Assert.Equal("configured", new ApplicationGuard(firewall).Set(Plan, true));
        Assert.Equal(1, firewall.Adds);
        Assert.Equal(2, Plan.Direction);
        Assert.Equal(0, Plan.Action);
        Assert.Equal(256, Plan.Protocol);
        Assert.Contains("126.255.255.255,128.", Plan.RemoteAddresses);
        Assert.Contains("::2-", Plan.RemoteAddresses);
        Assert.Equal("disabled", guard.Set(Plan, false));
        Assert.Equal("disabled", guard.Set(Plan, false));
    }

    [Fact]
    public void NeverClaimsCoverageForDisabledFirewallOrRemovesAnotherRule()
    {
        Firewall firewall = new() { LocalRulesEnabled = false };
        ApplicationGuard guard = new(firewall);
        Assert.Throws<InvalidOperationException>(() => guard.Set(Plan, true));
        Assert.Null(firewall.Rule);
        firewall.Rule = Plan with { Owner = "another-admin" };
        Assert.Equal("conflict", guard.Status(Plan));
        Assert.Throws<InvalidOperationException>(() => guard.Set(Plan, false));
        Assert.NotNull(firewall.Rule);
    }

    [Fact]
    public void NeverAcceptsOrDeletesRulesLimitedToAnInterfaceAddressOrService()
    {
        foreach (GuardRule narrowed in new[]
        {
            Plan with { LocalAddresses = "192.0.2.1" }, Plan with { InterfaceTypes = "Wireless" },
            Plan with { HasInterfaceFilter = true }, Plan with { ServiceName = "OtherService" }
        })
        {
            Firewall firewall = new() { Rule = narrowed };
            var guard = new ApplicationGuard(firewall);
            Assert.Equal("conflict", guard.Status(Plan));
            Assert.Throws<InvalidOperationException>(() => guard.Set(Plan, false));
            Assert.Same(narrowed, firewall.Rule);
        }
    }

    [Fact]
    public void UnregisteredComRuleRoundTripsAndDetectsLocalNarrowing()
    {
        if (!OperatingSystem.IsWindows()) return;
        // An in-memory COM object only. This never accesses or changes the system rule collection.
        dynamic rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", true)!)!;
        rule.Name = Plan.Name;
        rule.Description = Plan.Owner;
        rule.ApplicationName = Plan.Executable;
        rule.Direction = Plan.Direction;
        rule.Protocol = Plan.Protocol;
        rule.Profiles = Plan.Profiles;
        rule.RemoteAddresses = Plan.RemoteAddresses;
        rule.Action = Plan.Action;
        rule.Enabled = true;
        GuardRule Snapshot() => WindowsApplicationFirewall.Snapshot((object)rule);
        Firewall firewall = new() { Rule = Snapshot() };
        var guard = new ApplicationGuard(firewall);
        Assert.Equal("configured", guard.Status(Plan));
        rule.LocalAddresses = "192.0.2.1";
        firewall.Rule = Snapshot();
        Assert.Equal("conflict", guard.Status(Plan));
    }

    [Fact]
    public void FailedReadbackRollsBackOnlyNewRule()
    {
        Firewall firewall = new() { Mutate = true };
        Assert.Throws<IOException>(() => new ApplicationGuard(firewall).Set(Plan, true));
        Assert.Null(firewall.Rule);
        Assert.Throws<ArgumentException>(() => ApplicationGuard.Plan("relative.exe"));
        Assert.Throws<ArgumentException>(() => ApplicationGuard.Plan("*.exe"));
    }

    /// <summary>Fake Windows firewall for testing without administrator access.</summary>
    private sealed class Firewall : IApplicationFirewall
    {
        public bool LocalRulesEnabled { get; init; } = true;
        public bool Mutate { get; init; }
        public int Adds { get; private set; }
        public GuardRule? Rule { get; set; }
        public GuardRule? Read(string name) => Rule;
        public void Add(GuardRule rule)
        {
            Adds++;
            Rule = Mutate ? rule with { Action = 1 } : rule;
        }
        public void Remove(string name) => Rule = null;
    }
}
