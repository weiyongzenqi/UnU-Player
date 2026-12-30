using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SiblingSubtitleLoaderTests
{
    [Fact]
    public async Task LocalLoaderListsAndMaterializesSiblingSubtitles()
    {
        var root = TestFiles.CreateDirectory("sibling-subs-");
        try
        {
            var videoPath = Path.Combine(root, "Anime S01E01.mkv");
            var scPath = Path.Combine(root, "Anime S01E01.sc.ass");
            var tcPath = Path.Combine(root, "Anime S01E01.tc.srt");
            var otherPath = Path.Combine(root, "Other.mkv");
            File.WriteAllBytes(videoPath, [1, 2, 3]);
            File.WriteAllText(scPath, "sc");
            File.WriteAllText(tcPath, "tc");
            File.WriteAllBytes(otherPath, [4]);

            using var loader = SiblingSubtitleLoader.CreateLocal(videoPath);
            Assert.NotNull(loader);
            Assert.False(loader!.IsRemote);
            var sc = await loader.ListAutomaticCandidatesAsync("sc");
            Assert.Equal(2, sc.Count);
            Assert.Equal("Anime S01E01.sc.ass", sc[0].Name);
            Assert.Equal("Anime S01E01.tc.srt", sc[1].Name);
            Assert.All(sc, item => Assert.False(item.IsRemote));
            var materialized = await loader.MaterializeAsync(sc[0]);
            Assert.NotNull(materialized);
            Assert.False(materialized!.IsTemporary);
            Assert.Equal(scPath, materialized.Path);
            Assert.Equal("Anime S01E01.sc", materialized.Title);

            var tc = await loader.ListAutomaticCandidatesAsync("tc");
            Assert.Equal(2, tc.Count);
            Assert.Equal("Anime S01E01.tc.srt", tc[0].Name);

            var all = await loader.ListAllSubtitlesAsync();
            Assert.Equal(2, all.Count);
            Assert.Equal(["Anime S01E01.sc.ass", "Anime S01E01.tc.srt"], all.Select(item => item.Name));

            Assert.Null(await loader.MaterializeAsync(new SiblingSubtitleCandidate("escape.srt", "../escape.srt", 1, false)));
            Assert.Null(await loader.MaterializeAsync(new SiblingSubtitleCandidate("bad.exe", scPath, 1, false)));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task LocalLoaderRejectsOversizeAndHandlesVobSubPairAndSup()
    {
        var root = TestFiles.CreateDirectory("sibling-subs-formats-");
        try
        {
            var videoPath = Path.Combine(root, "Ep.mkv");
            var idxPath = Path.Combine(root, "Ep.idx");
            var subPath = Path.Combine(root, "Ep.sub");
            var supPath = Path.Combine(root, "Ep.sup");
            var orphanIdxPath = Path.Combine(root, "Orphan.idx");
            var bigPath = Path.Combine(root, "Ep.tc.srt");
            File.WriteAllBytes(videoPath, [1]);
            File.WriteAllText(idxPath, "idx");
            File.WriteAllBytes(subPath, [2, 3]);
            File.WriteAllBytes(supPath, [4, 5]);
            File.WriteAllText(orphanIdxPath, "idx");
            using (var big = new FileStream(bigPath, FileMode.Create, FileAccess.Write))
            {
                big.SetLength(SiblingSubtitleLoader.MaxSubtitleBytes + 1);
            }

            using var loader = SiblingSubtitleLoader.CreateLocal(videoPath);
            Assert.NotNull(loader);
            var all = await loader.ListAllSubtitlesAsync();
            Assert.Contains(all, item => item.Name == "Ep.idx");
            Assert.Contains(all, item => item.Name == "Ep.sub");
            Assert.Contains(all, item => item.Name == "Ep.sup");

            var idx = await loader.MaterializeAsync(all.Single(item => item.Name == "Ep.idx"));
            Assert.NotNull(idx);
            Assert.False(idx!.IsTemporary);
            Assert.Equal(idxPath, idx.Path);

            var sup = await loader.MaterializeAsync(all.Single(item => item.Name == "Ep.sup"));
            Assert.NotNull(sup);
            Assert.Equal(supPath, sup!.Path);

            Assert.Null(await loader.MaterializeAsync(all.Single(item => item.Name == "Ep.tc.srt")));
            // 缺少配套 .sub 的 .idx 不可用，不能作为自动字幕交给 mpv。
            var orphan = new SiblingSubtitleCandidate("Orphan.idx", orphanIdxPath, 3, false);
            Assert.Null(await loader.MaterializeAsync(orphan));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task LocalLoaderRejectsNonLocalAndMissingMedia()
    {
        var root = TestFiles.CreateDirectory("sibling-missing-");
        try
        {
            Assert.Null(SiblingSubtitleLoader.CreateLocal("av://lavfi:testsrc"));
            Assert.Null(SiblingSubtitleLoader.CreateLocal(Path.Combine(root, "missing-video.mkv")));
            Assert.Null(await SiblingSubtitleLoader.CreateAsync(
                new PlayableMedia("https://example.invalid/a.mkv", "a.mkv", MediaSourceKind.Jellyfin)));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
