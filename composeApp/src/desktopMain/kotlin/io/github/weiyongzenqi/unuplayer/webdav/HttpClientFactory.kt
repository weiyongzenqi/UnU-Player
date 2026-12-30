package io.github.weiyongzenqi.unuplayer.webdav

import io.github.weiyongzenqi.unuplayer.mediaserver.closeSharedMediaServerTransport
import io.ktor.client.HttpClient
import io.ktor.client.engine.okhttp.OkHttp
import okhttp3.ConnectionPool
import okhttp3.OkHttpClient
import java.security.KeyStore
import java.security.cert.X509Certificate
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.TrustManagerFactory
import javax.net.ssl.X509TrustManager

/**
 * 桌面(JVM/Linux) HttpClient 工厂, 对应 androidMain 的 HttpClientFactory.kt。
 *
 * 与 android 版一致: 用 OkHttp 引擎(JVM 通用), 返回**进程级共享单例**。
 * OkHttp 引擎支持自定义 HTTP 方法(如 WebDAV PROPFIND)。HttpClient(OkHttp) 内部持有
 * 连接池 + Dispatcher 线程池, 重复创建会泄漏线程池。共享单例是 OkHttp 推荐用法。
 *
 * 请求级配置(auth/header/Range)在请求时注入, 不依赖 HttpClient 级配置, 故 WebDAV/
 * 弹弹play/远程哈希可共享同一实例。调用方**不应 close()** 返回的实例。
 *
 * 引擎配置与 android 版逐值一致(单例创建时设; TLS 开关值动态读, 非创建时快照):
 * - 超时(P3⑲): connectTimeout=15s / readTimeout=60s / writeTimeout=60s。OkHttp 默认
 *   各 10s 且长连无上限; read/write 为 WebDAV 大目录 PROPFIND 与慢链路留足读取余量;
 *   **不设 callTimeout**——流式下载/视频传输不能整体限时。
 * - TLS(B12): [delegatingTrustManager] + 动态 hostnameVerifier 委托 OkHttp 默认实现；仅当
 *   标志为 true 才放行全部证书与主机名。标志经 [setSharedHttpClientTlsInsecure] 由
 *   DesktopAppGraph 的设置收集联动, 覆盖 WebDAV 列目录/弹弹play 匹配/字幕下载等应用内 HTTP。
 */

/**
 * 进程级共享 HTTP 客户端的 TLS 验证降级开关(B12)。
 *
 * 默认 false = 安全底线(始终走系统信任链, 任何改动不得翻成 true);
 * true = 跳过全部证书链/主机名校验(自签/私有 CA 等特殊服务器, 用户知情同意中间人风险)。
 * 因共享客户端是 lazy 单例(可能在设置加载前已被 DandanplayApi 等默认参对象创建),
 * 所有消费方在握手时经委托动态读取本标志——不在创建时快照, 更不因设置变更重建客户端
 * (重建会泄漏连接池/Dispatcher 线程池)。
 */
private object SharedHttpTlsPolicy {
    @Volatile
    var allowInsecure: Boolean = false
        private set

    fun setAllowInsecure(allow: Boolean): Boolean {
        if (allowInsecure == allow) return false
        allowInsecure = allow
        return true
    }
}

/** 系统默认 X509TrustManager(系统 CA 信任链)。TrustManagerFactory 是平台 JVM API, 在 actual 内合法。 */
private val systemTrustManager: X509TrustManager by lazy {
    val factory = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm())
    // null KeyStore = 加载平台默认信任材料(系统 CA), 等同 OkHttp 默认信任路径。
    factory.init(null as KeyStore?)
    factory.trustManagers.filterIsInstance<X509TrustManager>().firstOrNull()
        ?: error("无法获取系统默认 X509TrustManager")
}

/**
 * 委托 TrustManager: 每次握手动态读 [SharedHttpTlsPolicy.allowInsecure]。
 * - false(默认): 原样委托 [systemTrustManager](系统信任链), 与现状行为一致;
 * - true: 放行所有客户端/服务端证书(不校验, 用户已知情同意)。
 */
private val delegatingTrustManager = object : X509TrustManager {
    override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) {
        if (SharedHttpTlsPolicy.allowInsecure) return
        systemTrustManager.checkClientTrusted(chain, authType)
    }

    override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
        if (SharedHttpTlsPolicy.allowInsecure) return
        systemTrustManager.checkServerTrusted(chain, authType)
    }

    override fun getAcceptedIssuers(): Array<X509Certificate> = systemTrustManager.acceptedIssuers
}

