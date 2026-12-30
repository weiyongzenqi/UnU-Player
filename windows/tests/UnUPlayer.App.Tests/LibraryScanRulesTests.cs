using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryScanRulesTests
{
    [Fact]
    public void InfersSeasonNfoOnlyWhenDirectoryAndVideosAgree()
    {
        var hints = new[] { "示例番剧", "示例番剧", "示例番剧" };
        Assert.True(LibraryScanRules.CanInferSeasonNfoForShow(hints, "Season 2"));
        Assert.False(LibraryScanRules.CanInferSeasonNfoForShow(hints, "另一部 第2季"));
        Assert.False(LibraryScanRules.CanInferSeasonNfoForShow(hints, "2026年第2季度新番"));

        var matchingVideos = new[]
        {
            new MediaEntry("示例.S02E01.mkv", "/s/S01/1.mkv", false, 10, 0),
            new MediaEntry("示例.S02E02.mkv", "/s/S01/2.mkv", false, 10, 0),
        };
        var inferred = LibraryScanRules.InferSeasonNfoFromDirectoryAndVideos("示例 第二季", matchingVideos);
        Assert.Equal(new SeasonNfo(2, "第 2 季", null, null), inferred);

        var noSxx = new[] { new MediaEntry("示例 第1话.mkv", "/s/1.mkv", false, 10, 0) };
        Assert.Null(LibraryScanRules.InferSeasonNfoFromDirectoryAndVideos("示例 第二季", noSxx));
        Assert.Null(LibraryScanRules.InferSeasonNfoFromDirectoryAndVideos("示例", matchingVideos));
        Assert.Null(LibraryScanRules.InferSeasonNfoFromDirectoryAndVideos("2025年第2季度新番", matchingVideos));
        var mismatched = new[]
        {
            new MediaEntry("示例.S01E01.mkv", "/s/1.mkv", false, 10, 0),
            new MediaEntry("示例.S02E02.mkv", "/s/2.mkv", false, 10, 0),
        };
        Assert.Null(LibraryScanRules.InferSeasonNfoFromDirectoryAndVideos("示例 第二季", mismatched));
    }

    [Fact]
    public void AssignsStableUniqueEpisodeNumbersPreferringExplicitNumbers()
    {
        var assigned = LibraryScanRules.AssignStableEpisodeNumbers(
            candidates: [3, 3, null, 1, null, 2],
            preferred: [true, false, false, false, false, true]);
        // 首选 3 和 2 先占位，其次未重复的 3/1 按顺序占位，缺失与重复项从最大值之后递增。
        Assert.Equal([3, 4, 5, 1, 6, 2], assigned);

        Assert.Equal([1, 2, 3], LibraryScanRules.AssignStableEpisodeNumbers([null, null, null]));
        Assert.Equal([1, 2], LibraryScanRules.AssignStableEpisodeNumbers([1, 1]));
        Assert.Equal([0, 1], LibraryScanRules.AssignStableEpisodeNumbers([0, 0]));
        Assert.Empty(LibraryScanRules.AssignStableEpisodeNumbers([]));
        Assert.Throws<ArgumentException>(() =>
            LibraryScanRules.AssignStableEpisodeNumbers([1], [true, false]));
        Assert.Throws<ArgumentNullException>(() =>
            LibraryScanRules.AssignStableEpisodeNumbers(null!));
    }

    [Fact]
    public void ComputesMediaKeysPerSourceKind()
    {
        var localRoot = TestFiles.CreateDirectory("scan-rules-");
        try
        {
            var localVideo = Path.Combine(localRoot, "show", "01.mkv");
            Assert.Equal(MediaKeys.Local(localVideo),
                LibraryScanRules.ComputeMediaKey(MediaSourceKind.Local, null, localVideo));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(localRoot);
        }
        Assert.Equal("webdav:conn-1:/show/01.mkv",
            LibraryScanRules.ComputeMediaKey(MediaSourceKind.WebDav, "conn-1", "/show/01.mkv"));
        Assert.Null(LibraryScanRules.ComputeMediaKey(MediaSourceKind.WebDav, null, "/show/01.mkv"));
        Assert.Null(LibraryScanRules.ComputeMediaKey(MediaSourceKind.WebDav, "bad:id", "/show/01.mkv"));
        Assert.Null(LibraryScanRules.ComputeMediaKey(MediaSourceKind.WebDav, "a:/b", "/show/01.mkv"));
        Assert.False(MediaKeys.TryCreateWebDav("a:/b", "/show/01.mkv", out _));
        Assert.Null(LibraryScanRules.ComputeMediaKey(MediaSourceKind.WebDav, "conn\u0001", "/show/01.mkv"));
        Assert.Null(LibraryScanRules.ComputeMediaKey(MediaSourceKind.WebDav, "conn-1", "relative.mkv"));
        Assert.Null(LibraryScanRules.ComputeMediaKey(MediaSourceKind.WebDav, "conn-1", "/show/\u0001.mkv"));
        Assert.False(MediaKeys.TryParseWebDav("webdav:conn-1:/show/\u0001.mkv", out _, out _));
        Assert.False(MediaKeys.TryParseWebDav("webdav:" + new string('a', 129) + ":/show/01.mkv", out _, out _));
        Assert.Equal("smb:conn-1:/show/01.mkv",
            LibraryScanRules.ComputeMediaKey(MediaSourceKind.Smb, "conn-1", "/show/01.mkv"));
        Assert.Null(LibraryScanRules.ComputeMediaKey(MediaSourceKind.Smb, "conn-1", "/../secret.mkv"));
        Assert.Null(LibraryScanRules.ComputeMediaKey(MediaSourceKind.Jellyfin, "conn-1", "/show/01.mkv"));
        Assert.Null(LibraryScanRules.ComputeMediaKey(MediaSourceKind.Local, null, ""));
    }
}
