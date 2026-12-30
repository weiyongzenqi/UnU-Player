using System.Text.Json;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.WebDav;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class WebDavSeasonNavigationTests
{
    [Fact]
    public void PreferencesAreOptInAndExactNavigationNeverAutoEnters()
    {
        var context = SettingsJsonContext.Default.AppSettings;
        var settings = JsonSerializer.Deserialize("{}", context)!;
        settings.Normalize();
        Assert.False(settings.Network.WebDavAutoEnterSeasonFolder);
        Assert.Equal("Season*", settings.Network.WebDavSeasonFolderPattern);
        Assert.Null(WebDavSeasonNavigation.AutoPattern(settings.Network, DavNavigation.Open, null));
        settings.Network.WebDavAutoEnterSeasonFolder = true;
        settings.Network.WebDavSeasonFolderPattern = "第?季";
        var roundTrip = JsonSerializer.Deserialize(JsonSerializer.Serialize(settings, context), context)!;
        roundTrip.Normalize();
        var network = roundTrip.Network;
        Assert.Equal("第?季", WebDavSeasonNavigation.AutoPattern(network, DavNavigation.Open, null));
        Assert.Null(WebDavSeasonNavigation.AutoPattern(network, DavNavigation.Exact, null));
        Assert.Null(WebDavSeasonNavigation.AutoPattern(network, DavNavigation.Search, null));
        Assert.Null(WebDavSeasonNavigation.AutoPattern(network, DavNavigation.Open, "/TV/1.mkv"));
        network.WebDavSeasonFolderPattern = "";
        Assert.Null(WebDavSeasonNavigation.AutoPattern(network, DavNavigation.Open, null));
        network.WebDavSeasonFolderPattern = new string('*', 129);
        roundTrip.Normalize();
        Assert.False(network.WebDavAutoEnterSeasonFolder);
    }

    [Fact]
    public async Task MatchesOnlyDirectSafeDirectoriesAndUsesTheirEncodedPathsInNaturalOrder()
    {
        List<string> reads = [];
        var landing = await WebDavSeasonNavigation.ResolveAsync("/TV/", [
            new("Season 0", "/TV/Season%200.mkv", false),
            new("Season 0", "/TV2/outside/", true),
            new("Season 0", "/TV/other/season/", true),
            new("Season 0", "/TV/%252e%252e/", true),
            new("Season 10", "/TV/Season%2010/", true),
            new("Season 02", "/TV/Season%2002/", true),
            new("sEASON 2", "/TV/S%202/", true),
        ], "Season*", (path, _) =>
        {
            reads.Add(path);
            return Task.FromResult<IReadOnlyList<MediaEntry>>([new("1.mkv", path + "1.mkv", false)]);
        }, default);
        Assert.Equal("/TV/S%202/", Assert.Single(reads));
        Assert.Equal("/TV/S%202/", landing.Path);
        Assert.Equal("/TV/S%202/1.mkv", Assert.Single(landing.Entries).Path);
        Assert.Null(landing.Warning);
    }

    [Theory]
    [InlineData("第?季", "第三季", true)]
    [InlineData("第?季", "第十六季", false)]
    [InlineData("[S].*", "[S].01", true)]
    [InlineData("[S].*", "SA01", false)]
    [InlineData("", "Season 1", false)]
    public async Task OnlyStarAndQuestionMarkAreWildcards(string pattern, string name, bool matches)
    {
        var landing = await WebDavSeasonNavigation.ResolveAsync("/", [new(name, "/folder/", true)], pattern,
            (_, _) => Task.FromResult<IReadOnlyList<MediaEntry>>([]), default);
        Assert.Equal(matches ? "/folder/" : "/", landing.Path);
    }

    [Fact]
    public async Task UnreachableSubfolderKeepsLastAccessibleListingAndDoesNotExposeExceptionText()
    {
        var first = new MediaEntry("Season 1", "/Season1/", true);
        var second = new MediaEntry("Season 2", "/Season1/Season2/", true);
        var result = await WebDavSeasonNavigation.ResolveAsync("/", [first], "Season*", (path, _) =>
            path == first.Path ? Task.FromResult<IReadOnlyList<MediaEntry>>([second]) :
                throw new WebDavException("sensitive-detail", statusCode: 403), default);
        Assert.Equal(first.Path, result.Path);
        Assert.Same(second, Assert.Single(result.Entries));
        Assert.Contains("权限", result.Warning);
        Assert.DoesNotContain("sensitive-detail", result.Warning);
    }

    [Fact]
    public async Task NestedMatchesAreBoundedAndNavigationCancellationPropagates()
    {
        var root = new MediaEntry("Season", "/S/", true);
        var calls = 0;
        var listing = await WebDavSeasonNavigation.ResolveAsync("/", [root], "*", (path, _) =>
        {
            calls++;
            return Task.FromResult<IReadOnlyList<MediaEntry>>([new("Season", path + "S/", true)]);
        }, default);
        Assert.Equal(10, calls);
        Assert.Equal(10, listing.Path.Count(ch => ch == 'S'));

        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WebDavSeasonNavigation.ResolveAsync("/", [root], "*", (_, token) =>
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult<IReadOnlyList<MediaEntry>>([]);
            }, cts.Token));
    }

    [Fact]
    public void BackSkipsAutoEnteredLevelsButPhysicalParentCanStillBeVisited()
    {
        var history = new WebDavBrowserHistory();
        history.Commit(null, "/", DavNavigation.Open);
        history.Commit("/", "/TV/", DavNavigation.Open);
        history.Commit("/TV/", "/TV/Show/Season1/", DavNavigation.Open);
        Assert.Equal("/TV/", history.Previous);
        history.Commit("/TV/Show/Season1/", "/TV/Show/", DavNavigation.Exact);
        Assert.Equal("/TV/", history.Previous);
        history.Commit("/TV/Show/", "/TV/", DavNavigation.Exact);
        Assert.Equal("/", history.Previous);
        history.Commit("/TV/", "/Other/", DavNavigation.Search);
        Assert.Equal("/TV/", history.Previous);
        history.Commit("/Other/", "/TV/", DavNavigation.Exact);
        Assert.Equal("/", history.Previous);
        history.Clear();
        Assert.Null(history.Previous);
    }
}
