using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

/// <summary>设置页网关连接卡片：自定义网关地址、优选 IP、IPv6 与独立 API Key 的校验、DPAPI 保存与运行期应用。</summary>
public sealed partial class MainWindow
{
    private bool _gatewaySettingsReady;
    private bool _gatewaySettingsBusy;
    private bool _gatewaySyncingForm;
    private bool _gatewayFormDirty;
    private int _gatewaySettingsActionGeneration;
    private CancellationTokenSource? _gatewaySettingsActionCts;

    private void CancelGatewaySettingsOperations()
    {
        CancelBangumiSourceSettingsOperation();
        _gatewaySettingsActionGeneration++;
        var wasBusy = _gatewaySettingsBusy;
        _gatewaySettingsBusy = false;
        var cts = _gatewaySettingsActionCts;
        _gatewaySettingsActionCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        if (wasBusy && _gatewaySettingsReady && !_disposed)
        {
            GatewayMessageText.Text = "操作已取消";
        }
        if (_gatewaySettingsReady && !_disposed)
        {
            UpdateGatewaySettingsButtons();
        }
    }

    private bool IsGatewayFormDirty()
    {
        var settings = SettingsStore.Current.Gateway;
        return !string.Equals(GatewayBaseUrlBox.Text ?? string.Empty, settings.BaseUrl, StringComparison.Ordinal) ||
               !string.Equals(GatewayPreferredIpsBox.Text ?? string.Empty, settings.PreferredIps, StringComparison.Ordinal) ||
               GatewayIpv6Toggle.IsOn != settings.Ipv6Enabled ||
               !string.IsNullOrEmpty(GatewayApiKeyBox.Password) ||
               GatewayClearKeyCheck.IsChecked == true;
    }

    private void GatewayBaseUrlBox_TextChanged(object sender, TextChangedEventArgs e) => OnGatewayFormChanged();

    private void GatewayPreferredIpsBox_TextChanged(object sender, TextChangedEventArgs e) => OnGatewayFormChanged();

    private void GatewayIpv6Toggle_Toggled(object sender, RoutedEventArgs e) => OnGatewayFormChanged();

