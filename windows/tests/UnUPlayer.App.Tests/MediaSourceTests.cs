using System.Diagnostics;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaSourceTests
{
    [Fact]
    public void VideoFileFilterMatchesKnownExtensionsAndRejectsUrlTlds()
    {
        Assert.Equal(18, VideoFileFilter.Extensions.Count);
        Assert.True(VideoFileFilter.IsVideoFile("a.mp4"));
        Assert.True(VideoFileFilter.IsVideoFile("A.MKV"));
        Assert.True(VideoFileFilter.IsVideoFile("episode.01.rmvb"));
        Assert.False(VideoFileFilter.IsVideoFile("page.com"));
        Assert.False(VideoFileFilter.IsVideoFile("clip.tv"));
        Assert.False(VideoFileFilter.IsVideoFile("subtitle.srt"));
        Assert.False(VideoFileFilter.IsVideoFile("noextension"));
        Assert.False(VideoFileFilter.IsVideoFile(".mp4."));
        Assert.False(VideoFileFilter.IsVideoFile(""));
        Assert.False(VideoFileFilter.IsVideoFile(null));
        Assert.All(DefaultPlayerService.VideoExtensions, ext =>
            Assert.True(VideoFileFilter.IsVideoFile("video" + ext), ext));
    }

    [Fact]
    public void SiblingSubtitleMatcherHonorsLanguageExtensionAndStrictNameRules()
    {
        static MediaEntry Entry(string name, bool directory = false) =>
            new(name, Path.Combine("D:/videos", name), directory);

        var entries = new[]
        {
            Entry("ep01.sc.ass"),
            Entry("ep01.tc.srt"),
            Entry("ep01.srt"),
            Entry("ep01.chs.vtt"),
            Entry("ep01.sc.ssa"),
            Entry("ep02.srt"),
            Entry("ep01.sc.ass", directory: true),
            Entry("note.txt"),
        };

        var sc = SiblingSubtitleMatcher.AutomaticCandidates(entries, "ep01.mkv", "sc");
        Assert.Equal(
            ["ep01.sc.ass", "ep01.sc.ssa", "ep01.chs.vtt", "ep01.tc.srt", "ep01.srt"],
            sc.Select(entry => entry.Name));

        var tc = SiblingSubtitleMatcher.AutomaticCandidates(entries, "ep01.mkv", "tc");
        Assert.Equal(
            ["ep01.tc.srt", "ep01.sc.ass", "ep01.sc.ssa", "ep01.chs.vtt", "ep01.srt"],
            tc.Select(entry => entry.Name));

        var none = SiblingSubtitleMatcher.AutomaticCandidates(entries, "ep01.mkv", null);
        Assert.Equal(["ep01.srt"], none.Select(entry => entry.Name));

        var all = SiblingSubtitleMatcher.AllSubtitles(entries);
        Assert.Equal(
            ["ep01.chs.vtt", "ep01.sc.ass", "ep01.sc.ssa", "ep01.srt", "ep01.tc.srt", "ep02.srt"],
            all.Select(entry => entry.Name));
        Assert.Empty(SiblingSubtitleMatcher.AutomaticCandidates(entries, null!, "sc"));
        var duplicates = Enumerable.Range(0, 24)
            .Select(index => new MediaEntry("ep01.srt", $"D:/{index:00}/ep01.srt", false))
            .ToList();
        var expectedDuplicatePaths = duplicates.Select(entry => entry.Path).ToList();
        Assert.Equal(
            expectedDuplicatePaths,
            SiblingSubtitleMatcher.AutomaticCandidates(duplicates, "ep01.mkv", "sc")
                .Select(entry => entry.Path));
        Assert.Equal(
            expectedDuplicatePaths,
            SiblingSubtitleMatcher.AllSubtitles(duplicates).Select(entry => entry.Path));

        var graphicSubtitles = new[]
        {
            Entry("ep01.sup"),
            Entry("ep01.sub"),
            Entry("ep01.idx"),
        };
        Assert.Equal(
            ["ep01.idx", "ep01.sub", "ep01.sup"],
            SiblingSubtitleMatcher.AutomaticCandidates(graphicSubtitles, "ep01.mkv", "sc")
                .Select(entry => entry.Name));
    }

    [Fact]
    public void LocalPathUtilNormalizesAndChecksContainment()
    {
        var normalized = LocalPathUtil.Normalize(@"D:\Movies\");
        Assert.Equal(@"D:\Movies", normalized);
        Assert.Equal(@"D:\Movies", LocalPathUtil.Normalize(@"D:\Movies"));
        Assert.True(LocalPathUtil.IsWithinRoot(@"D:\Movies", @"D:\Movies"));
        Assert.True(LocalPathUtil.IsWithinRoot(@"D:\Movies", @"d:\movies\sub\a.mp4"));
        Assert.False(LocalPathUtil.IsWithinRoot(@"D:\Movies", @"D:\Movies2\a.mp4"));
        Assert.False(LocalPathUtil.IsWithinRoot(@"D:\Movies", @"D:\Other\a.mp4"));
        Assert.Throws<ArgumentException>(() => LocalPathUtil.Normalize(" "));
    }

    [Fact]
    public async Task LocalMediaSourceListsVideosAndResolvesPlayableMedia()
    {
        var root = TestFiles.CreateDirectory("local-src-");
        var sub = Path.Combine(root, "Season 1");
        var outsideFile = Path.Combine(Path.GetDirectoryName(root)!, Path.GetFileName(root) + "-outside.mp4");
        try
        {
            Directory.CreateDirectory(sub);
            File.WriteAllBytes(Path.Combine(root, "a.mp4"), new byte[10]);
            File.WriteAllText(Path.Combine(root, "b.srt"), "subtitle");
            File.WriteAllText(Path.Combine(root, "note.txt"), "hello");
            File.WriteAllBytes(Path.Combine(sub, "ep02.MKV"), new byte[20]);
            File.WriteAllBytes(outsideFile, new byte[5]);

            using var source = new LocalMediaSource(root);
            Assert.Equal(MediaSourceKind.Local, source.Kind);
            Assert.Equal(Path.GetFileName(root), source.DisplayName);
            Assert.True(await source.TestConnectionAsync());

            var entries = await source.ListFolderAsync(root);
            Assert.Equal(2, entries.Count);
            Assert.Equal("Season 1", entries[0].Name);
            Assert.True(entries[0].IsDirectory);
            Assert.Equal("a.mp4", entries[1].Name);
            Assert.False(entries[1].IsDirectory);
            Assert.Equal(10, entries[1].Size);
            Assert.Equal("MP4", entries[1].KindLabel);
            Assert.False(string.IsNullOrWhiteSpace(entries[1].DetailText));

            var all = await source.ListFolderAllAsync(root);
            Assert.Equal(4, all.Count);
            Assert.Contains(all, entry => entry.Name == "b.srt");
            Assert.Contains(all, entry => entry.Name == "note.txt");

            var subEntries = await source.ListFolderAsync(sub);
            Assert.Single(subEntries);
            Assert.Equal("ep02.MKV", subEntries[0].Name);
            Assert.Equal("MKV", subEntries[0].KindLabel);

            var playable = await source.ResolvePlayMediaAsync(entries[1]);
            Assert.Equal(entries[1].Path, playable.Url);
            Assert.Equal("a.mp4", playable.Title);
            Assert.Equal(MediaSourceKind.Local, playable.SourceKind);
            Assert.Equal(MediaKeys.Local(entries[1].Path), playable.MediaKey);

            var outsideEntry = new MediaEntry("outside.mp4", outsideFile, false);
            await Assert.ThrowsAsync<ArgumentException>(() => source.ResolvePlayMediaAsync(outsideEntry));
            Assert.Empty(await source.ListFolderAsync(".."));
            Assert.Empty(await source.ListFolderAsync(Path.GetDirectoryName(root)!));
            await Assert.ThrowsAsync<DirectoryNotFoundException>(
                () => source.ListFolderAsync(Path.Combine(root, "missing")));
        }
        finally
        {
            TestFiles.TryDeleteFile(outsideFile);
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task LocalMediaSourceReadsDownloadsAndDeletesSafely()
    {
        var root = TestFiles.CreateDirectory("local-ops-");
        var downloadRoot = TestFiles.CreateDirectory("local-download-");
        var sub = Path.Combine(root, "sub");
        try
        {
            Directory.CreateDirectory(sub);
            File.WriteAllText(Path.Combine(root, "note.txt"), "hello");
            File.WriteAllBytes(Path.Combine(root, "a.mp4"), new byte[10]);
            File.WriteAllBytes(Path.Combine(sub, "b.mkv"), new byte[4]);

            using var source = new LocalMediaSource(root);
            Assert.Equal("hello", await source.ReadTextFileAsync(Path.Combine(root, "note.txt")));
            Assert.Null(await source.ReadTextFileAsync(Path.Combine(root, "missing.txt")));
            Assert.Null(await source.ReadTextFileAsync(sub));

            var bomFile = Path.Combine(root, "bom.txt");
            File.WriteAllBytes(bomFile, [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes("中文")]);
            Assert.Equal("中文", await source.ReadTextFileAsync(bomFile));

            var exact = Path.Combine(root, "exact.txt");
            File.WriteAllBytes(exact, new byte[(int)LocalMediaSource.MaxTextFileBytes]);
            Assert.Equal((int)LocalMediaSource.MaxTextFileBytes, (await source.ReadTextFileAsync(exact))?.Length);

            var oversized = Path.Combine(root, "oversized.txt");
            File.WriteAllBytes(oversized, new byte[(int)LocalMediaSource.MaxTextFileBytes + 1]);
            Assert.Null(await source.ReadTextFileAsync(oversized));

            using (var cancelSource = new CancellationTokenSource())
            using (var cancelStream = new CancelingReadStream(cancelSource))
            {
                Assert.ThrowsAny<OperationCanceledException>(
                    () => LocalMediaSource.ReadTextLimited(cancelStream, LocalMediaSource.MaxTextFileBytes, cancelSource.Token));
            }
            using (var copyCancel = new CancellationTokenSource())
            using (var copyStream = new CancelingReadStream(copyCancel))
            using (var sink = new MemoryStream())
            {
                Assert.ThrowsAny<OperationCanceledException>(
                    () => LocalMediaSource.CopyLimited(copyStream, sink, LocalMediaSource.MaxTextFileBytes, copyCancel.Token));
                Assert.Equal(1, sink.Length);
            }

            var bigSource = Path.Combine(root, "big.bin");
            using (var big = new FileStream(bigSource, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                big.SetLength(128L * 1024 * 1024);
            }
            var bigDest = Path.Combine(downloadRoot, "big.mp4");
            using (var bigCancel = new CancellationTokenSource())
            {
                var downloadTask = source.DownloadToFileAsync(bigSource, bigDest, ct: bigCancel.Token);
                var deadline = Environment.TickCount64 + 5000;
                var sawPart = false;
                while (!downloadTask.IsCompleted && Environment.TickCount64 < deadline)
                {
                    if (Directory.EnumerateFiles(downloadRoot, "*.part").Any())
                    {
                        sawPart = true;
                        break;
                    }
                    await Task.Delay(1);
                }
                Assert.True(sawPart, "下载应已创建临时 .part 文件");
                bigCancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloadTask);
                Assert.False(File.Exists(bigDest));
                Assert.Empty(Directory.GetFiles(downloadRoot, "*.part"));
            }

            var dest = Path.Combine(downloadRoot, "out.mp4");
            File.WriteAllBytes(dest, [9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9]);
            Assert.True(await source.DownloadToFileAsync(Path.Combine(root, "a.mp4"), dest, maxBytes: 10));
            Assert.Equal(10, new FileInfo(dest).Length);
            Assert.Empty(Directory.GetFiles(downloadRoot, "*.part"));

            var tooSmall = Path.Combine(downloadRoot, "too-small.mp4");
            Assert.False(await source.DownloadToFileAsync(Path.Combine(root, "a.mp4"), tooSmall, maxBytes: 9));
            Assert.False(File.Exists(tooSmall));
            Assert.Empty(Directory.GetFiles(downloadRoot, "*.part"));

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => source.ReadTextFileAsync(bomFile, canceled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => source.ListFolderAsync(root, canceled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => source.DownloadToFileAsync(Path.Combine(root, "a.mp4"), Path.Combine(downloadRoot, "canceled.mp4"), 100, canceled.Token));
            Assert.False(File.Exists(Path.Combine(downloadRoot, "canceled.mp4")));
            Assert.Empty(Directory.GetFiles(downloadRoot, "*.part"));

            Assert.False(await source.DeleteFileAsync(root));
            Assert.True(await source.DeleteFileAsync(Path.Combine(root, "note.txt")));
            Assert.False(File.Exists(Path.Combine(root, "note.txt")));
            Assert.True(await source.DeleteFileAsync(sub));
            Assert.False(Directory.Exists(sub));
            Assert.False(await source.DeleteFileAsync(Path.Combine(root, "missing.txt")));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
            TestFiles.TryDeleteDirectory(downloadRoot);
        }
    }

    [Fact]
    public async Task LocalMediaSourceReportsMissingRootAsDisconnected()
    {
        var parent = TestFiles.CreateDirectory("local-missing-");
        var root = Path.Combine(parent, "gone");
        try
        {
            using var source = new LocalMediaSource(root);
            Assert.False(await source.TestConnectionAsync());
            await Assert.ThrowsAsync<DirectoryNotFoundException>(() => source.ListFolderAsync(root));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(parent);
        }
    }

    [Fact]
    public async Task StrictListingRejectsDisappearingChildrenAndInvalidDirectories()
    {
        var root = TestFiles.CreateDirectory("local-strict-");
        try
        {
            using var browser = new LocalMediaSource(root);
            using var scanner = new LocalMediaSource(root, strictListing: true);
            var video = Path.Combine(root, "01.mkv");
            File.WriteAllBytes(video, [1]);
            var listed = Assert.Single(await scanner.ListFolderAllAsync(root));
            Assert.Equal(video, listed.Path);
            Assert.Empty(await browser.ListFolderAllAsync(video));
            await Assert.ThrowsAsync<DirectoryNotFoundException>(() => scanner.ListFolderAllAsync(video));

            // 模拟目录已列出子项、读取其属性前子项消失。正常浏览容错，扫描必须报告不完整。
            File.Delete(video);
            Assert.Null(browser.ReadListingAttributes(listed.Path));
            Assert.Throws<FileNotFoundException>(() => scanner.ReadListingAttributes(listed.Path));
            Assert.Empty(await scanner.ListFolderAllAsync(root));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task LocalMediaSourceRejectsReparsePointsAndAllowsDotDotPrefixedNames()
    {
        var parent = TestFiles.CreateDirectory("local-reparse-");
        var root = Path.Combine(parent, "root");
        var outside = Path.Combine(parent, "outside");
        var junction = Path.Combine(root, "link-out");
        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(outside);
            File.WriteAllBytes(Path.Combine(root, "..hidden.mp4"), new byte[3]);
            File.WriteAllBytes(Path.Combine(root, "a.mp4"), new byte[4]);
            File.WriteAllBytes(Path.Combine(outside, "secret.mp4"), new byte[5]);
            CreateJunction(junction, outside);

            using var source = new LocalMediaSource(root);
            var entries = await source.ListFolderAsync(root);
            Assert.Equal(["..hidden.mp4", "a.mp4"], entries.Select(entry => entry.Name));
            using var scanner = new LocalMediaSource(root, strictListing: true);
            var scanned = await scanner.ListFolderAllAsync(root);
            Assert.Equal(["..hidden.mp4", "a.mp4"], scanned.Select(entry => entry.Name));
            await Assert.ThrowsAsync<DirectoryNotFoundException>(() => scanner.ListFolderAllAsync(junction));

            var hidden = entries.Single(entry => entry.Name == "..hidden.mp4");
            var playable = await source.ResolvePlayMediaAsync(hidden);
            Assert.Equal(hidden.Path, playable.Url);

            var linked = new MediaEntry("secret.mp4", Path.Combine(junction, "secret.mp4"), false);
            await Assert.ThrowsAsync<ArgumentException>(() => source.ResolvePlayMediaAsync(linked));
            Assert.False(await source.DeleteFileAsync(junction));
            Assert.True(Directory.Exists(outside));
            Assert.True(File.Exists(Path.Combine(outside, "secret.mp4")));
            Assert.True(await source.DeleteFileAsync(hidden.Path));
            Assert.False(File.Exists(hidden.Path));
        }
        finally
        {
            TryDeleteJunction(junction);
            TestFiles.TryDeleteDirectory(root);
            TestFiles.TryDeleteDirectory(outside);
            TestFiles.TryDeleteDirectory(parent);
        }
    }

    [Fact]
    public async Task LocalMediaSourceAllowsExplicitReparsePointRoot()
    {
        var parent = TestFiles.CreateDirectory("local-link-root-");
        var realRoot = Path.Combine(parent, "real");
        var linkedRoot = Path.Combine(parent, "linked");
        try
        {
            Directory.CreateDirectory(realRoot);
            File.WriteAllBytes(Path.Combine(realRoot, "ep.mp4"), new byte[6]);
            CreateJunction(linkedRoot, realRoot);

            using var source = new LocalMediaSource(linkedRoot);
            Assert.True(await source.TestConnectionAsync());
            var entries = await source.ListFolderAsync(linkedRoot);
            var entry = Assert.Single(entries);
            Assert.Equal("ep.mp4", entry.Name);
            var playable = await source.ResolvePlayMediaAsync(entry);
            Assert.Equal(6, new FileInfo(playable.Url).Length);
        }
        finally
        {
            TryDeleteJunction(linkedRoot);
            TestFiles.TryDeleteDirectory(realRoot);
            TestFiles.TryDeleteDirectory(parent);
        }
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        var startInfo = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 mklink");
        Assert.True(process.WaitForExit(5000), "创建目录联接超时");
        Assert.Equal(0, process.ExitCode);
    }

    private static void TryDeleteJunction(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: false);
        }
        catch
        {
            // 清理失败不影响测试结果。
        }
    }

    private sealed class CancelingReadStream(CancellationTokenSource cts) : Stream
    {
        private bool _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_read) return 0;
            _read = true;
            buffer[offset] = 1;
            cts.Cancel();
            return 1;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
