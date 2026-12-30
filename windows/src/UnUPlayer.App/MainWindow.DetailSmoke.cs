using System.IO;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Services;
using Windows.Graphics.Imaging;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private async Task VerifyArtworkViewerAsync()
    {
        try
        {
            var deadline = Environment.TickCount64 + 4500;
            while (!ImageViewer.IsReady)
            {
                if (!ArtworkViewerOpen || Environment.TickCount64 > deadline) throw new TimeoutException("未能查看大图。");
                await Task.Delay(50);
            }
            if (!ImageViewer.IsEnabled) throw new InvalidOperationException("详情刷新禁用了查看器。");
            var original = ImageViewer.ZoomFactor;
            ImageViewer.ZoomBy(1.5);
            if (ImageViewer.ZoomFactor <= original) throw new InvalidOperationException("放大无效。");
            ImageViewer.ZoomBy(1 / 1.5);
            if (Math.Abs(ImageViewer.ZoomFactor - original) > 0.001) throw new InvalidOperationException("缩小无效。");
            AppLog.Info("详情大图解码、缩放与还原正常");
        }
        finally { CloseArtworkViewer(); }
    }

    private static async Task VerifyEpisodeRailAsync(ScrollViewer rail, ItemsRepeater repeater, int total)
    {
        var deadline = Environment.TickCount64 + 4000;
        while (repeater.TryGetElement(total - 1) is null || rail.ScrollableWidth - rail.HorizontalOffset > 1)
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("无法横向浏览到末集。");
            rail.ChangeView(rail.ScrollableWidth, null, null, true);
            await Task.Delay(50);
        }
        if (rail.ScrollableWidth <= 0 || rail.ScrollableHeight > 1)
            throw new InvalidOperationException("剧集视口没有横向排布。");
        AppLog.Info($"横排 {total} 集，末集可达，视口宽 {rail.ViewportWidth:0}，横向行程 {rail.ScrollableWidth:0}");
    }

    // 在独立诊断库内编码真实 JPEG，避免依赖网络、外部图片或用户媒体。
    private static async Task CreateSmokeLandscapeAsync(string path, int index, bool portrait = false)
    {
        var width = portrait ? 240 : 512;
        var height = portrait ? 360 : 288;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var offset = (y * width + x) * 4;
            var u = (double)x / width;
            var v = (double)y / height;
            var sun = Math.Pow((u - (portrait ? 0.59 : 0.78)) * width / height, 2) + Math.Pow(v - 0.37, 2) < 0.007;
            var ridge = v > 0.58 + 0.09 * Math.Sin(u * 13 + index) + 0.045 * Math.Cos(u * 29);
            var sea = v >= 0.71;
            pixels[offset] = (byte)(sea ? 108 + 32 * Math.Sin(y) : ridge ? 91 : sun ? 176 : 151 + v * 31);
            pixels[offset + 1] = (byte)(sea ? 65 : ridge ? 46 : sun ? 240 : 60 + v * 128);
            pixels[offset + 2] = (byte)(sea ? 31 : ridge ? 40 : sun ? 255 : 54 + v * 185 + index * 17 % 47);
            pixels[offset + 3] = 255;
        }
        using var file = File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite);
        using var stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
    }
}
