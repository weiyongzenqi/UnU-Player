using UnUPlayer.App.Library;
using Windows.Storage;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class ArtworkViewerTests
{
    [Fact]
    public void WheelZoomKeepsPixelUnderPointerAndIsReversible()
    {
        var view = new ArtworkViewport();
        view.Arrange(1000, 600, 1000, 600);
        view.ZoomBy(2, 700, 200);
        Assert.Equal(-200, view.X);
        Assert.Equal(100, view.Y);
        view.ZoomBy(0.5, 700, 200);
        Assert.Equal(0, view.X);
        Assert.Equal(0, view.Y);
        Assert.False(view.CanPan);
    }

    [Fact]
    public void PortraitImageCanOnlyPanOnOverflowingAxisAndRetainsPositionOnResize()
    {
        var view = new ArtworkViewport();
        view.Arrange(800, 600, 400, 800);
        view.ZoomBy(2);
        view.Pan(-999, 999);
        Assert.Equal(0, view.X);
        Assert.Equal(300, view.Y);
        view.Arrange(400, 300, 400, 800);
        Assert.Equal(150, view.Y);
        view.ZoomBy(0.01);
        Assert.Equal(ArtworkViewport.Minimum, view.Zoom);
        Assert.Equal(0, view.Y);
        Assert.False(view.CanPan);
        view.ZoomBy(10_000);
        view.ZoomBy(double.NaN);
        Assert.Equal(ArtworkViewport.Maximum, view.Zoom);
        view.Pan(100, -100);
        view.Reset();
        Assert.Equal(1, view.Zoom);
        Assert.Equal(0, view.X);
        Assert.Equal(0, view.Y);
    }

    [Fact]
    public void PreviewBoundsBothDimensionsAndDecodedMemory()
    {
        Assert.Null(ArtworkOriginal.DecodeSize(0, 1));
        Assert.Null(ArtworkOriginal.DecodeSize(8001, 8000));
        Assert.Null(ArtworkOriginal.DecodeSize(uint.MaxValue, uint.MaxValue));
        Assert.Equal((3840, 2160), ArtworkOriginal.DecodeSize(3840, 2160));
        Assert.Equal((4096, 1), ArtworkOriginal.DecodeSize(16_000, 1));
        Assert.Equal((2896, 2896), ArtworkOriginal.DecodeSize(8000, 8000));
    }

    [Fact]
    public void SuggestedFileNameAndExtensionDoNotTrustCaptionOrPath()
    {
        Assert.Equal("UnU-图片", ArtworkOriginal.SuggestedName("... "));
        Assert.Equal("UnU-海报_第1季__封面", ArtworkOriginal.SuggestedName("海报:第1季/\n封面"));
        Assert.Equal("UnU-海报_gnp_", ArtworkOriginal.SuggestedName("海报\u202Egnp\u202C"));
        var title = new string('a', 95);
        Assert.Equal($"UnU-{title}", ArtworkOriginal.SuggestedName(title + "🎬"));
        Assert.Equal(".jpg", ArtworkOriginal.ImageExtension(["image/JPEG"]));
        Assert.Null(ArtworkOriginal.ImageExtension(["text/html"]));
    }

    [Fact]
    public async Task OpeningArtworkRejectsUntrustedPathFormsAndHonorsCancellation()
    {
        foreach (var path in new[] { "https://invalid.example/art.jpg", @"\\server\images\art.jpg",
                     @"\\?\D:\images\art.jpg", @"D:art.jpg", @"D:\images\poster.jpg:stream.jpg", @"..\poster.jpg" })
            await Assert.ThrowsAsync<InvalidDataException>(() => ArtworkOriginal.OpenAsync(path, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArtworkOriginal.OpenAsync("poster.jpg", new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task CachedArtworkSavesOriginalBytesRegardlessOfCacheSuffix()
    {
        var root = TestFiles.CreateDirectory("artwork-");
        try
        {
            var source = Path.Combine(root, "poster.bin");
            var destination = Path.Combine(root, "导出.png");
            var bytes = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            await File.WriteAllBytesAsync(source, bytes);
            await File.WriteAllBytesAsync(destination, new byte[256]);
            using var original = await ArtworkOriginal.OpenAsync(source, default);
            Assert.Equal(".png", original.Extension);
            Assert.Equal("1 × 1", original.Dimensions);
            using (var preview = original.Stream.CloneStream())
                preview.Seek(preview.Size);
            var mismatch = Path.Combine(root, "扩展名不匹配.jpg");
            var untouched = new byte[] { 1, 2, 3 };
            await File.WriteAllBytesAsync(mismatch, untouched);
            var wrongType = await StorageFile.GetFileFromPathAsync(mismatch);
            await Assert.ThrowsAsync<InvalidDataException>(() => original.SaveAsync(wrongType));
            Assert.Equal(untouched, await File.ReadAllBytesAsync(mismatch));
            await original.SaveAsync(await StorageFile.GetFileFromPathAsync(destination));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(destination));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(source));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
