using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LocalLibraryScannerTests
{
    [Fact]
    public async Task NfoModeScansShowMetadataSeasonsEpisodesAndBangumi()
    {
        var root = TestFiles.CreateDirectory("library-scan-nfo-");
        try
        {
            var show = Path.Combine(root, "示例番剧 (2024)");
            var season1 = Path.Combine(show, "Season 1");
            Directory.CreateDirectory(season1);
            File.WriteAllText(Path.Combine(show, "tvshow.nfo"), """
                <tvshow>
                    <title>示例番剧</title>
                    <originaltitle>Sample Anime</originaltitle>
                    <year>2024</year>
                    <tmdbid>12345</tmdbid>
                    <plot>简介内容</plot>
                    <rating>8.5</rating>
                    <releasedate>2024-04-01</releasedate>
                    <genre>科幻</genre>
                    <genre>冒险</genre>
                    <studio>Studio A</studio>
                </tvshow>
                """);
            File.WriteAllBytes(Path.Combine(show, "poster.jpg"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(show, "fanart.jpg"), [1]);
            File.WriteAllBytes(Path.Combine(show, "season01-poster.jpg"), [9]);
            File.WriteAllText(Path.Combine(season1, "season.nfo"), """
                <season>
                    <seasonnumber>1</seasonnumber>
                    <title>第一季</title>
                    <year>2024</year>
                    <releasedate>2024-04-01</releasedate>
                </season>
                """);
            File.WriteAllText(Path.Combine(season1, "bangumi.ini"), "[Bangumi]\nid=400602\noffset=2\n");
            File.WriteAllText(Path.Combine(season1, "示例 - 01.mkv"), "");
            File.WriteAllText(Path.Combine(season1, "示例 - 01.nfo"), """
                <episodedetails>
                    <title>第一话标题</title>
                    <plot>第一话剧情</plot>
                    <rating>7.5</rating>
                    <aired>2024-04-01</aired>
                    <episode>1</episode>
                    <runtime>24</runtime>
                </episodedetails>
                """);
            File.WriteAllBytes(Path.Combine(season1, "示例 - 01-thumb.jpg"), [4, 5]);
            File.WriteAllText(Path.Combine(season1, "示例 - 02.mkv"), "");

            var wrapper = Path.Combine(root, "新番合集");
            var otherShow = Path.Combine(wrapper, "另一部");
            Directory.CreateDirectory(otherShow);
            File.WriteAllText(Path.Combine(otherShow, "tvshow.nfo"),
                "<tvshow><title>另一部</title></tvshow>");
            var noNfo = Path.Combine(root, "随便视频");
            Directory.CreateDirectory(noNfo);
            File.WriteAllText(Path.Combine(noNfo, "video.mkv"), "");

            using var source = new LocalMediaSource(root, "本地库");
            var result = await LocalLibraryScanner.ScanAsync(source, new LibraryScanRequest(
                "lib-1",
                MediaSourceKind.Local,
                null,
                root));

            Assert.False(result.Stopped);
            Assert.Equal(2, result.Shows.Count);
            Assert.Empty(result.Errors);
            var scanned = Assert.Single(result.Shows, item => item.Title == "示例番剧");
            Assert.Equal("Sample Anime", scanned.OriginalTitle);
            Assert.Equal(2024, scanned.Year);
            Assert.Equal(12345, scanned.TmdbId);
            Assert.Equal("简介内容", scanned.Plot);
            Assert.Equal(8.5, scanned.Rating);
            Assert.Equal("2024-04-01", scanned.ReleaseDate);
            Assert.Equal(["科幻", "冒险"], scanned.Genres);
            Assert.Equal(["Studio A"], scanned.Studios);
            Assert.EndsWith("poster.jpg", scanned.PosterPath, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Path.Combine(show, "fanart.jpg"), scanned.FanartPath);
            Assert.True(scanned.Complete);
            var season = Assert.Single(scanned.Seasons);
            Assert.Equal(1, season.SeasonNumber);
            Assert.Equal("第一季", season.Title);
            Assert.Equal(2024, season.Year);
            Assert.EndsWith("season01-poster.jpg", season.SeasonPosterPath, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(new BangumiIni(400602, 2), season.Bangumi);
            Assert.Equal(2, season.Episodes.Count);
            Assert.Equal(1, season.Episodes[0].EpisodeNumber);
            Assert.Equal("第一话标题", season.Episodes[0].Title);
            Assert.Equal("第一话剧情", season.Episodes[0].Plot);
            Assert.Equal(7.5, season.Episodes[0].Rating);
            Assert.Equal("2024-04-01", season.Episodes[0].Aired);
            Assert.Equal(24, season.Episodes[0].Runtime);
            Assert.Equal(1, season.Episodes[0].SeasonNumber);
            Assert.EndsWith("示例 - 01-thumb.jpg", season.Episodes[0].ThumbPath, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("local:" + Path.GetFullPath(season.Episodes[0].VideoPath),
                season.Episodes[0].MediaKey);
            Assert.Equal(2, season.Episodes[1].EpisodeNumber);
            Assert.Null(season.Episodes[1].Title);

            var other = Assert.Single(result.Shows, item => item.Title == "另一部");
            Assert.Equal("另一部", other.FolderName);
            Assert.Empty(other.Seasons);
            Assert.Equal(2, result.FoundEpisodes);
            Assert.True(result.ScannedDirectories >= 5);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task NfoModeInfersSeasonAndMarksPartialShowIncomplete()
    {
        var root = TestFiles.CreateDirectory("library-scan-infer-");
        try
        {
            var show = Path.Combine(root, "示例番剧");
            var season2 = Path.Combine(show, "示例番剧 第2季");
            var season3 = Path.Combine(show, "Season 3");
            Directory.CreateDirectory(season2);
            Directory.CreateDirectory(season3);
            File.WriteAllText(Path.Combine(show, "tvshow.nfo"),
                "<tvshow><title>示例番剧</title></tvshow>");
            File.WriteAllText(Path.Combine(season2, "示例.S02E01.mkv"), "");
            File.WriteAllText(Path.Combine(season2, "示例.S02E02.mkv"), "");
            File.WriteAllText(Path.Combine(season3, "无季集号.mkv"), "");

            using var source = new LocalMediaSource(root, "本地库");
            var result = await LocalLibraryScanner.ScanAsync(source, new LibraryScanRequest(
                "lib-1",
                MediaSourceKind.Local,
                null,
                root));

            var scanned = Assert.Single(result.Shows);
            Assert.False(scanned.Complete);
            var season = Assert.Single(scanned.Seasons);
            Assert.Equal(2, season.SeasonNumber);
            Assert.Equal("第 2 季", season.Title);
            Assert.Equal([1, 2], season.Episodes.Select(item => item.EpisodeNumber));
            Assert.Contains(result.Errors, error => error.Message.Contains("season.nfo", StringComparison.Ordinal));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task AnchorModeUsesAnchorAndSeasonDirectoriesWithoutNfo()
    {
        var root = TestFiles.CreateDirectory("library-scan-anchor-");
        try
        {
            var showA = Path.Combine(root, "番剧A");
            Directory.CreateDirectory(showA);
            File.WriteAllBytes(Path.Combine(showA, "poster.jpg"), [1]);
            File.WriteAllBytes(Path.Combine(showA, "FanArt.JPG"), [1]);
            File.WriteAllBytes(Path.Combine(showA, "season01-poster.jpg"), [2]);
            File.WriteAllText(Path.Combine(showA, "番剧A - 01.mkv"), "");
            File.WriteAllText(Path.Combine(showA, "番剧A - 02.mkv"), "");

            var showB = Path.Combine(root, "番剧B");
            var bSeason1 = Path.Combine(showB, "第1季");
            var bSeason2 = Path.Combine(showB, "第2季");
            Directory.CreateDirectory(bSeason1);
            Directory.CreateDirectory(bSeason2);
            File.WriteAllBytes(Path.Combine(showB, "season02-poster.jpg"), [3]);
            File.WriteAllBytes(Path.Combine(bSeason1, "poster.jpg"), [4]);
            File.WriteAllBytes(Path.Combine(bSeason1, "fanart.jpg"), [5]);
            File.WriteAllText(Path.Combine(bSeason1, "B - 03.mkv"), "");
            File.WriteAllText(Path.Combine(bSeason2, "B - 01.mkv"), "");
            File.WriteAllText(Path.Combine(bSeason2, "B - 02.mkv"), "");

            using var source = new LocalMediaSource(root, "本地库");
            var result = await LocalLibraryScanner.ScanAsync(source, new LibraryScanRequest(
                "lib-1",
                MediaSourceKind.Local,
                null,
                root,
                Mode: LibraryScanMode.Anchor,
                AnchorFilenames: ["poster.jpg", "cover.jpg"]));

            Assert.False(result.Stopped);
            Assert.Empty(result.Errors);
            Assert.Equal(2, result.Shows.Count);

            var scannedA = Assert.Single(result.Shows, item => item.Title == "番剧A");
            Assert.EndsWith("poster.jpg", scannedA.PosterPath, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Path.Combine(showA, "FanArt.JPG"), scannedA.FanartPath);
            var seasonA = Assert.Single(scannedA.Seasons);
            Assert.Equal(1, seasonA.SeasonNumber);
            Assert.Equal([1, 2], seasonA.Episodes.Select(item => item.EpisodeNumber));
            Assert.Null(seasonA.Bangumi);
            Assert.EndsWith("season01-poster.jpg", seasonA.SeasonPosterPath, StringComparison.OrdinalIgnoreCase);

            var scannedB = Assert.Single(result.Shows, item => item.Title == "番剧B");
            Assert.Null(scannedB.PosterPath);
            Assert.Null(scannedB.FanartPath);
            Assert.Equal([1, 2], scannedB.Seasons.Select(item => item.SeasonNumber));
            var first = scannedB.Seasons[0];
            var second = scannedB.Seasons[1];
            Assert.Equal(Path.Combine(bSeason1, "poster.jpg"), first.SeasonPosterPath);
            Assert.Equal(Path.Combine(showB, "season02-poster.jpg"), second.SeasonPosterPath);
            Assert.Equal(3, Assert.Single(first.Episodes).EpisodeNumber);
            Assert.Equal([1, 2], second.Episodes.Select(item => item.EpisodeNumber));
            Assert.Null(second.Episodes[0].Title);
            Assert.Equal(5, result.FoundEpisodes);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task NfoModeFindsSeasonPosterInSeasonDirectoryIgnoringCase()
    {
        var root = TestFiles.CreateDirectory("library-scan-nfo-season-poster-");
        try
        {
            var show = Path.Combine(root, "示例番剧");
            var season = Path.Combine(show, "Season 1");
            Directory.CreateDirectory(season);
            File.WriteAllText(Path.Combine(show, "tvshow.nfo"),
                "<tvshow><title>示例番剧</title></tvshow>");
            File.WriteAllText(Path.Combine(season, "season.nfo"),
                "<season><seasonnumber>1</seasonnumber><title>第一季</title></season>");
            File.WriteAllBytes(Path.Combine(season, "Season01-Poster.JPG"), [1]);
            File.WriteAllText(Path.Combine(season, "示例 - 01.mkv"), "");

            using var source = new LocalMediaSource(root, "本地库");
            var result = await LocalLibraryScanner.ScanAsync(source, new LibraryScanRequest(
                "lib-1",
                MediaSourceKind.Local,
                null,
                root));

            Assert.Empty(result.Errors);
            var scanned = Assert.Single(result.Shows);
            var scannedSeason = Assert.Single(scanned.Seasons);
            Assert.Equal(Path.Combine(season, "Season01-Poster.JPG"), scannedSeason.SeasonPosterPath);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task NormalizesScanRootAndKeepsLiteralPercentInLocalFolderNames()
    {
        Assert.Equal(@"D:\", LocalLibraryScanner.NormalizeScanRootPath(@"D:\"));
        Assert.Equal("D:/", LocalLibraryScanner.NormalizeScanRootPath("D:/"));
        Assert.Equal("D:/", LocalLibraryScanner.NormalizeScanRootPath("D://"));
        Assert.Equal(@"D:\", LocalLibraryScanner.NormalizeScanRootPath(@"D:\\"));
        Assert.Equal(@"C:\", LocalLibraryScanner.NormalizeScanRootPath("C:"));
        Assert.Equal("/", LocalLibraryScanner.NormalizeScanRootPath("///"));
        Assert.Equal("/media/anime", LocalLibraryScanner.NormalizeScanRootPath("/media/anime/"));

        var root = TestFiles.CreateDirectory("library-scan-percent-");
        try
        {
            var show = Path.Combine(root, "100%25动画");
            Directory.CreateDirectory(show);
            File.WriteAllText(Path.Combine(show, "100%25 - 01.mkv"), "");

            using var source = new LocalMediaSource(root, "本地库");
            var result = await LocalLibraryScanner.ScanAsync(source, new LibraryScanRequest(
                "lib-1",
                MediaSourceKind.Local,
                null,
                root,
                Mode: LibraryScanMode.Anchor,
                AnchorFilenames: ["poster.jpg"]));

            Assert.False(result.Stopped);
            Assert.Empty(result.Errors);
            var scanned = Assert.Single(result.Shows);
            Assert.Equal("100%25动画", scanned.Title);
            Assert.Equal("100%25动画", scanned.FolderName);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
