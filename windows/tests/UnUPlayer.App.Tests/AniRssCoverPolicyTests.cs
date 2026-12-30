using UnUPlayer.App.AniRss;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class AniRssCoverPolicyTests
{
    [Fact]
    public void FailedPathBypassesRepeatedHitsUntilAtomicReplacement()
    {
        var failures = new AniRssCoverFailures();
        failures.Record("bangumi-42.jpg");
        Assert.True(failures.ShouldRetry("BANGUMI-42.jpg"));
        Assert.True(failures.ShouldRetry("bangumi-42.jpg"));
        Assert.False(failures.ShouldRetry("bangumi-42.png"));
        failures.Published("bangumi-43.jpg");
        Assert.True(failures.ShouldRetry("bangumi-42.jpg"));
        failures.Published("BANGUMI-42.jpg");
        Assert.False(failures.ShouldRetry("bangumi-42.jpg"));
    }

    [Fact]
    public void FailedPathsExpireOldestFirstAndRepeatedFailuresRefreshTheirPlace()
    {
        var failures = new AniRssCoverFailures();
        for (var id = 1; id <= AniRssCoverFailures.Capacity; id++)
            failures.Record($"bangumi-{id}.jpg");
        failures.Record("BANGUMI-1.jpg");
        failures.Record("bangumi-999.jpg");
        Assert.True(failures.ShouldRetry("bangumi-1.jpg"));
        Assert.False(failures.ShouldRetry("bangumi-2.jpg"));
        Assert.True(failures.ShouldRetry("bangumi-3.jpg"));
        Assert.True(failures.ShouldRetry("bangumi-999.jpg"));
    }

    [Fact]
    public void SubscriptionCoverPrefersServerImageAndFallsBackToSchedulePoster()
    {
        var subscription = Subscription(42, "https://lain.bgm.tv/pic/cover/test.jpg");
        var request = AniRssCoverPolicy.ForSubscription(subscription, "https://schedule.example/fallback.jpg");
        Assert.NotNull(request);
        Assert.Equal(42, request!.Value.SubjectId);
        Assert.Equal("https://lain.bgm.tv/pic/cover/test.jpg", request.Value.PosterUrl);

        var missingServer = Subscription(42, null);
        var fallback = AniRssCoverPolicy.ForSubscription(missingServer, " https://schedule.example/fallback.jpg ");
        Assert.Equal("https://schedule.example/fallback.jpg", fallback!.Value.PosterUrl);

        var badServer = Subscription(42, "file:///tmp/a.jpg");
        var fallbackFromBad = AniRssCoverPolicy.ForSubscription(badServer, "https://schedule.example/fallback.jpg");
        Assert.Equal("https://schedule.example/fallback.jpg", fallbackFromBad!.Value.PosterUrl);

        Assert.Null(AniRssCoverPolicy.ForSubscription(Subscription(null, "https://img.example/a.jpg"), null));
        Assert.Null(AniRssCoverPolicy.ForSubscription(Subscription(42, "https://user:pass@img.example/a.jpg"), null));
        Assert.Null(AniRssCoverPolicy.ForSubscription(Subscription(42, "https://img.example/" + new string('a', 2048)), null));
        Assert.Null(AniRssCoverPolicy.ForSubscription(Subscription(42, "https://img.example/\u0001.jpg"), null));
        Assert.Null(AniRssCoverPolicy.ForSubscription(Subscription(42, "ftp://img.example/a.jpg"), null));
        Assert.Null(AniRssCoverPolicy.ForSubscription(Subscription(42, "https:///a.jpg"), null));
        Assert.Equal(
            "http://img.example/a.jpg",
            AniRssCoverPolicy.ForSubscription(Subscription(42, " http://img.example/a.jpg "), null)!.Value.PosterUrl);
        Assert.Null(AniRssCoverPolicy.Resolve(42, "https://img.example/bad\u0000.jpg", "file:///a.jpg"));
        Assert.Equal(
            "https://fallback.example/a.jpg",
            AniRssCoverPolicy.Resolve(42, "https://img.example/bad\u0000.jpg", "https://fallback.example/a.jpg")!.Value.PosterUrl);
    }

    [Fact]
    public void CandidateCoverSkipsUnverifiedCandidateAndRequiresFallbackPermission()
    {
        var verified = Candidate(true, "https://mikan.example/cover.jpg");
        var request = AniRssCoverPolicy.ForCandidate(
            42,
            verified,
            "https://schedule.example/fallback.jpg",
            fallbackAllowed: false);
        Assert.Equal("https://mikan.example/cover.jpg", request!.Value.PosterUrl);

        var verifiedNoCover = Candidate(true, null);
        Assert.Null(AniRssCoverPolicy.ForCandidate(42, verifiedNoCover, "https://schedule.example/fallback.jpg", false));
        var fallback = AniRssCoverPolicy.ForCandidate(
            42,
            verifiedNoCover,
            "https://schedule.example/fallback.jpg",
            fallbackAllowed: true);
        Assert.Equal("https://schedule.example/fallback.jpg", fallback!.Value.PosterUrl);

        var unverified = Candidate(false, "https://mikan.example/unverified.jpg");
        Assert.Null(AniRssCoverPolicy.ForCandidate(42, unverified, "https://schedule.example/fallback.jpg", false));
        var unverifiedFallback = AniRssCoverPolicy.ForCandidate(
            42,
            unverified,
            "https://schedule.example/fallback.jpg",
            fallbackAllowed: true);
        Assert.Equal("https://schedule.example/fallback.jpg", unverifiedFallback!.Value.PosterUrl);
        Assert.Null(AniRssCoverPolicy.ForCandidate(0, verified, null, true));
    }

    private static AniRssSubscription Subscription(long? subjectId, string? posterUrl) =>
        new("ani-1", subjectId, "测试番剧", "主组", true, "https://rss.example/main.xml", posterUrl);

    private static AniRssMikanCandidate Candidate(bool verified, string? coverUrl) =>
        new(
            "测试番剧",
            "https://mikanani.me/Home/Bangumi/100",
            verified ? "https://bgm.tv/subject/42" : null,
            verified ? 42 : null,
            100,
            "星期日",
            coverUrl,
            8.5,
            false,
            verified);
}