    private void GatewayApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _gatewaySyncingForm || !_gatewaySettingsReady || _gatewaySettingsBusy) return;
        if (!string.IsNullOrEmpty(GatewayApiKeyBox.Password) && GatewayClearKeyCheck.IsChecked == true)
        {
            GatewayClearKeyCheck.IsChecked = false;
        }
        OnGatewayFormChanged();
    }

    private void GatewayClearKeyCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _gatewaySyncingForm || !_gatewaySettingsReady || _gatewaySettingsBusy) return;
        if (GatewayClearKeyCheck.IsChecked == true && !string.IsNullOrEmpty(GatewayApiKeyBox.Password))
        {
            GatewayApiKeyBox.Password = string.Empty;
        }
        OnGatewayFormChanged();
    }

    private void OnGatewayFormChanged()
    {
        if (_syncingUi || _gatewaySyncingForm || !_gatewaySettingsReady || _gatewaySettingsBusy) return;
        _gatewayFormDirty = IsGatewayFormDirty();
        GatewayMessageText.Text = string.Empty;
        UpdateGatewaySettingsButtons();
    }

    private void RefreshGatewaySettingsFromStore(bool forceFormSync = false)
    {
        if (!_gatewaySettingsReady || _disposed) return;
        var settings = SettingsStore.Current.Gateway;
        if (!_gatewaySettingsBusy && (forceFormSync || !_gatewayFormDirty))
        {
            if (forceFormSync)
            {
                GatewayMessageText.Text = string.Empty;
            }
            SyncGatewayFormFromSettings(settings, clearSecrets: forceFormSync);
            _gatewayFormDirty = false;
        }
        UpdateGatewayStatusText(settings);
        UpdateGatewaySettingsButtons();
    }

    private void SyncGatewayFormFromSettings(GatewaySettings settings, bool clearSecrets)
    {
        _gatewaySyncingForm = true;
        try
        {
            var baseUrl = settings.BaseUrl ?? string.Empty;
            if ((clearSecrets || GatewayBaseUrlBox.FocusState == FocusState.Unfocused) &&
                !string.Equals(GatewayBaseUrlBox.Text ?? string.Empty, baseUrl, StringComparison.Ordinal))
            {
                GatewayBaseUrlBox.Text = baseUrl;
            }
            var preferredIps = settings.PreferredIps ?? string.Empty;
            if ((clearSecrets || GatewayPreferredIpsBox.FocusState == FocusState.Unfocused) &&
                !string.Equals(GatewayPreferredIpsBox.Text ?? string.Empty, preferredIps, StringComparison.Ordinal))
            {
                GatewayPreferredIpsBox.Text = preferredIps;
            }
            if (GatewayIpv6Toggle.IsOn != settings.Ipv6Enabled)
            {
                GatewayIpv6Toggle.IsOn = settings.Ipv6Enabled;
            }
            if (clearSecrets)
            {
                if (!string.IsNullOrEmpty(GatewayApiKeyBox.Password))
                {
                    GatewayApiKeyBox.Password = string.Empty;
                }
                if (GatewayClearKeyCheck.IsChecked == true)
                {
                    GatewayClearKeyCheck.IsChecked = false;
                }
            }
        }
        finally
        {
            _gatewaySyncingForm = false;
        }
    }

    private void UpdateGatewayStatusText(GatewaySettings settings)
    {
        var state = GatewayConnectionService.Inspect(settings);
        var gatewayLabel = string.IsNullOrEmpty(settings.BaseUrl) ? "内置网关" : "自定义网关";
        GatewaySettingsStatusText.Text = state.ErrorMessage is null
            ? $"运行期配置：{gatewayLabel} · {(state.HasIndependentApiKey ? "独立 API Key" : "内置兼容密钥")}"
            : $"配置异常：{state.ErrorMessage}";
        GatewayKeyHintText.Text = state.ApiKeyErrorMessage is not null
            ? $"独立 API Key 不可用：{state.ApiKeyErrorMessage}；可重新输入，或勾选“清除独立密钥”恢复内置兼容配置。"
            : state.HasIndependentApiKey
                ? "已配置独立密钥，完整值不回显。"
                : "当前使用内置兼容密钥，建议给每人/设备配置独立密钥。";
    }

    private void UpdateGatewaySettingsButtons()
    {
        if (!_gatewaySettingsReady) return;
        var enabled = !_gatewaySettingsBusy;
        GatewayBaseUrlBox.IsEnabled = enabled;
        GatewayPreferredIpsBox.IsEnabled = enabled;
        GatewayIpv6Toggle.IsEnabled = enabled;
        GatewayApiKeyBox.IsEnabled = enabled;
        GatewayClearKeyCheck.IsEnabled = enabled;
        GatewaySaveButton.IsEnabled = enabled;
    }

    private async void GatewaySaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _gatewaySettingsBusy || _disposed) return;
        var baseUrl = GatewayBaseUrlBox.Text ?? string.Empty;
        if (!GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(baseUrl, out _, out var baseError))
        {
            GatewayMessageText.Text = baseError ?? "网关地址无效";
            return;
        }
        var preferredIps = GatewayPreferredIpsBox.Text ?? string.Empty;
        var ipv6Enabled = GatewayIpv6Toggle.IsOn;
        if (!GatewayConnectionPolicy.TryNormalizePreferredIps(
                preferredIps,
                ipv6Enabled,
                out _,
                out var ipsError))
        {
            GatewayMessageText.Text = ipsError ?? "优选 IP 无效";
            return;
        }
        var apiKey = GatewayApiKeyBox.Password ?? string.Empty;
        var clearKey = GatewayClearKeyCheck.IsChecked == true;
        if (!clearKey &&
            !string.IsNullOrWhiteSpace(apiKey) &&
            !GatewayConnectionPolicy.IsValidIndependentApiKey(apiKey))
        {
            GatewayMessageText.Text = "密钥需为 16~256 个可见 ASCII 字符";
            return;
        }
        CancelGatewaySettingsOperations();
        var generation = ++_gatewaySettingsActionGeneration;
        _gatewaySettingsBusy = true;
        var cts = new CancellationTokenSource();
        _gatewaySettingsActionCts = cts;
        GatewayMessageText.Text = "正在保存网关设置…";
        UpdateGatewaySettingsButtons();
        try
        {
            var state = await GatewayConnectionService.SaveAsync(
                SettingsStore.Current.Gateway,
                baseUrl,
                preferredIps,
                ipv6Enabled,
                apiKey,
                clearKey,
                () => SettingsStore.RequestSave(),
                cts.Token);
            if (_disposed || generation != _gatewaySettingsActionGeneration) return;
            _gatewayFormDirty = false;
            SyncGatewayFormFromSettings(SettingsStore.Current.Gateway, clearSecrets: true);
            UpdateGatewayStatusText(SettingsStore.Current.Gateway);
            GatewayMessageText.Text = state.ErrorMessage is null
                ? "运行配置已应用，设置已加入保存队列"
                : "设置已加入保存队列，但运行配置未生效：" + state.ErrorMessage;
            AppLog.Info("网关连接设置已保存");
        }
        catch (OperationCanceledException)
        {
            // 取消入口已递增代次并写入“操作已取消”。
        }
        catch (ArgumentException ex)
        {
            if (!_disposed && generation == _gatewaySettingsActionGeneration)
            {
                GatewayMessageText.Text = ex.Message;
            }
            AppLog.Warn("网关连接设置校验失败");
        }
        catch (SecretProtectionException ex)
        {
            if (!_disposed && generation == _gatewaySettingsActionGeneration)
            {
                GatewayMessageText.Text = ex.Message;
            }
            AppLog.Warn("网关凭据保护失败");
        }
        catch (Exception ex)
        {
            if (!_disposed && generation == _gatewaySettingsActionGeneration)
            {
                UpdateGatewayStatusText(SettingsStore.Current.Gateway);
                GatewayMessageText.Text = "保存网关设置失败，请稍后重试";
            }
            AppLog.Warn($"保存网关连接设置失败: {ex.GetType().Name}");
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_gatewaySettingsActionCts, cts))
            {
                _gatewaySettingsActionCts = null;
            }
            if (generation == _gatewaySettingsActionGeneration)
            {
                _gatewaySettingsBusy = false;
                if (!_disposed)
                {
                    UpdateGatewaySettingsButtons();
                }
            }
        }
    }
}
