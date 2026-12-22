package io.github.weiyongzenqi.unuplayer.ui.settings

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.Button
import androidx.compose.material3.Checkbox
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import io.github.weiyongzenqi.unuplayer.core.network.GatewayConnectionPolicy
import io.github.weiyongzenqi.unuplayer.core.network.normalizeGatewayPreferredIps
import io.github.weiyongzenqi.unuplayer.domain.SettingsRepository
import io.github.weiyongzenqi.unuplayer.domain.SettingsState
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

/** 当前保存的网关设置是否已与运行期生效策略一致（重启前测试按钮必须检查）。 */
internal fun isGatewayRuntimeCurrent(settings: SettingsState): Boolean {
    val normalizedIps = runCatching {
        normalizeGatewayPreferredIps(settings.gatewayPreferredIps, settings.gatewayIpv6Enabled)
    }.getOrDefault(settings.gatewayPreferredIps)
    val current = GatewayConnectionPolicy.current
    val currentIps = runCatching {
        normalizeGatewayPreferredIps(current.preferredIps, current.ipv6Enabled)
    }.getOrDefault(current.preferredIps)
    return currentIps == normalizedIps &&
        current.ipv6Enabled == settings.gatewayIpv6Enabled &&
        current.gatewayBaseUrl == settings.gatewayBaseUrl &&
        GatewayConnectionPolicy.apiKeyOverride() == settings.gatewayApiKey
}

@Composable
internal fun GatewayConnectionSettingsSlot(repository: SettingsRepository) {
    val settings by repository.state.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()
    var baseUrl by remember(settings.gatewayBaseUrl) { mutableStateOf(settings.gatewayBaseUrl) }
    var ips by remember(settings.gatewayPreferredIps) { mutableStateOf(settings.gatewayPreferredIps) }
    var ipv6 by remember(settings.gatewayIpv6Enabled) { mutableStateOf(settings.gatewayIpv6Enabled) }
    // 密钥不放入 rememberSaveable/Bundle；只在安全存储中持久化。
    var key by remember { mutableStateOf("") }
    var clearKey by remember { mutableStateOf(false) }
    var saving by remember { mutableStateOf(false) }
    var message by remember { mutableStateOf<String?>(null) }
    var failed by remember { mutableStateOf(false) }
    Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
        Text("网关连接", style = MaterialTheme.typography.titleMedium)
        Text("网关承载的 Bangumi（中性路由）、弹弹play、TMDB、时间表聚合、图片与映射请求统一走当前网关；媒体源、个人服务以及手动选择的官方/自定义 Bangumi 镜像按各自源设置直连。", style = MaterialTheme.typography.bodySmall)
        OutlinedTextField(
            value = baseUrl, onValueChange = { baseUrl = it.take(512); message = null },
            modifier = Modifier.fillMaxWidth(), singleLine = true, enabled = !saving,
            label = { Text("自定义网关地址（可留空）") },
            supportingText = { Text("例如 https://gateway.example.com 或 https://gateway.example.com/prefix；留空使用内置网关。必须 HTTPS，可带端口；不要填写 /bgm、/tmdb、/dandan 子路径，客户端会自动拼接。") },
        )
        OutlinedTextField(
            value = ips, onValueChange = { ips = it.take(2048); message = null },
            modifier = Modifier.fillMaxWidth(), minLines = 3, maxLines = 8, enabled = !saving,
            label = { Text("优选 IP（可留空）") },
            supportingText = { Text("最多8个数字IP，用换行、空格或逗号分隔，按输入顺序提供候选；留空使用系统DNS结果。手动地址全部失败时不回退系统DNS。") },
        )
        Row(verticalAlignment = Alignment.CenterVertically) {
            Switch(checked = ipv6, onCheckedChange = { ipv6 = it; message = null }, enabled = !saving)
            Text("允许 IPv6（默认仅使用 IPv4）")
        }
        Text("手动 IP 只改变连接地址，HTTPS 仍校验原域名证书；不需要填写端口或修改域名。手动优选时网关绕过系统HTTP代理；VPN/TUN仍遵循系统路由。使用HTTP代理代为解析时，代理端DNS不受本地IPv4筛选控制。", style = MaterialTheme.typography.bodySmall)
        Text(if (settings.gatewayApiKey.isBlank()) "当前使用内置兼容密钥，建议给每人/设备配置独立密钥。" else "已配置独立密钥，完整值不回显。", style = MaterialTheme.typography.bodySmall)
        OutlinedTextField(
            value = key, onValueChange = { key = it.take(256); clearKey = false; message = null },
            modifier = Modifier.fillMaxWidth(), singleLine = true, enabled = !saving,
            visualTransformation = PasswordVisualTransformation(),
            label = { Text("独立 API Key（留空保留）") },
        )
        Row(verticalAlignment = Alignment.CenterVertically) {
            Checkbox(checked = clearKey, onCheckedChange = { clearKey = it; if (it) key = "" }, enabled = !saving)
            Text("清除独立密钥，恢复内置兼容配置")
        }
        Text("保存后重启播放器生效；重启前“测试连接/测试匹配”会拒绝用旧运行配置误测。独立密钥需在网关后台创建并具备 bgm:read、bgm:image、tmdb:read、dd:read 权限（单个密钥通道共用）。", style = MaterialTheme.typography.bodySmall)
        Button(enabled = !saving, onClick = save@ {
            if (saving) return@save
            // update 可能等待仓库锁；一次提交必须使用同一组输入，不能在等待时混入新编辑。
            val selectedBaseUrl = baseUrl
            val selectedIps = ips
            val selectedIpv6 = ipv6
            val entered = key.trim()
            val resetKey = clearKey
            saving = true
            scope.launch {
                try {
                    val normalizedBaseUrl = GatewayConnectionPolicy.normalizeGatewayBaseUrl(selectedBaseUrl)
                    val normalized = normalizeGatewayPreferredIps(selectedIps, selectedIpv6)
                    require(entered.isEmpty() || entered.length in 16..256 && entered.all { it.code in 33..126 }) { "密钥需为16~256个可见ASCII字符" }
                    repository.update { old -> old.copy(
                        gatewayBaseUrl = normalizedBaseUrl,
                        gatewayPreferredIps = normalized, gatewayIpv6Enabled = selectedIpv6,
                        gatewayApiKey = if (resetKey) "" else entered.ifEmpty { old.gatewayApiKey },
                    ) }
                    val failure = repository.writeFailure.value
                    failed = failure != null
                    message = failure?.message ?: "已保存，请重启播放器使网关连接、地址和密钥设置生效"
                    if (failure == null) { key = ""; clearKey = false }
                } catch (cancelled: CancellationException) { throw cancelled }
                catch (error: IllegalArgumentException) { failed = true; message = error.message ?: "配置无效" }
                finally { saving = false }
            }
        }) { Text(if (saving) "正在保存…" else "保存网关设置") }
        message?.let { Text(it, color = if (failed) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.primary) }
    }
}
