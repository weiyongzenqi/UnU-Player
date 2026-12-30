using System.Numerics;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2DFactoryType = Vortice.Direct2D1.FactoryType;
using DWriteFactoryType = Vortice.DirectWrite.FactoryType;

namespace UnUPlayer.App.Danmaku;

/// <summary>同一 D3D11 纹理同时作为 Direct2D 渲染目标与像素着色器采样源。</summary>
internal sealed record DanmakuAtlasSurface(
    ID3D11Texture2D Texture, ID3D11ShaderResourceView Srv, ID2D1Bitmap1 Bitmap, int Height) : IDisposable
{
    public void Dispose()
    {
        Bitmap.Dispose();
        Srv.Dispose();
        Texture.Dispose();
    }
}

/// <summary>扩容只替换纹理，当前帧固定的页、区域和批次仍引用同一对象。</summary>
internal sealed class DanmakuAtlasPage(DanmakuAtlasSurface surface) : IDisposable
{
    public DanmakuAtlasSurface Surface { get; set; } = surface;
    public HashSet<DanmakuAtlasKey> Keys { get; } = [];
    public int ShelfX { get; set; }
    public int ShelfY { get; set; }
    public int ShelfHeight { get; set; }
    public long LastUseTick { get; set; }

    public void Dispose() => Surface.Dispose();
}

internal readonly record struct DanmakuAtlasKey(string Text, int FontBits, int StrokeBits);

/// <summary>Direct2D 设备级持久失败（如 EndDraw 返回失败 HRESULT），与单条文本可跳过的布局失败区分。</summary>
internal sealed class DanmakuAtlasDeviceException : Exception
{
    public DanmakuAtlasDeviceException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

internal sealed record DanmakuAtlasRegion(
    DanmakuAtlasPage Page,
    float U0,
    float V0,
    float U1,
    float V1,
    float Width,
    float Height);

/// <summary>
/// DirectWrite 排版 + Direct2D 字形/描边栅格化到有界 LRU 图集页。
/// 只允许渲染线程访问；图集输出为预乘 alpha 的白色文字与黑色描边，逐实例着色在像素着色器完成。
/// </summary>
internal sealed class DanmakuTextAtlas : IDisposable
{
    public const int PageSize = 2048;
    public const int MaxPages = 4;
    private const int CompactHeight = 512;
    private const int Margin = 1;
    private const int UsableSize = PageSize - 2 * Margin;
    private const int MaxHorizontalReduction = 4;

    // 仅压缩超宽弹幕的横向采样，保留纵向清晰度。测量和顶点仍用原始宽高。
    internal readonly record struct RegionSize(int Width, int Height, int RasterWidth)
    {
        public Matrix3x2 RasterTransform(int x) =>
            Matrix3x2.CreateScale((float)RasterWidth / Width, 1f, new Vector2(x, 0f));
    }

    internal static RegionSize? SizeFor(int width, int height) =>
        width > 0 && width <= UsableSize * MaxHorizontalReduction && height > 0 && height <= UsableSize
            ? new RegionSize(width, height, Math.Min(width, UsableSize))
            : null;

    // 首次只分配 4 MiB；旧区域仍按 2048 的逻辑高度记录，最后写顶点时统一换算。
    internal static int SurfaceHeightFor(int y, int height) =>
        y + height + Margin <= CompactHeight ? CompactHeight : PageSize;

    internal static float VerticalScale(int surfaceHeight) => (float)PageSize / surfaceHeight;
    private const float LayoutMaxWidth = 16384f;

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID2D1Factory1 _d2dFactory;
    private readonly ID2D1Device _d2dDevice;
    private readonly ID2D1DeviceContext _d2dContext;
    private readonly IDWriteFactory _dwriteFactory;
    private readonly ID2D1SolidColorBrush _whiteBrush;
    private readonly ID2D1SolidColorBrush _blackBrush;
    private readonly ID2D1SolidColorBrush _transparentBrush;
    private readonly ID2D1StrokeStyle _strokeStyle;
    private readonly Dictionary<int, IDWriteTextFormat> _formats = [];
    private readonly Dictionary<DanmakuAtlasKey, DanmakuAtlasRegion> _entries = [];
    private readonly List<DanmakuAtlasPage> _pages = [];
    private readonly HashSet<DanmakuAtlasPage> _pinnedPages = [];
    private long _useTick;
    private int _skippedOversize;
    private int _rasterizeErrorLogged;
    private bool _disposed;

