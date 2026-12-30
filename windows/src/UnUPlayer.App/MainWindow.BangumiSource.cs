using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Library;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

/// <summary>设置页 Bangumi 数据源卡片：网关/官方/自定义预设、自定义端点保存、风险确认与连接测试。</summary>
public sealed partial class MainWindow
{
    private const string BangumiThirdPartyDisclaimer =
        "第三方镜像并非 Bangumi 官方服务。本应用不保证其内容真实性、完整性、可用性、维护状态或安全性。" +
        "镜像运营者可看到你的 IP、客户端信息及访问的条目和章节，也可能记录或修改响应。" +
        "请勿向第三方源发送 Bangumi 密码、Cookie 或 Access Token；第三方源可能随时失效、限流或更换域名。";

    private bool _bangumiSourceSettingsReady;
    private bool _bangumiSourceEditingCustom;
    private bool _bangumiSourceTesting;
    private ContentDialog? _bangumiSourceDisclaimerDialog;
    private CancellationTokenSource? _bangumiSourceTestCts;

    private void CancelBangumiSourceSettingsOperation()
    {
        var cts = _bangumiSourceTestCts;
        _bangumiSourceTestCts = null;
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
        if (!_bangumiSourceTesting) return;
        _bangumiSourceTesting = false;
        if (_bangumiSourceSettingsReady && !_disposed)
        {
            BangumiSourceTestText.Text = "连接测试已取消";
            UpdateBangumiSourceButtons();
        }
    }

