using System.IO;
using Microsoft.Data.Sqlite;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class RecentLibraryTests : IDisposable
{
    private readonly string _root = TestFiles.CreateDirectory("recent-library-");

    public RecentLibraryTests()
    {
        SourcesStore.ResetForTests();
        SourcesStore.Configure(_root);
    }

    public void Dispose()
    {
        SourcesStore.ResetForTests();
        TestFiles.TryDeleteDirectory(_root);
    }

    [Fact]
    public void ExistingLibraryAddsAnIndexedMediaLookupWithoutRaisingTheSchemaVersion()
    {
        SourcesStore.ListLibraryShows();
        var database = Path.Combine(_root, "library.db");
        using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DROP INDEX ix_library_episodes_recent;";
        command.ExecuteNonQuery();
        connection.Close();
        SourcesStore.ResetForTests();
        SourcesStore.Configure(_root);
        SourcesStore.ListLibraryShows();
        // 用与生产查询相同的新连接读取迁移后的架构，避免 EXPLAIN 复用迁移前的连接缓存。
        connection.Open();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'ix_library_episodes_recent';";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "EXPLAIN QUERY PLAN SELECT id FROM library_episodes WHERE media_key COLLATE NOCASE IN ('a', 'b');";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Contains("ix_library_episodes_recent", reader.GetString(3));
        reader.Close();
        command.CommandText = "PRAGMA user_version;";
        Assert.Equal(12L, command.ExecuteScalar());
    }

    [Fact]
    public async Task LibraryRowsResolveToTheirActualSeasonAndDisappearAfterLibraryRemoval()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "节目")).FullName;
        var file = Path.Combine(folder, "S02E07.mkv");
        File.WriteAllText(file, "");
        File.WriteAllText(Path.Combine(folder, "tvshow.nfo"), "<tvshow><title>深海</title><tmdbid>12</tmdbid></tvshow>");
        var target = LibraryScanTarget.AddLocal(folder, "片库", LibraryScanMode.Nfo, []);
        Assert.Empty((await target.ScanAsync(default)).Errors);
        var valid = new PlaybackHistoryEntry { Path = file, ShowOverrideKey = "tmdb:12" };
        var wrong = new PlaybackHistoryEntry { Path = file, ShowOverrideKey = "tmdb:13" };
        var moved = new PlaybackHistoryEntry { Path = Path.Combine(folder, "new.mkv"), ShowOverrideKey = "tmdb:12" };
        var hit = Assert.Single(SourcesStore.MatchRecentLibrary([valid, wrong, moved], default));
        Assert.Same(valid, hit.Key);
        Assert.Equal("深海", hit.Value.Show.Title);
        var titles = SourcesStore.MatchRecentLibrary([valid, wrong, moved], default);
        string? Title(PlaybackHistoryEntry entry) => titles.GetValueOrDefault(entry)?.Show.Title;
        Assert.Same(valid, Assert.Single(RecentHistoryPage.Rows([valid, wrong, moved], true, "深海", Title)).Latest);
        Assert.Empty(RecentHistoryPage.Rows([valid], false, "深海", Title));
        Assert.Equal(2, hit.Value.Season);
        Assert.Equal(7, hit.Value.Episode);
        Assert.True(target.Remove());
        Assert.Empty(SourcesStore.MatchRecentLibrary([valid], default));
        Assert.Throws<OperationCanceledException>(() => SourcesStore.MatchRecentLibrary([valid], new CancellationToken(true)));
    }

    [Theory]
    [InlineData("webdav", "/show/EP01.mkv")]
    [InlineData("smb", "/show/EP01.mkv")]
    [InlineData("smb", "/show/Ép01.mkv")]
    public void RemoteEpisodeRequiresMatchingConnectionAndExactPathCase(string kind, string path)
    {
        var source = kind == "webdav" ? SourcesStore.AddWebDavSource("片库", "https://example.invalid/dav", "", "").Record
            : SourcesStore.AddSmbSource("片库", @"\\nas\anime", "", "").Record;
        var folder = kind == "webdav" ? "/show/" : "/show";
        var key = LibraryScanRules.ComputeMediaKey(source.Kind, source.Id, path)!;
        var episode = new ScannedEpisode(1, 1, path, Path.GetFileName(path), key, null, 0, null, null, null, null, null, null);
        var season = new ScannedSeason(1, null, null, null, folder, null, null, [episode]);
        var show = new ScannedShow(folder, "show", "海风", null, null, null, null, null, null,
            null, null, null, [], [], [season], true, 1);
        var stored = SourcesStore.UpsertScannedShow(source.Id, kind, show)!;
        PlaybackHistoryEntry Entry(string id, string file) => new()
        {
            SourceKind = kind, ConnectionId = id, EntryPath = file,
            Path = LibraryScanRules.ComputeMediaKey(source.Kind, id, file)!,
            ShowOverrideKey = ShowOverrideIdentity.Anchor(id, folder),
        };
        var valid = Entry(source.Id, path);
        var wrongConnection = Entry("other", path);
        var wrongCase = Entry(source.Id, path.ToLowerInvariant());
        // 旧路径排在前面时也不能吞掉有效路径的查询参数。
        var hit = Assert.Single(SourcesStore.MatchRecentLibrary([wrongCase, wrongConnection, valid], default));
        Assert.Same(valid, hit.Key);
        Assert.Equal(stored.Id, hit.Value.Show.Id);
    }
}
