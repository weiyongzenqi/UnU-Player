using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class RemoteDanmakuHashTests
{
    [Theory]
    [InlineData(@"\\nas\share\E1.mkv")]
    [InlineData("//nas/share/E1.mkv")]
    [InlineData(@"\\?\UNC\nas\share\E1.mkv")]
    [InlineData(@"\\.\UNC\nas\share\E1.mkv")]
    [InlineData("file://nas/share/E1.mkv")]
    public async Task DirectSharePathsCannotUseTheLocalFingerprint(string path)
    {
        var source = new DanmakuPlaybackSource("E1.mkv", path, path);
        var (key, fingerprint) = await DanmakuPlaybackLoader.ResolveManualMatchKeyAsync(source);
        Assert.Null(fingerprint);
        Assert.StartsWith("url:", key);
        Assert.DoesNotContain("nas", key);
        foreach (var allow in new[] { false, true })
        {
            var settings = new DanmakuSettings { AllowRemoteHash = allow, MatchPriority = "HASH" };
            Assert.Null(DanmakuPlaybackLoader.BuildRequest(source, settings,
                new DanmakuFileFingerprint(42, "old")).HashProvider);
        }
    }

    [Theory]
    [InlineData(DriveType.Network, false)]
    [InlineData(DriveType.Unknown, false)]
    [InlineData(DriveType.NoRootDirectory, false)]
    [InlineData(DriveType.Fixed, true)]
    [InlineData(DriveType.Removable, true)]
    public void OnlyKnownLocalDrivesAllowFingerprinting(DriveType type, bool expected) =>
        Assert.Equal(expected, DanmakuPlaybackLoader.IsLocalDrive(type));

    [Fact]
    public async Task ReadsOnlyPrefixRejectsTruncationAndHonorsCancellation()
    {
        using var stream = new MemoryStream(new byte[DanmakuFileHash.HashWindowBytes + 8]);
        const long size = 8L * 1024 * 1024 * 1024;
        var result = await RemoteDanmakuHash.ReadPrefixAsync(stream, size, default);
        Assert.Equal(size, result!.Value.Item1);
        Assert.Equal(DanmakuFileHash.HashWindowBytes, stream.Position);
        await Assert.ThrowsAsync<EndOfStreamException>(() => RemoteDanmakuHash.ReadPrefixAsync(stream, 9, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RemoteDanmakuHash.ReadPrefixAsync(stream, 8, new CancellationToken(true)));
    }

    [Fact]
    public async Task SmbHashRequiresPreparedFileAndValidMountIdentity()
    {
        var key = MediaKeys.Smb("id", "/节目/E1.mkv");
        var item = new PlayableMedia(@"\\nas\share\节目\E1.mkv", "显示标题", MediaSourceKind.Smb, key);
        var settings = new DanmakuSettings();
        DanmakuRequest Build(PlayableMedia media) =>
            DanmakuPlaybackLoader.BuildRequest(DanmakuPlaybackLoader.CreatePlaybackSource(media), settings);
        Assert.Null(Build(item).HashProvider);
        var prepared = item with { RemoteHashIdentity = RemoteDanmakuHash.Identity("id", @"\\nas\share", "user", "/节目/E1.mkv") };
        Assert.Null(Build(prepared).HashProvider);
        settings.AllowRemoteHash = true;
        settings.MatchPriority = "TMDB_PATH";
        Assert.Null(Build(prepared).HashProvider);
        settings.MatchPriority = "HASH";
        Assert.Null(Build(item).HashProvider);
        var request = Build(prepared);
        Assert.NotNull(request.HashProvider);
        Assert.Equal("E1.mkv", request.FileName);
        Assert.Equal("/节目/E1.mkv", request.UrlOrPath);
        Assert.Null(Build(prepared with { MediaKey = "smb:id:/../E1.mkv" }).HashProvider);
        Assert.Null(Build(prepared with { MediaKey = "smb:id:/E1.txt" }).HashProvider);
        Assert.Null(Build(prepared with { MediaKey = "webdav:id:/E1.mkv" }).HashProvider);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.HashProvider!(new CancellationToken(true)));
    }

    [Fact]
    public void DisablingAutoLoadLeavesManualSelectionAndRefreshAlone()
    {
        var remote = new DanmakuPlaybackSource("E1.mkv", "/E1.mkv") { RemoteHashIdentity = "prepared" };
        var local = new DanmakuPlaybackSource("E1.mkv", "E1.mkv", "E1.mkv");
        var started = new DanmakuSettings { AllowRemoteHash = true };
        var current = started.Clone();
        current.FontSize = 18;
        Assert.False(DanmakuPlaybackLoader.ShouldCancelAutoLoad(started, current, remote));
        current.AllowRemoteHash = false;
        Assert.True(DanmakuPlaybackLoader.ShouldCancelAutoLoad(started, current, remote));
        Assert.False(DanmakuPlaybackLoader.ShouldCancelAutoLoad(started, current, local));
        current.AllowRemoteHash = true;
        current.MatchPriority = "TMDB_PATH,TMDB_DATABASE";
        Assert.True(DanmakuPlaybackLoader.ShouldCancelAutoLoad(started, current, remote));
        current.MatchPriority = started.MatchPriority;
        current.Enabled = false;
        Assert.True(DanmakuPlaybackLoader.ShouldCancelAutoLoad(started, current, remote));
        Assert.True(DanmakuPlaybackLoader.ShouldCancelAutoLoad(started, current, local));
        Assert.False(DanmakuPlaybackLoader.ShouldCancelAutoLoad(null, current, remote));
    }
}
