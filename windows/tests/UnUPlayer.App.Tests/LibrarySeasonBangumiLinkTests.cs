using System.IO.Compression;
using System.Text.Json;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibrarySeasonBangumiLinkTests : IDisposable
{
    private readonly List<string> _roots = [];

    public LibrarySeasonBangumiLinkTests()
    {
        SourcesStore.ResetForTests();
    }

    public void Dispose()
    {
        SourcesStore.ResetForTests();
        foreach (var root in _roots) TestFiles.TryDeleteDirectory(root);
    }

    private string NewRoot(string prefix)
    {
        var root = TestFiles.CreateDirectory(prefix);
        _roots.Add(root);
        SourcesStore.ResetForTests();
        SourcesStore.Configure(root);
        return root;
    }

    [Fact]
    public void PolicyResolvesPriorityAndDisabledBlocksShowFallback()
    {
        Assert.Equal(((long?)null, LibrarySeasonBangumiLinkPolicy.SourceDisabled),
            LibrarySeasonBangumiLinkPolicy.Resolve("disabled", "manual", 123, 456));
        Assert.Equal((123L, LibrarySeasonBangumiLinkPolicy.SourceManual),
            LibrarySeasonBangumiLinkPolicy.Resolve("confirmed", "manual", 123, 456));
        Assert.Equal((456L, LibrarySeasonBangumiLinkPolicy.SourceScanned),
            LibrarySeasonBangumiLinkPolicy.Resolve("confirmed", "auto", 123, 456));
        Assert.Equal((123L, LibrarySeasonBangumiLinkPolicy.SourceAuto),
            LibrarySeasonBangumiLinkPolicy.Resolve("confirmed", "auto", 123, null));
        Assert.Equal(((long?)null, LibrarySeasonBangumiLinkPolicy.SourceNone),
            LibrarySeasonBangumiLinkPolicy.Resolve("confirmed", "manual", -1, null));
        Assert.Equal(LibrarySeasonBangumiLinkPolicy.MaxOffset, LibrarySeasonBangumiLinkPolicy.NormalizeOffset(999_999));
        Assert.Equal(LibrarySeasonBangumiLinkPolicy.MinOffset, LibrarySeasonBangumiLinkPolicy.NormalizeOffset(-999_999));

        var show = new LibraryShowRecord(
            "show-1", "lib-1", "local", "folder", "/root/show", "示例", null, null, null, null, null,
            12345, null, null, null, [], [], [], 1, 777, null, null, 0, false);
        var blocked = Season(show, 1, LibrarySeasonBangumiLinkPolicy.SourceDisabled, null);
        Assert.Null(LibrarySeasonBangumiLinkPolicy.EffectiveSubjectId(show, blocked));
        var manual = Season(show, 1, LibrarySeasonBangumiLinkPolicy.SourceManual, new BangumiIni(888, 0));
        Assert.Equal(888L, LibrarySeasonBangumiLinkPolicy.EffectiveSubjectId(show, manual));
        var none = Season(show, 1, LibrarySeasonBangumiLinkPolicy.SourceNone, null);
        Assert.Equal(777L, LibrarySeasonBangumiLinkPolicy.EffectiveSubjectId(show, none));
    }

    [Fact]
    public void ManualDisableRestoreAndOffsetPersistAcrossRescanAndPlaybackBinding()
    {
        var root = NewRoot("season-link-store-");
        var mediaDir = Directory.CreateDirectory(Path.Combine(root, "media")).FullName;
        var (source, added) = SourcesStore.AddLocalFolder(mediaDir);
        Assert.True(added);
        var scanned = BuildScannedShow("/root/show", 400602, 2);
        var stored = SourcesStore.UpsertScannedShow(source.Id, "local", scanned);
        Assert.NotNull(stored);
        var showId = stored!.Id;
        var episodeKey = "local:/root/show/S1/01.mkv";

        Assert.True(SourcesStore.SetLibrarySeasonBangumiLink(showId, 1, 900001));
        Assert.False(SourcesStore.SetLibrarySeasonBangumiLink(showId, 1, 0));
        Assert.False(SourcesStore.SetLibrarySeasonBangumiLink("missing-show", 1, 900001));
        Assert.False(SourcesStore.SetLibrarySeasonBangumiLink(showId, 2, 900002));

        var manual = SourcesStore.GetLibraryShow(showId)!;
        var manualSeason = Assert.Single(manual.Seasons);
        Assert.Equal(new BangumiIni(900001, 2), manualSeason.Bangumi);
        Assert.Equal(LibrarySeasonBangumiLinkPolicy.SourceManual, manualSeason.BangumiLinkSource);
        Assert.Equal(400602L, manualSeason.ScannedBangumiSubjectId);
        Assert.Equal(900001L, manualSeason.OverrideBangumiSubjectId);
        Assert.Equal(2, manualSeason.BangumiLinkOffset);
        Assert.True(manualSeason.HasBangumiLinkOverride);
        var link = Assert.Single(SourcesStore.ListLibrarySeasonBangumiLinks());
        Assert.Equal(900001L, link.SubjectId);
        Assert.Equal(2L, link.BangumiOffset);
        Assert.Empty(SourcesStore.ListLibraryDisabledBangumiSeasonShowIds());

        // 重扫更新 bangumi.ini offset，但手动 subject 覆盖不能丢失。
        var rescanned = SourcesStore.UpsertScannedShow(source.Id, "local", BuildScannedShow("/root/show", 400602, 5));
        Assert.NotNull(rescanned);
        var rescannedSeason = Assert.Single(rescanned!.Seasons);
        Assert.Equal(new BangumiIni(900001, 5), rescannedSeason.Bangumi);
        Assert.Equal(LibrarySeasonBangumiLinkPolicy.SourceManual, rescannedSeason.BangumiLinkSource);
        Assert.Equal(400602L, rescannedSeason.ScannedBangumiSubjectId);

        // 手动偏移更新清空 TMDB 集照缓存与核对时间。
        var seeded = SourcesStore.ApplyLibraryTmdbEnrichmentChecked(
            showId, 12345, null, null, null, null,
            [new LibraryTmdbSeasonStillsUpdate(1, 4242, [new LibraryTmdbEpisodeStillUpdate(1, "/cache/still-s1e1.jpg")])]);
        Assert.Equal(LibraryScrapeApplyStatus.Applied, seeded.Status);
        var seededSeason = Assert.Single(SourcesStore.GetLibraryShow(showId)!.Seasons);
        Assert.Equal(4242, seededSeason.TmdbStillCheckedAtMs);
        Assert.Equal("/cache/still-s1e1.jpg", seededSeason.Episodes[0].TmdbStillPath);
        var episodeId = seededSeason.Episodes[0].Id;

        Assert.True(SourcesStore.UpdateLibrarySeasonBangumiOffset(showId, 1, -11));
        Assert.True(SourcesStore.UpdateLibrarySeasonBangumiOffset(showId, 1, -11));
        var offsetSeason = Assert.Single(SourcesStore.GetLibraryShow(showId)!.Seasons);
        Assert.Equal(-11, offsetSeason.BangumiLinkOffset);
        Assert.Equal(-11, offsetSeason.Bangumi!.Offset);
        Assert.Equal(0, offsetSeason.TmdbStillCheckedAtMs);
        Assert.Null(offsetSeason.Episodes[0].TmdbStillPath);
        Assert.Equal(episodeId, offsetSeason.Episodes[0].Id);

        // 节目级 Bangumi 匹配在未禁用时可作为第一季兜底，禁用后必须阻断。
        var bound = SourcesStore.FindPlaybackEpisode(episodeKey);
        Assert.NotNull(bound);
        Assert.Equal(900001L, bound!.Binding?.Id);
        Assert.Equal(-11, bound.Binding?.Offset);
        SourcesStore.ApplyLibraryScrape(showId, new LibraryScrapeUpdate(
            777, "示例番剧", null, null, null, null, null, null, null, [], [], ManualMatch: false));
        Assert.True(SourcesStore.DisableLibrarySeasonBangumiLink(showId, 1));
        var disabled = SourcesStore.GetLibraryShow(showId)!;
        var disabledSeason = Assert.Single(disabled.Seasons);
        Assert.Null(disabledSeason.Bangumi);
        Assert.Equal(LibrarySeasonBangumiLinkPolicy.SourceDisabled, disabledSeason.BangumiLinkSource);
        Assert.Equal(-11, disabledSeason.BangumiLinkOffset);
        Assert.Null(disabledSeason.OverrideBangumiSubjectId);
        Assert.Empty(SourcesStore.ListLibrarySeasonBangumiLinks());
        Assert.Equal(showId, Assert.Single(SourcesStore.ListLibraryDisabledBangumiSeasonShowIds()));
        var disabledPlayback = SourcesStore.FindPlaybackEpisode(episodeKey);
        Assert.NotNull(disabledPlayback);
        Assert.Null(disabledPlayback!.Binding);
        Assert.Null(disabledPlayback.ShowSubjectId);

        // 恢复 bangumi.ini：清除覆盖后回到扫描到的 subject 与偏移，同时保留 map 中的 show 级兜底。
        Assert.True(SourcesStore.ClearLibrarySeasonBangumiLink(showId, 1));
        Assert.False(SourcesStore.ClearLibrarySeasonBangumiLink(showId, 1));
        var restored = SourcesStore.GetLibraryShow(showId)!;
        var restoredSeason = Assert.Single(restored.Seasons);
        Assert.Equal(new BangumiIni(400602, -11), restoredSeason.Bangumi);
        Assert.Equal(LibrarySeasonBangumiLinkPolicy.SourceScanned, restoredSeason.BangumiLinkSource);
        Assert.False(restoredSeason.HasBangumiLinkOverride);
        Assert.Equal(400602L, Assert.Single(SourcesStore.ListLibrarySeasonBangumiLinks()).SubjectId);
        Assert.Empty(SourcesStore.ListLibraryDisabledBangumiSeasonShowIds());
        Assert.Equal(400602L, SourcesStore.FindPlaybackEpisode(episodeKey)!.Binding?.Id);
    }

    [Fact]
    public void ExportAndImportPreserveManualAndDisabledSeasonLinks()
    {
        var root = NewRoot("season-link-export-");
        var (source, added) = SourcesStore.AddWebDavSource("NAS", "https://nas.example/dav", "user", "secret");
        Assert.True(added);
        var target = LibraryScanTarget.Add(source, "/anime", "番剧库", LibraryScanMode.Nfo, ["poster.jpg"]);
        const string showPath = "/anime/Show";
        var imported = SourcesStore.ImportLibraryShows(source.Id, "webdav",
        [
            new LibraryImportShowWrite(
                "webdav", 12345, "Show", showPath, "测试番剧", null, 2024, null, null, null,
                null, null, Favorite: false, Hidden: false, ScannedAtMs: 1_700_000_000_000,
                BangumiSubjectId: null, PosterSource: null, PosterUrl: null, ScrapedAtMs: 0,
                MatchLocked: false, TmdbLocked: false, TmdbScrapedAtMs: 0,
                Seasons:
                [
                    SeasonWrite(1, showPath + "/Season 1", 456, 2),
                    SeasonWrite(2, showPath + "/Season 2", 457, -3),
                ],
                OverrideJson: null, OverrideUpdatedAtMs: 0),
        ]);
        var showId = imported[showPath].ShowId;
        Assert.True(SourcesStore.SetLibrarySeasonBangumiLink(showId, 1, 900001));
        Assert.True(SourcesStore.DisableLibrarySeasonBangumiLink(showId, 2));

        var exportPath = Path.Combine(root, "library-links.zip");
        var exported = LibraryExporter.ExportToFile(
            target,
            new LibraryExportOptions(IncludeImages: false, IncludePlayback: false,
                IncludeOverrides: true, IncludeBlocked: false),
            exportPath, Path.Combine(root, "cache"), root);
        Assert.Equal(1, exported.Shows);

        string dataJson;
        using (var archive = ZipFile.OpenRead(exportPath))
        {
            using var reader = new StreamReader(archive.GetEntry("data/library.json")!.Open());
            dataJson = reader.ReadToEnd();
        }
        var data = LibraryTransferCodec.DecodeData(dataJson) ?? throw new InvalidOperationException("导出数据无法解析");
        var exportedShow = Assert.Single(data.Shows!);
        Assert.Equal(456L, exportedShow.Seasons![0].BangumiId);
        Assert.Equal(457L, exportedShow.Seasons![1].BangumiId);
        Assert.Equal(2, exportedShow.Seasons[0].BangumiOffset);
        Assert.Equal(-3, exportedShow.Seasons[1].BangumiOffset);
        var links = exportedShow.BangumiLinks!;
        Assert.Equal(2, links.Count);
        Assert.Equal("tmdb-tv:12345:season:1", links[0].IdentityKey);
        Assert.Equal("CONFIRMED", links[0].State);
        Assert.Equal("MANUAL", links[0].Source);
        Assert.Equal(900001L, links[0].SubjectId);
        Assert.Equal("tmdb-tv:12345:season:2", links[1].IdentityKey);
        Assert.Equal("DISABLED", links[1].State);
        Assert.Equal("MANUAL", links[1].Source);
        Assert.Null(links[1].SubjectId);

        var importRoot = NewRoot("season-link-import-");
        var preview = LibraryImporter.ReadPreview(exportPath);
        var create = Assert.IsType<LibraryImportCreateCandidate>(preview.Candidate.Create);
        var outcome = LibraryImporter.Import(
            preview,
            new LibraryImportRequest(
                "导入库", new CreateLibraryConnection(create.Edit), null,
                new LibraryImportOptions(IncludeImages: false, IncludePlayback: false,
                    IncludeOverrides: true, IncludeBlocked: false, ScanAfterImport: false)),
            posterCacheDir: Path.Combine(importRoot, "cache", "library", "posters"));
        Assert.Equal(1, outcome.Shows);
        var newSource = Assert.Single(SourcesStore.ListSources());
        var newSummary = Assert.Single(SourcesStore.ListLibraryShows(newSource.Id));
        var record = SourcesStore.GetLibraryShow(newSummary.Id)!;
        var first = record.Seasons.Single(season => season.SeasonNumber == 1);
        Assert.Equal(new BangumiIni(900001, 2), first.Bangumi);
        Assert.Equal(LibrarySeasonBangumiLinkPolicy.SourceManual, first.BangumiLinkSource);
        Assert.Equal(456L, first.ScannedBangumiSubjectId);
        Assert.Equal(900001L, first.OverrideBangumiSubjectId);
        var second = record.Seasons.Single(season => season.SeasonNumber == 2);
        Assert.Null(second.Bangumi);
        Assert.Equal(LibrarySeasonBangumiLinkPolicy.SourceDisabled, second.BangumiLinkSource);
        Assert.Equal(457L, second.ScannedBangumiSubjectId);
        Assert.Null(second.OverrideBangumiSubjectId);
        Assert.Equal(-3, second.BangumiLinkOffset);
        var effective = Assert.Single(SourcesStore.ListLibrarySeasonBangumiLinks());
        Assert.Equal(900001L, effective.SubjectId);
        Assert.Equal(1, effective.SeasonNumber);
    }

    private static LibrarySeasonRecord Season(
        LibraryShowRecord show, int seasonNumber, string source, BangumiIni? bangumi) =>
        new LibrarySeasonRecord($"season-{seasonNumber}", show.Id, seasonNumber, "季", null, null, "/root/show",
            null, bangumi, [])
        {
            BangumiLinkSource = source,
        };

    private static LibraryImportSeasonWrite SeasonWrite(int number, string path, long bangumiId, int offset) =>
        new(number, path, $"第 {number} 季", 2024, null, bangumiId, offset,
        [
            new LibraryImportEpisodeWrite(1, "第1话", null, null, 2024, 24, null,
                path + "/01.mkv", "01.mkv", null, 123),
        ]);

    private static ScannedShow BuildScannedShow(string showPath, long bangumiId, int offset)
    {
        var seasonPath = showPath + "/S1";
        return new ScannedShow(
            ShowPath: showPath,
            FolderName: "示例番剧",
            Title: "示例番剧",
            OriginalTitle: null,
            Year: 2024,
            Plot: null,
            Rating: null,
            ReleaseDate: null,
            TmdbId: 12345,
            PosterPath: null,
            FanartPath: null,
            ClearlogoPath: null,
            Genres: [],
            Studios: [],
            Seasons:
            [
                new ScannedSeason(
                    SeasonNumber: 1,
                    Title: "第一季",
                    Year: 2024,
                    ReleaseDate: null,
                    SeasonPath: seasonPath,
                    SeasonPosterPath: null,
                    Bangumi: new BangumiIni(bangumiId, offset),
                    Episodes:
                    [
                        new ScannedEpisode(
                            1, 1, seasonPath + "/01.mkv", "01.mkv",
                            "local:" + seasonPath + "/01.mkv", null, 123,
                            "第一话", null, null, null, null, null),
                        new ScannedEpisode(
                            2, 2, seasonPath + "/02.mkv", "02.mkv",
                            "local:" + seasonPath + "/02.mkv", null, 456,
                            null, null, null, null, null, null),
                    ]),
            ],
            Complete: true,
            ScannedAtMs: 1_700_000_000_000);
    }
}
