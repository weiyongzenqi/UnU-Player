using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryWallStateTests
{
    private static LibraryShowSummary Show(string id) =>
        new(id, "library", "local", id, null, 2026, 81, null, ["动画"], 1, 12, 0, 42, 0, false);

    private static LibraryScanTarget LocalRoot(string id) => new(id, "library",
        UnUPlayer.App.Media.MediaSourceKind.Local, "本地", $@"D:\{id}", id, LibraryScanMode.Anchor, "");

    private static LibraryShowSummary Preview(string id, string path) =>
        Show(id) with { IsScanPreview = true, ShowPath = path };

    [Fact]
    public async Task CurrentScanShowsFirstSightingsAndStoredMatchesWithoutReplacingPlaybackOrChangingTheLibrary()
    {
        var state = new LibraryWallState();
        var saved = Show("旧番") with { SourceKind = "webdav", ShowPath = "/Show/", IsFavorite = true };
        var hidden = saved with { Id = "隐藏", Title = "隐藏", IsHidden = true, ShowPath = "/hidden/" };
        var others = new[]
        {
            saved with { Id = "不同目录", ShowPath = "/show/" },
            saved with { Id = "不同来源", LibraryId = "elsewhere" },
            saved with { Id = "不同协议", SourceKind = "smb" }
        };
        await state.CompleteAsync(state.BeginLoad(), [saved, hidden, .. others], null);
        var original = state.Items.Single(card => card.Summary == saved);
        Assert.True(await state.SetCurrentScanOnlyAsync(true));
        Assert.Empty(state.Items);
        Assert.Equal(5, state.Count);
        var hit = saved with { Id = "scan:1", IsScanPreview = true };
        var fresh = Preview("新番", "/new/") with { SourceKind = "webdav" };
        await state.SetScanPreviewsAsync([hit, fresh, hidden with { Id = "scan:2", IsScanPreview = true }]);
        Assert.Equal(2, state.Items.Count);
        Assert.Contains(original, state.Items);
        Assert.Contains(state.Items, card => card.Summary == fresh);
        Assert.Equal(saved.Id, state.OpenId(original));
        await state.ChangeShelfAsync(LibraryShelf.Favorites);
        Assert.Same(original, Assert.Single(state.Items));
        await state.ChangeShelfAsync(LibraryShelf.All);
        await state.FilterAsync("新番", LibraryWallSort.Title);
        Assert.Equal(fresh, Assert.Single(state.Items).Summary);
        await state.FilterAsync("", LibraryWallSort.ReleaseMonth);
        await state.SetCurrentScanOnlyAsync(false);
        Assert.Equal(5, state.Items.Count);
        await state.SetScanPreviewsAsync([]);
        Assert.Equal(4, state.Items.Count);
        Assert.Contains(original, state.Items);
        Assert.Equal(5, state.Count);
    }

    [Fact]
    public async Task CurrentScanSeparatesReplacementFromSavedPlaybackUntilCommitAndRestoresOnStop()
    {
        var state = new LibraryWallState();
        var saved = Show("旧节目") with { SourceKind = "webdav", ShowPath = "/A/", TmdbId = 123 };
        var incoming = saved with { Id = "scan:A", Title = "新节目", IsScanPreview = true, TmdbId = 456 };
        await state.CompleteAsync(state.BeginLoad(), [saved], null);
        var original = Assert.Single(state.Items);
        await state.SetScanPreviewsAsync([incoming]);
        Assert.Same(original, Assert.Single(state.Items));
        await state.SetCurrentScanOnlyAsync(true);
        var temporary = Assert.Single(state.Items);
        Assert.Same(incoming, temporary.Summary);
        Assert.Equal(incoming.Id, state.OpenId(temporary));
        await state.FilterAsync("新节目", LibraryWallSort.Title);
        Assert.Same(temporary, Assert.Single(state.Items));
        await state.FilterAsync("旧节目", LibraryWallSort.Title);
        Assert.Empty(state.Items);
        await state.FilterAsync("", LibraryWallSort.ReleaseMonth);
        await state.SetScanPreviewsAsync([]);
        Assert.Empty(state.Items);
        await state.SetCurrentScanOnlyAsync(false);
        Assert.Same(original, Assert.Single(state.Items));

        await state.SetCurrentScanOnlyAsync(true);
        await state.SetScanPreviewsAsync([incoming]);
        var committed = incoming with { Id = saved.Id, IsScanPreview = false, SourceNfoTmdbId = 456 };
        await state.CompleteAsync(state.BeginLoad(), [committed], null);
        Assert.Same(committed, Assert.Single(state.Items).Summary);
        Assert.Equal(committed.Id, state.OpenId(state.Items[0]));
        await state.SetCurrentScanOnlyAsync(false);
        await state.SetScanPreviewsAsync([]);
        Assert.Same(committed, Assert.Single(state.Items).Summary);
    }

    [Fact]
    public async Task CurrentScanUsesOriginalNfoIdentityAfterManualTmdbMatch()
    {
        var state = new LibraryWallState();
        var saved = Show("已匹配") with { SourceKind = "webdav", ShowPath = "/A/", SourceNfoTmdbId = 123, TmdbId = 456 };
        var incoming = Preview("预览", "/A/") with { SourceKind = "webdav", SourceNfoTmdbId = 123, TmdbId = 123 };
        await state.CompleteAsync(state.BeginLoad(), [saved], null);
        await state.SetCurrentScanOnlyAsync(true);
        await state.SetScanPreviewsAsync([incoming]);
        Assert.Equal(saved.Id, state.OpenId(Assert.Single(state.Items)));
        await state.SetScanPreviewsAsync([incoming with { SourceNfoTmdbId = 456, TmdbId = 456 }]);
        Assert.Equal(incoming.Id, state.OpenId(Assert.Single(state.Items)));
    }

    [Fact]
    public async Task CurrentScanSurvivesDetailWithoutShowingOtherShowsAndIsReleasedWhenLeaving()
    {
        var state = new LibraryWallState();
        var saved = Show("节目") with { ShowPath = @"D:\one\Show" };
        var other = Show("其他") with { ShowPath = @"D:\one\Other" };
        await state.CompleteAsync(state.BeginLoad(), [saved, other], null);
        var hit = Preview("临时", @"D:\one\show");
        await state.SetScanPreviewsAsync([hit, Preview("新节目", @"D:\one\New")]);
        await state.SetCurrentScanOnlyAsync(true);
        Assert.Equal(2, state.Items.Count);
        state.Invalidate(keepScanFilter: true);
        Assert.True(state.CurrentScanOnly);
        Assert.Equal(saved, Assert.Single(state.Items).Summary);
        await state.SetScanPreviewsAsync([hit]);
        state.Invalidate();
        Assert.False(state.CurrentScanOnly);
        Assert.Equal(2, state.Items.Count);
        Assert.All(state.Items, card => Assert.False(card.Summary.IsScanPreview));
    }

    [Fact]
    public async Task PreviewsBeforeFirstSnapshotRespectDefaultRootSearchAndSort()
    {
        var state = new LibraryWallState();
        var version = state.BeginLoad();
        var first = LocalRoot("one");
        var second = LocalRoot("two");
        var saved = Show("晚风") with { ShowPath = @"D:\two\A", Year = 2020 };
        var expected = Preview("来信", @"D:\two\B") with { OriginalTitle = "风铃" };
        Assert.False(await state.FilterAsync("风", LibraryWallSort.YearDescending));
        Assert.False(await state.SetScanPreviewsAsync([expected, Preview("微风", @"D:\one\C"), Preview("春雨", @"D:\two\D")]));
        Assert.Empty(state.Items);
        Assert.True(await state.CompleteAsync(version, [saved], null, [first, second], "two"));
        Assert.Same(second, state.Selected);
        Assert.Equal(4, state.Count);
        Assert.Equal(["来信", "晚风"], state.Items.Select(card => card.Title));
        Assert.Equal("待入库", state.Items[0].EpisodeLabel);
        Assert.Equal("12 集", state.Items[1].EpisodeLabel);
        var storedCard = state.Items[1];
        Assert.True(await state.SetScanPreviewsAsync([Preview("西风", @"D:\two\E")]));
        Assert.Equal(["西风", "晚风"], state.Items.Select(card => card.Title));
        Assert.Same(storedCard, state.Items[1]);
        Assert.Equal(2, state.Count);
    }

    [Theory]
    [InlineData("local", 1)]
    [InlineData("webdav", 2)]
    [InlineData("smb", 2)]
    public async Task StoredPathsWinWithinSourceAndRemoteCaseIsSignificant(string kind, int count)
    {
        var state = new LibraryWallState();
        var path = kind == "local" ? @"D:\one\Show" : "/Show/";
        var saved = Show("已入库") with { ShowPath = path, SourceKind = kind };
        var same = Preview("预览", path) with { SourceKind = kind };
        var other = same with { LibraryId = "elsewhere", Id = "其他库" };
        var variant = same with { ShowPath = path.ToLowerInvariant(), Id = "大小写" };
        await state.CompleteAsync(state.BeginLoad(), [saved], null);
        var original = Assert.Single(state.Items);
        await state.SetScanPreviewsAsync([same, other, variant, variant with { Id = "重复" }]);
        Assert.Equal(count + 1, state.Count);
        Assert.Contains(original, state.Items);
        Assert.Contains(state.Items, card => card.Summary == other);
        Assert.DoesNotContain(state.Items, card => card.Summary == same || card.Title == "重复");
        Assert.Equal(kind != "local", state.Items.Any(card => card.Summary == variant));
        var before = state.Items;
        await state.SetScanPreviewsAsync([other with { Genres = ["动画"] }, variant]);
        Assert.Same(before, state.Items);
        Assert.Empty(state.Edits!);

        var committed = other with { IsScanPreview = false, Id = "正式记录" };
        await state.CompleteAsync(state.BeginLoad(), [saved with { Genres = ["动画"] }, committed], "已刷新");
        await state.SetScanPreviewsAsync([]);
        Assert.Equal("已刷新", state.Notice);
        Assert.Equal(2, state.Count);
        Assert.Contains(original, state.Items);
        Assert.Contains(state.Items, card => card.Summary == committed);
        Assert.All(state.Items, card => Assert.False(card.Summary.IsScanPreview));
    }

    [Fact]
    public async Task LivePostersKeepTheSavedCardAndRestoreItOnCancellationOrLeave()
    {
        var state = new LibraryWallState();
        var saved = Show("已入库") with { SourceKind = "webdav", ShowPath = "/Series/", IsFavorite = true };
        var preview = Preview("新标题", "/Series/") with
        {
            SourceKind = "webdav", PosterPath = "source-123.jpg", EpisodeCount = 1
        };
        await state.CompleteAsync(state.BeginLoad(), [saved], null);
        var original = Assert.Single(state.Items);
        await state.SetScanPreviewsAsync([preview]);
        var updated = Assert.Single(state.Items);
        Assert.Same(saved, updated.Summary);
        Assert.Equal(saved.Id, state.OpenId(updated));
        Assert.Equal("12 集", updated.EpisodeLabel);
        Assert.Equal(1, state.FavoriteCount);
        Assert.Same(preview, updated.ArtworkOwner);
        await state.SetScanPreviewsAsync([preview with { Genres = ["动画"] }]);
        Assert.Same(updated, Assert.Single(state.Items));
        await state.SetScanPreviewsAsync([]);
        Assert.Same(original, Assert.Single(state.Items));
        await state.SetScanPreviewsAsync([preview]);
        state.Invalidate();
        Assert.Same(original, Assert.Single(state.Items));
        Assert.Same(original, Assert.Single(Assert.Single(state.Months).Cards));
    }

    [Fact]
    public async Task ScansNeverReplaceAnExistingChoiceOrBorrowAcrossRootsAndSources()
    {
        var state = new LibraryWallState();
        var saved = Show("已入库") with { ShowPath = @"D:\one\Show", LocalRoot = @"D:\one" };
        var preview = Preview("预览", saved.ShowPath!) with { PosterPath = @"D:\one\Show\poster.jpg", LocalRoot = saved.LocalRoot };
        await state.CompleteAsync(state.BeginLoad(), [saved], null);
        foreach (var unrelated in new[]
        {
            preview with { LibraryId = "elsewhere" }, preview with { SourceKind = "smb" },
            preview with { LocalRoot = @"D:\two" }, preview with { ShowPath = @"D:\one\other" }
        })
        {
            await state.SetScanPreviewsAsync([unrelated]);
            Assert.Same(saved, Assert.Single(state.Items, card => card.Summary.Id == saved.Id).ArtworkOwner);
        }
        await state.SetScanPreviewsAsync([preview]);
        Assert.Same(preview, Assert.Single(state.Items).ArtworkOwner);
        var committed = saved with { PosterPath = "manual.jpg" };
        await state.CompleteAsync(state.BeginLoad(), [committed], null);
        Assert.Same(committed, Assert.Single(state.Items).ArtworkOwner);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedCandidateRetriesOnlyBlankVisibleCardsWithMatchingResource(bool missingSeasonCover)
    {
        var state = new LibraryWallState();
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("library\n/Series/\nposter"));
        var key = Path.GetFullPath($"source-{Convert.ToHexString(hash.AsSpan(0, 16))}-{new string('A', 32)}");
        var saved = Show("已入库") with { SourceKind = "webdav", ShowPath = "/Series/", PosterPath = key + ".jpg" };
        var preview = saved with { Id = "临时", IsScanPreview = true, PosterPath = key + ".png" };
        if (missingSeasonCover)
            saved = saved with { PosterSeasonNumber = 2, DefaultPosterPath = saved.PosterPath, PosterPath = key + "-season.jpg" };
        await state.CompleteAsync(state.BeginLoad(), [saved], null);
        var initial = Assert.Single(state.Items);
        await state.SetScanPreviewsAsync([preview]);
        Assert.Same(initial, Assert.Single(state.Items));
        var missing = new HashSet<string> { saved.Id };
        await state.SetScanPreviewsAsync([preview with { PosterPath = key[..^1] + "B.jpg" }], missing);
        Assert.Same(initial, Assert.Single(state.Items));
        await state.SetScanPreviewsAsync([preview], missing);
        var retry = Assert.Single(state.Items);
        Assert.Same(saved, retry.Summary);
        Assert.Same(preview, retry.ArtworkOwner);
        await state.SetScanPreviewsAsync([preview]);
        Assert.Same(retry, Assert.Single(state.Items));
        await state.SetScanPreviewsAsync([]);
        Assert.Same(initial, Assert.Single(state.Items));
    }

    [Fact]
    public async Task FullRescanRejectsArtworkFromAReplacementAtTheSamePath()
    {
        var state = new LibraryWallState();
        var saved = Show("原记录") with { SourceKind = "webdav", ShowPath = "/Series/", Title = "Night" };
        var preview = saved with { Id = "临时", IsScanPreview = true, PosterPath = "source-123.jpg" };
        await state.CompleteAsync(state.BeginLoad(), [saved], null);
        var original = Assert.Single(state.Items);
        await state.SetScanPreviewsAsync([preview]);
        Assert.Same(preview, Assert.Single(state.Items).ArtworkOwner);
        foreach (var other in new[] { preview with { TmdbId = 82 }, preview with { TmdbId = null } })
        {
            await state.SetScanPreviewsAsync([other]);
            Assert.Same(original, Assert.Single(state.Items));
        }

        var unnamed = saved with { TmdbId = null };
        await state.CompleteAsync(state.BeginLoad(), [unnamed], null);
        var same = preview with { TmdbId = null, Title = " night " };
        await state.SetScanPreviewsAsync([same]);
        Assert.Same(same, Assert.Single(state.Items).ArtworkOwner);
        foreach (var other in new[] { preview, same with { Title = "别的节目" }, same with { Year = 2001 } })
        {
            await state.SetScanPreviewsAsync([other]);
            Assert.Same(unnamed, Assert.Single(state.Items).ArtworkOwner);
        }
    }

    [Fact]
    public async Task LiveArtworkFromSecondPartLeavesBothPlaybackTargetsIntact()
    {
        var state = new LibraryWallState();
        var target = LocalRoot("one");
        var first = Show("上篇") with { ShowPath = @"D:\one\A", LocalRoot = target.RootPath, SingleSeason = 1 };
        var second = first with { Id = "下篇", Title = "下篇", ShowPath = @"D:\one\B" };
        var preview = second with { Id = "临时", IsScanPreview = true, PosterPath = @"D:\one\B\poster.png" };
        await state.CompleteAsync(state.BeginLoad(), [first, second], null, [target]);
        await state.SetScanPreviewsAsync([preview with { TmdbId = second.TmdbId + 1 }]);
        Assert.Null(Assert.Single(state.Items).ArtworkOwner.PosterPath);
        await state.SetScanPreviewsAsync([preview]);
        var joined = Assert.Single(state.Items);
        Assert.Same(preview, joined.ArtworkOwner);
        Assert.Equal(first.Id, state.OpenId(joined));
        await state.SetCurrentScanOnlyAsync(true);
        var current = Assert.Single(state.Items);
        Assert.Null(current.Parts);
        Assert.Same(second, current.Summary);
        Assert.Same(preview, current.ArtworkOwner);
        Assert.Equal(second.Id, state.OpenId(current));
        await state.FilterAsync("下篇", LibraryWallSort.Title);
        Assert.Equal(second.Id, state.OpenId(Assert.Single(state.Items)));
    }

    [Fact]
    public async Task ClearingAndLeavingPreventPendingQueriesFromRestoringPreviews()
    {
        var state = new LibraryWallState();
        var preview = Preview("待入库", @"D:\one\A");
        var initial = state.BeginLoad();
        await state.SetScanPreviewsAsync([preview]);
        await state.SetScanPreviewsAsync([]);
        await state.CompleteAsync(initial, [], null);
        Assert.Empty(state.Items);
        await state.SetScanPreviewsAsync([preview]);
        var pending = state.FilterAsync("待", LibraryWallSort.Recent);
        await state.SetScanPreviewsAsync([]);
        Assert.False(await pending);
        Assert.Empty(state.Items);
        await state.SetScanPreviewsAsync([preview]);
        Assert.Single(state.Items);
        var refresh = state.BeginLoad();
        var search = state.FilterAsync("入库", LibraryWallSort.Title);
        state.Invalidate();
        Assert.False(await search);
        Assert.False(await state.CompleteAsync(refresh, [], null));
        Assert.Equal(0, state.Count);
        Assert.Empty(state.Items);
        await state.CompleteAsync(state.BeginLoad(), [], null);
        Assert.Empty(state.Items);
        Assert.True(await state.SetScanPreviewsAsync([preview]));
        Assert.Single(state.Items);
    }

    [Fact]
    public async Task SmallBatchesPatchOnlyChangedCardsAndLargeChangesUseOneReset()
    {
        var state = new LibraryWallState();
        var a = Preview("A", "/A/");
        var b = Preview("B", "/B/");
        var c = Preview("C", "/C/");
        var d = Preview("D", "/D/");
        await state.CompleteAsync(state.BeginLoad(), [], null);
        await state.SetScanPreviewsAsync([b, c, d]);
        var visible = state.Items.ToList();
        var retained = visible[1];
        await state.SetScanPreviewsAsync([a, b, c]);
        foreach (var edit in state.Edits!)
        {
            Assert.False(edit.Replace);
            if (edit.Card is null) visible.RemoveAt(edit.Index);
            else visible.Insert(edit.Index, edit.Card);
        }
        Assert.Equal(state.Items, visible);
        Assert.Same(retained, state.Items[2]);
        await state.SetScanPreviewsAsync([a, b with { PosterPath = "cover.jpg" }, c]);
        var replacement = Assert.Single(state.Edits!);
        Assert.True(replacement.Replace);
        Assert.Equal(1, replacement.Index);
        Assert.Same(state.Items[1], replacement.Card);
        await state.SetScanPreviewsAsync(Enumerable.Range(1, 2000).Select(i => Preview($"剧{i}", $"/{i}/")).ToArray());
        Assert.Null(state.Edits);
        Assert.Equal(2000, state.Count);
    }

    [Theory]
    [InlineData("", LibraryWallSort.Recent)]
    [InlineData("来信", LibraryWallSort.Title)]
    public async Task EarlyFiltersCannotConsumeStartupScopeOrBroadenScan(string keyword, LibraryWallSort sort)
    {
        var state = new LibraryWallState();
        var first = LocalRoot("one");
        var second = LocalRoot("two");
        LibraryShowSummary[] shows = [
            Show("雨夜来信") with { ShowPath = @"D:\one\A" },
            Show("深海来信") with { ShowPath = @"D:\two\B" },
            Show("冬日") with { ShowPath = @"D:\two\C" },
        ];
        var slow = state.BeginLoad();
        Assert.False(await state.FilterAsync(keyword, sort));
        Assert.False(state.ScopeReady);
        Assert.True(state.Loading);
        Assert.True(await state.CompleteAsync(slow, shows, null, [first, second], "two"));
        Assert.True(state.ScopeReady);
        Assert.Same(second, state.ScopedTarget);
        Assert.Equal(keyword.Length == 0 ? 2 : 1, state.Items.Count);
        Assert.All(state.Items, item => Assert.True(second.Contains(item.Summary)));
        Assert.True(await state.SelectAsync(null));
        Assert.True(await state.CompleteAsync(state.BeginLoad(), shows, null, [first, second], "two"));
        Assert.Null(state.ScopedTarget);
        Assert.Equal(keyword.Length == 0 ? 3 : 2, state.Items.Count);
    }

    [Fact]
    public async Task StaleCancelledAndFailedLoadsCannotConsumeInitialOrNewlySavedScope()
    {
        var state = new LibraryWallState();
        var first = LocalRoot("one");
        var second = LocalRoot("two");
        var cancelled = state.BeginLoad();
        state.Invalidate();
        var obsolete = state.BeginLoad();
        var failed = state.BeginLoad();
        Assert.False(await state.CompleteAsync(cancelled, [], null, [first], "one"));
        Assert.False(await state.CompleteAsync(obsolete, [], null, [first], "one"));
        Assert.True(state.Fail(failed));
        Assert.False(state.ScopeReady);
        Assert.True(await state.CompleteAsync(state.BeginLoad(), [], null, [first, second], "two"));
        Assert.Same(second, state.ScopedTarget);

        var stale = state.BeginLoad();
        state.FocusOnNextLoad("three");
        Assert.False(await state.CompleteAsync(stale, [], null, [first, second], "two"));
        Assert.False(await state.SelectAsync(first));
        Assert.False(state.ScopeReady);
        var added = LocalRoot("three");
        Assert.True(await state.CompleteAsync(state.BeginLoad(), [], null, [first, second, added], "two"));
        Assert.Same(added, state.ScopedTarget);
        Assert.True(state.ScopeReady);
        Assert.True(await state.CompleteAsync(state.BeginLoad(), [], null, [first, second], "two"));
        Assert.Null(state.ScopedTarget);
        Assert.False(await state.SelectAsync(added));
    }

    [Fact]
    public async Task SingleRemainingLibraryIsTheExplicitScanAndDefaultButtonTarget()
    {
        var state = new LibraryWallState();
        var first = LocalRoot("one");
        var second = LocalRoot("two");
        Assert.True(await state.CompleteAsync(state.BeginLoad(), [], null, [first, second], "two"));
        Assert.True(await state.CompleteAsync(state.BeginLoad(), [], null, [second], "two"));
        Assert.Same(second, state.ScopedTarget);
        Assert.True(await state.CompleteAsync(state.BeginLoad(), [], null, [first]));
        Assert.Null(state.Selected);
        Assert.Same(first, state.ScopedTarget);
        Assert.True(await state.CompleteAsync(state.BeginLoad(), [], null, []));
        Assert.Null(state.ScopedTarget);
        Assert.False(state.ScopeReady);
    }

    [Fact]
    public async Task DefaultScopeUsesTheConfiguredRootAndFallsBackToAllWhenMissing()
    {
        var first = new LibraryScanTarget("one", "library", UnUPlayer.App.Media.MediaSourceKind.Local,
            "本地", @"D:\Shows", "动画", LibraryScanMode.Anchor, "");
        var second = new LibraryScanTarget("two", "other", UnUPlayer.App.Media.MediaSourceKind.Local,
            "本地", @"D:\Other", "其他", LibraryScanMode.Anchor, "");
        var a = Show("甲") with { ShowPath = @"D:\Shows\A" };
        var b = Show("乙") with { ShowPath = @"D:\Other\B", LibraryId = "other" };
        var state = new LibraryWallState();
        Assert.True(await state.CompleteAsync(state.BeginLoad(), [a, b], null, [first, second], "two"));
        Assert.Same(second, state.Selected);
        Assert.Equal("乙", Assert.Single(state.Items).Title);
        Assert.True(await state.SelectAsync(null));
        Assert.True(await state.CompleteAsync(state.BeginLoad(), [a, b], null, [first, second]));
        Assert.Equal(2, state.Items.Count);
        Assert.True(await state.CompleteAsync(state.BeginLoad(), [a], null, [first], "two"));
        Assert.Null(state.Selected);
        Assert.Equal("甲", Assert.Single(state.Items).Title);
    }

    [Fact]
    public async Task LibraryFilterCombinesWithSearchAndSurvivesRuleChangesButNotRemoval()
    {
        var state = new LibraryWallState();
        static LibraryScanTarget Root(string id, string path) => new(id, "library",
            UnUPlayer.App.Media.MediaSourceKind.WebDav, "共享", path, id, LibraryScanMode.Nfo, "");
        var first = Root("1", "/A/");
        var second = Root("2", "/AB/");
        LibraryShowSummary[] shows = [
            Show("晴空") with { ShowPath = "/A/a/" },
            Show("晴空续集") with { ShowPath = "/AB/a/" },
            Show("雨夜") with { ShowPath = "/A/b/" },
        ];
        Assert.True(await state.CompleteAsync(state.BeginLoad(), shows, null, [first, second]));
        Assert.True(await state.SelectAsync(first));
        Assert.Equal(2, state.Items.Count);
        Assert.True(await state.FilterAsync("晴空", default));
        Assert.Equal("晴空", Assert.Single(state.Items).Title);
        var updated = Root("3", "/A/");
        Assert.True(await state.CompleteAsync(state.BeginLoad(), shows, null, [updated, second]));
        Assert.Same(updated, state.Selected);
        Assert.False(await state.SelectAsync(first));
        Assert.True(await state.CompleteAsync(state.BeginLoad(), [shows[1]], null, [second]));
        Assert.Null(state.Selected);
        Assert.Equal("晴空续集", Assert.Single(state.Items).Title);
    }

    [Fact]
    public async Task RefreshRejectsStaleSuccessAndFailureAndKeepsPreviousSnapshotOnError()
    {
        var state = new LibraryWallState();
        var first = state.BeginLoad();
        var second = state.BeginLoad();
        Assert.False(state.Fail(first));
        Assert.True(state.Loading);
        Assert.True(await state.CompleteAsync(second, [Show("最新")], "已更新"));
        Assert.False(await state.CompleteAsync(first, [Show("过期")], null));
        Assert.Equal("已更新", state.Notice);
        Assert.True(state.Fail(state.BeginLoad()));
        Assert.True(state.Failed);
        Assert.Equal("最新", Assert.Single(state.Items).Title);
        var late = state.BeginLoad();
        state.Invalidate();
        Assert.False(await state.CompleteAsync(late, [], null));
        Assert.False(state.Loading);
        Assert.Single(state.Items);
    }

    [Fact]
    public async Task NewSearchSupersedesOldQueryAndSurvivesReload()
    {
        var state = new LibraryWallState();
        var snapshot = Enumerable.Range(1, 5000).Select(n => Show($"番剧{n:D4}")).ToArray();
        await state.CompleteAsync(state.BeginLoad(), snapshot, null);
        var old = state.FilterAsync("番剧3", LibraryWallSort.Title);
        var current = state.FilterAsync("番剧4088", LibraryWallSort.Recent);
        Assert.False(await old);
        Assert.True(await current);
        Assert.Equal("番剧4088", Assert.Single(state.Items).Title);
        Assert.Equal(5000, state.Count);
        Assert.False(await state.FilterAsync(" 番剧4088 ", LibraryWallSort.Recent));
        var pending = state.FilterAsync("番剧0002", LibraryWallSort.Title);
        Assert.True(state.RefreshPending);
        state.Invalidate();
        Assert.False(await pending);
        Assert.True(await state.CompleteAsync(state.BeginLoad(), snapshot, null));
        Assert.Equal("番剧0002", Assert.Single(state.Items).Title);
        Assert.False(state.RefreshPending);
    }

    [Fact]
    public async Task FiltersAndSortReuseCardsUntilTheSnapshotChanges()
    {
        var state = new LibraryWallState();
        var one = Show("同名剧集") with { OriginalTitle = "summer", Year = 2024 };
        var two = Show("冬日") with { Year = 2025 };
        await state.CompleteAsync(state.BeginLoad(), [one, two], null);
        var card = state.Items.Single(item => item.Summary.Id == one.Id);
        await state.FilterAsync("sum", LibraryWallSort.Title);
        var result = state.Items;
        Assert.Same(card, Assert.Single(result));
        await state.FilterAsync("summer", LibraryWallSort.Title);
        Assert.Same(result, state.Items);
        await state.FilterAsync("", LibraryWallSort.YearDescending);
        Assert.Same(card, state.Items[1]);
        await state.CompleteAsync(state.BeginLoad(), [one with { Year = 2026 }, two], null);
        Assert.NotSame(card, state.Items[0]);
        Assert.Equal(2026, state.Items[0].Summary.Year);
    }

    [Theory]
    [InlineData(225, 198)]
    [InlineData(440, 172)]
    [InlineData(780, 146)]
    [InlineData(1600, 172)]
    public void TilesFitTheViewportAndPreservePosterProportions(int viewport, int target)
    {
        var (width, height) = LibraryWallState.TileSize(viewport, target);
        var columns = Math.Floor((viewport - 18) / width);
        Assert.True(columns >= 1);
        Assert.InRange(viewport - 18 - columns * width, 0, columns);
        Assert.InRange(Math.Abs((width - 12) * 1.5 - (height - 74)), 0, 0.5);
    }

    [Theory]
    [InlineData("https://lain.bgm.tv/pic/cover/l/123.jpg", true, true)]
    [InlineData("https://image.tmdb.org/t/p/w500/cover.jpg", false, true)]
    [InlineData("https://image.tmdb.org/t/p/w500/cover.jpg", true, false)]
    [InlineData("https://lain.bgm.tv.evil.example/pic/cover.jpg", true, false)]
    [InlineData("https://account@lain.bgm.tv/pic/cover.jpg", true, false)]
    [InlineData("http://localhost/file", false, false)]
    public void RefillOnlyAcceptsMatchingImageEndpoints(string url, bool bangumi, bool accepted) =>
        Assert.Equal(accepted, LibraryWallPosters.CanRefetch(url, bangumi));

    [Fact]
    public async Task WallRevalidatesRootAndCacheIdentityOnEveryBind()
    {
        var dir = TestFiles.CreateDirectory("wall-");
        try
        {
            var cache = Directory.CreateDirectory(Path.Combine(dir, "cache")).FullName;
            var series = Directory.CreateDirectory(Path.Combine(dir, "show")).FullName;
            var file = Path.Combine(series, "poster.jpg");
            File.WriteAllBytes(file, [1]);
            var show = Show("本地") with { ShowPath = series, LocalRoot = dir, PosterPath = file };
            Task<string?> Lookup(LibraryShowSummary record) =>
                LibraryWallPosters.FindAsync(record, cache, null, CancellationToken.None);
            Assert.Equal(file, await Lookup(show));
            Assert.Equal(file, await Lookup(show with { IsScanPreview = true }));
            Assert.Null(await Lookup(show with { IsScanPreview = true, ShowPath = cache }));
            Assert.Null(await Lookup(show with { LocalRoot = cache }));
            Assert.Null(await Lookup(show with { LocalRoot = null }));
            var newPath = Path.Combine(cache, "bangumi-42.webp");
            File.WriteAllBytes(newPath, [2]);
            var cached = show with { PosterPath = Path.Combine(cache, "bangumi-42.jpg") };
            Assert.Equal(newPath, await Lookup(cached));
            Assert.Null(await Lookup(cached with { BangumiSubjectId = 13 }));
            File.Delete(newPath);
            Assert.Null(await Lookup(cached));
        }
        finally { TestFiles.TryDeleteDirectory(dir); }
    }
}
