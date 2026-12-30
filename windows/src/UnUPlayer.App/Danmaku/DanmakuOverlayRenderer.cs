using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace UnUPlayer.App.Danmaku;

/// <summary>
/// D3D11 弹幕叠层渲染器：DirectWrite/Direct2D 图集负责文字与描边栅格化，
/// 本类负责构建每帧动态顶点缓冲、按图集页合批绘制到交换链 backbuffer。
/// 只允许播放器渲染线程访问；初始化失败仅禁用弹幕层，不影响视频播放。
/// </summary>
internal sealed class DanmakuOverlayRenderer : IDisposable
{
    private const int VertexBytes = 32;

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly List<PageBatch> _batches = [];
    private DanmakuTextAtlas? _atlas;
    private ID3D11VertexShader? _vertexShader;
    private ID3D11PixelShader? _pixelShader;
    private ID3D11InputLayout? _inputLayout;
    private ID3D11Buffer? _vertexBuffer;
    private ID3D11BlendState? _blendState;
    private ID3D11RasterizerState? _rasterizerState;
    private ID3D11DepthStencilState? _depthStencilState;
    private ID3D11SamplerState? _samplerState;
    private int _vertexCapacity;
    private bool _initialized;
    private bool _failed;
    private Exception? _failure;
    private bool _disposed;
    private long _drawnFrames;
    private long _skippedNoRegion;

    public DanmakuOverlayRenderer(ID3D11Device device, ID3D11DeviceContext context)
    {
        _device = device;
        _context = context;
    }

    public long DrawnFrames => Interlocked.Read(ref _drawnFrames);
    public long SkippedNoRegion => Interlocked.Read(ref _skippedNoRegion);
    public bool Failed => _failed;
    public Exception? Failure => _failure;

    public bool IsCached(string text, float fontPx, float strokePx) =>
        _atlas?.IsCached(text, fontPx, strokePx) == true;

    /// <summary>在引擎激活回调中按当前字号/描边测量并确保图集区域存在，返回渲染宽度（像素）。</summary>
    public float MeasureAndRasterize(string text, float fontPx, float strokePx)
    {
        var region = TryGetRegion(text, fontPx, strokePx);
        return region?.Width ?? 0f;
    }

    public DanmakuAtlasRegion? TryGetRegion(string text, float fontPx, float strokePx)
    {
        if (!EnsureInitialized()) return null;
        try
        {
            _atlas ??= new DanmakuTextAtlas(_device, _context);
            return _atlas.TryGetRegion(text, fontPx, strokePx);
        }
        catch (Exception ex)
        {
            // 图集设备级异常（EndDraw 失败等）视为持久失败，交由宿主禁用弹幕层；
            // 单条文本的布局/栅格化失败已在图集内部降级为 null，不会走到这里。
            MarkFailed(ex);
            return null;
        }
    }

    /// <summary>帧首标记当前活跃弹幕所在图集页，防止本帧栅格化新弹幕时淘汰在用页。</summary>
    public void BeginPinnedFrame(IReadOnlyList<ActiveDanmaku> active, float fontPx, float strokePx)
    {
        if (_disposed || _atlas is null) return;
        try
        {
            _atlas.BeginPinnedFrame(active, fontPx, strokePx);
        }
        catch
        {
            // 页固定仅用于减少抖动，失败不影响渲染。
        }
    }

