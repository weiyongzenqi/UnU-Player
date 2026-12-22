package io.github.weiyongzenqi.unuplayer.core.network

import io.ktor.http.Headers

/**
 * Cloudflare 响应特征识别与错误文案。
 *
 * 只用于诊断和退避，不做任何绕过/重试挑战页的动作；`cf-ray` 可让用户与 Cloudflare 日志对照。
 */
internal object CloudflareProtection {
    const val HEADER_MITIGATED = "cf-mitigated"
    const val HEADER_RAY = "cf-ray"
    private val CF_RAY_PATTERN = Regex("^[A-Za-z0-9-]{1,64}$")

    fun isChallenge(headers: Headers): Boolean =
        headers[HEADER_MITIGATED]?.trim()?.equals("challenge", ignoreCase = true) == true

    fun isEdgeFailure(statusCode: Int): Boolean = statusCode in 520..524

    fun isBlocked(statusCode: Int, headers: Headers): Boolean =
        isChallenge(headers) || isEdgeFailure(statusCode)

    fun cfRay(headers: Headers): String? =
        headers[HEADER_RAY]?.trim()?.takeIf { CF_RAY_PATTERN.matches(it) }

    /** 追加到异常消息末尾的人类可读诊断；普通错误不追加（返回空串）。 */
    fun diagnosticSuffix(statusCode: Int, headers: Headers): String {
        val blocked = isBlocked(statusCode, headers)
        val category = when {
            blocked -> if (isChallenge(headers)) "Cloudflare 验证挑战" else "Cloudflare 边缘/源站异常"
            statusCode == 429 -> "请求过于频繁"
            statusCode == 401 || statusCode == 403 -> "鉴权失败或缺少权限"
            else -> return ""
        }
        val ray = cfRay(headers)
        return buildString {
            append("（").append(category)
            if (ray != null) append("，cf-ray=").append(ray)
            append('）')
        }
    }
}
