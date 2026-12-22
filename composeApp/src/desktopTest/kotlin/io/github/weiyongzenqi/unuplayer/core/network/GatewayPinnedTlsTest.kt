package io.github.weiyongzenqi.unuplayer.core.network

import com.sun.net.httpserver.HttpsConfigurator
import com.sun.net.httpserver.HttpsExchange
import com.sun.net.httpserver.HttpsServer
import okhttp3.Dns
import okhttp3.OkHttpClient
import okhttp3.Request
import java.net.InetSocketAddress
import java.net.Proxy
import java.nio.file.Files
import java.nio.file.Path
import java.security.KeyStore
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.net.ssl.ExtendedSSLSession
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SNIHostName
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLPeerUnverifiedException
import javax.net.ssl.TrustManagerFactory
import javax.net.ssl.X509TrustManager
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith

class GatewayPinnedTlsTest {
    @Test
    fun pinnedAddressRetainsDomainHostSniAndCertificateVerification() {
        val work = Files.createTempDirectory("unu-gateway-tls-")
        val keytool = Path.of(System.getProperty("java.home"), "bin", if (System.getProperty("os.name").startsWith("Windows")) "keytool.exe" else "keytool")
        val process = ProcessBuilder(keytool.toString(), "-genkeypair", "-alias", "test", "-keyalg", "RSA",
            "-keysize", "2048", "-storetype", "PKCS12", "-keystore", work.resolve("server.p12").toString(),
            "-storepass", "test-only-password", "-keypass", "test-only-password", "-dname", "CN=gateway.test",
            "-ext", "SAN=dns:gateway.test", "-validity", "1", "-noprompt")
            .redirectErrorStream(true).redirectOutput(work.resolve("keytool.log").toFile()).start()
        try {
            check(process.waitFor(15, TimeUnit.SECONDS)) { "测试证书生成超时" }
            check(process.exitValue() == 0) { "测试证书生成失败" }
            val store = KeyStore.getInstance("PKCS12")
            Files.newInputStream(work.resolve("server.p12")).use { store.load(it, "test-only-password".toCharArray()) }
            val keys = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()).apply { init(store, "test-only-password".toCharArray()) }
            val trust = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm()).apply { init(store) }
            val manager = trust.trustManagers.filterIsInstance<X509TrustManager>().single()
            val context = SSLContext.getInstance("TLS").apply { init(keys.keyManagers, trust.trustManagers, null) }
            val executor = Executors.newSingleThreadExecutor()
            val server = HttpsServer.create(InetSocketAddress("127.0.0.1", 0), 0)
            var receivedHost: String? = null
            var receivedSni: String? = null
            server.httpsConfigurator = HttpsConfigurator(context)
            server.executor = executor
            server.createContext("/") { exchange ->
                receivedHost = exchange.requestHeaders.getFirst("Host")
                receivedSni = ((exchange as HttpsExchange).sslSession as ExtendedSSLSession).requestedServerNames
                    .filterIsInstance<SNIHostName>().firstOrNull()?.asciiName
                val body = "ok".toByteArray()
                exchange.sendResponseHeaders(200, body.size.toLong())
                exchange.responseBody.use { it.write(body) }
            }
            server.start()
            val client = OkHttpClient.Builder()
                .proxy(Proxy.NO_PROXY)
                .dns(GatewayDns(Dns { error("manual pin must not use DNS") },
                    { GatewayConnectionOptions("127.0.0.1") }, setOf("gateway.test", "wrong.test")))
                .sslSocketFactory(context.socketFactory, manager)
                .connectTimeout(3, TimeUnit.SECONDS).readTimeout(3, TimeUnit.SECONDS)
                .build()
            try {
                client.newCall(Request.Builder().url("https://gateway.test:" + server.address.port + "/").build()).execute().use {
                    assertEquals("ok", it.body!!.string())
                }
                assertEquals("gateway.test:" + server.address.port, receivedHost)
                assertEquals("gateway.test", receivedSni)
                assertFailsWith<SSLPeerUnverifiedException> {
                    client.newCall(Request.Builder().url("https://wrong.test:" + server.address.port + "/").build()).execute().close()
                }
            } finally {
                client.connectionPool.evictAll()
                client.dispatcher.executorService.shutdownNow()
                server.stop(0)
                executor.shutdownNow()
            }
        } finally {
            if (process.isAlive) process.destroyForcibly()
            process.waitFor(5, TimeUnit.SECONDS)
            Files.walk(work).use { files -> files.sorted(Comparator.reverseOrder()).forEach(Files::deleteIfExists) }
        }
    }
}