/** 使用委托 TrustManager 的 SSLContext, 供 OkHttp 握手校验(随客户端单例创建惰性初始化)。 */
private val delegatingSslContext: SSLContext by lazy {
    SSLContext.getInstance("TLS").apply { init(null, arrayOf(delegatingTrustManager), null) }
}

/**
 * OkHttp 自身的严格 hostname verifier。
 *
 * 不能使用 `HttpsURLConnection.getDefaultHostnameVerifier()`：JDK 的默认对象只是
 * `HttpsURLConnection` 内部触发 JSSE endpoint identification 的标记，其 `verify()` 本身恒为 false；
 * 将它作为普通回调交给 OkHttp 会错误拒绝全部 HTTPS，包括合法的 IP SAN 证书。
 */
private val strictHostnameVerifier = OkHttpClient().hostnameVerifier

/** TLS 策略从不安全切回严格时必须断开旧连接，禁止复用在跳过身份校验时建立的 socket。 */
private val sharedConnectionPool = ConnectionPool()

internal fun verifyDesktopHostname(host: String, session: javax.net.ssl.SSLSession): Boolean =
    strictHostnameVerifier.verify(host, session)

private val sharedHttpClientDelegate = lazy {
    HttpClient(OkHttp) {
        engine {
            config {
                // P3⑲ 显式超时: OkHttp 默认各 10s 且长连无上限, 此处统一调整。
                // connect 15s: 弱 Wi-Fi/TLS 握手比默认略宽松;
                // read 60s: WebDAV 大目录 PROPFIND 与慢链路留足读取余量;
                // write 60s: 与 read 对齐, 慢上行留余量;
                // 不设 callTimeout: 流式下载/视频传输不能整体限时。
                connectTimeout(15, TimeUnit.SECONDS)
                readTimeout(60, TimeUnit.SECONDS)
                writeTimeout(60, TimeUnit.SECONDS)
                connectionPool(sharedConnectionPool)
                // B12 TLS 降级挂接: 握手校验经委托动态读 SharedHttpTlsPolicy.allowInsecure。
                // 必须 sslSocketFactory + trustManager 双参版一起提供, 否则 OkHttp 退回平台反射
                // 取信任管理器, 委托失效; 单参版本已废弃, 同样原因不用。
                sslSocketFactory(delegatingSslContext.socketFactory, delegatingTrustManager)
                hostnameVerifier { host, session ->
                    if (SharedHttpTlsPolicy.allowInsecure) true else verifyDesktopHostname(host, session)
                }
            }
        }
        // 后续按需: install(Logging) / UserAgent / ContentNegotiation
    }
}

private val sharedHttpClient: HttpClient get() = sharedHttpClientDelegate.value

private val strictHttpClientDelegate = lazy {
    HttpClient(OkHttp) {
        followRedirects = false
        install(io.github.weiyongzenqi.unuplayer.core.network.GatewayHostThrottlePlugin)
        engine {
            config {
                dns(io.github.weiyongzenqi.unuplayer.core.network.GatewayDns())
                proxySelector(io.github.weiyongzenqi.unuplayer.core.network.GatewayProxySelector())
                connectTimeout(15, TimeUnit.SECONDS)
                readTimeout(60, TimeUnit.SECONDS)
                writeTimeout(60, TimeUnit.SECONDS)
                // 严格客户端只承载 JSON/受控图片；加单次总超时防慢速滴流长期占用。
                // 流式/视频共享客户端(上方 sharedHttpClient)保持不设 callTimeout。
                callTimeout(60, TimeUnit.SECONDS)
            }
        }
    }
}

actual fun createHttpClient(): HttpClient = sharedHttpClient

actual fun createStrictHttpClient(): HttpClient = strictHttpClientDelegate.value

actual fun closeSharedHttpClient() {
    val images = io.github.weiyongzenqi.unuplayer.core.network.coilImageHttpClient
    if (images.isInitialized()) images.value.close()
    closeSharedMediaServerTransport()
    if (strictHttpClientDelegate.isInitialized()) strictHttpClientDelegate.value.close()
    if (sharedHttpClientDelegate.isInitialized()) sharedHttpClientDelegate.value.close()
}

/** B12: 设置共享 HTTP 客户端 TLS 降级开关; 动态生效, 下次握手即按新值走。见 [SharedHttpTlsPolicy]。 */
actual fun setSharedHttpClientTlsInsecure(allow: Boolean) {
    if (SharedHttpTlsPolicy.setAllowInsecure(allow)) {
        sharedConnectionPool.evictAll()
    }
}
