using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryTransferTests : IDisposable
{
    private readonly List<string> _roots = [];

    public LibraryTransferTests()
    {
        SourcesStore.ResetForTests();
        PlaybackHistoryStore.ResetForTests();
    }

    public void Dispose()
    {
        SourcesStore.ResetForTests();
        PlaybackHistoryStore.ResetForTests();
        foreach (var root in _roots) TestFiles.TryDeleteDirectory(root);
    }

    private string NewRoot(string prefix)
    {
        var root = TestFiles.CreateDirectory(prefix);
        _roots.Add(root);
        SourcesStore.ResetForTests();
        SourcesStore.Configure(root);
        PlaybackHistoryStore.ResetForTests();
        PlaybackHistoryStore.LoadFrom(root);
        return root;
    }

    [Fact]
    public void ExportCryptoInteroperatesWithAndroidVectorAndRejectsWrongPassword()
    {
        const string token =
            "unu-export-sec:v1:EBESExQVFhcYGRobHB0eHzAxMjM0NTY3ODk6OxKZybzZPZRJzYcqyMQ0LL6yg1I7ZJ7b/xp9SmFP9pSzjK1yYduDJw==";
        Assert.Equal("secret-pässword-密码", LibraryExportCrypto.Unprotect("migrate-12345", token));

        var roundTrip = LibraryExportCrypto.Protect("migrate-12345", "secret-pässword-密码");
        Assert.StartsWith("unu-export-sec:v1:", roundTrip);
        Assert.Equal("secret-pässword-密码", LibraryExportCrypto.Unprotect("migrate-12345", roundTrip));
        Assert.Throws<InvalidOperationException>(() => LibraryExportCrypto.Unprotect("wrong-password", token));
        Assert.Throws<ArgumentException>(() => LibraryExportCrypto.Protect("short", "x"));
    }

    [Fact]
    public void ExportedLibraryRoundTripsIntoCleanWindowsDataRoot()
    {
        var root = NewRoot("library-transfer-export-");
        var cache = Path.Combine(root, "cache", "library", "posters");
        Directory.CreateDirectory(cache);
        const string password = "S3cret-Unique-Pw";
        const string exportPassword = "migrate-12345";
        var (source, added) = SourcesStore.AddWebDavSource("我的NAS", "https://nas.example/dav", "user", password);
        Assert.True(added);
        var target = LibraryScanTarget.Add(source, "/anime", "番剧库", LibraryScanMode.Nfo, ["poster.jpg"]);
        const string showPath = "/anime/Show";
        var imported = SourcesStore.ImportLibraryShows(source.Id, "webdav",
        [
            new LibraryImportShowWrite(
                "webdav", 12345, "Show", showPath, "测试番剧", "Test Show", 2024, "简介", 8.5, "2024-04-01",
                "动画,奇幻", "Studio", Favorite: true, Hidden: false, ScannedAtMs: 1_700_000_000_000,
                BangumiSubjectId: 999, PosterSource: "bangumi", PosterUrl: "https://img.example/poster.jpg",
                ScrapedAtMs: 1_700_000_001_000, MatchLocked: true, TmdbLocked: false, TmdbScrapedAtMs: 1_700_000_001_000,
                Seasons:
                [
                    new LibraryImportSeasonWrite(1, showPath + "/Season 1", "第一季", 2024, "2024-04-01", 456, 1,
                    [
                        new LibraryImportEpisodeWrite(1, "第1话", "第一集简介", "2024-04-01", 2024, 24, 8.0,
                            showPath + "/Season 1/01.mkv", "01.mkv",
                            $"webdav:{source.Id}:{showPath}/Season 1/01.mkv", 123456),
                        new LibraryImportEpisodeWrite(2, "第2话", null, "2024-04-08", 2024, 24, 7.5,
                            showPath + "/Season 1/02.mkv", "02.mkv",
                            $"webdav:{source.Id}:{showPath}/Season 1/02.mkv", 654321),
                    ]),
                ],
                OverrideJson: ShowOverrideJson.Encode(new ShowOverrideSettings
                {
                    DanmakuOpacity = 0.75,
                    DanmakuMatchPriority = "hash,tmdb",
                }),
                OverrideUpdatedAtMs: 1_700_000_002_000),
        ]);
        var showId = imported[showPath].ShowId;
        var show = SourcesStore.GetLibraryShow(showId) ?? throw new InvalidOperationException("测试番剧未写入");
        var episode = show.Seasons[0].Episodes[0];
        var posterPath = Path.Combine(cache, "tmdb-12345-poster.jpg");
        var fanartPath = Path.Combine(cache, "tmdb-12345-backdrop.jpg");
        var seasonPosterPath = Path.Combine(cache, "tmdb-12345-s1.jpg");
        File.WriteAllBytes(posterPath, [1, 2, 3, 4]);
        File.WriteAllBytes(fanartPath, [5, 6, 7]);
        File.WriteAllBytes(seasonPosterPath, [8, 9, 10]);
        SourcesStore.UpdateImportedShowArtwork(showId, posterPath, fanartPath);
        SourcesStore.UpdateImportedSeasonPoster(showId, 1, seasonPosterPath);
        var thumbPrefix = "source-" + ShaHex($"{source.Id}\n{showPath}\ns1e1") + "-";
        var thumbPath = Path.Combine(cache, thumbPrefix + new string('A', 32) + ".jpg");
        File.WriteAllBytes(thumbPath, [11, 12, 13]);
        SourcesStore.UpdateImportedEpisodeThumb(episode.Id, thumbPath);
        var episode2 = show.Seasons[0].Episodes[1];
        var stillPath = Path.Combine(cache, "tmdb-12345-s1e2.jpg");
        File.WriteAllBytes(stillPath, [14, 15, 16]);
        SourcesStore.UpdateImportedEpisodeTmdbStill(episode2.Id, stillPath);
        PlaybackHistoryStore.RecordWebDav(
            $"webdav:{source.Id}:{showPath}/Season 1/01.mkv", "测试番剧 · 第1话", 120, 1440);

        var exportPath = Path.Combine(root, "library-export.zip");
        var exported = LibraryExporter.ExportToFile(
            target,
            new LibraryExportOptions(
                IncludePassword: true, ExportPassword: exportPassword, IncludeImages: true,
                IncludePlayback: true, IncludeOverrides: true, IncludeBlocked: true),
            exportPath, cache, root);
        Assert.Equal(1, exported.Shows);
        Assert.Equal(2, exported.Episodes);
        Assert.Equal(5, exported.Images);
        Assert.True(File.Exists(exportPath));

        string manifestJson;
        string dataJson;
        var entryNames = new List<string>();
        using (var archive = ZipFile.OpenRead(exportPath))
        {
            foreach (var entry in archive.Entries) entryNames.Add(entry.FullName);
            manifestJson = ReadZipText(archive, "manifest.json");
            dataJson = ReadZipText(archive, "data/library.json");
        }
        Assert.Contains("images/online/online-" + showId + "/poster-", entryNames.Single(name => name.Contains("/poster-")));
        Assert.Contains(entryNames, name => name.StartsWith(
            "images/online/online-" + showId + "/season1-episode2-", StringComparison.Ordinal));
        Assert.Contains("images/ep/show-" + showId + "/s1e1.jpg", entryNames);
        Assert.DoesNotContain(password, dataJson, StringComparison.Ordinal);
        var manifest = LibraryTransferCodec.DecodeManifest(manifestJson) ?? throw new InvalidOperationException("manifest 无法解析");
        var data = LibraryTransferCodec.DecodeData(dataJson) ?? throw new InvalidOperationException("library 数据无法解析");
        Assert.Equal(LibraryExportManifest.CurrentFormatVersion, manifest.FormatVersion);
        Assert.True(manifest.Content!.IncludePassword);
        Assert.True(manifest.Content.HasImages);
        Assert.Equal("WEBDAV", data.Connection!.Type);
        Assert.Null(data.Connection.Password);
        Assert.StartsWith(LibraryExportCrypto.PasswordPrefix, data.Connection.PasswordEnvelope);
        Assert.Equal("/anime/", data.Library!.RootPath);
        var exportedShow = Assert.Single(data.Shows!);
        Assert.Equal(12345L, exportedShow.TmdbId);
        Assert.Equal(1L, exportedShow.IsFavorite);
        Assert.Equal(0L, exportedShow.IsHidden);
        Assert.Equal("动画,奇幻", exportedShow.Genres);
        Assert.Null(exportedShow.PosterPath);
        Assert.Equal(456L, exportedShow.Seasons![0].BangumiId);
        Assert.Equal(1, exportedShow.Seasons![0].BangumiOffset);
        Assert.Equal($"webdav:{source.Id}:{showPath}/Season 1/01.mkv",
            exportedShow.Seasons![0].Episodes![0].MediaKey);
        Assert.Null(exportedShow.Seasons![0].Episodes![0].ThumbPath);
        Assert.Equal(999L, exportedShow.OnlineMeta!.BangumiId);
        Assert.Equal("https://img.example/poster.jpg", exportedShow.OnlineMeta.RemotePosterUrl);
        Assert.Equal("MANUAL_BANGUMI", exportedShow.OnlineMeta.ScrapeSource);
        var link = Assert.Single(exportedShow.BangumiLinks!);
        Assert.Equal("tmdb-tv:12345:season:1", link.IdentityKey);
        Assert.Equal(456L, link.SubjectId);
        using (var overrideDoc = JsonDocument.Parse(exportedShow.OverrideJson!))
        {
            Assert.Equal(0.75, overrideDoc.RootElement.GetProperty("danmakuOpacity").GetDouble(), 3);
            var priority = overrideDoc.RootElement.GetProperty("danmakuMatchPriority");
            Assert.Equal(JsonValueKind.Array, priority.ValueKind);
            Assert.Equal(["hash", "tmdb"], priority.EnumerateArray().Select(item => item.GetString() ?? "").ToArray());
        }
        var playback = Assert.Single(data.Playback!);
        Assert.Equal(120_000L, playback.PositionMs);
        Assert.Equal(1_440_000L, playback.DurationMs);
        Assert.Equal(0L, playback.IsCompleted);
        Assert.Equal(12345L, playback.TmdbId);
        Assert.Equal(1L, playback.SeasonNumber);
        Assert.Equal(1L, playback.EpisodeNumber);
        Assert.Single(data.EpisodeProgress!);

        // 导入到全新数据根
        var importRoot = NewRoot("library-transfer-import-");
        var importCache = Path.Combine(importRoot, "cache", "library", "posters");
        var preview = LibraryImporter.ReadPreview(exportPath);
        Assert.Null(preview.Candidate.Reuse);
        var create = Assert.IsType<LibraryImportCreateCandidate>(preview.Candidate.Create);
        Assert.True(create.PasswordProtected);
        Assert.Equal("https://nas.example/dav", create.Edit.BaseUrl);
        Assert.Equal("user", create.Edit.Username);
        var outcome = LibraryImporter.Import(
            preview,
            new LibraryImportRequest(
                "导入库", new CreateLibraryConnection(create.Edit), exportPassword,
                new LibraryImportOptions(IncludeImages: true, IncludePlayback: true, IncludeOverrides: true,
                    IncludeBlocked: true, ScanAfterImport: false)),
            posterCacheDir: importCache);
        Assert.Equal(1, outcome.Shows);
        Assert.Equal(2, outcome.Episodes);
        Assert.Equal(1, outcome.PlaybackImported);
        Assert.Equal(1, outcome.PlaybackSkipped);
        Assert.False(outcome.PlaybackFailed);
        Assert.Equal(5, outcome.ImagesRestored);
        Assert.Equal(0, outcome.ImagesSkipped);
        Assert.False(outcome.ImagesFailed);

        var newSource = Assert.Single(SourcesStore.ListSources());
        Assert.Equal(MediaSourceKind.WebDav, newSource.Kind);
        Assert.Equal("https://nas.example/dav", newSource.Address);
        Assert.Equal(password, SourcesStore.GetWebDavSourceCredentials(newSource.Id)!.Password);
        var newTarget = Assert.Single(LibraryScanTarget.Load());
        Assert.Equal("导入库", newTarget.Name);
        Assert.Equal("/anime/", newTarget.RootPath);
        var importedSummary = Assert.Single(SourcesStore.ListLibraryShows(newSource.Id));
        Assert.Equal(12345L, importedSummary.TmdbId);
        Assert.True(importedSummary.IsFavorite);
        Assert.False(importedSummary.IsHidden);
        var record = SourcesStore.GetLibraryShow(importedSummary.Id)
            ?? throw new InvalidOperationException("导入番剧不存在");
        Assert.Equal(999L, record.BangumiSubjectId);
        Assert.Equal("https://img.example/poster.jpg", record.PosterUrl);
        Assert.Equal("bangumi", record.PosterSource);
        Assert.True(record.MatchLocked);
        Assert.Equal("测试番剧", record.Title);
        Assert.Equal("动画", record.Genres[0]);
        Assert.Equal("奇幻", record.Genres[1]);
        Assert.Equal(456L, record.Seasons[0].Bangumi!.Id);
        Assert.Equal(1, record.Seasons[0].Bangumi!.Offset);
        var importedEpisode = record.Seasons[0].Episodes[0];
        Assert.Equal($"webdav:{newSource.Id}:{showPath}/Season 1/01.mkv", importedEpisode.MediaKey);
        Assert.Equal("第1话", importedEpisode.Title);
        Assert.NotNull(record.PosterPath);
        Assert.True(File.Exists(record.PosterPath));
        Assert.NotNull(record.FanartPath);
        Assert.True(File.Exists(record.FanartPath));
        Assert.NotNull(record.Seasons[0].SeasonPosterPath);
        Assert.True(File.Exists(record.Seasons[0].SeasonPosterPath));
        Assert.NotNull(importedEpisode.ThumbPath);
        Assert.True(File.Exists(importedEpisode.ThumbPath));
        Assert.NotNull(RemoteLibraryArtwork.Resolve(importCache, importedEpisode.ThumbPath!, newSource.Id, showPath, "s1e1"));
        var importedEpisode2 = record.Seasons[0].Episodes[1];
        Assert.NotNull(importedEpisode2.TmdbStillPath);
        Assert.True(File.Exists(importedEpisode2.TmdbStillPath));
        Assert.NotNull(LibraryDetailPosterResolver.ResolveEpisodeStill(
            importedEpisode2.TmdbStillPath!, record, importedEpisode2, importRoot, importCache));
        var overrideSettings = SourcesStore.GetShowOverride(ShowOverrideIdentity.Tmdb(12345));
        Assert.NotNull(overrideSettings);
        Assert.Equal(0.75, overrideSettings!.DanmakuOpacity!.Value);
        Assert.Equal("hash,tmdb", overrideSettings.DanmakuMatchPriority);
        var history = Assert.Single(PlaybackHistoryStore.Snapshot());
        Assert.Equal($"webdav:{newSource.Id}:{showPath}/Season 1/01.mkv", history.Path);
        Assert.Equal(120d, history.Position);
        Assert.Equal(1440d, history.Duration);
        Assert.Equal("tmdb:12345", history.ShowOverrideKey);
    }

    [Fact]
    public void BlockedShowsRoundTripThroughExportedLibraryWithoutExportingHiddenShow()
    {
        var root = NewRoot("library-transfer-blocked-");
        var (source, added) = SourcesStore.AddWebDavSource("NAS", "https://nas.example/dav", "user", "secret");
        Assert.True(added);
        var target = LibraryScanTarget.Add(source, "/anime", "番剧库", LibraryScanMode.Nfo, ["poster.jpg"]);
        LibraryImportShowWrite Show(string path, string title) => new(
            "webdav", null, title, path, title, null, null, null, null, null,
            null, null, Favorite: false, Hidden: false, ScannedAtMs: 1_700_000_000_000,
            BangumiSubjectId: null, PosterSource: null, PosterUrl: null,
            ScrapedAtMs: 0, MatchLocked: false, TmdbLocked: false, TmdbScrapedAtMs: 0,
            Seasons: [], OverrideJson: null, OverrideUpdatedAtMs: 0);
        var imported = SourcesStore.ImportLibraryShows(source.Id, "webdav",
        [
            Show("/anime/Visible", "可见番剧"),
            Show("/anime/Blocked", "已屏蔽番剧"),
        ]);
        var blockedId = imported["/anime/Blocked"].ShowId;
        Assert.True(SourcesStore.BlockLibraryShow(blockedId));
        Assert.Single(SourcesStore.ListLibraryShows(source.Id));

        var exportPath = Path.Combine(root, "library-blocked.zip");
        var exported = LibraryExporter.ExportToFile(
            target,
            new LibraryExportOptions(IncludeImages: false, IncludePlayback: false,
                IncludeOverrides: false, IncludeBlocked: true),
            exportPath);
        Assert.Equal(1, exported.Shows);
        string dataJson;
        using (var archive = ZipFile.OpenRead(exportPath))
        {
            dataJson = ReadZipText(archive, "data/library.json");
        }
        var data = LibraryTransferCodec.DecodeData(dataJson) ?? throw new InvalidOperationException("library 数据无法解析");
        var blockedExport = Assert.Single(data.Blocked!);
        Assert.Equal("/anime/Blocked", blockedExport.ShowPath);
        Assert.Equal("已屏蔽番剧", blockedExport.Title);

        var importRoot = NewRoot("library-transfer-blocked-import-");
        var preview = LibraryImporter.ReadPreview(exportPath);
        var create = Assert.IsType<LibraryImportCreateCandidate>(preview.Candidate.Create);
        var outcome = LibraryImporter.Import(
            preview,
            new LibraryImportRequest(
                "导入屏蔽库", new CreateLibraryConnection(create.Edit), null,
                new LibraryImportOptions(IncludeImages: false, IncludePlayback: false,
                    IncludeOverrides: false, IncludeBlocked: true, ScanAfterImport: false)),
            posterCacheDir: Path.Combine(importRoot, "cache", "library", "posters"));
        Assert.Equal(1, outcome.Shows);
        var newSource = Assert.Single(SourcesStore.ListSources());
        var blocked = Assert.Single(SourcesStore.ListBlockedLibraryShows(newSource.Id));
        Assert.Equal("/anime/Blocked", blocked.ShowPath);
        Assert.Equal("已屏蔽番剧", blocked.Title);
        var visible = Assert.Single(SourcesStore.ListLibraryShows(newSource.Id));
        Assert.Equal("可见番剧", visible.Title);
    }

    [Fact]
    public void ImportsAndroidV3SampleWithOmittedDefaultsAndOnlineEpisodeText()
    {
        var root = NewRoot("library-transfer-android-");
        var cache = Path.Combine(root, "cache", "library", "posters");
        var zipPath = Path.Combine(root, "android-export.zip");
        const string exportPassword = "migrate-12345";
        const string connectionPassword = "Android-Pw-77";
        var envelope = LibraryExportCrypto.Protect(exportPassword, connectionPassword);
        var dataJson = $$"""
        {
          "connection": {
            "type": "WEBDAV",
            "name": "Android 连接",
            "baseUrl": "https://dav.example/dav/",
            "username": "alice",
            "passwordEnvelope": "{{envelope}}",
            "includePassword": true
          },
          "library": {
            "name": "安卓库",
            "rootPath": "/",
            "scanDepth": 8,
            "scanMode": "ANCHOR",
            "anchorFilenames": ["poster.jpg"]
          },
          "shows": [
            {
              "sourceKind": "WEBDAV",
              "tmdbId": 777,
              "folderName": "Show",
              "showPath": "/Show",
              "title": "安卓番剧",
              "isFavorite": 1,
              "seasons": [
                {
                  "seasonNumber": 1,
                  "seasonPath": "/Show/Season 1",
                  "bangumiId": 88,
                  "episodeCount": 1,
                  "episodes": [
                    {
                      "episodeNumber": 1,
                      "videoPath": "/Show/Season 1/01.mkv",
                      "videoName": "01.mkv",
                      "mediaKey": "webdav:old-conn:/Show/Season 1/01.mkv",
                      "fileSize": 42
                    }
                  ],
                  "onlineMeta": {
                    "seasonNumber": 1,
                    "scrapeSource": "BANGUMI",
                    "bangumiId": 88,
                    "episodes": [
                      {"episodeNumber": 1, "title": "在线标题", "plot": "在线简介", "aired": "2025-01-02"}
                    ],
                    "scrapedAt": 1700000005000
                  }
                }
              ],
              "onlineMeta": {
                "seasonNumber": 0,
                "scrapeSource": "MANUAL_BANGUMI",
                "bangumiId": 88,
                "remotePosterUrl": "https://img.example/remote.jpg",
                "posterSource": "BANGUMI",
                "title": "安卓番剧",
                "plot": "番剧简介",
                "rating": 9.1,
                "scrapedAt": 1700000005000
              },
              "bangumiLinks": [
                {
                  "identityKey": "tmdb-tv:777:season:1",
                  "subjectId": 88,
                  "state": "CONFIRMED",
                  "source": "AUTO",
                  "updatedAt": 1700000005000
                }
              ],
              "overrideJson": "{\"danmakuOpacity\":0.5,\"danmakuFontSize\":36,\"subtitleScale\":1.2}",
              "overrideUpdatedAt": 1700000006000,
              "exportShowCacheKey": "legacy-show-key",
              "exportOnlineCacheKey": "legacy-online-key"
            }
          ]
        }
        """;
        const string manifestJson = """
        {"exportedAt":1700000000000,"connection":{"type":"WEBDAV","name":"Android 连接"},"library":{"name":"安卓库","rootPath":"/","scanMode":"ANCHOR"},"content":{"shows":1,"episodes":1,"hasImages":true,"includePassword":true}}
        """;
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            PutZipText(archive, "manifest.json", manifestJson);
            PutZipText(archive, "data/library.json", dataJson);
            PutZipBytes(archive, "images/ep/legacy-show-key/s1e1.jpg", [1, 2, 3]);
            PutZipBytes(archive, "images/online/legacy-online-key/season1-episode1-still.jpg", [4, 5, 6, 7]);
            PutZipBytes(archive, "images/online/legacy-online-key/poster-cover.png", [8, 9]);
            PutZipBytes(archive, "images/online/legacy-online-key/fanart-bg.jpg", [10, 11]);
        }

        var preview = LibraryImporter.ReadPreview(zipPath);
        Assert.Equal(LibraryExportManifest.CurrentFormatVersion, preview.Manifest.FormatVersion);
        Assert.Null(preview.Candidate.Reuse);
        var create = Assert.IsType<LibraryImportCreateCandidate>(preview.Candidate.Create);
        Assert.True(create.PasswordProtected);
        Assert.Equal(string.Empty, create.Edit.Password);
        Assert.Equal("https://dav.example/dav", create.Edit.BaseUrl);
        var outcome = LibraryImporter.Import(
            preview,
            new LibraryImportRequest(
                "安卓导入库", new CreateLibraryConnection(create.Edit), exportPassword,
                new LibraryImportOptions(IncludeImages: true, IncludePlayback: true, IncludeOverrides: true,
                    IncludeBlocked: true, ScanAfterImport: false)),
            posterCacheDir: cache);
        Assert.Equal(1, outcome.Shows);
        Assert.Equal(1, outcome.Episodes);
        Assert.Equal(4, outcome.ImagesRestored);
        Assert.Equal(0, outcome.ImagesSkipped);
        Assert.False(outcome.ImagesFailed);

        var source = Assert.Single(SourcesStore.ListSources());
        Assert.Equal(connectionPassword, SourcesStore.GetWebDavSourceCredentials(source.Id)!.Password);
        var target = Assert.Single(LibraryScanTarget.Load());
        Assert.Equal("安卓导入库", target.Name);
        Assert.Equal(LibraryScanMode.Anchor, target.Mode);
        Assert.Equal("/", target.RootPath);
        var summary = Assert.Single(SourcesStore.ListLibraryShows(source.Id));
        Assert.Equal(777L, summary.TmdbId);
        Assert.True(summary.IsFavorite);
        var record = SourcesStore.GetLibraryShow(summary.Id) ?? throw new InvalidOperationException("导入番剧不存在");
        Assert.Equal(88L, record.BangumiSubjectId);
        Assert.True(record.MatchLocked);
        Assert.Equal("https://img.example/remote.jpg", record.PosterUrl);
        Assert.Equal("BANGUMI", record.PosterSource);
        var episode = record.Seasons[0].Episodes[0];
        Assert.Equal($"webdav:{source.Id}:/Show/Season 1/01.mkv", episode.MediaKey);
        Assert.Equal("在线标题", episode.Title);
        Assert.Equal("在线简介", episode.Plot);
        Assert.Equal("2025-01-02", episode.Aired);
        Assert.NotNull(record.PosterPath);
        Assert.True(File.Exists(record.PosterPath));
        Assert.NotNull(record.FanartPath);
        Assert.True(File.Exists(record.FanartPath));
        Assert.NotNull(episode.ThumbPath);
        Assert.NotNull(RemoteLibraryArtwork.Resolve(cache, episode.ThumbPath!, source.Id, "/Show", "s1e1"));
        var overrideSettings = SourcesStore.GetShowOverride(ShowOverrideIdentity.Tmdb(777));
        Assert.NotNull(overrideSettings);
        Assert.Equal(0.5, overrideSettings!.DanmakuOpacity!.Value);
        Assert.Equal(36, overrideSettings.DanmakuFontSize!.Value);
        Assert.Null(overrideSettings.DanmakuMatchPriority);
    }

    [Fact]
    public void AndroidSmbExportNormalizesShowPathForImagesAndUsesOnlineMetaTmdbIdentityForLinks()
    {
        var root = NewRoot("library-transfer-android-smb-");
        var (source, added) = SourcesStore.AddSmbSource("NAS SMB", @"\\nas\anime", "bob", "pw-77");
        Assert.True(added);
        var zipPath = Path.Combine(root, "android-smb.zip");
        var dataJson = """
        {
          "connection": {"type":"SMB","name":"NAS SMB","host":"nas","share":"anime","port":445,"username":"bob"},
          "library": {"name":"安卓SMB库","rootPath":"/","scanDepth":8,"scanMode":"ANCHOR"},
          "shows": [{
            "sourceKind": "SMB",
            "folderName": "Show",
            "showPath": "Show",
            "title": "安卓 SMB 番剧",
            "seasons": [{
              "seasonNumber": 1,
              "seasonPath": "Show/Season 1",
              "episodeCount": 1,
              "episodes": [{
                "episodeNumber": 1,
                "videoPath": "Show/Season 1/01.mkv",
                "videoName": "01.mkv",
                "mediaKey": "smb:old-conn:/Show/Season 1/01.mkv"
              }]
            }],
            "onlineMeta": {
              "seasonNumber": 0,
              "bangumiId": 88,
              "tmdbId": 777,
              "scrapedAt": 1700000005000
            },
            "bangumiLinks": [{
              "identityKey": "tmdb-tv:777:season:1",
              "subjectId": 88,
              "state": "CONFIRMED",
              "source": "AUTO",
              "updatedAt": 1700000005000
            }],
            "exportShowCacheKey": "legacy-show-key",
            "exportOnlineCacheKey": "legacy-online-key"
          }]
        }
        """;
        const string manifestJson = """
        {"formatVersion":3,"exportedAt":1700000000000,"connection":{"type":"SMB","name":"NAS SMB"},"library":{"name":"安卓SMB库","rootPath":"/","scanMode":"ANCHOR"},"content":{"shows":1,"episodes":1,"hasImages":true}}
        """;
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            PutZipText(archive, "manifest.json", manifestJson);
            PutZipText(archive, "data/library.json", dataJson);
            PutZipBytes(archive, "images/ep/legacy-show-key/s1e1.jpg", [1, 2, 3]);
            PutZipBytes(archive, "images/online/legacy-online-key/season1-episode1-still.jpg", [4, 5, 6, 7]);
            PutZipBytes(archive, "images/online/legacy-online-key/poster-cover.png", [8, 9]);
            PutZipBytes(archive, "images/online/legacy-online-key/fanart-bg.jpg", [10, 11]);
        }

        var cache = Path.Combine(root, "cache", "library", "posters");
        var preview = LibraryImporter.ReadPreview(zipPath);
        var reuse = Assert.IsType<LibraryImportReuseCandidate>(preview.Candidate.Reuse);
        Assert.Equal(source.Id, reuse.ConnectionId);
        var outcome = LibraryImporter.Import(
            preview,
            new LibraryImportRequest(
                "SMB 安卓导入库", new ReuseLibraryConnection(source.Id), null,
                new LibraryImportOptions(IncludeImages: true, IncludePlayback: false, IncludeOverrides: false,
                    IncludeBlocked: false, ScanAfterImport: false)),
            posterCacheDir: cache);
        Assert.Equal(1, outcome.Shows);
        Assert.Equal(4, outcome.ImagesRestored);
        Assert.Equal(0, outcome.ImagesSkipped);
        Assert.False(outcome.ImagesFailed);
        var summary = Assert.Single(SourcesStore.ListLibraryShows(source.Id));
        Assert.Equal("/Show", summary.ShowPath);
        Assert.Equal(777L, summary.TmdbId);
        Assert.Equal(88L, summary.BangumiSubjectId);
        var record = SourcesStore.GetLibraryShow(summary.Id)!;
        Assert.NotNull(record.PosterPath);
        Assert.True(File.Exists(record.PosterPath));
        Assert.True(PosterCacheDirectory.IsOwned(Path.GetFileName(record.PosterPath!)));
        Assert.NotNull(record.FanartPath);
        Assert.True(File.Exists(record.FanartPath));
        Assert.NotNull(record.Seasons[0].Episodes[0].ThumbPath);
        Assert.True(File.Exists(record.Seasons[0].Episodes[0].ThumbPath));
        Assert.Empty(Directory.EnumerateFiles(cache, "*.part"));
        var link = Assert.Single(SourcesStore.ListLibrarySeasonBangumiLinks());
        Assert.Equal(88L, link.SubjectId);
        Assert.Equal(1, link.SeasonNumber);
    }

    [Fact]
    public void SmbConnectionExportsAndImportsAsShareRoot()
    {
        var root = NewRoot("library-transfer-smb-");
        var (source, added) = SourcesStore.AddSmbSource("NAS SMB", @"\\nas\anime", "bob", "pw-77");
        Assert.True(added);
        var target = LibraryScanTarget.Add(source, "/", "SMB库", LibraryScanMode.Anchor, ["poster.jpg"]);
        SourcesStore.ImportLibraryShows(source.Id, "smb",
        [
            new LibraryImportShowWrite(
                "smb", null, "Show", "/Show", "SMB番剧", null, null, null, null, null, null, null,
                Favorite: false, Hidden: false, ScannedAtMs: 1_700_000_000_000, BangumiSubjectId: null,
                PosterSource: null, PosterUrl: null, ScrapedAtMs: 0, MatchLocked: false, TmdbLocked: false,
                TmdbScrapedAtMs: 0,
                Seasons:
                [
                    new LibraryImportSeasonWrite(1, "/Show", null, null, null, null, 0,
                    [
                        new LibraryImportEpisodeWrite(1, null, null, null, null, null, null,
                            "/Show/01.mkv", "01.mkv", $"smb:{source.Id}:/Show/01.mkv", 1),
                    ]),
                ],
                OverrideJson: null, OverrideUpdatedAtMs: 0),
        ]);
        var exportPath = Path.Combine(root, "smb-export.zip");
        var exported = LibraryExporter.ExportToFile(
            target,
            new LibraryExportOptions(IncludeImages: false, IncludePlayback: false),
            exportPath, Path.Combine(root, "cache"), root);
        Assert.Equal(1, exported.Shows);
        using (var archive = ZipFile.OpenRead(exportPath))
        {
            var data = LibraryTransferCodec.DecodeData(ReadZipText(archive, "data/library.json"))
                ?? throw new InvalidOperationException("SMB 导出数据无法解析");
            Assert.Equal("SMB", data.Connection!.Type);
            Assert.Equal("nas", data.Connection.Host);
            Assert.Equal("anime", data.Connection.Share);
            Assert.Equal(445, data.Connection.Port);
            Assert.Null(data.Connection.RequireEncryption);
            Assert.Equal("bob", data.Connection.Username);
            Assert.Equal("/", data.Library!.RootPath);
            Assert.Equal("ANCHOR", data.Library.ScanMode);
        }

        NewRoot("library-transfer-smb-import-");
        var preview = LibraryImporter.ReadPreview(exportPath);
        var create = Assert.IsType<LibraryImportCreateCandidate>(preview.Candidate.Create);
        Assert.Equal("SMB", create.Edit.Type);
        var outcome = LibraryImporter.Import(
            preview,
            new LibraryImportRequest(
                "SMB 导入库", new CreateLibraryConnection(create.Edit with { Password = "pw-77" }), null,
                new LibraryImportOptions(IncludeImages: false, IncludePlayback: false)),
            posterCacheDir: Path.Combine(root, "import-cache"));
        Assert.Equal(1, outcome.Shows);
        var newSource = Assert.Single(SourcesStore.ListSources());
        Assert.Equal(MediaSourceKind.Smb, newSource.Kind);
        Assert.Equal(@"\\nas\anime", newSource.Address);
        Assert.Equal("bob", newSource.Username);
        Assert.Equal("pw-77", SourcesStore.GetSmbSourceCredentials(newSource.Id)!.Password);
        var importedTarget = Assert.Single(LibraryScanTarget.Load());
        Assert.Equal("SMB 导入库", importedTarget.Name);
        Assert.Equal(LibraryScanMode.Anchor, importedTarget.Mode);
        var importedShow = Assert.Single(SourcesStore.ListLibraryShows(newSource.Id));
        var record = SourcesStore.GetLibraryShow(importedShow.Id) ?? throw new InvalidOperationException("SMB 番剧不存在");
        Assert.Equal($"smb:{newSource.Id}:/Show/01.mkv", record.Seasons[0].Episodes[0].MediaKey);
    }

    [Fact]
    public void ImportRejectsPlaintextPasswordAndRollsBackCreatedConnection()
    {
        var root = NewRoot("library-transfer-reject-");
        var badZip = Path.Combine(root, "plain-password.zip");
        using (var archive = ZipFile.Open(badZip, ZipArchiveMode.Create))
        {
            PutZipText(archive, "manifest.json",
                """{"formatVersion":3,"exportedAt":1,"connection":{"type":"WEBDAV","name":"c"},"library":{"name":"l","rootPath":"/","scanMode":"NFO"}}""");
            PutZipText(archive, "data/library.json",
                """{"connection":{"type":"WEBDAV","name":"c","baseUrl":"https://dav.example/dav","username":"u","password":"plain"},"library":{"name":"l","rootPath":"/","scanDepth":8,"scanMode":"NFO"},"shows":[]}""");
        }
        var error = Assert.Throws<InvalidDataException>(() => LibraryImporter.ReadPreview(badZip));
        Assert.Contains("未加密连接密码", error.Message);

        var data = new LibraryExportData
        {
            Connection = new ConnectionExport
            {
                Type = "WEBDAV", Name = "c", BaseUrl = "https://dav.example/dav", Username = "u",
            },
            Library = new LibraryExport { Name = "lib", RootPath = "/anime", ScanMode = "NFO" },
            Shows =
            [
                new ShowExport
                {
                    SourceKind = "WEBDAV", FolderName = "x", ShowPath = "/other/x", Title = "x",
                    Seasons = [],
                },
            ],
        };
        var candidate = LibraryImporter.ResolveConnectionCandidate(data, null);
        var preview = new LibraryImportPreview(
            string.Empty,
            new LibraryExportManifest
            {
                Connection = new ManifestConnection { Type = "WEBDAV", Name = "c" },
                Library = new ManifestLibrary { Name = "lib", RootPath = "/anime", ScanMode = "NFO" },
            },
            data, candidate);
        var request = new LibraryImportRequest(
            "测试库", new CreateLibraryConnection(candidate.Create!.Edit), null,
            new LibraryImportOptions(IncludeImages: false, IncludePlayback: false, IncludeOverrides: false,
                IncludeBlocked: false));
        var pathError = Assert.Throws<InvalidDataException>(() => LibraryImporter.Import(preview, request));
        Assert.Contains("不在媒体库根目录下", pathError.Message);
        Assert.Empty(SourcesStore.ListSources());
        Assert.Empty(LibraryScanTarget.Load());
    }

    [Fact]
    public void ImportRejectsDuplicateLibraryName()
    {
        var root = NewRoot("library-transfer-name-");
        var (source, _) = SourcesStore.AddWebDavSource("连接", "https://dav.example/dav", "u", "p");
        LibraryScanTarget.Add(source, "/anime", "已有库", LibraryScanMode.Nfo, []);
        var data = new LibraryExportData
        {
            Connection = new ConnectionExport
            {
                Type = "WEBDAV", Name = "c", BaseUrl = "https://dav.example/other", Username = "u",
            },
            Library = new LibraryExport { Name = "lib", RootPath = "/", ScanMode = "NFO" },
            Shows = [],
        };
        var candidate = LibraryImporter.ResolveConnectionCandidate(data, null);
        var preview = new LibraryImportPreview(
            string.Empty,
            new LibraryExportManifest
            {
                Connection = new ManifestConnection { Type = "WEBDAV", Name = "c" },
                Library = new ManifestLibrary { Name = "lib", RootPath = "/", ScanMode = "NFO" },
            },
            data, candidate);
        var request = new LibraryImportRequest(
            " 已有库 ", new CreateLibraryConnection(candidate.Create!.Edit), null,
            new LibraryImportOptions(IncludeImages: false, IncludePlayback: false, IncludeOverrides: false,
                IncludeBlocked: false));
        var error = Assert.Throws<InvalidOperationException>(() => LibraryImporter.Import(preview, request));
        Assert.Contains("同名媒体库", error.Message);
        Assert.Single(SourcesStore.ListSources());
    }

    [Fact]
    public void ImportedCacheWriteReplacesExistingFileAndCleansTempOnFailure()
    {
        var root = NewRoot("library-transfer-cache-write-");
        var cache = Path.Combine(root, "cache", "library", "posters");
        Directory.CreateDirectory(cache);
        var fileName = "source-" + new string('A', 32) + "-" + new string('B', 32) + ".jpg";
        var path = Path.Combine(cache, fileName);
        File.WriteAllBytes(path, [1, 2]);
        Assert.True(LibraryImporter.TryWriteCacheImage(
            cache, fileName, [3, 4, 5], CancellationToken.None, out var full, out var created));
        Assert.False(created);
        Assert.Equal(path, full);
        Assert.Equal(new byte[] { 3, 4, 5 }, File.ReadAllBytes(path));
        Assert.Empty(Directory.EnumerateFiles(cache, "*.part"));

        var collision = "source-" + new string('C', 32) + "-" + new string('D', 32) + ".jpg";
        Directory.CreateDirectory(Path.Combine(cache, collision));
        Assert.False(LibraryImporter.TryWriteCacheImage(
            cache, collision, [6], CancellationToken.None, out _, out _));
        Assert.Empty(Directory.EnumerateFiles(cache, "*.part"));
    }

    private static string ShaHex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));

    private static string ReadZipText(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name) ?? throw new InvalidOperationException($"缺少条目 {name}");
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void PutZipText(ZipArchive archive, string name, string text)
    {
        var entry = archive.CreateEntry(name);
        using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void PutZipBytes(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }
}
