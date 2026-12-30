using System.Text.Json;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LocalEpisodeProgressTests
{
    private static PlayableMedia LibraryFile(string path) =>
        new(path, "同名", MediaSourceKind.Local, TmdbId: 321, SeasonNumber: 1, EpisodeNumber: 2, ShowOverrideKey: "tmdb:321");

    [Theory]
    [InlineData("S01E02.mkv", true)]
    [InlineData("a.S01E02.1080p.mkv", true)]
    [InlineData("番剧 s1e2.mp4", true)]
    [InlineData("S01E02-E03.mkv", false)]
    [InlineData("S01E02 - E03.mkv", false)]
    [InlineData("S01E02+03.mkv", false)]
    [InlineData("S01E02 E03.mkv", false)]
    [InlineData("S01E02 S01E03.mkv", false)]
    [InlineData("S01E02.5.mkv", false)]
    [InlineData("S00E02.mkv", false)]
    [InlineData("S01E01.mkv", false)]
    [InlineData("S01E0200.mkv", false)]
    [InlineData("bonus.mkv", false)]
    public void RejectsSpecialsAmbiguityAndAssignedFallbacks(string name, bool allowed)
    {
        var media = LibraryFile(Path.GetFullPath(name));
        Assert.Equal(allowed, LocalEpisodeKey.From(media).HasValue);
        Assert.Null(LocalEpisodeKey.From(media with { SourceKind = MediaSourceKind.Emby }));
        Assert.Null(LocalEpisodeKey.From(media with { ShowOverrideKey = "tmdb:2" }));
        Assert.Null(LocalEpisodeKey.From(media with { TmdbId = null }));
    }

    [Fact]
    public void ArchiveIsBoundedAndSnapshotsRemainStable()
    {
        var archive = new EpisodeProgressArchive();
        var path = Path.GetFullPath("Shelf");
        var entry = new PlaybackHistoryEntry
        {
            ShowOverrideKey = "tmdb:321", Position = 120, Duration = 1400,
        };
        for (var i = 0; i <= EpisodeProgressArchive.Capacity; i++)
        {
            entry.Path = Path.Combine(path, $"{i}.mkv");
            entry.UpdatedAtMs = i;
            archive.Archive(entry);
        }
        var before = archive.Snapshot();
        Assert.Equal(EpisodeProgressArchive.Capacity, before.Files.Count);
        Assert.Null(before.Find(Path.Combine(path, "0.mkv")));
        var key = Path.Combine(path, "1.mkv");
        archive.Remove(key.ToUpperInvariant());
        Assert.NotNull(before.Find(key));
        Assert.Null(archive.Snapshot().Find(key));
    }

    [Fact]
    public void ReplayedAnchorEpisodesSurviveTwoEvictionsAndReloadsAcrossSources()
    {
        var root = TestFiles.CreateDirectory("repeat-archive-");
        try
        {
            var folder = Path.Combine(root, "PrivateFolder");
            var file = Path.Combine(folder, "01.mkv");
            const string dav = "webdav:archive:/PrivateFolder/01.mkv";
            const string smb = "smb:archive:/PrivateFolder/01.mkv";
            void Reload()
            {
                PlaybackHistoryStore.SaveNow();
                PlaybackHistoryStore.LoadFrom(root);
            }
            void Evict(int pass)
            {
                for (var i = 0; i < 300; i++)
                    PlaybackHistoryStore.Record(Path.Combine(root, $"other-{pass}-{i}.mkv"), 15, 120);
                Reload();
                Assert.Equal(3, PlaybackHistoryStore.ProgressSnapshot().Archive.Files.Count);
                foreach (var path in Directory.GetFiles(root, "*.json"))
                {
                    var json = File.ReadAllText(path);
                    Assert.DoesNotContain("PrivateFolder", json);
                    Assert.DoesNotContain("PrivateTitle", json);
                    Assert.DoesNotContain("show:archive", json);
                }
            }
            PlaybackHistoryStore.LoadFrom(root);
            PlaybackHistoryStore.Record(file, 40, 600, $"show:archive:{folder}");
            PlaybackHistoryStore.RecordWebDav(dav, "PrivateTitle", 50, 600, "show:archive:/PrivateFolder");
            PlaybackHistoryStore.RecordSmb(smb, "PrivateTitle", 60, 600, "show:archive:/PrivateFolder");
            Evict(1);
            PlaybackHistoryStore.Record(file, 101, 600);
            PlaybackHistoryStore.RecordWebDav(dav, "PrivateTitle", 102, 600);
            PlaybackHistoryStore.RecordSmb(smb, "PrivateTitle", 103, 600);
            Reload();
            Evict(2);
            Assert.Equal(101, PlaybackHistoryStore.Find(file)!.Position);
            Assert.Equal(102, PlaybackHistoryStore.Find(dav)!.Position);
            Assert.Equal(103, PlaybackHistoryStore.Find(smb)!.Position);
            PlaybackHistoryStore.Remove(dav);
            Reload();
            Assert.Null(PlaybackHistoryStore.Find(dav));
            Assert.Equal(103, PlaybackHistoryStore.Find(smb)!.Position);
            PlaybackHistoryStore.Clear();
            Reload();
            Assert.False(PlaybackHistoryStore.HasHistory);
            Assert.Empty(Directory.GetFiles(root, "episode-progress-*.json"));
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    private static string MigrateArchive(string root, string file)
    {
        var archive = new EpisodeProgressArchive();
        archive.Archive(new PlaybackHistoryEntry { Path = file, Position = 78, Duration = 500, ShowOverrideKey = "tmdb:42" });
        var old = new PlaybackHistoryFile { EpisodeProgress = archive.Files };
        File.WriteAllText(Path.Combine(root, "playback-history.json"),
            JsonSerializer.Serialize(old, PlaybackHistoryJsonContext.Default.PlaybackHistoryFile));
        PlaybackHistoryStore.LoadFrom(root);
        Assert.Equal(78, PlaybackHistoryStore.Find(file)!.Position);
        PlaybackHistoryStore.SaveNow();
        PlaybackHistoryStore.LoadFrom(root);
        Assert.Equal(78, PlaybackHistoryStore.Find(file)!.Position);
        return Assert.Single(Directory.GetFiles(root, "episode-progress-*.json"));
    }

    [Fact]
    public void LockedArchiveCannotReviveDeletedProgressThroughAnotherPath()
    {
        var root = TestFiles.CreateDirectory("archive-id-delete-");
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            var first = LibraryFile(Path.Combine(root, "A", "S01E02.mkv"));
            var replacement = LibraryFile(Path.Combine(root, "B", "S01E02.mkv"));
            PlaybackHistoryStore.Record(first.Url, 41, 500, first.ShowOverrideKey, LocalEpisodeKey.From(first));
            PushOutOfRecent(root);
            var slot = Assert.Single(Directory.GetFiles(root, "episode-progress-*.json"));
            using (File.Open(slot, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                PlaybackHistoryStore.LoadFrom(root);
                PlaybackHistoryStore.Record(replacement.Url, 123, 500, replacement.ShowOverrideKey,
                    LocalEpisodeKey.From(replacement));
                PlaybackHistoryStore.SaveNow();
                PlaybackHistoryStore.LoadFrom(root);
                PlaybackHistoryStore.Remove(replacement.Url);
                PlaybackHistoryStore.SaveNow();
            }
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Null(PlaybackHistoryStore.FindLocalEpisode(first));
            Assert.Null(PlaybackHistoryStore.FindLocalEpisode(replacement));
            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Null(PlaybackHistoryStore.Find(first.Url));
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    private static void PushOutOfRecent(string root)
    {
        for (var i = 0; i < 301; i++)
            PlaybackHistoryStore.Record(Path.Combine(root, $"ordinary{i}.mp4"), 15, 500);
        PlaybackHistoryStore.SaveNow();
    }

    [Fact]
    public void DeferredReplayKeepsLatestPositionAfterClockRollback()
    {
        var path = Path.GetFullPath("S01E02.mkv");
        var hash = EpisodeProgressArchive.Hash(path);
        var key = new LocalEpisodeKey(321, 1, 2);
        var archive = new EpisodeProgressArchive();
        archive.Archive(new PlaybackHistoryEntry
        {
            Path = path, ShowOverrideKey = "tmdb:321", EpisodeKey = key,
            Position = 300, Duration = 500, UpdatedAtMs = 2000,
        });
        archive.RestoreDeferred(new PlaybackHistoryFile
        {
            DeferredEpisodes = System.Collections.Immutable.ImmutableDictionary<string, ArchivedEpisode>.Empty
                .Add(hash, new ArchivedEpisode(100, 0, 1000, null, null)),
        });

        var replayed = archive.Snapshot().Find(Path.GetFullPath("alternate/S01E02.mp4"), key);
        Assert.NotNull(replayed);
        Assert.Equal(100, replayed.Position);
        Assert.Equal(500, replayed.Duration);
        Assert.Equal(1000, replayed.UpdatedAtMs);
        Assert.Equal("tmdb:321", replayed.ShowOverrideKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LockedArchiveReconcilesOnlyKnownFilesAndPreservesIdentity(bool evictedBeforeUnlock)
    {
        var root = TestFiles.CreateDirectory("archive-replay-");
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            var media = LibraryFile(Path.Combine(root, "PrivateFolder", "S01E02.mkv"));
            var alternate = LibraryFile(Path.Combine(root, "other", "S01E02.mp4"));
            const string dav = "webdav:archive:/PrivateFolder/01.mkv";
            const string smb = "smb:archive:/PrivateFolder/01.mkv";
            var ordinary = Path.Combine(root, "ordinary-extra.mkv");
            PlaybackHistoryStore.Record(media.Url, 41, 500, media.ShowOverrideKey, LocalEpisodeKey.From(media));
            PlaybackHistoryStore.RecordWebDav(dav, "PrivateTitle", 42, 500, "show:archive:/PrivateFolder");
            PlaybackHistoryStore.RecordSmb(smb, "PrivateTitle", 43, 500, "tmdb:42");
            PushOutOfRecent(root);
            var slot = Assert.Single(Directory.GetFiles(root, "episode-progress-*.json"));
            using (File.Open(slot, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                PlaybackHistoryStore.LoadFrom(root);
                PlaybackHistoryStore.Record(media.Url, 101, 500);
                PlaybackHistoryStore.RecordWebDav(dav, "PrivateTitle", 102, 500);
                PlaybackHistoryStore.RecordSmb(smb, "PrivateTitle", 103, 500);
                PlaybackHistoryStore.Record(ordinary, 104, 500);
                if (evictedBeforeUnlock) PushOutOfRecent(root);
                PlaybackHistoryStore.SaveNow();
                PlaybackHistoryStore.LoadFrom(root);
                if (evictedBeforeUnlock)
                {
                    Assert.Null(PlaybackHistoryStore.Find(ordinary));
                    var json = File.ReadAllText(Path.Combine(root, "playback-history.json"));
                    Assert.DoesNotContain("PrivateFolder", json);
                    Assert.DoesNotContain("PrivateTitle", json);
                }
                PlaybackHistoryStore.SaveNow();
            }
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Equal(101, PlaybackHistoryStore.FindLocalEpisode(alternate)!.Position);
            Assert.Equal("tmdb:42", PlaybackHistoryStore.Find(smb)!.ShowOverrideKey);
            if (!evictedBeforeUnlock) PushOutOfRecent(root);
            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Equal(3, PlaybackHistoryStore.ProgressSnapshot().Archive.Files.Count);
            Assert.Null(PlaybackHistoryStore.Find(ordinary));
            Assert.Equal(101, PlaybackHistoryStore.FindLocalEpisode(alternate)!.Position);
            Assert.Equal(102, PlaybackHistoryStore.Find(dav)!.Position);
            Assert.Equal(103, PlaybackHistoryStore.Find(smb)!.Position);
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void FailureAfterWritingAnInactiveSlotKeepsEvenAnUnreadableActiveSlot()
    {
        var root = TestFiles.CreateDirectory("archive-rollback-");
        try
        {
            var main = Path.Combine(root, "playback-history.json");
            var slot = MigrateArchive(root, Path.Combine(root, "old.mkv"));
            PlaybackHistoryStore.ResetForTests();
            var original = File.ReadAllBytes(slot);
            var bytes = File.ReadAllBytes(main);
            var history = JsonSerializer.Deserialize(bytes, PlaybackHistoryJsonContext.Default.PlaybackHistoryFile)!;
            var storage = new EpisodeArchiveStorage();
            var other = Path.Combine(root, $"episode-progress-{1 - history.EpisodeArchive!.Slot}.json");
            using (File.Open(slot, FileMode.Open, FileAccess.Read, FileShare.None))
                storage.Load(main, history);

            // 清空后再写入新节目。旧槽已解锁，但只有主文件提交成功后才能回收。
            var replacement = new EpisodeProgressArchive();
            replacement.Archive(new PlaybackHistoryEntry
            {
                Path = Path.Combine(root, "new.mkv"), ShowOverrideKey = "tmdb:12", Position = 24, Duration = 500,
            });
            File.WriteAllText(other, "旧的非当前槽");
            using (File.Open(main, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var error = Record.Exception(() => storage.Publish(main,
                    new PlaybackHistoryFile { EpisodeProgress = replacement.Files }));
                Assert.True(error is IOException or UnauthorizedAccessException);
            }
            Assert.False(File.Exists(other));
            Assert.Equal(original, File.ReadAllBytes(slot));
            Assert.Equal(bytes, File.ReadAllBytes(main));
            storage.Publish(main, new PlaybackHistoryFile());
            Assert.False(File.Exists(slot));
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void RecentUpdatesReuseArchiveAndFailedCommitKeepsTheOldSnapshot()
    {
        var root = TestFiles.CreateDirectory("archive-write-");
        try
        {
            var file = Path.Combine(root, "old.mkv");
            var recent = Path.Combine(root, "recent.mkv");
            var slot = MigrateArchive(root, file);
            var bytes = File.ReadAllBytes(slot);
            using (File.Open(slot, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                for (var i = 1; i <= 3; i++)
                {
                    PlaybackHistoryStore.Record(recent, i * 15, 500);
                    PlaybackHistoryStore.SaveNow();
                    Assert.False(PlaybackHistoryStore.HasUnsavedChanges);
                    Assert.Equal(slot, Assert.Single(Directory.GetFiles(root, "episode-progress-*.json")));
                    Assert.Equal(bytes, File.ReadAllBytes(slot));
                }
            }
            var main = Path.Combine(root, "playback-history.json");
            using (File.Open(main, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                PlaybackHistoryStore.Remove(file);
                Assert.Null(PlaybackHistoryStore.Find(file));
                PlaybackHistoryStore.SaveNow();
                PlaybackHistoryStore.LoadFrom(root);
                Assert.Equal(78, PlaybackHistoryStore.Find(file)!.Position);
                Assert.Equal(45, PlaybackHistoryStore.Find(recent)!.Position);
            }
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void UnavailableArchiveDoesNotBlockRecentWritesAndCannotReviveClearedProgress()
    {
        var root = TestFiles.CreateDirectory("archive-read-");
        try
        {
            var file = Path.Combine(root, "old.mkv");
            var recent = Path.Combine(root, "recent.mkv");
            var slot = MigrateArchive(root, file);
            var bytes = File.ReadAllBytes(slot);
            using (File.Open(slot, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                PlaybackHistoryStore.LoadFrom(root);
                Assert.False(PlaybackHistoryStore.IsSaveBlocked);
                PlaybackHistoryStore.Record(recent, 33, 500);
                PlaybackHistoryStore.SaveNow();
            }
            Assert.Equal(bytes, File.ReadAllBytes(slot));
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Equal(33, PlaybackHistoryStore.Find(recent)!.Position);
            Assert.Equal(78, PlaybackHistoryStore.Find(file)!.Position);
            using (File.Open(slot, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                PlaybackHistoryStore.LoadFrom(root);
                PlaybackHistoryStore.Clear();
                PlaybackHistoryStore.SaveNow();
            }
            PlaybackHistoryStore.LoadFrom(root);
            Assert.False(PlaybackHistoryStore.HasHistory);
            Assert.Null(PlaybackHistoryStore.Find(file));
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task EvictedLibraryProgressSurvivesReloadAndRenameWithoutKeepingPaths()
    {
        var root = TestFiles.CreateDirectory("episode-archive-");
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            var original = LibraryFile(Path.Combine(root, "PrivateFolder", "S01E02.mkv"));
            var renamed = LibraryFile(Path.Combine(root, "新版", "新名.S01E02.mp4"));
            var completed = LibraryFile(Path.Combine(root, "PrivateFolder", "S01E03.mkv")) with { EpisodeNumber = 3 };
            PlaybackHistoryStore.Record(original.Url, 210, 1400, original.ShowOverrideKey, LocalEpisodeKey.From(original));
            PlaybackHistoryStore.Record(completed.Url, 1390, 1400, completed.ShowOverrideKey, LocalEpisodeKey.From(completed));
            const string dav = "webdav:archive:/PrivateFolder/Episode.mkv";
            const string smb = "smb:archive:/PrivateFolder/Episode.mkv";
            PlaybackHistoryStore.RecordWebDav(dav, "PrivateTitle", 75, 1400, "show:archive:/PrivateFolder");
            PlaybackHistoryStore.RecordSmb(smb, "PrivateTitle", 130, 1400, "tmdb:321");
            for (var i = 0; i < 301; i++)
                PlaybackHistoryStore.Record(Path.Combine(root, $"video{i}.mp4"), 10, 100);
            await PlaybackHistoryStore.SaveNowAsync();
            var json = File.ReadAllText(Path.Combine(root, "playback-history.json"));
            Assert.DoesNotContain("PrivateFolder", json);
            Assert.DoesNotContain("PrivateTitle", json);
            PlaybackHistoryStore.LoadFrom(root);
            var (recent, archive) = PlaybackHistoryStore.ProgressSnapshot();
            Assert.Equal(300, recent.Count);
            Assert.Equal(4, archive.Files.Count);
            var progress = new LocalEpisodeProgress(recent, archive);
            Assert.Equal(210, PlayerWindow.GetResumeSeconds(renamed));
            Assert.Equal(210, progress.Find(renamed.Url, LocalEpisodeKey.From(renamed))!.Position);
            Assert.Null(progress.Find(original.Url, new LocalEpisodeKey(33, 1, 2)));
            Assert.Equal("已看完", LocalEpisodeProgress.Label(progress.Find(completed.Url, LocalEpisodeKey.From(completed))));
            Assert.Equal(75, archive.FindRemote(dav, "webdav", "archive")!.Position);
            Assert.Null(archive.FindRemote(dav, "smb", "archive"));
            Assert.Null(archive.FindRemote(dav, "webdav", "other"));
            Assert.Null(PlaybackHistoryStore.Find(dav.ToLowerInvariant()));
            Assert.Equal(130, PlaybackHistoryStore.Find(smb)!.Position);
            PlaybackHistoryStore.Record(renamed.Url, 400, 1400, renamed.ShowOverrideKey, LocalEpisodeKey.From(renamed));
            Assert.Equal(400, PlayerWindow.GetResumeSeconds(original));
            PlaybackHistoryStore.Remove(renamed.Url);
            PlaybackHistoryStore.Remove(dav);
            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Equal(0, PlayerWindow.GetResumeSeconds(original));
            Assert.Null(PlaybackHistoryStore.Find(dav));
            Assert.Equal(130, PlaybackHistoryStore.Find(smb)!.Position);
            foreach (var entry in PlaybackHistoryStore.Snapshot()) PlaybackHistoryStore.Remove(entry.Path);
            Assert.Empty(PlaybackHistoryStore.Snapshot());
            Assert.True(PlaybackHistoryStore.HasHistory);
            PlaybackHistoryStore.Clear();
            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            Assert.False(PlaybackHistoryStore.HasHistory);
            Assert.Null(PlaybackHistoryStore.Find(smb));
            Assert.Null(PlaybackHistoryStore.FindLocalEpisode(completed));
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void SharesConfirmedHistoryAcrossLibrariesAndReloadsWithoutRevivingClearedData()
    {
        var root = TestFiles.CreateDirectory("episode-progress-");
        try
        {
            PlaybackHistoryStore.LoadFrom(root);
            var first = LibraryFile(Path.Combine(root, "甲", "S01E02.mkv"));
            var second = LibraryFile(Path.Combine(root, "乙", "S01E02.mp4"));
            PlaybackHistoryStore.Record(first.Url, 80, 1400, "tmdb:13");
            Assert.Equal(0, PlayerWindow.GetResumeSeconds(first));
            PlaybackHistoryStore.Record(first.Url, 128, 1400, first.ShowOverrideKey, LocalEpisodeKey.From(first));
            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Equal(128, PlayerWindow.GetResumeSeconds(second));
            Assert.Equal(0, PlayerWindow.GetResumeSeconds(second with { TmdbId = 11, ShowOverrideKey = "tmdb:11" }));
            Assert.Equal(0, PlayerWindow.GetResumeSeconds(second with { SeasonNumber = 2 }));
            PlaybackHistoryStore.Record(second.Url, 350, 1400, second.ShowOverrideKey, LocalEpisodeKey.From(second));
            Assert.Equal(350, PlayerWindow.GetResumeSeconds(first));
            PlaybackHistoryStore.Record(second.Url, 1360, 1400, second.ShowOverrideKey, LocalEpisodeKey.From(second));
            Assert.Equal(0, PlayerWindow.GetResumeSeconds(first));
            PlaybackHistoryStore.Clear();
            PlaybackHistoryStore.SaveNow();
            PlaybackHistoryStore.LoadFrom(root);
            Assert.Equal(0, PlayerWindow.GetResumeSeconds(first));
            Assert.Empty(PlaybackHistoryStore.Snapshot());
        }
        finally
        {
            PlaybackHistoryStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
