using UnUPlayer.App.Media;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlaybackAndTracksTests
{
    [Fact]
    public void TrackListParserHandlesMpvNodeTree()
    {
        var node = new List<object?>
        {
            new Dictionary<string, object?>
            {
                ["id"] = 1L,
                ["type"] = "video",
                ["codec"] = "hevc",
                ["selected"] = true,
                ["default"] = true,
            },
            new Dictionary<string, object?>
            {
                ["id"] = 2L,
                ["type"] = "audio",
                ["title"] = "日语原声",
                ["lang"] = "jpn",
                ["codec"] = "aac",
                ["selected"] = true,
            },
            new Dictionary<string, object?>
            {
                ["id"] = 3L,
                ["type"] = "sub",
                ["lang"] = "chi",
                ["codec"] = "ass",
                ["external"] = true,
                ["external-filename"] = "D:/subs/a.ass",
                ["ff-index"] = 4L,
            },
        };
        var tracks = PlayerTrackListParser.Parse(node);
        Assert.Equal(3, tracks.Count);
        Assert.Equal("audio", tracks[1].Type);
        Assert.Equal("日语原声", tracks[1].Title);
        Assert.Contains("日语原声", tracks[1].DisplayLabel);
        Assert.Null(tracks[0].FfIndex);
        Assert.True(tracks[2].IsExternal);
        Assert.Equal("D:/subs/a.ass", tracks[2].ExternalPath);
        Assert.Equal(4, tracks[2].FfIndex);
        Assert.Contains("外挂", tracks[2].DisplayLabel);
        Assert.Empty(PlayerTrackListParser.Parse(null));
    }

    [Fact]
    public void TrackSelectionPolicyMatchesOnlyInternalSubtitleByStreamIndex()
    {
        var tracks = new List<PlayerTrackInfo>
        {
            new(1, "video", "", "", "h264", true, true, false, false, 0),
            new(2, "audio", "", "jpn", "aac", true, true, false, false, 1),
            new(3, "sub", "内嵌中文", "chi", "ass", false, false, false, false, 2),
            new(4, "sub", "外挂中文", "chi", "ass", false, false, true, false, 3),
            new(5, "audio", "", "eng", "aac", false, false, false, false, 4),
        };

        var matched = PlayerTrackSelectionPolicy.FindInternalSubtitleByStreamIndex(tracks, 2);
        Assert.NotNull(matched);
        Assert.Equal(3, matched!.Id);

        Assert.Null(PlayerTrackSelectionPolicy.FindInternalSubtitleByStreamIndex(tracks, 3));
        Assert.Null(PlayerTrackSelectionPolicy.FindInternalSubtitleByStreamIndex(tracks, 1));
        Assert.Null(PlayerTrackSelectionPolicy.FindInternalSubtitleByStreamIndex(tracks, 99));
        Assert.Null(PlayerTrackSelectionPolicy.FindInternalSubtitleByStreamIndex(tracks, null));
        Assert.Null(PlayerTrackSelectionPolicy.FindInternalSubtitleByStreamIndex(tracks, -1));

        var noFfIndex = new List<PlayerTrackInfo>
        {
            new(6, "sub", "", "chi", "ass", false, false, false, false, null),
        };
        Assert.Null(PlayerTrackSelectionPolicy.FindInternalSubtitleByStreamIndex(noFfIndex, 0));
    }

    [Fact]
    public void TrackPatternMatchesTitleOrLanguageAndDegradesSafely()
    {
        var japanese = new PlayerTrackInfo(1, "audio", "日语原声", "jpn", "aac", true, false, false, false);
        var chinese = new PlayerTrackInfo(2, "sub", "简体中文", "chi", "ass", false, false, false, false);
        var english = new PlayerTrackInfo(3, "sub", "English", "eng", "srt", false, false, false, false);
        var albumArt = new PlayerTrackInfo(4, "video", "简体", "chi", "mjpeg", false, false, false, true);

        Assert.True(PlayerTrackPattern.Matches(japanese, PlayerTrackPattern.DefaultAudioPattern));
        Assert.False(PlayerTrackPattern.Matches(japanese, PlayerTrackPattern.DefaultSubtitlePattern));
        Assert.True(PlayerTrackPattern.Matches(chinese, PlayerTrackPattern.DefaultSubtitlePattern));
        Assert.True(PlayerTrackPattern.Matches(english, "english|eng"));
        Assert.False(PlayerTrackPattern.Matches(chinese, " "));
        Assert.False(PlayerTrackPattern.Matches(chinese, "["));

        var tracks = new List<PlayerTrackInfo> { albumArt, english, chinese };
        var subtitle = PlayerTrackPattern.FindFirstMatch(tracks, "sub", PlayerTrackPattern.DefaultSubtitlePattern);
        Assert.NotNull(subtitle);
        Assert.Equal(2, subtitle!.Id);
        Assert.Null(PlayerTrackPattern.FindFirstMatch(tracks, "audio", PlayerTrackPattern.DefaultAudioPattern));
        Assert.Null(PlayerTrackPattern.FindFirstMatch(tracks, "sub", ""));

        // 超长 pattern 退化为字面子串匹配，不进入正则引擎。
        var literal = "简体" + new string('x', PlayerTrackPattern.MaxPatternLength + 10);
        Assert.False(PlayerTrackPattern.Matches(chinese, literal));
        var exactLong = new string('简', PlayerTrackPattern.MaxPatternLength + 10);
        Assert.False(PlayerTrackPattern.Matches(chinese, exactLong));
        Assert.True(PlayerTrackPattern.Matches(chinese, "简体中文"));
    }

    [Fact]
    public void ResumePositionSkipsNearStartAndCompletedEntries()
    {
        Assert.Equal(0, PlaybackHistoryStore.ComputeResumeSeconds(null));
        Assert.Equal(0, PlaybackHistoryStore.ComputeResumeSeconds(new PlaybackHistoryEntry { Position = 4, Duration = 1440 }));
        Assert.Equal(120, PlaybackHistoryStore.ComputeResumeSeconds(new PlaybackHistoryEntry { Position = 120, Duration = 1440 }));
        Assert.Equal(0, PlaybackHistoryStore.ComputeResumeSeconds(new PlaybackHistoryEntry { Position = 1300, Duration = 1440 }));
        Assert.Equal(0, PlaybackHistoryStore.ComputeResumeSeconds(new PlaybackHistoryEntry { Position = 1430, Duration = 1440 }));
        Assert.Equal(300, PlaybackHistoryStore.ComputeResumeSeconds(new PlaybackHistoryEntry { Position = 300 }));
    }

    [Fact]
    public void PlaybackHistoryStoreRecordsAndReloads()
    {
        var root = CreateTestDataDir();
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            PlaybackHistoryStore.Record("D:/videos/a.mp4", 42.5, 100.0);
            PlaybackHistoryStore.Record("D:/videos/b.mkv", 3.0, 60.0);
            PlaybackHistoryStore.Record("D:/videos/a.mp4", 55.0, 100.0);
            PlaybackHistoryStore.SaveNow();

            var entries = PlaybackHistoryStore.Snapshot();
            Assert.Equal(2, entries.Count);
            Assert.Equal("a", entries[0].Title);
            Assert.Equal(55.0, PlaybackHistoryStore.Find("D:/videos/a.mp4")!.Position);
            Assert.True(File.Exists(Path.Combine(root, "playback-history.json")));
            Assert.False(File.Exists(Path.Combine(root, "playback-history.json.part")));

            PlaybackHistoryStore.LoadFrom(root);
            Assert.Equal(2, PlaybackHistoryStore.Snapshot().Count);
            Assert.Equal(100.0, PlaybackHistoryStore.Find("D:/videos/a.mp4")!.Duration);

            PlaybackHistoryStore.Remove("D:/videos/b.mkv");
            Assert.Null(PlaybackHistoryStore.Find("D:/videos/b.mkv"));
            var beforeClear = PlaybackHistoryStore.ClearGeneration;
            PlaybackHistoryStore.Clear();
            Assert.True(PlaybackHistoryStore.ClearGeneration > beforeClear);
            PlaybackHistoryStore.SaveNow();
            Assert.Empty(PlaybackHistoryStore.Snapshot());
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Empty(PlaybackHistoryStore.Snapshot());
        }
        finally
        {
            CleanupTestDataDir(root);
        }
    }

    [Fact]
    public void PlaybackHistoryStoreRecordsWebDavEntriesWithStableKey()
    {
        var root = CreateTestDataDir();
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            var key = MediaKeys.WebDav("abc123", "/Anime/01.mp4");
            Assert.True(MediaKeys.TryParseWebDav(key, out var connectionId, out var entryPath));
            Assert.Equal("abc123", connectionId);
            Assert.Equal("/Anime/01.mp4", entryPath);
            Assert.False(MediaKeys.TryParseWebDav("https://host/a.mp4", out _, out _));

            PlaybackHistoryStore.RecordWebDav(key, " 第一集 ", 120.0, 1440.0);
            var caseVariant = MediaKeys.WebDav("abc123", "/anime/01.mp4");
            PlaybackHistoryStore.RecordWebDav(caseVariant, "小写路径", 10.0, 100.0);
            PlaybackHistoryStore.RecordWebDav(key, "第一集", 130.0, 1440.0);

            var entries = PlaybackHistoryStore.Snapshot();
            Assert.Equal(2, entries.Count);
            Assert.Equal(key, entries[0].Path);
            Assert.Equal("第一集", entries[0].Title);
            Assert.True(entries[0].IsWebDav);
            Assert.Equal("webdav", entries[0].SourceKind);
            Assert.Equal("abc123", entries[0].ConnectionId);
            Assert.Equal("/Anime/01.mp4", entries[0].EntryPath);
            Assert.Equal(130.0, PlaybackHistoryStore.Find(key)!.Position);
            Assert.Equal(10.0, PlaybackHistoryStore.Find(caseVariant)!.Position);
            Assert.Equal("小写路径", PlaybackHistoryStore.Find(caseVariant)!.Title);

            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            var reloaded = PlaybackHistoryStore.Find(key);
            Assert.NotNull(reloaded);
            Assert.Equal(130.0, reloaded!.Position);
            Assert.Equal("/Anime/01.mp4", reloaded.EntryPath);
            Assert.Equal(130.0, PlaybackHistoryStore.ComputeResumeSeconds(reloaded));

            PlaybackHistoryStore.Remove(key);
            Assert.Null(PlaybackHistoryStore.Find(key));
            Assert.NotNull(PlaybackHistoryStore.Find(caseVariant));
            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Null(PlaybackHistoryStore.Find(key));
            Assert.NotNull(PlaybackHistoryStore.Find(caseVariant));
        }
        finally
        {
            CleanupTestDataDir(root);
        }
    }

    [Fact]
    public void PlaybackHistoryStoreLoadsLegacyJsonAndRejectsTamperedRemoteEntries()
    {
        var root = CreateTestDataDir();
        try
        {
            var json = """
                {
                  "version": 1,
                  "entries": [
                    {
                      "path": "D:/videos/legacy.mp4",
                      "title": "legacy",
                      "position": 30,
                      "duration": 100,
                      "updatedAtMs": 3
                    },
                    null,
                    {
                      "path": "webdav:abc:/Anime/01.mp4",
                      "title": "valid",
                      "position": 12,
                      "duration": 100,
                      "updatedAtMs": 5,
                      "sourceKind": "webdav",
                      "connectionId": "abc",
                      "entryPath": "/Anime/01.mp4"
                    },
                    {
                      "path": "webdav:abc:/Anime/02.mp4",
                      "title": "bad-connection",
                      "updatedAtMs": 4,
                      "sourceKind": "webdav",
                      "connectionId": "other",
                      "entryPath": "/Anime/02.mp4"
                    },
                    {
                      "path": "webdav:abc:/Anime/03.mp4",
                      "title": "missing-kind",
                      "updatedAtMs": 4,
                      "connectionId": "abc",
                      "entryPath": "/Anime/03.mp4"
                    },
                    {
                      "path": "webdav:abc:/Anime/04.mp4",
                      "title": "trailing-space-kind",
                      "updatedAtMs": 4,
                      "sourceKind": "webdav ",
                      "connectionId": "abc",
                      "entryPath": "/Anime/04.mp4"
                    },
                    {
                      "path": "D:/videos/unknown.mp4",
                      "title": "unknown-kind",
                      "updatedAtMs": 2,
                      "sourceKind": "ftp"
                    },
                    {
                      "path": "webdav:abc:relative.mp4",
                      "title": "malformed-webdav",
                      "updatedAtMs": 1
                    }
                  ]
                }
                """;
            File.WriteAllText(Path.Combine(root, "playback-history.json"), json);
            PlaybackHistoryStore.LoadFrom(root);
            var entries = PlaybackHistoryStore.Snapshot();
            Assert.Equal(2, entries.Count);
            Assert.Equal("valid", entries[0].Title);
            Assert.True(entries[0].IsWebDav);
            Assert.Equal("legacy", entries[1].Title);
            Assert.False(entries[1].IsWebDav);
            Assert.Null(entries[1].SourceKind);
            Assert.NotNull(PlaybackHistoryStore.Find("D:/videos/legacy.mp4"));
            Assert.NotNull(PlaybackHistoryStore.Find("webdav:abc:/Anime/01.mp4"));
            Assert.Null(PlaybackHistoryStore.Find("webdav:abc:/Anime/02.mp4"));
            Assert.Null(PlaybackHistoryStore.Find("D:/videos/unknown.mp4"));
            Assert.Null(PlaybackHistoryStore.Find("webdav:abc:relative.mp4"));
        }
        finally
        {
            CleanupTestDataDir(root);
        }
    }

    [Fact]
    public void PlaybackHistoryStoreRejectsInvalidWebDavKeysAndKeepsLocalSeparate()
    {
        var root = CreateTestDataDir();
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            foreach (var bad in new[]
            {
                string.Empty,
                "https://host/x.mp4",
                "webdav:abc:no-leading-slash.mp4",
                "webdav::/x.mp4",
                "webdav:abc:",
            })
            {
                PlaybackHistoryStore.RecordWebDav(bad, "bad", 10, 100);
            }
            Assert.Empty(PlaybackHistoryStore.Snapshot());

            PlaybackHistoryStore.Record("webdav:abc:relative.mp4", 10, 100);
            Assert.Empty(PlaybackHistoryStore.Snapshot());
            PlaybackHistoryStore.Record("D:/videos/local.mp4", 20, 100);
            var remoteKey = MediaKeys.WebDav("abc123", "/Anime/part:01.mp4");
            PlaybackHistoryStore.RecordWebDav(remoteKey, "  ", 50, 200);
            var entries = PlaybackHistoryStore.Snapshot();
            Assert.Equal(2, entries.Count);
            Assert.Equal(remoteKey, entries[0].Path);
            Assert.Equal("/Anime/part:01.mp4", entries[0].Title);
            Assert.Equal("/Anime/part:01.mp4", entries[0].EntryPath);
            Assert.True(MediaKeys.TryParseWebDav(remoteKey, out var conn, out var path));
            Assert.Equal("abc123", conn);
            Assert.Equal("/Anime/part:01.mp4", path);
            Assert.False(MediaKeys.TryParseWebDav("webdav:abc:relative.mp4", out _, out _));
            Assert.NotNull(PlaybackHistoryStore.Find("D:/videos/local.mp4"));
            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Equal(2, PlaybackHistoryStore.Snapshot().Count);
            Assert.Equal(50.0, PlaybackHistoryStore.Find(remoteKey)!.Position);
            PlaybackHistoryStore.Clear();
            PlaybackHistoryStore.SaveNow();
        }
        finally
        {
            CleanupTestDataDir(root);
        }
    }

    [Fact]
    public void PlaybackHistoryStoreHandlesCorruptFileAndEntryLimit()
    {
        var root = CreateTestDataDir();
        try
        {
            File.WriteAllText(Path.Combine(root, "playback-history.json"), "{ not json");
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Empty(PlaybackHistoryStore.Snapshot());

            for (var i = 0; i < 305; i++)
            {
                PlaybackHistoryStore.Record($"D:/videos/v{i}.mp4", i + 10, 1440);
            }
            var snapshot = PlaybackHistoryStore.Snapshot();
            Assert.Equal(300, snapshot.Count);
            Assert.Equal("v304", snapshot[0].Title);
            Assert.DoesNotContain(snapshot, e => e.Title == "v0");
            PlaybackHistoryStore.SaveNow();
        }
        finally
        {
            CleanupTestDataDir(root);
        }
    }

    [Fact]
    public void PlaybackHistoryStoreRetriesAfterSaveFailure()
    {
        var root = CreateTestDataDir();
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            var path = Path.Combine(root, "playback-history.json");
            Directory.CreateDirectory(path);
            PlaybackHistoryStore.SaveNow();
            Assert.True(Directory.Exists(path));
            Assert.True(PlaybackHistoryStore.HasUnsavedChanges);
            Directory.Delete(path);
            PlaybackHistoryStore.SaveNow();
            Assert.False(PlaybackHistoryStore.HasUnsavedChanges);
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".part"));

            PlaybackHistoryStore.LoadFrom(root);
            PlaybackHistoryStore.Record("D:/videos/retry.mp4", 88.0, 120.0);
            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Equal(88.0, PlaybackHistoryStore.Find("D:/videos/retry.mp4")!.Position);
        }
        finally
        {
            CleanupTestDataDir(root);
        }
    }

    private static string CreateTestDataDir() => TestFiles.CreateDirectory("history-");

    private static void CleanupTestDataDir(string root) => TestFiles.TryDeleteDirectory(root);
}
