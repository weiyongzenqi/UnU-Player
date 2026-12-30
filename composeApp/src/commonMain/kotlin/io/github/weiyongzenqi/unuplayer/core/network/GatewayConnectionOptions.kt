package io.github.weiyongzenqi.unuplayer.core.network

import io.ktor.http.Url
import kotlinx.coroutines.flow.MutableStateFlow

data class GatewayConnectionOptions(
    val preferredIps: String = "",
    val ipv6Enabled: Boolean = false,
    /** 自定义网关基础地址（仅 origin + 可选路径前缀）；空串=内置网关。 */
    val gatewayBaseUrl: String = "",
)

/** 同一批端点和密钥共同发布。普通类避免默认 toString 展开密钥。 */
internal class GatewayConnectionSnapshot(val options: GatewayConnectionOptions, val apiKey: String) {
    val endpoints by lazy { GatewayEndpoints(options) }
}

internal object GatewayConnectionPolicy {
    private val state = MutableStateFlow(GatewayConnectionSnapshot(GatewayConnectionOptions(), ""))
    val snapshot: GatewayConnectionSnapshot get() = state.value
    val current: GatewayConnectionOptions get() = snapshot.options
    fun configure(options: GatewayConnectionOptions, apiKey: String) {
        val normalized = options.copy(gatewayBaseUrl = normalizeGatewayBaseUrl(options.gatewayBaseUrl))
        state.value = GatewayConnectionSnapshot(normalized, apiKey)
    }
    fun apiKeyOverride(): String = snapshot.apiKey
    fun gatewayBaseUrlOverride(): String = current.gatewayBaseUrl

    /**
     * 校验并规范化自定义网关基础地址：
     * - 留空表示使用内置网关；
     * - 仅允许 HTTPS origin + 可选路径前缀（允许显式端口），不接受账号密码、查询串、片段；
     * - 末尾 `/` 去掉；客户端自动拼接 `/bgm`、`/tmdb`、`/dandan` 与 `/bgm/i`。
     */
    fun normalizeGatewayBaseUrl(raw: String): String {
        val trimmed = raw.trim()
        if (trimmed.isEmpty()) return ""
        require(trimmed.length <= 512) { "网关地址不能超过 512 个字符" }
        require(trimmed.none { it.isWhitespace() || it.code < 0x20 || it.code == 0x7F }) { "网关地址不能包含空白或控制字符" }
        require('\\' !in trimmed) { "网关地址不能包含反斜杠" }
        require(trimmed.startsWith("https://", ignoreCase = true)) { "网关地址必须使用 https://" }
        val afterScheme = trimmed.substringAfter("://")
        require(afterScheme.isNotEmpty() && afterScheme.first() != '/' && afterScheme.first() != '?') {
            "网关地址缺少主机名"
        }
        // 先校验原始路径再解析：避免 URL 规范化悄悄消掉 `.`/`..`/连续斜杠，最终却返回原串。
        val rawPath = afterScheme.substringAfter('/', missingDelimiterValue = "")
        if (rawPath.isNotEmpty()) {
            require(!rawPath.startsWith('/') && !rawPath.contains("//")) { "网关地址路径不能包含连续斜杠" }
            validateGatewayBasePath(rawPath)
        }
        val parsed = runCatching { Url(trimmed) }.getOrNull() ?: throw IllegalArgumentException("网关地址格式无效")
        require(parsed.protocol.name.equals("https", ignoreCase = true)) { "网关地址必须使用 https://" }
        require(parsed.host.isNotBlank()) { "网关地址缺少主机名" }
        require(parsed.user == null && parsed.password == null) { "网关地址不能包含账号或密码" }
        require(parsed.encodedQuery.isEmpty() && !parsed.trailingQuery && '#' !in trimmed) { "网关地址不能包含查询参数或片段" }
        return trimmed.trimEnd('/')
    }

    private fun validateGatewayBasePath(rawPath: String) {
        require('\\' !in rawPath) { "网关地址路径不能包含反斜杠" }
        val withoutTrailingSlash = rawPath.removeSuffix("/")
        require(withoutTrailingSlash.split('/').none { it == "." || it == ".." }) { "网关地址路径不能包含 . 或 .." }
        var index = 0
        while (index < rawPath.length) {
            val ch = rawPath[index]
            if (ch == '%') {
                require(index + 2 < rawPath.length) { "网关地址包含无效的百分号编码" }
                val high = hexValue(rawPath[index + 1]) ?: throw IllegalArgumentException("网关地址包含无效的百分号编码")
                val low = hexValue(rawPath[index + 2]) ?: throw IllegalArgumentException("网关地址包含无效的百分号编码")
                val decoded = (high shl 4) or low
                val allowed = decoded >= 0x80 || (decoded in 0x21..0x7E && decoded != 0x25 && decoded != 0x2E && decoded != 0x2F && decoded != 0x5C)
                require(allowed) { "网关地址路径不能包含编码的点、斜杠、反斜杠、百分号或控制字符" }
                index += 3
            } else {
                val code = ch.code
                require(code >= 0x21 && code != 0x7F) { "网关地址不能包含控制字符" }
                index++
            }
        }
    }

    private fun hexValue(ch: Char): Int? = when (ch) {
        in '0'..'9' -> ch - '0'
        in 'a'..'f' -> ch - 'a' + 10
        in 'A'..'F' -> ch - 'A' + 10
        else -> null
    }
}

/** 只接受数字 IP，避免“优选 IP”触发第二个域名解析；不改变 URL/Host/TLS 身份。 */
expect fun normalizeGatewayPreferredIps(raw: String, ipv6Enabled: Boolean): String

/** 启动完成设置读取后应用；保存的连接/密钥设置在重启后完整生效。 */
expect fun applyGatewayConnectionOptions(options: GatewayConnectionOptions, apiKey: String)
