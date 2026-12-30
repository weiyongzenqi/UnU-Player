using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaServerHistoryTests
{
    [Fact]
    public void PlaybackHistoryStoreRecordsAndReloadsMediaServerEntries()
    {
        var root = TestFiles.CreateDirectory("ms-history-");
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            var key = MediaServerHistoryKeys.MediaKey(MediaServerVendor.Jellyfin, "srv", "user", "item-1");
            PlaybackHistoryStore.RecordMediaServer(key, " 第一话 ", 120.0, 1440.0);
            var entry = PlaybackHistoryStore.Find(key);
            Assert.NotNull(entry);
            Assert.Equal("第一话", entry!.Title);
            Assert.Equal(PlaybackHistoryStore.JellyfinSourceKind, entry.SourceKind);
            Assert.Null(entry.ConnectionId);
            Assert.Equal("item-1", entry.EntryPath);
            Assert.True(entry.IsMediaServer);
            Assert.False(entry.IsWebDav);
            Assert.Equal(120.0, entry.Position);

            PlaybackHistoryStore.RecordMediaServer(key, "第一话", 130.0, 1440.0);
            Assert.Single(PlaybackHistoryStore.Snapshot());

            // 非稳定旧格式与本地 Record 均不得写入媒体服务器历史。
            PlaybackHistoryStore.RecordMediaServer("jellyfin:conn-1:item-1", "bad", 10, 100);
            PlaybackHistoryStore.Record(key, 10, 100);
            Assert.Single(PlaybackHistoryStore.Snapshot());

            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            var reloaded = PlaybackHistoryStore.Find(key);
            Assert.NotNull(reloaded);
            Assert.Equal(130.0, PlaybackHistoryStore.ComputeResumeSeconds(reloaded));
            Assert.Equal(PlaybackHistoryStore.JellyfinSourceKind, reloaded!.SourceKind);
            Assert.Equal("item-1", reloaded.EntryPath);

            PlaybackHistoryStore.Remove(key);
            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Empty(PlaybackHistoryStore.Snapshot());
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }


    [Fact]
    public void PlaybackHistoryPersistsShowOverrideKeyForLocalLibraryEntries()
    {
        var root = TestFiles.CreateDirectory("history-show-override-");
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            var path = Path.Combine(root, "episode.mkv");
            PlaybackHistoryStore.Record(path, 30, 120, "show:lib-1:/root/show");
            var entry = PlaybackHistoryStore.Find(path);
            Assert.NotNull(entry);
            Assert.Equal("show:lib-1:/root/show", entry!.ShowOverrideKey);
            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Equal("show:lib-1:/root/show", PlaybackHistoryStore.Find(path)!.ShowOverrideKey);

            // 更新时清除覆盖键，非法控制字符键被归一为 null。
            PlaybackHistoryStore.Record(path, 40, 120, "bad\u0001key");
            Assert.Null(PlaybackHistoryStore.Find(path)!.ShowOverrideKey);
            PlaybackHistoryStore.Record(path, 50, 120, "tmdb:123");
            Assert.Equal("tmdb:123", PlaybackHistoryStore.Find(path)!.ShowOverrideKey);
            // 未提供覆盖键时保留已有值。
            PlaybackHistoryStore.Record(path, 60, 120);
            Assert.Equal("tmdb:123", PlaybackHistoryStore.Find(path)!.ShowOverrideKey);
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void ResumePolicyReusesWatchThresholdsAndBounds()
    {
        Assert.Equal(0, PlaybackHistoryStore.ComputeResumeSeconds(2.0, 100.0));
        Assert.Equal(50.0, PlaybackHistoryStore.ComputeResumeSeconds(50.0, 100.0));
        Assert.Equal(0, PlaybackHistoryStore.ComputeResumeSeconds(90.0, 100.0));
        Assert.Equal(0, PlaybackHistoryStore.ComputeResumeSeconds(88.0, 100.0));
        Assert.Equal(120.0, PlaybackHistoryStore.ComputeResumeSeconds(120.0, null));
        Assert.Equal(PlaybackHistoryStore.MaxResumeSeconds, PlaybackHistoryStore.ComputeResumeSeconds(1e20, null));
        Assert.Equal(0L, PlaybackHistoryStore.ToMilliseconds(-5));
        Assert.Equal((long)(PlaybackHistoryStore.MaxResumeSeconds * 1000), PlaybackHistoryStore.ToMilliseconds(1e20));
    }

    [Fact]
    public void PlayerResumePrefersLocalHistoryAndFallsBackToBoundedServerProgress()
    {
        var root = TestFiles.CreateDirectory("ms-history-resume-");
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            var key = MediaServerHistoryKeys.MediaKey(MediaServerVendor.Jellyfin, "srv", "user", "item-1");
            var playable = new PlayableMedia(
                "https://media.example.test/jellyfin/Videos/item-1/stream.mkv",
                "测试",
                MediaSourceKind.Jellyfin,
                MediaKey: key,
                InitialPositionSeconds: 45);
            Assert.Equal(45.0, PlayerWindow.GetResumeSeconds(playable));
            Assert.Equal(0.0, PlayerWindow.GetResumeSeconds(playable with { InitialPositionSeconds = 2 }));

            PlaybackHistoryStore.RecordMediaServer(key, "测试", 120.0, 1440.0);
            Assert.Equal(120.0, PlayerWindow.GetResumeSeconds(playable with { InitialPositionSeconds = 45 }));

            PlaybackHistoryStore.RecordMediaServer(key, "测试", 1400.0, 1440.0);
            Assert.Equal(0.0, PlayerWindow.GetResumeSeconds(playable with { InitialPositionSeconds = 45 }));

            var legacy = playable with { MediaKey = "jellyfin:conn-1:item-1", InitialPositionSeconds = 45 };
            Assert.Equal(0.0, PlayerWindow.GetResumeSeconds(legacy));
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void RecordMediaServerSanitizesTitleAndRejectsMalformedKeys()
    {
        var root = TestFiles.CreateDirectory("ms-history-title-");
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            var key = MediaServerHistoryKeys.MediaKey(MediaServerVendor.Emby, "srv", "user", "item-2");
            PlaybackHistoryStore.RecordMediaServer(key, "   ", 20.0, 100.0);
            Assert.Equal("item-2", PlaybackHistoryStore.Find(key)!.Title);

            PlaybackHistoryStore.RecordMediaServer(key, "bad\nline", 25.0, 100.0);
            Assert.Equal("badline", PlaybackHistoryStore.Find(key)!.Title);
            Assert.Contains("badline", PlaybackHistoryStore.Find(key)!.Title);

            Assert.Null(MediaServerHistoryKeys.Parse("jellyfin:v2:bad:item-1"));
            Assert.Null(MediaServerHistoryKeys.Parse("jellyfin:v2:" + new string(' ', 43) + ":item-1"));
            Assert.Null(MediaServerHistoryKeys.Parse("jellyfin:v2:" + MediaServerHistoryKeys.ConnectionKey(MediaServerVendor.Jellyfin, "srv", "user") + ":bad\nitem"));
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void RecentMediaServerEntryValidationRequiresConsistentStableIdentity()
    {
        var key = MediaServerHistoryKeys.MediaKey(MediaServerVendor.Emby, "srv", "user", "item-1");
        PlaybackHistoryEntry Make(
            string sourceKind = PlaybackHistoryStore.EmbySourceKind,
            string entryPath = "item-1",
            string? connectionId = null,
            string path = "") => new()
            {
                Path = string.IsNullOrEmpty(path) ? key : path,
                Title = "有效条目",
                SourceKind = sourceKind,
                EntryPath = entryPath,
                ConnectionId = connectionId,
            };
        Assert.True(PlaybackHistoryStore.TryParseRecentMediaServerEntry(Make(), out var parsed));
        Assert.Equal("item-1", parsed.ItemId);
        Assert.False(PlaybackHistoryStore.TryParseRecentMediaServerEntry(Make(sourceKind: "jellyfin"), out _));
        Assert.False(PlaybackHistoryStore.TryParseRecentMediaServerEntry(Make(entryPath: "item-2"), out _));
        Assert.False(PlaybackHistoryStore.TryParseRecentMediaServerEntry(Make(connectionId: "conn-1"), out _));
        Assert.False(PlaybackHistoryStore.TryParseRecentMediaServerEntry(
            Make(path: "emby:conn-1:item-1"), out _));
    }

    [Fact]
    public void PlaybackHistoryStoreRejectsTamperedMediaServerEntries()
    {
        var root = TestFiles.CreateDirectory("ms-history-tampered-");
        try
        {
            var key = MediaServerHistoryKeys.MediaKey(MediaServerVendor.Emby, "srv", "user", "item-1");
            var json = $$"""
                {
                  "version": 1,
                  "entries": [
                    {
                      "path": "{{key}}",
                      "title": "有效条目",
                      "position": 30,
                      "duration": 100,
                      "updatedAtMs": 5,
                      "sourceKind": "emby",
                      "entryPath": "item-1"
                    },
                    {
                      "path": "{{key}}",
                      "title": "错误来源",
                      "updatedAtMs": 4,
                      "sourceKind": "jellyfin",
                      "entryPath": "item-1"
                    },
                    {
                      "path": "{{key}}",
                      "title": "错误条目",
                      "updatedAtMs": 3,
                      "sourceKind": "emby",
                      "entryPath": "item-2"
                    },
                    {
                      "path": "{{key}}",
                      "title": "携带连接 ID",
                      "updatedAtMs": 2,
                      "sourceKind": "emby",
                      "connectionId": "conn-1",
                      "entryPath": "item-1"
                    },
                    {
                      "path": "emby:conn-1:item-1",
                      "title": "旧格式",
                      "updatedAtMs": 1,
                      "sourceKind": "emby",
                      "entryPath": "item-1"
                    }
                  ]
                }
                """;
            File.WriteAllText(Path.Combine(root, "playback-history.json"), json);
            PlaybackHistoryStore.LoadFrom(root);
            var entry = Assert.Single(PlaybackHistoryStore.Snapshot());
            Assert.Equal("有效条目", entry.Title);
            Assert.True(entry.IsMediaServer);
            Assert.Equal(30.0, entry.Position);
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
