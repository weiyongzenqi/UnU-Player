package io.github.weiyongzenqi.unuplayer.domain

import io.github.weiyongzenqi.unuplayer.core.network.GatewayConnectionOptions
import io.github.weiyongzenqi.unuplayer.core.network.GatewayConnectionPolicy
import io.github.weiyongzenqi.unuplayer.core.network.applyGatewayConnectionOptions
import io.github.weiyongzenqi.unuplayer.core.network.gatewayEndpointHosts
import io.github.weiyongzenqi.unuplayer.core.network.isGatewayEndpointUrl
import io.github.weiyongzenqi.unuplayer.core.platform.Storage
import io.github.weiyongzenqi.unuplayer.core.platform.StorageBatch
import io.github.weiyongzenqi.unuplayer.core.platform.StorageBatchValue
import io.github.weiyongzenqi.unuplayer.core.platform.StorageSnapshot
import io.github.weiyongzenqi.unuplayer.core.security.CredentialCipher
import io.github.weiyongzenqi.unuplayer.core.security.EncryptedSecretStorage
import io.github.weiyongzenqi.unuplayer.core.security.PROTECTED_CREDENTIAL_PREFIX
import io.github.weiyongzenqi.unuplayer.bangumi.BangumiGatewayConfig
import io.github.weiyongzenqi.unuplayer.bangumi.GATEWAY_BANGUMI_ENDPOINTS
import io.github.weiyongzenqi.unuplayer.bangumi.TmdbGatewayConfig
import io.github.weiyongzenqi.unuplayer.danmaku.source.DandanplayProxyConfig
import io.github.weiyongzenqi.unuplayer.bangumi.gatewayImageAuthHeaders
import io.github.weiyongzenqi.unuplayer.ui.settings.isGatewayRuntimeCurrent
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.runBlocking
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class GatewaySettingsPersistenceTest {
    private class TestCipher : CredentialCipher {
        override fun protect(purpose: String, plaintext: String) = PROTECTED_CREDENTIAL_PREFIX + (purpose + ":" + plaintext).reversed()
        override fun unprotect(purpose: String, protectedValue: String) =
            protectedValue.removePrefix(PROTECTED_CREDENTIAL_PREFIX).reversed().removePrefix(purpose + ":")
    }
    private class Memory : Storage {
        val values = mutableMapOf<String, Any>()
        var failNext = false
        var edits = 0
        override suspend fun readSnapshot() = StorageSnapshot(values)
        override suspend fun getString(key: String, default: String?) = values[key] as? String ?: default
        override suspend fun putString(key: String, value: String) { values[key] = value }
        override suspend fun getBoolean(key: String, default: Boolean) = values[key] as? Boolean ?: default
        override suspend fun putBoolean(key: String, value: Boolean) { values[key] = value }
        override suspend fun getInt(key: String, default: Int) = values[key] as? Int ?: default
        override suspend fun putInt(key: String, value: Int) { values[key] = value }
        override suspend fun remove(key: String) { values.remove(key) }
        override suspend fun edit(block: StorageBatch.() -> Unit) {
            edits++
            if (failNext) { failNext = false; error("test write failure") }
            StorageBatch().apply(block).changes.forEach { (key, value) ->
                when (value) {
                    is StorageBatchValue.StringValue -> values[key] = value.value
                    is StorageBatchValue.BooleanValue -> values[key] = value.value
                    is StorageBatchValue.IntValue -> values[key] = value.value
                    StorageBatchValue.Removed -> values.remove(key)
                }
            }
        }
    }

    @Test
    fun encryptedKeyAndAddressesPersistAtomicallyAndRuntimeUsesAllGatewayClients() = runBlocking {
        val memory = Memory()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        fun repository() = SettingsRepositoryImpl(memory, scope, EncryptedSecretStorage(memory, TestCipher()))
        try {
            val repo = repository()
            repo.awaitLoaded()
            assertFalse(repo.state.value.gatewayIpv6Enabled)
            assertTrue(isGatewayRuntimeCurrent(repo.state.value))
            val key = "private-test-key-0123456789"
            val edits = memory.edits
            val gatewayBaseUrl = "https://custom-gateway.example.test/prefix/"
            repo.update {
                it.copy(
                    gatewayPreferredIps = "192.0.2.1,192.0.2.2",
                    gatewayBaseUrl = gatewayBaseUrl,
                    gatewayApiKey = key,
                )
            }
            assertFalse(isGatewayRuntimeCurrent(repo.state.value))
            assertEquals(edits + 1, memory.edits)
            assertFalse(memory.values.values.any { it.toString().contains(key) })
            assertEquals(null, memory.values["gatewayApiKey"])
            assertTrue(memory.values["credential.gatewayApiKey"].toString().startsWith(PROTECTED_CREDENTIAL_PREFIX))
            assertEquals("https://custom-gateway.example.test/prefix", memory.values["gatewayBaseUrl"])
            val reloaded = repository()
            reloaded.awaitLoaded()
            assertTrue(isGatewayRuntimeCurrent(reloaded.state.value))
            assertEquals("192.0.2.1\n192.0.2.2", reloaded.state.value.gatewayPreferredIps)
            assertEquals("https://custom-gateway.example.test/prefix", reloaded.state.value.gatewayBaseUrl)
            assertEquals(key, reloaded.state.value.gatewayApiKey)
            assertEquals(key, BangumiGatewayConfig.apiKey())
            assertEquals(key, TmdbGatewayConfig.apiKey())
            assertEquals(key, DandanplayProxyConfig.apiKey())
            assertEquals("https://custom-gateway.example.test/prefix/bgm", BangumiGatewayConfig.apiBaseUrl())
            assertEquals("https://custom-gateway.example.test/prefix/bgm/i", BangumiGatewayConfig.imageBaseUrl())
            assertEquals("https://custom-gateway.example.test/prefix/tmdb", TmdbGatewayConfig.baseUrl())
            assertEquals("https://custom-gateway.example.test/prefix/dandan", DandanplayProxyConfig.proxyUrl())
            assertEquals("https://custom-gateway.example.test/prefix/bgm", GATEWAY_BANGUMI_ENDPOINTS.apiBaseUrl)
            assertEquals(setOf("custom-gateway.example.test"), gatewayEndpointHosts())
            assertTrue(isGatewayEndpointUrl("https://custom-gateway.example.test/prefix/bgm/i/pic/a.jpg"))
            assertEquals(
                key,
                gatewayImageAuthHeaders("https://custom-gateway.example.test/prefix/bgm/i/pic/a.jpg")["X-API-Key"],
            )
            assertTrue(
                gatewayImageAuthHeaders(BangumiGatewayConfig.builtinImageBaseUrl() + "/pic/a.jpg").isEmpty(),
                "切换到自定义网关后内置图片域不应再携带密钥",
            )
            val before = memory.values.toMap()
            memory.failNext = true
            reloaded.update { it.copy(gatewayApiKey = "replacement-key-0123456789", gatewayIpv6Enabled = true) }
            assertEquals(before, memory.values)
            assertEquals(key, reloaded.state.value.gatewayApiKey)
            assertFalse(reloaded.state.value.gatewayIpv6Enabled)
            assertTrue(reloaded.writeFailure.value != null)
        } finally {
            scope.cancel()
            applyGatewayConnectionOptions(GatewayConnectionOptions(), "")
        }
    }

    @Test
    fun `非法网关地址加载回退内置且更新失败不污染当前设置`() = runBlocking {
        val memory = Memory().apply {
            values["gatewayBaseUrl"] = "http://insecure.example.test"
        }
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        fun repository() = SettingsRepositoryImpl(memory, scope, EncryptedSecretStorage(memory, TestCipher()))
        try {
            applyGatewayConnectionOptions(GatewayConnectionOptions(), "")
            val repo = repository()
            repo.awaitLoaded()
            assertEquals(SettingsLoadState.Loaded, repo.loadState.value)
            assertEquals("", repo.state.value.gatewayBaseUrl)
            assertEquals("", GatewayConnectionPolicy.current.gatewayBaseUrl)
            assertEquals(BangumiGatewayConfig.builtinApiBaseUrl(), BangumiGatewayConfig.apiBaseUrl())

            var rejected = false
            try {
                repo.update { it.copy(gatewayBaseUrl = "https://bad.example.test/a/../b") }
            } catch (_: IllegalArgumentException) {
                rejected = true
            }
            assertTrue(rejected)
            assertEquals("", repo.state.value.gatewayBaseUrl)
            assertEquals("", GatewayConnectionPolicy.current.gatewayBaseUrl)
        } finally {
            scope.cancel()
            applyGatewayConnectionOptions(GatewayConnectionOptions(), "")
        }
    }
}
