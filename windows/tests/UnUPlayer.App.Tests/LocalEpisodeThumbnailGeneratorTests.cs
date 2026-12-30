using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LocalEpisodeThumbnailGeneratorTests
{
    [Fact]
    public async Task ReturnsCanceledBeforeStartingWhenTokenCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var output = Path.Combine(Path.GetTempPath(), "unu-thumb-cancel-" + Guid.NewGuid().ToString("N") + ".jpg");
        var result = await LocalEpisodeThumbnailGenerator.GenerateAsync(
            Path.Combine(Path.GetTempPath(), "missing.mp4"),
            output,
            "percent",
            10,
            30,
            cts.Token);
        Assert.Equal(EpisodeThumbnailOutcome.Canceled, result.Outcome);
        Assert.Null(result.Path);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task ReturnsFailedForMissingLocalVideoWithoutLeavingPartialFiles()
    {
        var root = TestFiles.CreateDirectory("thumb-missing-");
        try
        {
            var video = Path.Combine(root, "missing.mp4");
            var output = Path.Combine(root, "thumb.jpg");
            var result = await LocalEpisodeThumbnailGenerator.GenerateAsync(
                video,
                output,
                "seconds",
                10,
                30);
            Assert.Equal(EpisodeThumbnailOutcome.Failed, result.Outcome);
            Assert.Null(result.Path);
            Assert.False(File.Exists(output));
            Assert.Empty(Directory.EnumerateFiles(root, "*.part", SearchOption.TopDirectoryOnly));
            var empty = await LocalEpisodeThumbnailGenerator.GenerateAsync(" ", output, "percent", 10, 30);
            Assert.Equal(EpisodeThumbnailOutcome.Failed, empty.Outcome);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