    private void BangumiSourcePresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || !_bangumiSourceSettingsReady || _bangumiSourceTesting) return;
        if (sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } }) return;
        var preset = BangumiSourceSettings.NormalizePreset(tag);
        _ = HandleBangumiSourcePresetSelectionAsync(preset);
    }

    private async Task HandleBangumiSourcePresetSelectionAsync(string preset)
    {
        var settings = SettingsStore.Current.BangumiSource;
        var previous = BangumiSourceSettings.NormalizePreset(settings.Preset);
        try
        {
            BangumiSourceTestText.Text = string.Empty;
            if (preset == BangumiSourceSettings.PresetCustom)
            {
                var site = BangumiEndpointPolicy.TryNormalizeBaseUrl(
                    settings.CustomSiteBaseUrl, out var normalizedSite, out _)
                    ? normalizedSite
                    : BangumiSourceSettings.DefaultSiteBaseUrl;
                var apiText = (BangumiCustomApiBox.Text ?? string.Empty).Trim();
                var nextText = (BangumiCustomNextBox.Text ?? string.Empty).Trim();
                var imageText = (BangumiCustomImageBox.Text ?? string.Empty).Trim();
                var error = BangumiEndpointPolicy.ValidateCustomEndpoints(site, apiText, nextText, imageText);
                if (error is not null)
                {
                    _bangumiSourceEditingCustom = true;
                    BangumiCustomPanel.Visibility = Visibility.Visible;
                    BangumiThirdPartyDisclaimerText.Visibility = Visibility.Visible;
                    BangumiSourceMessageText.Text = error;
                    SetBangumiSourceCombo(previous);
                    return;
                }
                BangumiEndpointPolicy.TryNormalizeBaseUrl(apiText, out var api, out _);
                BangumiEndpointPolicy.TryNormalizeBaseUrl(nextText, out var next, out _);
                BangumiEndpointPolicy.TryNormalizeBaseUrl(imageText, out var image, out _);
                var candidate = new BangumiEndpointConfig(BangumiSourcePreset.Custom, site, api, next, image);
                if (!string.Equals(settings.ThirdPartyDisclaimerAcceptedFor, candidate.Identity, StringComparison.Ordinal))
                {
                    if (!await ConfirmBangumiThirdPartyDisclaimerAsync() || _disposed)
                    {
                        if (!_disposed) SetBangumiSourceCombo(previous);
                        return;
                    }
                    settings.ThirdPartyDisclaimerAcceptedFor = candidate.Identity;
                }
                settings.Preset = BangumiSourceSettings.PresetCustom;
                settings.CustomSiteBaseUrl = site;
                settings.CustomApiBaseUrl = api;
                settings.CustomNextApiBaseUrl = next;
                settings.CustomImageBaseUrl = image;
                _bangumiSourceEditingCustom = true;
                BangumiSourceMessageText.Text = "已切换为自定义 Bangumi 镜像。";
            }
            else
            {
                settings.Preset = preset;
                _bangumiSourceEditingCustom = false;
                BangumiSourceMessageText.Text = string.Empty;
                BangumiSourceTestText.Text = string.Empty;
            }
            SettingsStore.RequestSave();
            RefreshBangumiSourceSettingsFromStore(forceFormSync: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"切换 Bangumi 数据源失败: {ex.GetType().Name}");
            if (!_disposed)
            {
                BangumiSourceMessageText.Text = "保存 Bangumi 数据源设置失败。";
                SetBangumiSourceCombo(previous);
            }
        }
    }

    private async Task<bool> ConfirmBangumiThirdPartyDisclaimerAsync()
    {
        if (_disposed || _bangumiSourceDisclaimerDialog is not null) return false;
        var dialog = new ContentDialog
        {
            Title = "第三方 Bangumi 数据源风险",
            Content = new TextBlock
            {
                Text = BangumiThirdPartyDisclaimer,
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "理解风险并使用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = RootGrid.RequestedTheme,
        };
        _bangumiSourceDisclaimerDialog = dialog;
        try
        {
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"打开 Bangumi 第三方源确认失败: {ex.GetType().Name}");
            return false;
        }
        finally
        {
            if (ReferenceEquals(_bangumiSourceDisclaimerDialog, dialog)) _bangumiSourceDisclaimerDialog = null;
        }
    }

    private void BangumiCustomSave_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || !_bangumiSourceSettingsReady || _bangumiSourceTesting) return;
        var settings = SettingsStore.Current.BangumiSource;
        var site = BangumiEndpointPolicy.TryNormalizeBaseUrl(
            settings.CustomSiteBaseUrl, out var normalizedSite, out _)
            ? normalizedSite
            : BangumiSourceSettings.DefaultSiteBaseUrl;
        var apiText = (BangumiCustomApiBox.Text ?? string.Empty).Trim();
        var nextText = (BangumiCustomNextBox.Text ?? string.Empty).Trim();
        var imageText = (BangumiCustomImageBox.Text ?? string.Empty).Trim();
        var error = BangumiEndpointPolicy.ValidateCustomEndpoints(site, apiText, nextText, imageText);
        if (error is not null)
        {
            BangumiSourceMessageText.Text = error;
            return;
        }
        BangumiEndpointPolicy.TryNormalizeBaseUrl(apiText, out var api, out _);
        BangumiEndpointPolicy.TryNormalizeBaseUrl(nextText, out var next, out _);
        BangumiEndpointPolicy.TryNormalizeBaseUrl(imageText, out var image, out _);
        var candidate = new BangumiEndpointConfig(BangumiSourcePreset.Custom, site, api, next, image);
        var requiresReconfirmation = BangumiSourceSettings.NormalizePreset(settings.Preset) ==
            BangumiSourceSettings.PresetCustom &&
            !string.Equals(settings.ThirdPartyDisclaimerAcceptedFor, candidate.Identity, StringComparison.Ordinal);
        settings.CustomSiteBaseUrl = site;
        settings.CustomApiBaseUrl = api;
        settings.CustomNextApiBaseUrl = next;
        settings.CustomImageBaseUrl = image;
        if (requiresReconfirmation)
        {
            settings.Preset = BangumiSourceSettings.PresetGateway;
            _bangumiSourceEditingCustom = true;
            BangumiSourceMessageText.Text = "自定义源已保存；端点已变化，已切回网关预设，请重新选择自定义并确认风险";
        }
        else
        {
            BangumiSourceMessageText.Text = "自定义源已保存";
        }
        SettingsStore.RequestSave();
        RefreshBangumiSourceSettingsFromStore(forceFormSync: true);
    }

    private void RefreshBangumiSourceSettingsFromStore(bool forceFormSync = false)
    {
        if (!_bangumiSourceSettingsReady || _disposed) return;
        var settings = SettingsStore.Current.BangumiSource;
        var storedPreset = BangumiSourceSettings.NormalizePreset(settings.Preset);
        var gateway = GatewayConnectionPolicy.Snapshot;
        var effective = BangumiEndpointPolicy.Resolve(settings, gateway);
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            SelectComboByTag(BangumiSourcePresetCombo, storedPreset);
            if (forceFormSync || BangumiCustomApiBox.FocusState == FocusState.Unfocused)
                SetTextIfChanged(BangumiCustomApiBox, settings.CustomApiBaseUrl);
            if (forceFormSync || BangumiCustomNextBox.FocusState == FocusState.Unfocused)
                SetTextIfChanged(BangumiCustomNextBox, settings.CustomNextApiBaseUrl);
            if (forceFormSync || BangumiCustomImageBox.FocusState == FocusState.Unfocused)
                SetTextIfChanged(BangumiCustomImageBox, settings.CustomImageBaseUrl);
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
        var editingCustom = storedPreset == BangumiSourceSettings.PresetCustom || _bangumiSourceEditingCustom;
        BangumiCustomPanel.Visibility = editingCustom ? Visibility.Visible : Visibility.Collapsed;
        BangumiThirdPartyDisclaimerText.Visibility =
            storedPreset != BangumiSourceSettings.PresetOfficial || _bangumiSourceEditingCustom
                ? Visibility.Visible : Visibility.Collapsed;
        var customFallback = storedPreset == BangumiSourceSettings.PresetCustom && effective.IsGateway;
        BangumiSourceStatusText.Text = customFallback
            ? "当前生效：UnU Gateway转发bangumi（自定义源未确认风险或地址无效，已回退网关）"
            : $"当前生效：{effective.SourceLabel}";
        BangumiSourceDescriptionText.Text = effective.Preset switch
        {
            BangumiSourcePreset.Official => "当前使用 Bangumi 官方 v0 API、Next API 与图片服务。",
            BangumiSourcePreset.Custom => "当前使用用户配置的独立 v0 API、Next API 与图片地址。",
            _ => "当前使用 UnU Gateway转发bangumi：Bangumi 请求与图片均经自建网关中转。",
        };
        UpdateBangumiSourceButtons();
    }

    private void UpdateBangumiSourceButtons()
    {
        if (!_bangumiSourceSettingsReady || _disposed) return;
        var busy = _bangumiSourceTesting;
        BangumiSourcePresetCombo.IsEnabled = !busy;
        BangumiCustomSaveButton.IsEnabled = !busy;
        BangumiSourceTestButton.IsEnabled = !busy;
        BangumiCustomApiBox.IsEnabled = !busy;
        BangumiCustomNextBox.IsEnabled = !busy;
        BangumiCustomImageBox.IsEnabled = !busy;
    }

    private void SetBangumiSourceCombo(string preset)
    {
        var previousSyncing = _syncingUi;
        _syncingUi = true;
        try
        {
            SelectComboByTag(BangumiSourcePresetCombo, preset);
        }
        finally
        {
            _syncingUi = previousSyncing;
        }
    }

    private static void SetTextIfChanged(TextBox box, string? value)
    {
        var text = value ?? string.Empty;
        if (!string.Equals(box.Text ?? string.Empty, text, StringComparison.Ordinal)) box.Text = text;
    }

    private async void BangumiSourceTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_bangumiSourceSettingsReady || _bangumiSourceTesting || _disposed) return;
        if (!SettingsStore.Current.Library.RecognizeAnime)
        {
            BangumiSourceTestText.Text = "已在设置中关闭在线番剧识别与时间表，无法测试 Bangumi 数据源。";
            return;
        }
        var settings = SettingsStore.Current.BangumiSource;
        BangumiEndpointConfig endpoints;
        if (_bangumiSourceEditingCustom || BangumiSourceSettings.NormalizePreset(settings.Preset) ==
            BangumiSourceSettings.PresetCustom)
        {
            var site = BangumiEndpointPolicy.TryNormalizeBaseUrl(
                settings.CustomSiteBaseUrl, out var normalizedSite, out _)
                ? normalizedSite
                : BangumiSourceSettings.DefaultSiteBaseUrl;
            var apiText = (BangumiCustomApiBox.Text ?? string.Empty).Trim();
            var nextText = (BangumiCustomNextBox.Text ?? string.Empty).Trim();
            var imageText = (BangumiCustomImageBox.Text ?? string.Empty).Trim();
            var error = BangumiEndpointPolicy.ValidateCustomEndpoints(site, apiText, nextText, imageText);
            if (error is not null)
            {
                BangumiSourceTestText.Text = error;
                return;
            }
            BangumiEndpointPolicy.TryNormalizeBaseUrl(apiText, out var api, out _);
            BangumiEndpointPolicy.TryNormalizeBaseUrl(nextText, out var next, out _);
            BangumiEndpointPolicy.TryNormalizeBaseUrl(imageText, out var image, out _);
            var candidate = new BangumiEndpointConfig(BangumiSourcePreset.Custom, site, api, next, image);
            if (!string.Equals(settings.ThirdPartyDisclaimerAcceptedFor, candidate.Identity, StringComparison.Ordinal))
            {
                BangumiSourceTestText.Text = "请先选择该第三方源并确认风险";
                return;
            }
            endpoints = candidate;
        }
        else
        {
            endpoints = BangumiEndpointPolicy.Resolve(settings, GatewayConnectionPolicy.Snapshot);
        }
        _bangumiSourceTesting = true;
        var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        _bangumiSourceTestCts = cts;
        BangumiSourceTestText.Text = "测试中…";
        UpdateBangumiSourceButtons();
        try
        {
            var gateway = endpoints.IsGateway ? GatewayConnectionPolicy.Snapshot : null;
            using var scrape = new BangumiScrapeClient(
                null, endpoints.ApiBaseUrl, minRequestInterval: null, seasonFetchTimeout: null,
                gateway: gateway, endpoints: endpoints);
            using var comments = new BangumiCommentClient(
                null, endpoints.NextApiBaseUrl, minRequestInterval: null, requestTimeout: null,
                gateway: gateway, endpoints: endpoints);
            var token = cts.Token;
            var episodes = await scrape.GetEpisodesAsync(623854L, token);
            if (episodes.Count == 0) throw new InvalidOperationException("v0 API 未返回集数");
            var seasonComments = await comments.GetSubjectCommentsAsync(623854L, limit: 1, ct: token);
            var episodeComments = await comments.GetEpisodeCommentsAsync(1670640L, token);
            if (_disposed || !ReferenceEquals(_bangumiSourceTestCts, cts)) return;
            BangumiSourceTestText.Text =
                $"连接成功：v0 集索引 {episodes.Count} 条，季评论 {seasonComments.Total} 条，样例集评论 {episodeComments.Count} 条";
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && ReferenceEquals(_bangumiSourceTestCts, cts))
                BangumiSourceTestText.Text = "连接测试已取消或超时";
        }
        catch (Exception ex) when (ex is BangumiApiException or BangumiCommentApiException or InvalidOperationException)
        {
            if (!_disposed && ReferenceEquals(_bangumiSourceTestCts, cts))
                BangumiSourceTestText.Text = "连接失败：" + TruncateBangumiTestMessage(ex.Message);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"测试 Bangumi 数据源失败: {ex.GetType().Name}");
            if (!_disposed && ReferenceEquals(_bangumiSourceTestCts, cts))
                BangumiSourceTestText.Text = "连接失败：" + TruncateBangumiTestMessage(ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_bangumiSourceTestCts, cts))
            {
                _bangumiSourceTestCts = null;
                _bangumiSourceTesting = false;
                if (!_disposed)
                {
                    UpdateBangumiSourceButtons();
                }
            }
            try
            {
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static string TruncateBangumiTestMessage(string? message)
    {
        var text = (message ?? string.Empty).Trim();
        if (text.Length == 0) return "未知错误";
        return text.Length <= 160 ? text : text[..160];
    }
}
