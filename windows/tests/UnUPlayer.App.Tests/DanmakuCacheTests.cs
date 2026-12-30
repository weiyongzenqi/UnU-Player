using UnUPlayer.App.Danmaku;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class DanmakuCacheTests
{
    [Fact]
    public async Task WritesAndReadsEntriesAtomicallyWithHashedKey()
    {
        var root = TestFiles.CreateDirectory("danmaku-cache-");
        try
        {
            var cache = new DanmakuCache(root);
            var path = cache.GetCachePath("dd:900");
            Assert.EndsWith(".json", path, StringComparison.Ordinal);
            Assert.Equal(64 + 5, Path.GetFileName(path).Length);
            Assert.StartsWith(Path.GetFullPath(root), path, StringComparison.OrdinalIgnoreCase);

            var entries = new[]
            {
                new DanmakuEntry(2.5, DanmakuMode.Top, 0xFF0000, "title", DanmakuSource.Dandanplay, 25),
                new DanmakuEntry(0.5, DanmakuMode.Scroll, 0xFFFFFF, "early", DanmakuSource.Bilibili, null),
                new DanmakuEntry(1.0, DanmakuMode.Bottom, 0x00FF00, "text & <>", DanmakuSource.Local, 18),
            };
            await cache.WriteAsync("dd:900", entries);
            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(root, "*.part"));

            var loaded = await cache.TryReadAsync("dd:900");
            Assert.NotNull(loaded);
            Assert.Equal(3, loaded!.Count);
            Assert.Equal(0.5, loaded[0].TimeSec);
            Assert.Equal("early", loaded[0].Text);
            Assert.Equal(DanmakuSource.Bilibili, loaded[0].Source);
            Assert.Null(loaded[0].FontSize);
            Assert.Equal(1.0, loaded[1].TimeSec);
            Assert.Equal("text & <>", loaded[1].Text);
            Assert.Equal(DanmakuMode.Bottom, loaded[1].Mode);
            Assert.Equal(2.5, loaded[2].TimeSec);
            Assert.Equal(DanmakuMode.Top, loaded[2].Mode);
            Assert.Equal(25, loaded[2].FontSize);

            await cache.WriteAsync("dd:900", [entries[2]]);
            var replaced = await cache.TryReadAsync("dd:900");
            Assert.Single(replaced!);
            Assert.NotEqual(path, cache.GetCachePath("dd:901"));
            Assert.Null(await cache.TryReadAsync("dd:missing"));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task OversizedWriteAbortsAndCleansTempFile()
    {
        var root = TestFiles.CreateDirectory("danmaku-cache-oversize-");
        try
        {
            var cache = new DanmakuCache(root);
            var text = new string('a', 2000);
            var entries = Enumerable.Range(0, 9000)
                .Select(index => new DanmakuEntry(index, DanmakuMode.Scroll, 0xFFFFFF, text, DanmakuSource.Dandanplay))
                .ToArray();
            await Assert.ThrowsAsync<IOException>(() => cache.WriteAsync("dd:big", entries));
            Assert.Empty(Directory.GetFiles(root, "*.part"));
            Assert.False(File.Exists(cache.GetCachePath("dd:big")));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task WriteCapsEntriesAtMaximum()
    {
        var root = TestFiles.CreateDirectory("danmaku-cache-limit-");
        try
        {
            var cache = new DanmakuCache(root);
            var entries = Enumerable.Range(0, DanmakuCache.MaxEntries + 5)
                .Select(index => new DanmakuEntry(index % 1000, DanmakuMode.Scroll, 0xFFFFFF, "x", DanmakuSource.Dandanplay))
                .ToArray();
            await cache.WriteAsync("dd:many", entries);
            var loaded = await cache.TryReadAsync("dd:many");
            Assert.NotNull(loaded);
            Assert.Equal(DanmakuCache.MaxEntries, loaded!.Count);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CorruptCacheReturnsMissAndInvalidInputsAreRejected()
    {
        var root = TestFiles.CreateDirectory("danmaku-cache-corrupt-");
        try
        {
            var cache = new DanmakuCache(root);
            var path = cache.GetCachePath("dd:1");
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(path, "not json");
            Assert.Null(await cache.TryReadAsync("dd:1"));

            await File.WriteAllTextAsync(path, """{"entries":"bad"}""");
            Assert.Null(await cache.TryReadAsync("dd:1"));

            Assert.Throws<ArgumentException>(() => new DanmakuCache(" "));
            Assert.Throws<ArgumentException>(() => new DanmakuCache(root + "\u0001"));
            Assert.Throws<ArgumentException>(() => cache.GetCachePath(" "));
            await Assert.ThrowsAsync<ArgumentNullException>(() => cache.WriteAsync("k", null!));

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                cache.WriteAsync("dd:2", [new DanmakuEntry(1, DanmakuMode.Scroll, 0xFFFFFF, "x", DanmakuSource.Local)], cts.Token));
            Assert.Empty(Directory.GetFiles(root, "*.part"));
            Assert.False(File.Exists(cache.GetCachePath("dd:2")));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                cache.TryReadAsync("dd:1", cts.Token));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