    internal bool LastStrokeUsedOutline { get; private set; }

    public DanmakuTextAtlas(ID3D11Device device, ID3D11DeviceContext context)
    {
        _device = device;
        _context = context;
        var d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(D2DFactoryType.SingleThreaded, DebugLevel.None);
        ID2D1Device? d2dDevice = null;
        ID2D1DeviceContext? d2dContext = null;
        IDWriteFactory? dwriteFactory = null;
        ID2D1SolidColorBrush? whiteBrush = null;
        ID2D1SolidColorBrush? blackBrush = null;
        ID2D1SolidColorBrush? transparentBrush = null;
        ID2D1StrokeStyle? strokeStyle = null;
        try
        {
            using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
            d2dDevice = d2dFactory.CreateDevice(dxgiDevice);
            d2dContext = d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
            d2dContext.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
            dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>(DWriteFactoryType.Shared);
            whiteBrush = d2dContext.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 1f));
            blackBrush = d2dContext.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 1f));
            transparentBrush = d2dContext.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0f));
            strokeStyle = d2dFactory.CreateStrokeStyle(new StrokeStyleProperties
            {
                StartCap = CapStyle.Round,
                EndCap = CapStyle.Round,
                LineJoin = LineJoin.Round,
                MiterLimit = 10f,
            });
            _d2dFactory = d2dFactory;
            _d2dDevice = d2dDevice;
            _d2dContext = d2dContext;
            _dwriteFactory = dwriteFactory;
            _whiteBrush = whiteBrush;
            _blackBrush = blackBrush;
            _transparentBrush = transparentBrush;
            _strokeStyle = strokeStyle;
        }
        catch
        {
            strokeStyle?.Dispose();
            transparentBrush?.Dispose();
            blackBrush?.Dispose();
            whiteBrush?.Dispose();
            dwriteFactory?.Dispose();
            d2dContext?.Dispose();
            d2dDevice?.Dispose();
            d2dFactory.Dispose();
            throw;
        }
    }

    /// <summary>标记当前活跃弹幕对应区域所在页为 pinned，本轮与后续帧内禁止淘汰这些页。</summary>
    public void BeginPinnedFrame(IReadOnlyList<ActiveDanmaku> active, float fontPx, float strokePx)
    {
        _pinnedPages.Clear();
        if (_disposed || active.Count == 0) return;
        if (!(fontPx > 0) || !float.IsFinite(fontPx)) return;
        foreach (var item in active)
        {
            if (string.IsNullOrWhiteSpace(item.Entry.Text)) continue;
            var key = BuildKey(item.Entry.Text, fontPx, strokePx);
            if (_entries.TryGetValue(key, out var region))
            {
                _pinnedPages.Add(region.Page);
            }
        }
    }

    public bool IsCached(string text, float fontPx, float strokePx) =>
        !_disposed && _entries.ContainsKey(BuildKey(text, fontPx, strokePx));

    public DanmakuAtlasRegion? TryGetRegion(string text, float fontPx, float strokePx)
    {
        if (_disposed) return null;
        if (string.IsNullOrWhiteSpace(text) || !(fontPx > 0) || !float.IsFinite(fontPx)) return null;
        var key = BuildKey(text, fontPx, strokePx);
        if (_entries.TryGetValue(key, out var cached))
        {
            cached.Page.LastUseTick = ++_useTick;
            _pinnedPages.Add(cached.Page);
            return cached;
        }
        return Rasterize(key, text, fontPx, strokePx);
    }

    private DanmakuAtlasRegion? Rasterize(
        DanmakuAtlasKey key,
        string text,
        float fontPx,
        float strokePx)
    {
        IDWriteTextLayout layout;
        try
        {
            var format = GetTextFormat(fontPx);
            layout = _dwriteFactory.CreateTextLayout(
                text,
                format,
                LayoutMaxWidth,
                Math.Max(fontPx * 2.5f, fontPx + 8f));
        }
        catch (Exception ex)
        {
            LogRasterizeFailure(ex);
            return null;
        }
        using (layout)
        {
            var safeStroke = float.IsFinite(strokePx) ? Math.Max(0f, Math.Min(strokePx, 16f)) : 0f;
            var pad = (float)Math.Ceiling(safeStroke + 1f);
            int regionWidth;
            int regionHeight;
            try
            {
                var metrics = layout.Metrics;
                var textWidth = Math.Max(metrics.Width, metrics.WidthIncludingTrailingWhitespace);
                var textHeight = metrics.Height;
                if (!(textWidth > 0f) || !(textHeight > 0f) || !float.IsFinite(textWidth) || !float.IsFinite(textHeight))
                {
                    return null;
                }
                regionWidth = (int)Math.Ceiling(textWidth + pad * 2f);
                regionHeight = (int)Math.Ceiling(textHeight + pad * 2f);
            }
            catch (Exception ex)
            {
                LogRasterizeFailure(ex);
                return null;
            }
            if (SizeFor(regionWidth, regionHeight) is not { } size)
            {
                if (Interlocked.Increment(ref _skippedOversize) == 10)
                {
                    Services.AppLog.Warn("弹幕文本超出图集尺寸上限，后续超宽文本将被跳过");
                }
                return null;
            }

            try
            {
                if (!TryAllocatePage(size.RasterWidth, size.Height, out var page, out var regionX, out var regionY))
                {
                    return null;
                }
                if (page.Surface.Height < SurfaceHeightFor(regionY, size.Height)) GrowPage(page);
                try
                {
                    DrawRegion(page, layout, regionX, regionY, size, pad, safeStroke);
                }
                catch (DanmakuAtlasDeviceException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRasterizeFailure(ex);
                    return null;
                }

                var region = new DanmakuAtlasRegion(
                    page,
                    regionX / (float)PageSize,
                    regionY / (float)PageSize,
                    (regionX + size.RasterWidth) / (float)PageSize,
                    (regionY + size.Height) / (float)PageSize,
                    size.Width,
                    size.Height);
                _entries[key] = region;
                page.Keys.Add(key);
                page.LastUseTick = ++_useTick;
                _pinnedPages.Add(page);
                return region;
            }
            catch (DanmakuAtlasDeviceException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogRasterizeFailure(ex);
                return null;
            }
        }
    }

    private void LogRasterizeFailure(Exception ex)
    {
        // 单条文本布局/绘制可恢复失败不缓存区域，下一帧可重试；仅记录一次告警。
        if (Interlocked.Exchange(ref _rasterizeErrorLogged, 1) == 0)
        {
            Services.AppLog.Warn($"弹幕图集栅格化失败: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void DrawRegion(
        DanmakuAtlasPage page,
        IDWriteTextLayout layout,
        int x,
        int y,
        RegionSize size,
        float pad,
        float strokePx)
    {
        LastStrokeUsedOutline = false;
        _d2dContext.Target = page.Surface.Bitmap;
        _d2dContext.Transform = Matrix3x2.Identity;
        _d2dContext.BeginDraw();
        try
        {
            // 先在图集像素坐标下固定裁剪区，再以左边界为轴压缩字形和描边。
            _d2dContext.PushAxisAlignedClip(
                new RawRectF(x, y, x + size.RasterWidth, y + size.Height),
                AntialiasMode.Aliased);
            try
            {
                var compressed = size.RasterWidth != size.Width;
                if (compressed) _d2dContext.Transform = size.RasterTransform(x);
                if (strokePx > 0.01f)
                {
                    var outlines = new GlyphRunOutlineRenderer(_d2dFactory);
                    try
                    {
                        layout.Draw(outlines, 0f, 0f);
                        if (outlines.Runs.Count > 0)
                        {
                            // 用真实字形轮廓描边（圆角连接），避免多方向平移字形叠加造成重影和锯齿状描边。
                            foreach (var run in outlines.Runs)
                            {
                                var transform = Matrix3x2.CreateTranslation(run.Origin.X + x + pad, run.Origin.Y + y + pad);
                                if (compressed)
                                    transform *= Matrix3x2.CreateScale((float)size.RasterWidth / size.Width, 1f, new Vector2(x, 0f));
                                _d2dContext.Transform = transform;
                                _d2dContext.DrawGeometry(run.Geometry, _blackBrush, strokePx * 2f, _strokeStyle);
                            }
                            _d2dContext.Transform = compressed ? size.RasterTransform(x) : Matrix3x2.Identity;
                            LastStrokeUsedOutline = !outlines.HasUnsupportedRun;
                            // 个别 run 无轮廓时补走偏移回退，避免该 run 完全没有描边。
                            if (outlines.HasUnsupportedRun) DrawOffsetStroke(layout, x + pad, y + pad, strokePx);
                        }
                        else
                        {
                            DrawOffsetStroke(layout, x + pad, y + pad, strokePx);
                        }
                    }
                    finally
                    {
                        outlines.ReleaseGeometries();
                        outlines.Dispose();
                    }
                }
                _d2dContext.DrawTextLayout(new Vector2(x + pad, y + pad), layout, _whiteBrush);
            }
            finally
            {
                // 无论是否压缩或绘制抛异常，都清除本次设置的变换，防止影响后续文本。
                _d2dContext.Transform = Matrix3x2.Identity;
                _d2dContext.PopAxisAlignedClip();
            }
        }
        finally
        {
            var endResult = _d2dContext.EndDraw(out _, out _);
            if (endResult.Failure)
            {
                throw new DanmakuAtlasDeviceException($"Direct2D EndDraw 失败: {endResult}");
            }
        }
        // EndDraw 已结束本次写入。同设备的后续采样和 Present 按序提交，无需逐条强制 Flush。
    }

    private void DrawOffsetStroke(IDWriteTextLayout layout, float anchorX, float anchorY, float strokePx)
    {
        // 字体没有可描边轮廓（如位图/彩色字形）时保持原有回退，至少不丢失文字。
        for (var i = 0; i < 8; i++)
        {
            var angle = i * MathF.PI / 4f;
            var dx = MathF.Cos(angle) * strokePx;
            var dy = MathF.Sin(angle) * strokePx;
            _d2dContext.DrawTextLayout(new Vector2(anchorX + dx, anchorY + dy), layout, _blackBrush);
        }
    }

    /// <summary>收集文本布局各字形 run 的真实轮廓路径，供圆角描边使用。</summary>
    private sealed class GlyphRunOutlineRenderer : TextRendererBase
    {
        private readonly ID2D1Factory _factory;
        internal List<(ID2D1PathGeometry Geometry, Vector2 Origin)> Runs { get; } = [];
        internal bool HasUnsupportedRun { get; private set; }

        internal GlyphRunOutlineRenderer(ID2D1Factory factory) => _factory = factory;

        public override void DrawGlyphRun(
            IntPtr clientDrawingContext,
            float baselineOriginX,
            float baselineOriginY,
            MeasuringMode measuringMode,
            GlyphRun glyphRun,
            GlyphRunDescription glyphRunDescription,
            SharpGen.Runtime.IUnknown clientDrawingEffect)
        {
            if (glyphRun.Indices is not { Length: > 0 } indices) return;
            if (glyphRun.FontFace is null)
            {
                HasUnsupportedRun = true;
                return;
            }
            ID2D1PathGeometry? geometry = null;
            ID2D1GeometrySink? sink = null;
            try
            {
                geometry = _factory.CreatePathGeometry();
                sink = geometry.Open();
                glyphRun.FontFace.GetGlyphRunOutline(
                    glyphRun.FontEmSize,
                    indices,
                    glyphRun.Advances,
                    glyphRun.Offsets,
                    glyphRun.IsSideways,
                    (glyphRun.BidiLevel & 1) != 0,
                    sink);
                sink.Close();
                if (geometry.FigureCount == 0)
                {
                    geometry.Dispose();
                    return;
                }
                Runs.Add((geometry, new Vector2(baselineOriginX, baselineOriginY)));
                geometry = null;
            }
            catch
            {
                HasUnsupportedRun = true;
                geometry?.Dispose();
            }
            finally
            {
                sink?.Dispose();
            }
        }

        internal void ReleaseGeometries()
        {
            foreach (var run in Runs) run.Geometry.Dispose();
            Runs.Clear();
        }
    }

    private IDWriteTextFormat GetTextFormat(float fontPx)
    {
        var bits = BitConverter.SingleToInt32Bits(fontPx);
        if (_formats.TryGetValue(bits, out var existing)) return existing;
        var format = _dwriteFactory.CreateTextFormat(
            "Segoe UI",
            null,
            FontWeight.Normal,
            FontStyle.Normal,
            FontStretch.Normal,
            fontPx,
            "zh-CN");
        format.WordWrapping = WordWrapping.NoWrap;
        format.TextAlignment = TextAlignment.Leading;
        format.ParagraphAlignment = ParagraphAlignment.Near;
        _formats[bits] = format;
        return format;
    }

    private bool TryAllocatePage(
        int width,
        int height,
        out DanmakuAtlasPage page,
        out int x,
        out int y)
    {
        foreach (var candidate in _pages)
        {
            if (TryAllocateFromPage(candidate, width, height, out x, out y))
            {
                page = candidate;
                return true;
            }
        }
        if (_pages.Count < MaxPages)
        {
            // 仅第一页按需扩高，后续密集弹幕直接用大页，扩容瞬时开销也不超过四页的预算。
            var pageHeight = _pages.Count == 0 ? SurfaceHeightFor(Margin, height) : PageSize;
            page = new DanmakuAtlasPage(CreateSurface(pageHeight));
            _pages.Add(page);
            if (TryAllocateFromPage(page, width, height, out x, out y)) return true;
        }
        // 全部页已满：淘汰最久未使用的非 pinned 页，避免清掉当前活跃弹幕所在页导致单帧错字或闪烁。
        DanmakuAtlasPage? victim = null;
        var victimTick = long.MaxValue;
        foreach (var candidate in _pages)
        {
            if (_pinnedPages.Contains(candidate)) continue;
            if (candidate.LastUseTick < victimTick)
            {
                victimTick = candidate.LastUseTick;
                victim = candidate;
            }
        }
        if (victim is null)
        {
            page = null!;
            x = 0;
            y = 0;
            return false;
        }
        foreach (var key in victim.Keys) _entries.Remove(key);
        victim.Keys.Clear();
        victim.ShelfX = 0;
        victim.ShelfY = 0;
        victim.ShelfHeight = 0;
        ClearSurface(victim.Surface);
        page = victim;
        x = 0;
        y = 0;
        return TryAllocateFromPage(page, width, height, out x, out y);
    }

    private static bool TryAllocateFromPage(
        DanmakuAtlasPage page,
        int width,
        int height,
        out int x,
        out int y)
    {
        if (page.ShelfX > 0 && page.ShelfX + width > PageSize - Margin)
        {
            page.ShelfY += page.ShelfHeight + Margin;
            page.ShelfX = 0;
            page.ShelfHeight = 0;
        }
        if (page.ShelfY + height > PageSize - Margin)
        {
            x = 0;
            y = 0;
            return false;
        }
        x = page.ShelfX == 0 ? Margin : page.ShelfX;
        y = page.ShelfY == 0 ? Margin : page.ShelfY;
        if (x + width > PageSize - Margin)
        {
            x = 0;
            y = 0;
            return false;
        }
        page.ShelfX = x + width + Margin;
        page.ShelfHeight = Math.Max(page.ShelfHeight, height);
        return true;
    }

    private void GrowPage(DanmakuAtlasPage page)
    {
        var previous = page.Surface;
        var expanded = CreateSurface(PageSize);
        try
        {
            // 每页至多扩容一次。仅复制已有字形，不触碰视频纹理，也无需 CPU 回读。
            _context.CopySubresourceRegion(expanded.Texture, 0, 0, 0, 0, previous.Texture, 0);
        }
        catch (Exception ex)
        {
            expanded.Dispose();
            throw new DanmakuAtlasDeviceException("弹幕图集页扩容失败", ex);
        }
        page.Surface = expanded;
        previous.Dispose();
    }

    private DanmakuAtlasSurface CreateSurface(int height)
    {
        var description = new Texture2DDescription
        {
            Width = PageSize,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        ID3D11Texture2D? texture = null;
        ID3D11ShaderResourceView? srv = null;
        ID2D1Bitmap1? bitmap = null;
        try
        {
            texture = _device.CreateTexture2D(description);
            srv = _device.CreateShaderResourceView(texture);
            using var surface = texture.QueryInterface<IDXGISurface>();
            bitmap = _d2dContext.CreateBitmapFromDxgiSurface(
                surface,
                new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                    96f,
                    96f,
                    BitmapOptions.Target));
            var created = new DanmakuAtlasSurface(texture, srv, bitmap, height);
            ClearSurface(created);
            return created;
        }
        catch (DanmakuAtlasDeviceException)
        {
            bitmap?.Dispose();
            srv?.Dispose();
            texture?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            bitmap?.Dispose();
            srv?.Dispose();
            texture?.Dispose();
            // D3D/D2D 设备级资源创建失败，按持久失败上报给宿主禁用弹幕层，而非当作单条文本失败重试。
            throw new DanmakuAtlasDeviceException(
                $"弹幕图集页创建失败: {ex.GetType().Name}: {ex.Message}",
                ex);
        }
    }

    private void ClearSurface(DanmakuAtlasSurface surface)
    {
        _d2dContext.Target = surface.Bitmap;
        _d2dContext.BeginDraw();
        _d2dContext.PrimitiveBlend = PrimitiveBlend.Copy;
        _d2dContext.FillRectangle(
            new RawRectF(0, 0, PageSize, surface.Height),
            _transparentBrush);
        _d2dContext.PrimitiveBlend = PrimitiveBlend.SourceOver;
        var endResult = _d2dContext.EndDraw(out _, out _);
        if (endResult.Failure)
        {
            throw new DanmakuAtlasDeviceException($"Direct2D Clear EndDraw 失败: {endResult}");
        }
        _context.Flush();
    }

    private static DanmakuAtlasKey BuildKey(string text, float fontPx, float strokePx) =>
        new(
            text,
            BitConverter.SingleToInt32Bits(fontPx),
            BitConverter.SingleToInt32Bits(
                float.IsFinite(strokePx) ? Math.Min(16f, Math.Max(0f, strokePx)) : 0f));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _entries.Clear();
        _pinnedPages.Clear();
        foreach (var page in _pages) page.Dispose();
        _pages.Clear();
        foreach (var format in _formats.Values) format.Dispose();
        _formats.Clear();
        _strokeStyle.Dispose();
        _transparentBrush.Dispose();
        _blackBrush.Dispose();
        _whiteBrush.Dispose();
        _d2dContext.Dispose();
        _d2dDevice.Dispose();
        _d2dFactory.Dispose();
        _dwriteFactory.Dispose();
    }
}
