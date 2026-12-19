using Rovia.Config.Storage;
using Rovia.Core.Policies;

namespace Rovia.Config.Tests;

/// <summary>Checks rule precedence, persistence and strict process matching.</summary>
public sealed class ApplicationRouteStoreTests
{
    [Fact]
    public void ExactNamesAreUniqueAndPreserveManualRules()
    {
        using TemporaryDirectory temp = new();
        ApplicationRouteStore store = new(temp.Path);
        store.Set("Browser.exe", RouteAction.Proxy);
        store.Set("browser.exe", RouteAction.Direct);
        store.Set("Other.exe", RouteAction.Block);
        RoutingRule first = new() { Domains = ["deny.example"], Action = RouteAction.Block };
        var merged = new ApplicationRouteStore(temp.Path).Merge([first]);
        Assert.Equal(3, merged.Count);
        Assert.Same(first, merged[0]);
        Assert.Equal("Browser.exe", Assert.Single(merged.Single(r => r.Action == RouteAction.Direct).ProcessNames));
        store.Set("BROWSER.exe", null);
        Assert.Equal(RouteAction.Block, Assert.Single(store.Read()).Value);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("bad?.exe")]
    [InlineData("../target.exe")]
    [InlineData("target.exe ")]
    public void RejectsBroadOrAmbiguousMatches(string value) =>
        Assert.Throws<ArgumentException>(() => ApplicationRouteStore.Validate(value));
}