    /// <summary>
    /// 将活跃弹幕绘制到目标渲染目标。返回 true 表示至少提交了一次绘制。
    /// 调用前视频帧应已复制到同一 backbuffer，mpv 渲染后管线状态需完全重设。
    /// </summary>
    public bool TryRender(
        IReadOnlyList<ActiveDanmaku> active,
        DanmakuRenderEngine engine,
        float screenWidth,
        float screenHeight,
        ID3D11RenderTargetView targetView)
    {
        if (_disposed || active.Count == 0 || !(screenWidth > 0) || !(screenHeight > 0)) return false;
        if (!EnsureInitialized()) return false;
        var config = engine.Config;
        var opacity = Math.Clamp(config.Opacity, 0f, 1f);
        if (opacity <= 0f) return false;
        var fontPx = engine.FontPx;
        var strokePx = engine.StrokePx;

        foreach (var batch in _batches) batch.Vertices.Clear();
        var batchCount = 0;
        PageBatch? current = null;
        DanmakuAtlasPage? currentPage = null;
        var totalVertices = 0;
        foreach (var item in active)
        {
            var region = TryGetRegion(item.Entry.Text, fontPx, strokePx);
            if (region is null)
            {
                Interlocked.Increment(ref _skippedNoRegion);
                continue;
            }
            // 仅合并连续同页的弹幕，保持活跃列表的原始叠放顺序（后出现的弹幕在上层）。
            if (current is null || !ReferenceEquals(currentPage, region.Page))
            {
                if (batchCount < _batches.Count)
                {
                    current = _batches[batchCount];
                    current.Page = region.Page;
                }
                else
                {
                    current = new PageBatch(region.Page);
                    _batches.Add(current);
                }
                batchCount++;
                currentPage = region.Page;
            }
            var laneY = engine.LaneY(item.Entry.Mode, item.Lane, screenHeight);
            var y = laneY + Math.Max(0f, (engine.LaneHeight - region.Height) * 0.5f);
            AppendQuad(current, item, region, item.X, y, screenWidth, screenHeight, opacity);
            totalVertices += 6;
        }
        if (totalVertices == 0) return false;

        EnsureVertexCapacity(totalVertices);
        var mapped = _context.Map(_vertexBuffer!, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            unsafe
            {
                var destination = (DanmakuVertex*)mapped.DataPointer;
                for (var i = 0; i < batchCount; i++)
                {
                    var batch = _batches[i];
                    // 同一批次内后续文字可能使图集扩高，须按最终纹理高度统一换算采样坐标。
                    var scale = DanmakuTextAtlas.VerticalScale(batch.Page.Surface.Height);
                    foreach (var vertex in batch.Vertices)
                    {
                        var output = vertex;
                        output.Uv.Y *= scale;
                        *destination++ = output;
                    }
                }
            }
        }
        finally
        {
            _context.Unmap(_vertexBuffer!);
        }

        _context.OMSetRenderTargets(targetView, null!);
        _context.RSSetViewport(0, 0, screenWidth, screenHeight);
        _context.IASetVertexBuffer(0, _vertexBuffer!, VertexBytes);
        _context.IASetInputLayout(_inputLayout);
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _context.VSSetShader(_vertexShader!);
        _context.PSSetShader(_pixelShader!);
        _context.PSSetSampler(0, _samplerState!);
        _context.OMSetBlendState(_blendState!);
        _context.OMSetDepthStencilState(_depthStencilState!, 0);
        _context.RSSetState(_rasterizerState);

        var startVertex = 0u;
        for (var i = 0; i < batchCount; i++)
        {
            var batch = _batches[i];
            var count = batch.Vertices.Count;
            _context.PSSetShaderResource(0, batch.Page.Surface.Srv);
            _context.Draw((uint)count, startVertex);
            startVertex += (uint)count;
        }
        // 解除图集 SRV 绑定，避免下一帧 Direct2D 把同一纹理设为渲染目标时出现 SRV/RTV 冲突。
        _context.PSSetShaderResource(0, null!);
        Interlocked.Increment(ref _drawnFrames);
        return true;
    }

    private static void AppendQuad(
        PageBatch batch,
        ActiveDanmaku item,
        DanmakuAtlasRegion region,
        float x,
        float y,
        float screenWidth,
        float screenHeight,
        float opacity)
    {
        var x0 = x / screenWidth * 2f - 1f;
        var y0 = 1f - y / screenHeight * 2f;
        var x1 = (x + region.Width) / screenWidth * 2f - 1f;
        var y1 = 1f - (y + region.Height) / screenHeight * 2f;
        var u0 = region.U0;
        var v0 = region.V0;
        var u1 = region.U1;
        var v1 = region.V1;
        var rgb = item.Entry.Color;
        var color = new Vector4(
            ((rgb >> 16) & 0xFF) / 255f,
            ((rgb >> 8) & 0xFF) / 255f,
            (rgb & 0xFF) / 255f,
            opacity);
        batch.Vertices.Add(new DanmakuVertex(new Vector2(x0, y0), new Vector2(u0, v0), color));
        batch.Vertices.Add(new DanmakuVertex(new Vector2(x1, y0), new Vector2(u1, v0), color));
        batch.Vertices.Add(new DanmakuVertex(new Vector2(x1, y1), new Vector2(u1, v1), color));
        batch.Vertices.Add(new DanmakuVertex(new Vector2(x0, y0), new Vector2(u0, v0), color));
        batch.Vertices.Add(new DanmakuVertex(new Vector2(x1, y1), new Vector2(u1, v1), color));
        batch.Vertices.Add(new DanmakuVertex(new Vector2(x0, y1), new Vector2(u0, v1), color));
    }

