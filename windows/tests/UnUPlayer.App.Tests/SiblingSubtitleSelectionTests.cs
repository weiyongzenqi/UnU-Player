using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SiblingSubtitleSelectionTests
{
    [Fact]
    public async Task ManualSelectionLoadsNonMatchingFileWithoutChangingAutoCandidates()
    {
        var root = TestFiles.CreateDirectory("manual-subs-");
        try
        {
            var video = Path.Combine(root, "episode.mkv");
            var subtitle = Path.Combine(root, "other.ass");
            File.WriteAllText(video, "video");
            File.WriteAllText(subtitle, "subtitle");
            using var loader = SiblingSubtitleLoader.CreateLocal(video);
            Assert.NotNull(loader);
            Assert.Empty(await loader.ListAutomaticCandidatesAsync("sc"));
            await using var request = new SiblingSubtitleSelection(4);
            var candidates = await loader.ListAllSubtitlesAsync(request.Token);
            var item = Assert.Single(candidates);
            var choice = request.ChooseAsync(candidates);
            Assert.False(request.TrySelect(4, item with { }));
            Assert.False(request.TrySelect(5, item));
            Assert.True(request.TrySelect(4, item));
            Assert.False(request.TrySelect(4, item));
            var result = await loader.MaterializeAsync(await choice, request.Token);
            Assert.NotNull(result);
            Assert.False(result.IsTemporary);
            Assert.Equal(subtitle, result.Path);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task NavigationOrCancellationRejectsLateDownloadsEvenAfterSelection()
    {
        var item = new SiblingSubtitleCandidate("A.srt", "/A.srt", 100, true);
        await using var request = new SiblingSubtitleSelection(1);
        var choice = request.ChooseAsync([item]);
        Assert.True(request.TrySelect(1, item));
        Assert.Same(item, await choice);
        Assert.True(request.IsCurrent(1));
        Assert.False(request.IsCurrent(2));
        request.Cancel();
        Assert.False(request.IsCurrent(1));
        Assert.True(request.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task DismissingListUnblocksWaitAndRejectsStaleClick()
    {
        var item = new SiblingSubtitleCandidate("B.sup", "/B.sup", 128, true);
        await using var request = new SiblingSubtitleSelection(8);
        var choice = request.ChooseAsync([item]);
        request.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => choice);
        Assert.False(request.TrySelect(8, item));
    }
}
