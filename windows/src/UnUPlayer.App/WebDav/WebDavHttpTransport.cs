using System.Net;
using System.Net.Security;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.WebDav;

/// <summary>
/// WebDAV 专用 HTTP 传输：禁用自动重定向，由 WebDavClient 逐跳决定是否允许匿名读取。
/// TLS 校验默认走系统链，可注入动态 allowTlsInsecure 开关。
/// </summary>
public sealed class WebDavHttpTransport : IDisposable
{
    private static readonly object SharedGate = new();
    private static WebDavHttpTransport? _shared;
    private readonly HttpClient _client;
    private readonly HttpClient _anonymousClient;
    private readonly TimeSpan _timeout;
    private int _disposed;

    public WebDavHttpTransport(Func<bool>? allowTlsInsecure = null, TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            PreAuthenticate = false,
            Credentials = null,
            ActivityHeadersPropagator = null,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            AutomaticDecompression = DecompressionMethods.None,
        };
        if (allowTlsInsecure is not null)
        {
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = CreateTlsValidationCallback(allowTlsInsecure),
            };
        }
        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = _timeout,
        };
        // 复用无状态传输及连接池，隔离源站客户端可能附加的默认请求头。
        _anonymousClient = new HttpClient(handler, disposeHandler: false) { Timeout = _timeout };
    }

    internal TimeSpan Timeout => _timeout;

    internal static RemoteCertificateValidationCallback CreateTlsValidationCallback(Func<bool> allowTlsInsecure) =>
        (_, _, _, errors) => allowTlsInsecure() || errors == SslPolicyErrors.None;

    /// <summary>进程共享传输；TLS 降级开关每次握手动态读取设置。</summary>
    public static WebDavHttpTransport Shared
    {
        get
        {
            lock (SharedGate)
            {
                return _shared ??= new WebDavHttpTransport(() => SettingsStore.Current.Network.AllowTlsInsecure);
            }
        }
    }

    internal HttpClient Client => _client;
    internal HttpClient AnonymousClient => _anonymousClient;

    internal Task<HttpResponseMessage> SendAnonymousGetAsync(string url, CancellationToken ct) =>
        _anonymousClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// 丢弃当前共享传输与连接池。TLS 降级开关变化时必须调用，避免关闭校验后仍复用降级期间建立的连接。
    /// 在途请求可能因此失败，调用方应在没有共享请求进行时调用。
    /// </summary>
    public static void ResetShared()
    {
        WebDavHttpTransport? existing;
        lock (SharedGate)
        {
            existing = _shared;
            _shared = null;
        }
        existing?.Dispose();
    }

    /// <summary>停止共享传输；仅应在应用退出且所有 WebDavClient 调用均已结束后调用。</summary>
    public static void ShutdownShared() => ResetShared();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _anonymousClient.Dispose();
        _client.Dispose();
    }
}