    private void EnsureVertexCapacity(int vertexCount)
    {
        if (_vertexCapacity >= vertexCount && _vertexBuffer is not null) return;
        var capacity = Math.Max(256, _vertexCapacity);
        while (capacity < vertexCount)
        {
            capacity = capacity > 32_768 ? capacity + 32_768 : capacity * 2;
        }
        ID3D11Buffer? created = null;
        try
        {
            created = _device.CreateBuffer(
                (uint)(capacity * VertexBytes),
                BindFlags.VertexBuffer,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write,
                ResourceOptionFlags.None,
                0);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"弹幕顶点缓冲创建失败: {ex.Message}", ex);
        }
        if (created is null) throw new InvalidOperationException("弹幕顶点缓冲创建返回空");
        _vertexBuffer?.Dispose();
        _vertexBuffer = created;
        _vertexCapacity = capacity;
    }

    private void MarkFailed(Exception ex)
    {
        _failed = true;
        _failure ??= ex;
    }

    private bool EnsureInitialized()
    {
        if (_disposed || _failed) return false;
        if (_initialized) return true;
        try
        {
            var vsCode = CompileShader(VertexShaderSource, "VSMain", "vs_4_0");
            var psCode = CompileShader(PixelShaderSource, "PSMain", "ps_4_0");
            _vertexShader = _device.CreateVertexShader(vsCode.Span, null);
            _pixelShader = _device.CreatePixelShader(psCode.Span, null);
            _inputLayout = _device.CreateInputLayout(
                [
                    new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0),
                    new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
                    new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 16, 0),
                ],
                vsCode.Span);
            _blendState = _device.CreateBlendState(
                new BlendDescription(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha));
            _rasterizerState = _device.CreateRasterizerState(RasterizerDescription.CullNone);
            _depthStencilState = _device.CreateDepthStencilState(DepthStencilDescription.None);
            _samplerState = _device.CreateSamplerState(new SamplerDescription(
                Filter.MinMagMipLinear,
                TextureAddressMode.Clamp,
                TextureAddressMode.Clamp,
                TextureAddressMode.Clamp,
                0f,
                1,
                ComparisonFunction.Never,
                0f,
                0f));
            EnsureVertexCapacity(256);
            _initialized = true;
            Services.AppLog.Info("弹幕渲染器已初始化（DirectWrite 图集 + D3D11 合批）");
            return true;
        }
        catch (Exception ex)
        {
            MarkFailed(ex);
            DisposeNative();
            return false;
        }
    }

    private static ReadOnlyMemory<byte> CompileShader(string source, string entry, string profile)
    {
        return Compiler.Compile(
            source,
            entry,
            "danmaku.hlsl",
            profile,
            ShaderFlags.OptimizationLevel1,
            EffectFlags.None);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeNative();
    }

    /// <summary>切集、清空或关闭弹幕时释放图集与批次，保留已编译的着色器供下一次使用。</summary>
    public void ReleaseAtlas()
    {
        _batches.Clear();
        var atlas = _atlas;
        _atlas = null;
        atlas?.Dispose();
    }

    private void DisposeNative()
    {
        ReleaseAtlas();
        _inputLayout?.Dispose();
        _inputLayout = null;
        _vertexBuffer?.Dispose();
        _vertexBuffer = null;
        _blendState?.Dispose();
        _blendState = null;
        _rasterizerState?.Dispose();
        _rasterizerState = null;
        _depthStencilState?.Dispose();
        _depthStencilState = null;
        _samplerState?.Dispose();
        _samplerState = null;
        _pixelShader?.Dispose();
        _pixelShader = null;
        _vertexShader?.Dispose();
        _vertexShader = null;
        _vertexCapacity = 0;
    }

    private sealed class PageBatch
    {
        public PageBatch(DanmakuAtlasPage page)
        {
            Page = page;
        }

        public DanmakuAtlasPage Page { get; set; }
        public List<DanmakuVertex> Vertices { get; } = [];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DanmakuVertex
    {
        public DanmakuVertex(Vector2 position, Vector2 uv, Vector4 color)
        {
            Position = position;
            Uv = uv;
            Color = color;
        }

        public Vector2 Position;
        public Vector2 Uv;
        public Vector4 Color;
    }

    private const string VertexShaderSource = """
        struct VSInput
        {
            float2 position : POSITION;
            float2 uv : TEXCOORD0;
            float4 color : COLOR0;
        };

        struct PSInput
        {
            float4 position : SV_Position;
            float2 uv : TEXCOORD0;
            float4 color : COLOR0;
        };

        PSInput VSMain(VSInput input)
        {
            PSInput output;
            output.position = float4(input.position, 0.0f, 1.0f);
            output.uv = input.uv;
            output.color = input.color;
            return output;
        }
        """;

    private const string PixelShaderSource = """
        Texture2D atlasTexture : register(t0);
        SamplerState atlasSampler : register(s0);

        struct PSInput
        {
            float4 position : SV_Position;
            float2 uv : TEXCOORD0;
            float4 color : COLOR0;
        };

        float4 PSMain(PSInput input) : SV_Target
        {
            float4 texel = atlasTexture.Sample(atlasSampler, input.uv);
            return float4(
                texel.rgb * input.color.rgb * input.color.a,
                texel.a * input.color.a);
        }
        """;
}
