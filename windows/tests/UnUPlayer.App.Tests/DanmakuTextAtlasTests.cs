using System.Runtime.InteropServices;
using UnUPlayer.App.Danmaku;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Mathematics;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class DanmakuTextAtlasTests
{
    [Theory]
    [InlineData(1, 510, 512)]
    [InlineData(1, 511, 2048)]
    [InlineData(480, 31, 512)]
    [InlineData(480, 32, 2048)]
    [InlineData(1, 2046, 2048)]
    public void SurfaceHeightReservesBottomMargin(int y, int height, int expected)
    {
        Assert.Equal(expected, DanmakuTextAtlas.SurfaceHeightFor(y, height));
    }

    [Fact]
    public void ExpandingFirstPagePreservesPinnedGlyphPixelsAndSamplingCoordinates()
    {
        // 用软件设备验证真实的 Direct2D 栅格化与 GPU 复制，无需显卡或应用窗口。
        var result = D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Warp, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0 }, out var device, out _, out var context);
        Assert.False(result.Failure, result.ToString());
        using var ownedDevice = device!;
        using var ownedContext = context!;
        using var atlas = new DanmakuTextAtlas(ownedDevice, ownedContext);
        var first = Assert.IsType<DanmakuAtlasRegion>(atlas.TryGetRegion("UnU", 64, 2));
        Assert.Equal(512, first.Page.Surface.Height);
        var before = ReadGlyph(ownedDevice, ownedContext, first);
        Assert.Contains(before, value => value != 0);

        for (var i = 0; i < 32 && first.Page.Surface.Height == 512; i++)
        {
            var next = atlas.TryGetRegion($"{i} WWWWWWWWWWWWWWWWWWWW", 64, 2);
            Assert.NotNull(next);
            Assert.Same(first.Page, next.Page);
        }

        Assert.Equal(2048, first.Page.Surface.Height);
        Assert.Same(first, atlas.TryGetRegion("UnU", 64, 2));
        Assert.Equal(before, ReadGlyph(ownedDevice, ownedContext, first));
    }

    [Fact]
    public void StrokeDrawsSolidDarkOutlineWithinRegionPadding()
    {
        var result = D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Warp, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0 }, out var device, out _, out var context);
        Assert.False(result.Failure, result.ToString());
        using var ownedDevice = device!;
        using var ownedContext = context!;
        using var atlas = new DanmakuTextAtlas(ownedDevice, ownedContext);
        var region = Assert.IsType<DanmakuAtlasRegion>(atlas.TryGetRegion("弹幕Ag测试", 32, 2));
        Assert.True(atlas.LastStrokeUsedOutline, "正常字体文本应走字形轮廓描边而不是偏移回退");
        AssertStrokeAndBorder(ownedDevice, ownedContext, region);
    }

    [Fact]
    public void CompressedStrokeUsesGlyphOutlineAndStaysWithinRasterWidth()
    {
        var result = D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Warp, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0 }, out var device, out _, out var context);
        Assert.False(result.Failure, result.ToString());
        using var ownedDevice = device!;
        using var ownedContext = context!;
        using var atlas = new DanmakuTextAtlas(ownedDevice, ownedContext);
        var region = Assert.IsType<DanmakuAtlasRegion>(
            atlas.TryGetRegion(new string('长', 120) + "  ", 32, 2));
        Assert.True(region.Width > DanmakuTextAtlas.PageSize - 2, $"测试文本未触发压缩: {region.Width}");
        Assert.Equal(DanmakuTextAtlas.PageSize - 2, RegionRasterWidth(region));
        Assert.True(atlas.LastStrokeUsedOutline, "压缩弹幕应走字形轮廓描边");
        AssertStrokeAndBorder(ownedDevice, ownedContext, region);
    }

    private static void AssertStrokeAndBorder(ID3D11Device device, ID3D11DeviceContext context, DanmakuAtlasRegion region)
    {
        var pixels = ReadGlyph(device, context, region);
        var width = RegionRasterWidth(region);
        var height = (int)region.Height;
        var opaqueWhite = 0;
        var solidDark = 0;
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            byte b = pixels[offset], g = pixels[offset + 1], r = pixels[offset + 2], a = pixels[offset + 3];
            if (a == 255 && r >= 250 && g >= 250 && b >= 250) opaqueWhite++;
            if (a >= 200 && r <= 10 && g <= 10 && b <= 10) solidDark++;
        }
        Assert.True(opaqueWhite > 200, $"白色字形填充不足: {opaqueWhite}");
        Assert.True(solidDark > 200, $"黑色描边不足: {solidDark}");
        for (var x = 0; x < width; x++)
        {
            Assert.Equal(0, pixels[(x + 0) * 4 + 3]);
            Assert.Equal(0, pixels[((height - 1) * width + x) * 4 + 3]);
        }
        for (var y = 0; y < height; y++)
        {
            Assert.Equal(0, pixels[(y * width) * 4 + 3]);
            Assert.Equal(0, pixels[(y * width + width - 1) * 4 + 3]);
        }
    }

    private static int RegionRasterWidth(DanmakuAtlasRegion region) =>
        (int)Math.Round((region.U1 - region.U0) * DanmakuTextAtlas.PageSize);

    private static byte[] ReadGlyph(ID3D11Device device, ID3D11DeviceContext context, DanmakuAtlasRegion region)
    {
        var surface = region.Page.Surface;
        var left = (int)Math.Round(region.U0 * DanmakuTextAtlas.PageSize);
        var top = (int)Math.Round(region.V0 * DanmakuTextAtlas.PageSize);
        var width = RegionRasterWidth(region);
        var height = (int)region.Height;
        var desc = surface.Texture.Description;
        desc.Width = (uint)width;
        desc.Height = (uint)height;
        desc.Usage = ResourceUsage.Staging;
        desc.BindFlags = BindFlags.None;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        using var staging = device.CreateTexture2D(desc);
        context.CopySubresourceRegion(staging, 0, 0, 0, 0, surface.Texture, 0,
            new Box(left, top, 0, left + width, top + height, 1));
        var mapped = context.Map(staging, 0, MapMode.Read, MapFlags.None);
        try
        {
            var pixels = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(mapped.DataPointer + y * (int)mapped.RowPitch, pixels, y * width * 4, width * 4);
            }
            return pixels;
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }
}
