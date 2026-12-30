package io.github.weiyongzenqi.unuplayer.core.network

import io.ktor.client.HttpClient
import io.ktor.client.plugins.HttpRedirect
import io.ktor.client.plugins.pluginOrNull
import io.ktor.client.request.header
import io.ktor.client.request.prepareGet
import io.ktor.client.statement.HttpResponse
import io.ktor.client.statement.bodyAsChannel
import io.ktor.http.HttpHeaders
import io.ktor.http.URLProtocol
import io.ktor.http.Url

/** 只接受完整文件，不能拿部分响应替换图片、字幕或同步快照。 */
internal val HttpResponse.isCompleteFileResponse: Boolean
    get() = status.value == 200 && headers[HttpHeaders.ContentRange] == null

internal val fileRedirectStatuses = setOf(301, 302, 303, 307, 308)

internal class FileRedirectException(message: String) : Exception(message)

/** 只处理读取文件的 GET。跨源或离开允许的认证路径后永久匿名，即使随后跳回也不恢复。 */
internal class FileRedirectChain(
    private val initialUrl: String,
    private val allowCredentials: (String) -> Boolean = { true },
    private val guard: (String) -> Boolean = { true },
    private val maxRedirects: Int = 5,
) {
    private val visited = mutableSetOf<String>()
    var url = initialUrl
        private set
    var authenticated = true
        private set

    init {
        visit(initialUrl)
    }

    fun follow(location: String?) {
        if (visited.size > maxRedirects) throw FileRedirectException("文件重定向次数超过上限")
        val target = resolveFileRedirect(url, location) ?: throw FileRedirectException("文件重定向地址无效")
        visit(target)
    }

    private fun visit(target: String) {
        val parsed = safeFileUrl(target) ?: throw FileRedirectException("文件地址无效")
        if (!guard(target)) throw FileRedirectException("文件地址不允许加载")
        val key = "${parsed.protocol.name}://${parsed.host.lowercase()}:${parsed.port}${parsed.encodedPath}?${parsed.encodedQuery}"
        if (!visited.add(key)) throw FileRedirectException("文件重定向循环")
        authenticated = authenticated && sameFileOrigin(initialUrl, target) && allowCredentials(target)
        url = target
    }
}

/** 每跳新建请求，只有 Range 等非敏感选项会重设。响应始终在流式作用域内消费。 */
internal suspend fun <T> HttpClient.withFileRedirects(
    url: String,
    headers: Map<String, String> = emptyMap(),
    range: String? = null,
    allowCredentials: (String) -> Boolean = { true },
    guard: (String) -> Boolean = { true },
    maxRedirects: Int = 5,
    accept: String? = null,
    userAgent: String? = null,
    beforeRequest: suspend (String) -> Unit = {},
    consume: suspend (HttpResponse) -> T,
): T {
    val chain = FileRedirectChain(url, allowCredentials, guard, maxRedirects)
    // 生产客户端已关闭自动跳转。兼容调用方注入的默认客户端，不为每次 NFO 下载重建管线。
    val client = if (pluginOrNull(HttpRedirect) == null) this else config { followRedirects = false }
    try {
        while (true) {
            beforeRequest(chain.url)
            val result = client.prepareGet(chain.url) {
                if (chain.authenticated) headers.forEach { (name, value) -> header(name, value) }
                range?.let { header(HttpHeaders.Range, it) }
                accept?.let { header(HttpHeaders.Accept, it) }
                userAgent?.let { header(HttpHeaders.UserAgent, it) }
            }.execute { response ->
                if (response.status.value in fileRedirectStatuses) {
                    response.bodyAsChannel().cancel(null)
                    chain.follow(response.headers.getAll(HttpHeaders.Location)?.singleOrNull())
                    null
                } else {
                    Result.success(consume(response))
                }
            }
            if (result != null) return result.getOrThrow()
        }
    } finally {
        if (client !== this) client.close()
    }
}

private val uriScheme = Regex("^[a-zA-Z][a-zA-Z0-9+.-]*:")

internal fun safeFileUrl(value: String): Url? {
    if (!value.startsWith("https://", true) && !value.startsWith("http://", true)) return null
    if (value.any { it == '\\' || it.code < 32 || it.code == 127 }) return null
    val authority = value.substringAfter("://").substringBefore('/').substringBefore('?').substringBefore('#')
    if (authority.isBlank() || authority.any { it == '@' || it == '%' || it.isWhitespace() }) return null
    val parsed = runCatching { Url(value) }.getOrNull() ?: return null
    if (parsed.protocolOrNull != URLProtocol.HTTP && parsed.protocolOrNull != URLProtocol.HTTPS) return null
    if (parsed.host.isBlank() || parsed.user != null || parsed.password != null || parsed.port !in 1..65535) return null
    return parsed
}

internal fun sameFileOrigin(first: String, second: String): Boolean {
    val a = safeFileUrl(first) ?: return false
    val b = safeFileUrl(second) ?: return false
    return a.protocol == b.protocol && a.host.equals(b.host, true) && a.port == b.port
}

/** 相对地址和查询串按当前跳解析。保持签名参数的原始编码和顺序。 */
internal fun resolveFileRedirect(currentUrl: String, location: String?): String? {
    val target = location?.trim().orEmpty()
    if (target.isEmpty()) return null
    val base = safeFileUrl(currentUrl) ?: return null
    val current = currentUrl.substringBefore('#')
    val authority = current.substringAfter("://").substringBefore('/').substringBefore('?')
    val origin = "${base.protocol.name}://$authority"
    val resolved = when {
        uriScheme.containsMatchIn(target) -> target
        target.startsWith("//") -> "${base.protocol.name}:$target"
        target.startsWith('/') -> origin + normalizeRedirectPath(target)
        target.startsWith('?') -> origin + base.encodedPath.ifEmpty { "/" } + target
        target.startsWith('#') -> current
        else -> {
            val directory = base.encodedPath.substringBeforeLast('/', missingDelimiterValue = "") + "/"
            origin + normalizeRedirectPath(directory + target)
        }
    }.substringBefore('#')
    val parsed = safeFileUrl(resolved) ?: return null
    if (base.protocol == URLProtocol.HTTPS && parsed.protocol != URLProtocol.HTTPS) return null
    return resolved
}

private fun normalizeRedirectPath(value: String): String {
    val split = value.indexOfFirst { it == '?' || it == '#' }.let { if (it < 0) value.length else it }
    val path = value.take(split)
    val segments = mutableListOf<String>()
    path.removePrefix("/").split('/').forEach { segment ->
        when (segment) {
            "." -> Unit
            ".." -> if (segments.isNotEmpty()) segments.removeAt(segments.lastIndex)
            else -> segments += segment
        }
    }
    if (path.endsWith("/.") || path.endsWith("/..")) segments += ""
    return "/" + segments.joinToString("/") + value.substring(split)
}
