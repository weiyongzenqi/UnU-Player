using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryPresentationTests
{
    private static LibraryShowSummary Show(string id, int season, int month = 202607) =>
        new(id, "web", "webdav", id, null, 2026, 81, null, [], 1, 12, 0, null, 0, false)
        { SingleSeason = season, ReleaseMonth = month, ShowPath = "/A/" + Uri.EscapeDataString(id) + "/" };

    [Fact]
    public async Task GroupsWithinOneRootWithoutLosingArtworkIdentityOrSearchAliases()
    {
        LibraryScanTarget Root(string name) =>
            new(name, "web", MediaSourceKind.WebDav, "服务", "/" + name + "/", name, LibraryScanMode.Nfo, "");
        var roots = new[] { Root("A"), Root("B") };
        var first = Show("上篇", 1, 202604);
        var next = Show("下篇", 1) with { IsFavorite = true, PosterPath = "后篇海报", ScannedAtMs = 7 };
        var rows = new[] { next, Show("下一季", 2), first, Show("其他库", 1) with { ShowPath = "/B/other/" },
            Show("隐藏", 1) with { IsHidden = true }, Show("隐藏乙", 1) with { IsHidden = true },
            Show("未识别", 1) with { TmdbId = null },
            Show("多季", 1) with { SeasonCount = 2, SingleSeason = null } };
        var state = new LibraryWallState();
        await state.CompleteAsync(state.BeginLoad(), rows, null, roots);
        Assert.Equal(5, state.Items.Count);
        var joined = Assert.Single(state.Items, card => card.Parts is not null);
        Assert.Equal("上篇", joined.Title);
        Assert.Equal(7, joined.Summary.ScannedAtMs);
        Assert.Same(next, joined.ArtworkOwner);
        Assert.Equal(1, state.FavoriteCount);
        Assert.Equal(2, state.HiddenCount);
        Assert.Equal(first.Id, state.OpenId(joined));
        await state.FilterAsync("下篇", LibraryWallSort.Title);
        Assert.Same(joined, Assert.Single(state.Items));
        Assert.Equal(next.Id, state.OpenId(joined));
        await state.FilterAsync("", LibraryWallSort.ReleaseMonth);
        await state.ChangeShelfAsync(LibraryShelf.Favorites);
        Assert.Same(joined, Assert.Single(state.Items));
        Assert.Equal(next.Id, state.OpenId(joined));
        await state.FilterAsync("上篇", LibraryWallSort.ReleaseMonth);
        Assert.Empty(state.Items);
        await state.FilterAsync("", LibraryWallSort.ReleaseMonth);
        await state.ChangeShelfAsync(LibraryShelf.Hidden);
        Assert.Equal(2, state.Items.Count);
        Assert.All(state.Items, item => { Assert.Null(item.Parts); Assert.Equal(item.Title, state.OpenId(item)); });
        await state.SelectAsync(roots[1]);
        Assert.Empty(state.Items);
        Assert.Equal(0, state.HiddenCount);
        await state.ChangeShelfAsync(LibraryShelf.All);
        Assert.Equal("其他库", Assert.Single(state.Items).Title);
    }

    [Fact]
    public async Task MonthChangesPreserveUnchangedCardsAndClearCancelledPreviews()
    {
        var first = Show("一", 1);
        var second = Show("二", 1, 202604);
        var preview = Show("临时", 2, 202604) with { IsScanPreview = true };
        var state = new LibraryWallState();
        await state.CompleteAsync(state.BeginLoad(), [first, second], null);
        var july = state.Months[0].Cards;
        await state.SetScanPreviewsAsync([preview]);
        Assert.Same(july, state.Months[0].Cards);
        Assert.Empty(state.Months[0].Edits!);
        Assert.Equal("临时", Assert.Single(state.Months[1].Edits!).Card!.Title);
        state.Invalidate();
        Assert.Equal(state.Items.ToArray(), state.Months.SelectMany(g => g.Cards).ToArray());
        Assert.Equal("二", Assert.Single(state.Months[1].Cards).Title);
        await state.FilterAsync("", LibraryWallSort.Title);
        Assert.Empty(state.Months);
        await state.FilterAsync("", LibraryWallSort.ReleaseMonth);
        Assert.Equal(new[] { 202607, 202604 }, state.Months.Select(g => g.Month));
    }

    [Fact]
    public async Task PhysicalPreferencesSurviveRescanAndStaleGroupWritesRollBack()
    {
        var root = TestFiles.CreateDirectory("wall-presentation-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var media = Directory.CreateDirectory(Path.Combine(root, "media")).FullName;
            var target = LibraryScanTarget.AddLocal(media, "测试", LibraryScanMode.Nfo, []);
            foreach (var (name, number) in new[] { ("甲", 1), ("乙", 1), ("丙", 2) })
            {
                var path = Directory.CreateDirectory(Path.Combine(media, name)).FullName;
                File.WriteAllText(Path.Combine(path, "tvshow.nfo"), $"<tvshow><title>{name}</title><tmdbid>81</tmdbid></tvshow>");
                File.WriteAllText(Path.Combine(path, $"S{number:D2}E01.mkv"), "");
            }
            Assert.Equal(3, (await target.ScanAsync(default)).StoredShows);
            var rows = SourcesStore.ListLibraryShows();
            var a = rows.Single(s => s.Title == "甲");
            var b = rows.Single(s => s.Title == "乙");
            LibraryEntryKey Key(LibraryShowSummary item) => new(item.Id, item.LibraryId, item.ShowPath!);
            LibraryPresentation Read(LibraryShowSummary item) =>
                SourcesStore.LibraryPresentationFor(SourcesStore.GetLibraryShow(item.Id)!);
            Assert.Equal(3, Read(a).Parts.Count);
            Assert.False(SourcesStore.SetLibraryPreference([Key(a), Key(b) with { Path = "过期" }], LibraryPreference.Hidden, true));
            Assert.False(Read(a).Hidden);
            Assert.True(SourcesStore.SetLibraryPreference([Key(a), Key(b)], LibraryPreference.Favorite, true));
            Assert.True(SourcesStore.SetLibraryPreference([Key(b)], LibraryPreference.Hidden, true));
            Assert.Equal(3, (await target.ScanAsync(default)).StoredShows);
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            Assert.True(Read(a).Favorite);
            Assert.True(Read(b).Hidden);
            Assert.Equal(2, Read(a).Parts.Count);
            Assert.True(SourcesStore.SetLibraryPreference([Key(b)], LibraryPreference.Hidden, false));
            Assert.True(Read(b).Favorite);
            Assert.Equal(3, Read(a).Parts.Count);
            // 直属两套季号会按两端的冲突保护保留原库。此处使用季目录，明确声明第二个季度。
            var third = Directory.CreateDirectory(Path.Combine(media, "丙", "Season 03")).FullName;
            File.WriteAllText(Path.Combine(third, "S03E01.mkv"), "");
            var rescan = await target.ScanAsync(default);
            Assert.Empty(rescan.Errors);
            var multi = rows.Single(item => item.Title == "丙");
            Assert.Equal(new[] { 2, 3 }, Read(multi).Parts.Select(p => p.Number));
            Assert.Equal(2, Read(multi).Parts.Count);
            Assert.Equal(4, Read(a).Parts.Count);
            Assert.Equal(4, SourcesStore.ReadLibraryDetail(multi.Id, a.TmdbId).Presentation!.Parts.Count);
            Assert.Equal(2, SourcesStore.ReadLibraryDetail(multi.Id, 999).Presentation!.Parts.Count);
            Assert.True(target.Remove());
            Assert.False(SourcesStore.SetLibraryPreference([Key(b)], LibraryPreference.Favorite, true));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
