using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using UnUPlayer.App.AniRss;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

/// <summary>Ani-RSS 连接设置与订阅管理界面逻辑；与时间表页共享视图片段，网络请求全部异步且有界取消。</summary>
public sealed partial class MainWindow
{
    private const string AniRssScheduleView = "anirss";
    private const int AniRssMaxListedSubscriptions = 2000;
    private const int AniRssSubscriptionPageSize = 50;

    private bool _aniRssSettingsReady;
    private bool _aniRssSettingsBusy;
    private bool _aniRssSyncingForm;
    private bool _aniRssFormDirty;
    private int _aniRssProfileGeneration;
    private int _aniRssSettingsActionGeneration;
    private CancellationTokenSource? _aniRssProfileCts;
    private CancellationTokenSource? _aniRssSettingsActionCts;
    private AniRssServerProfile? _aniRssProfile;
    private string? _aniRssProfileBaseUrl;

    private IReadOnlyList<AniRssSubscription> _aniRssSubscriptions = [];
    private int _aniRssSubscriptionVisibleCount = AniRssSubscriptionPageSize;
    private bool _aniRssSubscriptionsLoaded;
    private bool _aniRssSubscriptionsBusy;
    private bool _aniRssSubscriptionsFailed;
    private string? _aniRssSubscriptionsNotice;
    private int _aniRssSubscriptionsGeneration;
    private CancellationTokenSource? _aniRssSubscriptionsCts;

    private bool _aniRssOperationBusy;
    private int _aniRssOperationGeneration;
    private CancellationTokenSource? _aniRssOperationCts;

    private static AniRssClient CreateAniRssClient() =>
        new(allowTlsInsecure: () => SettingsStore.Current.Network.AllowTlsInsecure);

    private static bool TryResolveAniRssContext(out AniRssRequestContext? context, out string? error)
    {
        if (AniRssConnectionService.TryResolveRequestContext(
                SettingsStore.Current.AniRss,
                out context,
                out error))
        {
            return true;
        }
        context = null;
        error ??= "Ani-RSS 尚未连接";
        return false;
    }

    private static string CleanAniRssText(string? value, int maxLength) =>
        AniRssPolicy.SanitizeDisplayText(value, maxLength);

    private static void CancelAniRssToken(CancellationTokenSource? cts, string logContext)
    {
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"{logContext}: {ex.GetType().Name}");
        }
    }

    private void InvalidateAniRssProfileCheck()
    {
        _aniRssProfileGeneration++;
        var cts = _aniRssProfileCts;
        _aniRssProfileCts = null;
        CancelAniRssToken(cts, "取消 Ani-RSS 连接状态检查失败");
    }

    private void CancelAniRssSettingsOperations()
    {
        InvalidateAniRssProfileCheck();
        _aniRssSettingsActionGeneration++;
        var wasBusy = _aniRssSettingsBusy;
        _aniRssSettingsBusy = false;
        var cts = _aniRssSettingsActionCts;
        _aniRssSettingsActionCts = null;
        CancelAniRssToken(cts, "取消 Ani-RSS 设置操作失败");
        if (wasBusy && _aniRssSettingsReady && !_disposed)
        {
            // 隐藏托盘/离开设置页时取消保存或断开，避免重新显示时仍停留在“正在验证…”。
            AniRssMessageText.Text = "操作已取消";
        }
        if (_aniRssSettingsReady && !_disposed)
        {
            // 代次已失效，被取消操作的 finally 不会再刷新按钮状态，这里负责恢复表单可用性。
            UpdateAniRssSettingsButtons(SettingsStore.Current.Library.RecognizeAnime);
        }
    }

    private bool IsAniRssFormDirty()
    {
        var settings = SettingsStore.Current.AniRss;
        var baseUrl = AniRssBaseUrlBox.Text ?? string.Empty;
        var cleartextConfirmed = AniRssCleartextConfirmCheck.IsChecked == true;
        return !string.IsNullOrEmpty(AniRssApiKeyBox.Password) ||
               !string.Equals(baseUrl, settings.BaseUrl, StringComparison.Ordinal) ||
               cleartextConfirmed != settings.CleartextConfirmed;
    }

    private void AniRssBaseUrlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingUi || _aniRssSyncingForm || !_aniRssSettingsReady) return;
        _aniRssFormDirty = IsAniRssFormDirty();
        UpdateAniRssCleartextUi();
        UpdateAniRssSettingsButtons(SettingsStore.Current.Library.RecognizeAnime);
        AniRssMessageText.Text = string.Empty;
    }

    private void AniRssCleartextConfirmCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _aniRssSyncingForm || !_aniRssSettingsReady) return;
        _aniRssFormDirty = IsAniRssFormDirty();
        UpdateAniRssSettingsButtons(SettingsStore.Current.Library.RecognizeAnime);
        AniRssMessageText.Text = string.Empty;
    }

    private void AniRssApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _aniRssSyncingForm || !_aniRssSettingsReady) return;
        _aniRssFormDirty = IsAniRssFormDirty();
        UpdateAniRssSettingsButtons(SettingsStore.Current.Library.RecognizeAnime);
        AniRssMessageText.Text = string.Empty;
    }

    private void UpdateAniRssCleartextUi()
    {
        var validation = AniRssPolicy.ValidateBaseUrl(AniRssBaseUrlBox.Text, cleartextConfirmed: true);
        var needsConfirmation = validation.IsValid && validation.RequiresCleartextConfirmation;
        AniRssCleartextConfirmCheck.Visibility = needsConfirmation ? Visibility.Visible : Visibility.Collapsed;
        if (!needsConfirmation)
        {
            AniRssCleartextConfirmCheck.IsChecked = false;
        }
    }

    private void UpdateAniRssSettingsButtons(bool recognizeAnime)
    {
        if (!_aniRssSettingsReady) return;
        var busy = _aniRssSettingsBusy;
        var cleartextConfirmed = AniRssCleartextConfirmCheck.IsChecked == true;
        var validation = AniRssPolicy.ValidateBaseUrl(AniRssBaseUrlBox.Text, cleartextConfirmed);
        AniRssBaseUrlBox.IsEnabled = recognizeAnime && !busy;
        AniRssApiKeyBox.IsEnabled = recognizeAnime && !busy;
        AniRssCleartextConfirmCheck.IsEnabled = recognizeAnime && !busy;
        AniRssDisconnectButton.IsEnabled = recognizeAnime && !busy;
        AniRssSaveButton.IsEnabled = recognizeAnime && !busy && validation.IsValid;
        if (!recognizeAnime && !busy)
        {
            AniRssMessageText.Text = "番剧识别总开关已关闭，Ani-RSS 连接与订阅不可用。";
        }
        else if (recognizeAnime && !busy &&
                 string.Equals(
                     AniRssMessageText.Text,
                     "番剧识别总开关已关闭，Ani-RSS 连接与订阅不可用。",
                     StringComparison.Ordinal))
        {
            AniRssMessageText.Text = string.Empty;
        }
    }

    private void RefreshAniRssSettingsFromStore(bool forceFormSync = false)
    {
        if (!_aniRssSettingsReady || _disposed) return;
        var settings = SettingsStore.Current.AniRss;
        var recognizeAnime = SettingsStore.Current.Library.RecognizeAnime;
        if (!_aniRssSettingsBusy && (forceFormSync || !_aniRssFormDirty))
        {
            _aniRssSyncingForm = true;
            try
            {
                if ((forceFormSync || AniRssBaseUrlBox.FocusState == FocusState.Unfocused) &&
                    !string.Equals(AniRssBaseUrlBox.Text, settings.BaseUrl, StringComparison.Ordinal))
                {
                    AniRssBaseUrlBox.Text = settings.BaseUrl;
                }
                if (AniRssCleartextConfirmCheck.IsChecked != settings.CleartextConfirmed)
                {
                    AniRssCleartextConfirmCheck.IsChecked = settings.CleartextConfirmed;
                }
                if (forceFormSync && !string.IsNullOrEmpty(AniRssApiKeyBox.Password))
                {
                    // 强制同步表示重新进入设置页，丢弃未保存的 API Key 输入，避免残留掩码与脏状态不一致。
                    AniRssApiKeyBox.Password = string.Empty;
                }
            }
            finally
            {
                _aniRssSyncingForm = false;
            }
            _aniRssFormDirty = IsAniRssFormDirty();
            if (forceFormSync) AniRssMessageText.Text = string.Empty;
        }
        var inspection = AniRssConnectionService.Inspect(settings);
        if (inspection.State.Configured)
        {
            if (_aniRssProfile is not null &&
                string.Equals(_aniRssProfileBaseUrl, inspection.State.BaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                var version = _aniRssProfile.Version.StartsWith('v') || _aniRssProfile.Version.StartsWith('V')
                    ? _aniRssProfile.Version[1..]
                    : _aniRssProfile.Version;
                AniRssStatusText.Text =
                    $"已验证 Ani-RSS v{CleanAniRssText(version, 40)} · 备用 RSS {(_aniRssProfile.StandbyRssEnabled ? "已开启" : "未开启")}";
            }
            else
            {
                AniRssStatusText.Text = "连接配置已保存，实时验证状态未知";
            }
        }
        else if (!string.IsNullOrEmpty(settings.BaseUrl) ||
                 !string.IsNullOrEmpty(settings.ApiKeyProtected))
        {
            AniRssStatusText.Text = string.IsNullOrEmpty(inspection.ErrorMessage)
                ? "尚未连接"
                : $"尚未连接（{CleanAniRssText(inspection.ErrorMessage, 80)}）";
        }
        else
        {
            AniRssStatusText.Text = "尚未连接";
        }
        var hasStoredConfig = !string.IsNullOrWhiteSpace(settings.BaseUrl) ||
                              !string.IsNullOrWhiteSpace(settings.ApiKeyProtected);
        AniRssDisconnectButton.Visibility = hasStoredConfig ? Visibility.Visible : Visibility.Collapsed;
        UpdateAniRssCleartextUi();
        UpdateAniRssSettingsButtons(recognizeAnime);
        if (!recognizeAnime)
        {
            if (_aniRssWizardOpen) CloseAniRssWizard(restoreFocus: false);
            CancelAniRssSubscriptionLoad();
            CancelAniRssOperation();
        }
        else if (_currentPage == "schedule" && _scheduleView == AniRssScheduleView && IsSchedulePageActive())
        {
            UpdateScheduleViewUi();
            RenderScheduleEntries();
            if (inspection.State.Configured && !_aniRssSubscriptionsLoaded && !_aniRssSubscriptionsBusy)
            {
                _ = LoadAniRssSubscriptionsAsync(forceRefresh: false);
            }
        }
    }

    private async Task RefreshAniRssProfileAsync()
    {
        if (_disposed || !_aniRssSettingsReady || _aniRssSettingsBusy) return;
        if (!SettingsStore.Current.Library.RecognizeAnime) return;
        if (!TryResolveAniRssContext(out var context, out _) || context is null) return;
        if (_aniRssProfile is not null &&
            string.Equals(_aniRssProfileBaseUrl, context.BaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        InvalidateAniRssProfileCheck();
        var generation = _aniRssProfileGeneration;
        var cts = new CancellationTokenSource();
        _aniRssProfileCts = cts;
        try
        {
            using var client = CreateAniRssClient();
            var profile = await client.GetProfileAsync(context.BaseUrl, context.ApiKey, cts.Token);
            if (_disposed || generation != _aniRssProfileGeneration) return;
            var current = AniRssConnectionService.Inspect(SettingsStore.Current.AniRss);
            if (!current.State.Configured ||
                !string.Equals(current.State.BaseUrl, context.BaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _aniRssProfile = profile;
            _aniRssProfileBaseUrl = context.BaseUrl;
            RefreshAniRssSettingsFromStore();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_disposed || generation != _aniRssProfileGeneration) return;
            _aniRssProfile = null;
            _aniRssProfileBaseUrl = null;
            var message = ex switch
            {
                SecretProtectionException secret => secret.Message,
                AniRssException known => known.Message,
                _ => "请检查网络或服务地址",
            };
            if (_currentPage == "settings" && !_aniRssSettingsBusy && !IsAniRssFormDirty())
            {
                // 后台连接检查晚于用户编辑/校验失败返回时，不覆盖用户正在查看的提示。
                AniRssMessageText.Text = $"连接状态检查失败：{message}";
            }
            AppLog.Warn($"Ani-RSS 连接状态检查失败: {ex.GetType().Name}");
            RefreshAniRssSettingsFromStore();
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_aniRssProfileCts, cts)) _aniRssProfileCts = null;
        }
    }

    private async void AniRssSaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _aniRssSettingsBusy || _disposed) return;
        if (!SettingsStore.Current.Library.RecognizeAnime)
        {
            AniRssMessageText.Text = "番剧识别总开关已关闭，请先在设置中开启。";
            return;
        }
        var baseUrl = AniRssBaseUrlBox.Text ?? string.Empty;
        var apiKey = AniRssApiKeyBox.Password ?? string.Empty;
        var cleartextConfirmed = AniRssCleartextConfirmCheck.IsChecked == true;
        var validation = AniRssPolicy.ValidateBaseUrl(baseUrl, cleartextConfirmed);
        if (!validation.IsValid)
        {
            AniRssMessageText.Text = validation.ErrorMessage ?? "Ani-RSS 地址无效";
            UpdateAniRssSettingsButtons(SettingsStore.Current.Library.RecognizeAnime);
            return;
        }
        CancelAniRssSettingsOperations();
        _aniRssSettingsBusy = true;
        var generation = _aniRssSettingsActionGeneration;
        var cts = new CancellationTokenSource();
        _aniRssSettingsActionCts = cts;
        AniRssMessageText.Text = "正在验证 Ani-RSS 连接…";
        UpdateAniRssSettingsButtons(SettingsStore.Current.Library.RecognizeAnime);
        try
        {
            using var client = CreateAniRssClient();
            var profile = await AniRssConnectionService.SaveAsync(
                SettingsStore.Current.AniRss,
                baseUrl,
                apiKey,
                cleartextConfirmed,
                client,
                () => SettingsStore.RequestSave(),
                cts.Token);
            if (_disposed || generation != _aniRssSettingsActionGeneration) return;
            _aniRssProfile = profile;
            _aniRssProfileBaseUrl = validation.NormalizedUrl;
            _aniRssFormDirty = false;
            _aniRssSyncingForm = true;
            try
            {
                AniRssApiKeyBox.Password = string.Empty;
                if (!string.Equals(AniRssBaseUrlBox.Text, validation.NormalizedUrl, StringComparison.Ordinal))
                {
                    AniRssBaseUrlBox.Text = validation.NormalizedUrl ?? string.Empty;
                }
            }
            finally
            {
                _aniRssSyncingForm = false;
            }
            MarkAniRssConnectionChanged();
            AniRssMessageText.Text = "连接已验证并保存";
            AppLog.Info($"Ani-RSS 连接已验证并保存: version={CleanAniRssText(profile.Version, 40)}");
        }
        catch (OperationCanceledException)
        {
            // 取消入口 CancelAniRssSettingsOperations 已递增代次并写入“操作已取消”。
        }
        catch (SecretProtectionException ex)
        {
            if (!_disposed && generation == _aniRssSettingsActionGeneration) AniRssMessageText.Text = ex.Message;
            AppLog.Warn("Ani-RSS 凭据加密或解密失败");
        }
        catch (AniRssException ex)
        {
            if (!_disposed && generation == _aniRssSettingsActionGeneration) AniRssMessageText.Text = "连接验证失败：" + ex.Message;
            AppLog.Warn("Ani-RSS 连接验证失败");
        }
        catch (Exception ex)
        {
            if (!_disposed && generation == _aniRssSettingsActionGeneration) AniRssMessageText.Text = "连接失败，请检查网络或服务地址";
            AppLog.Warn($"Ani-RSS 连接验证异常: {ex.GetType().Name}");
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_aniRssSettingsActionCts, cts)) _aniRssSettingsActionCts = null;
            if (!_disposed && generation == _aniRssSettingsActionGeneration)
            {
                _aniRssSettingsBusy = false;
                RefreshAniRssSettingsFromStore();
                UpdateAniRssSettingsButtons(SettingsStore.Current.Library.RecognizeAnime);
            }
        }
    }

    private async void AniRssDisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _aniRssSettingsBusy || _disposed) return;
        var settings = SettingsStore.Current.AniRss;
        if (string.IsNullOrWhiteSpace(settings.BaseUrl) && string.IsNullOrWhiteSpace(settings.ApiKeyProtected)) return;
        var dialog = new ContentDialog
        {
            Title = "断开 Ani-RSS",
            Content = "将清除本机保存的服务地址和 API Key，不会修改 Ani-RSS 服务端订阅。",
            PrimaryButtonText = "清除本机连接",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };
        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"打开断开 Ani-RSS 确认框失败: {ex.GetType().Name}");
            return;
        }
        if (result != ContentDialogResult.Primary || _disposed) return;
        CancelAniRssSettingsOperations();
        _aniRssSettingsBusy = true;
        var generation = _aniRssSettingsActionGeneration;
        var cts = new CancellationTokenSource();
        _aniRssSettingsActionCts = cts;
        AniRssMessageText.Text = "正在清除本机 Ani-RSS 连接…";
        UpdateAniRssSettingsButtons(SettingsStore.Current.Library.RecognizeAnime);
        try
        {
            await AniRssConnectionService.ClearAsync(
                SettingsStore.Current.AniRss,
                () => SettingsStore.RequestSave(),
                cts.Token);
            if (_disposed || generation != _aniRssSettingsActionGeneration) return;
            _aniRssProfile = null;
            _aniRssProfileBaseUrl = null;
            _aniRssFormDirty = false;
            _aniRssSyncingForm = true;
            try
            {
                AniRssBaseUrlBox.Text = string.Empty;
                AniRssApiKeyBox.Password = string.Empty;
                AniRssCleartextConfirmCheck.IsChecked = false;
            }
            finally
            {
                _aniRssSyncingForm = false;
            }
            MarkAniRssConnectionChanged();
            AniRssMessageText.Text = "本机 Ani-RSS 连接已清除";
        }
        catch (OperationCanceledException)
        {
            // 取消入口 CancelAniRssSettingsOperations 已递增代次并写入“操作已取消”。
        }
        catch (AniRssException ex)
        {
            if (!_disposed && generation == _aniRssSettingsActionGeneration) AniRssMessageText.Text = ex.Message;
        }
        catch (Exception ex)
        {
            if (!_disposed && generation == _aniRssSettingsActionGeneration) AniRssMessageText.Text = "断开连接失败，请稍后重试";
            AppLog.Warn($"清除 Ani-RSS 连接失败: {ex.GetType().Name}");
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_aniRssSettingsActionCts, cts)) _aniRssSettingsActionCts = null;
            if (!_disposed && generation == _aniRssSettingsActionGeneration)
            {
                _aniRssSettingsBusy = false;
                RefreshAniRssSettingsFromStore();
                UpdateAniRssSettingsButtons(SettingsStore.Current.Library.RecognizeAnime);
            }
        }
    }

    private void MarkAniRssConnectionChanged()
    {
        InvalidateAniRssProfileCheck();
        if (_aniRssWizardOpen) CloseAniRssWizard(restoreFocus: false);
        CancelAniRssSubscriptionLoad();
        CancelAniRssOperation();
        _aniRssSubscriptions = [];
        _aniRssSubscriptionVisibleCount = AniRssSubscriptionPageSize;
        _aniRssSubscriptionsLoaded = false;
        _aniRssSubscriptionsFailed = false;
        _aniRssSubscriptionsNotice = null;
        if (_currentPage == "schedule" && _scheduleView == AniRssScheduleView && IsSchedulePageActive())
        {
            UpdateScheduleViewUi();
            RenderScheduleEntries();
        }
    }

    // ---------------- 时间表 Ani-RSS 订阅视图 ----------------

    private void ScheduleAniRssViewButton_Click(object sender, RoutedEventArgs e) =>
        SwitchScheduleView(AniRssScheduleView);

    private void CancelAniRssSubscriptionLoad()
    {
        CancelAniRssSubscriptionCoverLoading();
        _aniRssSubscriptionCoverMemo.Clear();
        _aniRssSubscriptionsGeneration++;
        var cts = _aniRssSubscriptionsCts;
        _aniRssSubscriptionsCts = null;
        _aniRssSubscriptionsBusy = false;
        if (cts is null) return;
        _aniRssSubscriptionsLoaded = false;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"取消 Ani-RSS 订阅加载失败: {ex.GetType().Name}");
        }
    }

    private void CancelAniRssOperation()
    {
        _aniRssOperationGeneration++;
        var cts = _aniRssOperationCts;
        _aniRssOperationCts = null;
        _aniRssOperationBusy = false;
        if (cts is null) return;
        _aniRssSubscriptionsLoaded = false;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"取消 Ani-RSS 订阅操作失败: {ex.GetType().Name}");
        }
    }

    private async Task LoadAniRssSubscriptionsAsync(bool forceRefresh)
    {
        if (_disposed || !_schedulePageReady) return;
        if (!SettingsStore.Current.Library.RecognizeAnime)
        {
            if (_scheduleView == AniRssScheduleView && IsSchedulePageActive())
            {
                UpdateScheduleViewUi();
                RenderScheduleEntries();
            }
            return;
        }
        if (_aniRssSubscriptionsBusy) return;
        if (!forceRefresh && _aniRssSubscriptionsLoaded) return;
        if (!TryResolveAniRssContext(out var context, out var error) || context is null)
        {
            _aniRssSubscriptions = [];
            _aniRssSubscriptionsLoaded = false;
            _aniRssSubscriptionsFailed = false;
            _aniRssSubscriptionsNotice = null;
            if (_scheduleView == AniRssScheduleView && IsSchedulePageActive())
            {
                UpdateScheduleViewUi();
                RenderScheduleEntries();
            }
            return;
        }
        var generation = ++_aniRssSubscriptionsGeneration;
        var cts = new CancellationTokenSource();
        _aniRssSubscriptionsCts = cts;
        _aniRssSubscriptionsBusy = true;
        _aniRssSubscriptionsFailed = false;
        _aniRssSubscriptionsNotice = null;
        if (_scheduleView == AniRssScheduleView && IsSchedulePageActive())
        {
            UpdateScheduleViewUi();
            RenderScheduleEntries();
        }
        try
        {
            using var client = CreateAniRssClient();
            var subscriptions = await client.ListSubscriptionsAsync(context.BaseUrl, context.ApiKey, cts.Token);
            if (_disposed || generation != _aniRssSubscriptionsGeneration) return;
            _aniRssSubscriptions = subscriptions.Count > AniRssMaxListedSubscriptions
                ? subscriptions.Take(AniRssMaxListedSubscriptions).ToList()
                : subscriptions;
            _aniRssSubscriptionVisibleCount = AniRssSubscriptionPageSize;
            _aniRssSubscriptionsLoaded = true;
            _aniRssSubscriptionsFailed = false;
            _aniRssSubscriptionsNotice = subscriptions.Count > AniRssMaxListedSubscriptions
                ? $"订阅数量超过显示上限，仅显示前 {AniRssMaxListedSubscriptions} 条。"
                : null;
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && generation == _aniRssSubscriptionsGeneration)
            {
                _aniRssSubscriptionsNotice = "已取消加载 Ani-RSS 订阅";
            }
        }
        catch (SecretProtectionException ex)
        {
            if (!_disposed && generation == _aniRssSubscriptionsGeneration)
            {
                _aniRssSubscriptionsFailed = true;
                _aniRssSubscriptionsNotice = ex.Message;
            }
        }
        catch (AniRssException ex)
        {
            if (!_disposed && generation == _aniRssSubscriptionsGeneration)
            {
                _aniRssSubscriptionsFailed = true;
                _aniRssSubscriptionsNotice = "加载 Ani-RSS 订阅失败：" + ex.Message;
                AppLog.Warn("加载 Ani-RSS 订阅失败");
            }
        }
        catch (Exception ex)
        {
            if (!_disposed && generation == _aniRssSubscriptionsGeneration)
            {
                _aniRssSubscriptionsFailed = true;
                _aniRssSubscriptionsNotice = "加载 Ani-RSS 订阅失败，请稍后重试";
                AppLog.Warn($"加载 Ani-RSS 订阅异常: {ex.GetType().Name}");
            }
        }
        finally
        {
            cts.Dispose();
            if (!_disposed && generation == _aniRssSubscriptionsGeneration)
            {
                _aniRssSubscriptionsBusy = false;
                if (ReferenceEquals(_aniRssSubscriptionsCts, cts)) _aniRssSubscriptionsCts = null;
                if (_currentPage == "schedule" && _scheduleView == AniRssScheduleView && IsSchedulePageActive())
                {
                    UpdateScheduleViewUi();
                    RenderScheduleEntries();
                }
            }
        }
    }

    private void RefreshAniRssSubscriptions()
    {
        if (_scheduleView != AniRssScheduleView || !IsSchedulePageActive()) return;
        if (_aniRssSubscriptionsBusy) return;
        if (!SettingsStore.Current.Library.RecognizeAnime)
        {
            UpdateScheduleViewUi();
            RenderScheduleEntries();
            return;
        }
        if (!AniRssConnectionService.Inspect(SettingsStore.Current.AniRss).State.Configured)
        {
            UpdateScheduleViewUi();
            RenderScheduleEntries();
            return;
        }
        _ = LoadAniRssSubscriptionsAsync(forceRefresh: true);
    }

    private void RenderAniRssSubscriptions()
    {
        var recognizeAnime = SettingsStore.Current.Library.RecognizeAnime;
        var inspection = AniRssConnectionService.Inspect(SettingsStore.Current.AniRss);
        var configured = inspection.State.Configured;
        var coverTargets = new List<AniRssCoverTarget>();
        if (recognizeAnime && configured && !_aniRssSubscriptionsFailed)
        {
            var visibleCount = Math.Min(Math.Max(_aniRssSubscriptionVisibleCount, AniRssSubscriptionPageSize), _aniRssSubscriptions.Count);
            for (var index = 0; index < visibleCount; index++)
            {
                ScheduleEntriesPanel.Children.Add(BuildAniRssSubscriptionCard(_aniRssSubscriptions[index], coverTargets));
            }
            if (visibleCount < _aniRssSubscriptions.Count)
            {
                var more = new Button
                {
                    Content = $"显示更多（已显示 {visibleCount} / 共 {_aniRssSubscriptions.Count}）",
                    FontSize = 11.5,
                    Padding = new Thickness(12, 5, 12, 5),
                    MinWidth = 0,
                    MinHeight = 0,
                    CornerRadius = new CornerRadius(7),
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                ApplyScheduleStatusButtonStyle(more, false);
                more.Click += AniRssLoadMoreSubscriptionsButton_Click;
                ScheduleEntriesPanel.Children.Add(more);
            }
        }
        var missingCoverTargets = coverTargets.Count == 0
            ? new List<AniRssCoverTarget>()
            : ApplyAniRssCoverMemo(coverTargets, _aniRssSubscriptionCoverMemo);
        if (coverTargets.Count == 0)
        {
            CancelAniRssSubscriptionCoverLoading();
        }
        else if (!_aniRssSubscriptionsBusy && !_aniRssOperationBusy)
        {
            StartAniRssSubscriptionCoverLoading(missingCoverTargets);
        }
        if (ScheduleEntriesPanel.Children.Count == 0)
        {
            ScheduleEmptyText.Text = BuildAniRssEmptyText(recognizeAnime, configured, inspection.ErrorMessage);
            ScheduleEmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            ScheduleEmptyText.Visibility = Visibility.Collapsed;
        }
        UpdateScheduleSummary();
        RefreshScheduleStatusText();
        _scheduleStatusUiDirty = false;
        if (AniRssWizardOverlay.Visibility == Visibility.Visible)
        {
            SuppressScheduleBackgroundControls();
        }
    }

    private void AniRssLoadMoreSubscriptionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_aniRssSubscriptionsBusy || _aniRssOperationBusy) return;
        _aniRssSubscriptionVisibleCount = Math.Min(
            _aniRssSubscriptions.Count,
            _aniRssSubscriptionVisibleCount + AniRssSubscriptionPageSize);
        if (_currentPage == "schedule" && _scheduleView == AniRssScheduleView && IsSchedulePageActive())
        {
            RenderScheduleEntries();
        }
    }

    private string BuildAniRssEmptyText(bool recognizeAnime, bool configured, string? connectionError)
    {
        if (!recognizeAnime) return "番剧识别总开关已关闭，Ani-RSS 已停用";
        if (!configured)
        {
            return string.IsNullOrEmpty(connectionError)
                ? "Ani-RSS 尚未连接。请前往 设置 → Ani-RSS 完成连接验证"
                : $"Ani-RSS 尚未连接（{CleanAniRssText(connectionError, 80)}）。请前往 设置 → Ani-RSS 完成连接验证";
        }
        if (_aniRssSubscriptionsBusy && _aniRssSubscriptions.Count == 0) return "正在加载 Ani-RSS 订阅…";
        if (_aniRssSubscriptionsFailed) return _aniRssSubscriptionsNotice ?? "加载 Ani-RSS 订阅失败，可点击刷新重试";
        if (_aniRssSubscriptions.Count == 0) return "暂无 Ani-RSS 订阅";
        return string.Empty;
    }

    private Border BuildAniRssSubscriptionCard(
        AniRssSubscription subscription,
        List<AniRssCoverTarget> coverTargets)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Background = new SolidColorBrush(_themeCardColor),
            BorderBrush = new SolidColorBrush(_themeStrokeColor),
            BorderThickness = new Thickness(1),
        };
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = CleanAniRssText(subscription.Title, 300);
        var cover = BuildAniRssCoverPlaceholder(title, 58, 82, out var coverImage);
        Grid.SetColumn(cover, 0);
        grid.Children.Add(cover);
        var fallbackPoster = subscription.SubjectId is long coverSubject
            ? FindScheduleEntry(coverSubject)?.PosterUrl
            : null;
        if (AniRssCoverPolicy.ForSubscription(subscription, fallbackPoster) is { } coverRequest)
        {
            coverTargets.Add(new AniRssCoverTarget(
                AniRssCoverKey(coverRequest.SubjectId, coverRequest.PosterUrl),
                coverRequest.SubjectId,
                coverRequest.PosterUrl,
                coverImage));
        }

        var texts = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = title.Length > 0 ? title : "（未命名订阅）",
            FontSize = 14.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(_textColor),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(subscription.Subgroup))
        {
            metaParts.Add(CleanAniRssText(subscription.Subgroup, 120));
        }
        if (subscription.SubjectId is long subjectId) metaParts.Add($"Bangumi #{subjectId}");
        metaParts.Add(subscription.Enabled ? "已启用" : "已停用");
        texts.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", metaParts),
            FontSize = 11.5,
            Foreground = new SolidColorBrush(_themeDimColor),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (!string.IsNullOrWhiteSpace(subscription.RssUrl))
        {
            texts.Children.Add(new TextBlock
            {
                Text = CleanAniRssText(subscription.RssUrl, 400),
                FontSize = 10.5,
                Foreground = new SolidColorBrush(_themeDimColor),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var busy = _aniRssOperationBusy || _aniRssSubscriptionsBusy;
        var toggle = new Button
        {
            Content = subscription.Enabled ? "停用" : "启用",
            Tag = subscription,
            IsEnabled = !busy,
            FontSize = 11,
            Padding = new Thickness(8, 3, 8, 3),
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = new CornerRadius(7),
        };
        ApplyScheduleStatusButtonStyle(toggle, false);
        toggle.Click += AniRssToggleSubscriptionButton_Click;
        actions.Children.Add(toggle);
        var refresh = new Button
        {
            Content = "刷新",
            Tag = subscription,
            IsEnabled = !busy,
            FontSize = 11,
            Padding = new Thickness(8, 3, 8, 3),
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = new CornerRadius(7),
        };
        ApplyScheduleStatusButtonStyle(refresh, false);
        refresh.Click += AniRssRefreshSubscriptionButton_Click;
        actions.Children.Add(refresh);
        var delete = new Button
        {
            Content = "删除",
            Tag = subscription,
            IsEnabled = !busy,
            FontSize = 11,
            Padding = new Thickness(8, 3, 8, 3),
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = new CornerRadius(7),
        };
        ApplyScheduleStatusButtonStyle(delete, false);
        delete.Click += AniRssDeleteSubscriptionButton_Click;
        actions.Children.Add(delete);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        card.Child = grid;
        return card;
    }

    private async void AniRssToggleSubscriptionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AniRssSubscription subscription }) return;
        var enable = !subscription.Enabled;
        await RunAniRssSubscriptionOperationAsync(
            subscription,
            enable ? "正在启用订阅…" : "正在停用订阅…",
            enable ? "订阅已启用" : "订阅已停用",
            enable,
            remove: false,
            (client, context, token) =>
                client.SetSubscriptionEnabledAsync(context.BaseUrl, context.ApiKey, subscription.Id, enable, token));
    }

    private async void AniRssRefreshSubscriptionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AniRssSubscription subscription }) return;
        await RunAniRssSubscriptionOperationAsync(
            subscription,
            "正在提交刷新任务…",
            "已提交刷新任务",
            null,
            remove: false,
            (client, context, token) =>
                client.RefreshSubscriptionAsync(context.BaseUrl, context.ApiKey, subscription.Id, token));
    }

    private async void AniRssDeleteSubscriptionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AniRssSubscription subscription } || _aniRssOperationBusy || _disposed) return;
        var title = CleanAniRssText(subscription.Title, 120);
        var dialog = new ContentDialog
        {
            Title = "删除订阅",
            Content = $"只删除「{(title.Length > 0 ? title : "未命名订阅")}」的 Ani-RSS 订阅配置，不删除下载任务和本地文件。",
            PrimaryButtonText = "删除配置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };
        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"打开删除 Ani-RSS 订阅确认框失败: {ex.GetType().Name}");
            return;
        }
        if (result != ContentDialogResult.Primary || _disposed) return;
        await RunAniRssSubscriptionOperationAsync(
            subscription,
            "正在删除订阅…",
            "订阅已删除",
            null,
            remove: true,
            (client, context, token) =>
                client.DeleteSubscriptionAsync(context.BaseUrl, context.ApiKey, subscription.Id, token));
    }

    private async Task RunAniRssSubscriptionOperationAsync(
        AniRssSubscription subscription,
        string busyText,
        string successNotice,
        bool? newEnabled,
        bool remove,
        Func<AniRssClient, AniRssRequestContext, CancellationToken, Task> operation)
    {
        if (_disposed || _aniRssOperationBusy) return;
        if (!TryResolveAniRssContext(out var context, out var error) || context is null)
        {
            _aniRssSubscriptionsNotice = error;
            if (_scheduleView == AniRssScheduleView && IsSchedulePageActive())
            {
                UpdateScheduleViewUi();
                RenderScheduleEntries();
            }
            return;
        }
        var generation = ++_aniRssOperationGeneration;
        var cts = new CancellationTokenSource();
        _aniRssOperationCts = cts;
        _aniRssOperationBusy = true;
        _aniRssSubscriptionsNotice = busyText;
        if (_scheduleView == AniRssScheduleView && IsSchedulePageActive())
        {
            UpdateScheduleViewUi();
            RenderScheduleEntries();
        }
        try
        {
            using var client = CreateAniRssClient();
            await operation(client, context, cts.Token);
            if (_disposed || generation != _aniRssOperationGeneration) return;
            if (newEnabled is bool enabled)
            {
                _aniRssSubscriptions = _aniRssSubscriptions
                    .Select(item => item.Id == subscription.Id ? item with { Enabled = enabled } : item)
                    .ToList();
            }
            if (remove)
            {
                _aniRssSubscriptions = _aniRssSubscriptions
                    .Where(item => item.Id != subscription.Id)
                    .ToList();
            }
            _aniRssSubscriptionsNotice = successNotice;
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && generation == _aniRssOperationGeneration)
            {
                _aniRssSubscriptionsNotice = "已取消操作";
            }
        }
        catch (SecretProtectionException ex)
        {
            if (!_disposed && generation == _aniRssOperationGeneration)
            {
                _aniRssSubscriptionsNotice = ex.Message;
            }
        }
        catch (AniRssException ex)
        {
            if (!_disposed && generation == _aniRssOperationGeneration)
            {
                _aniRssSubscriptionsNotice = "Ani-RSS 操作失败：" + ex.Message;
                AppLog.Warn("Ani-RSS 订阅操作失败");
            }
        }
        catch (Exception ex)
        {
            if (!_disposed && generation == _aniRssOperationGeneration)
            {
                _aniRssSubscriptionsNotice = "Ani-RSS 操作失败，请稍后重试";
                AppLog.Warn($"Ani-RSS 订阅操作异常: {ex.GetType().Name}");
            }
        }
        finally
        {
            cts.Dispose();
            if (!_disposed && generation == _aniRssOperationGeneration)
            {
                _aniRssOperationBusy = false;
                if (ReferenceEquals(_aniRssOperationCts, cts)) _aniRssOperationCts = null;
                if (_currentPage == "schedule" && _scheduleView == AniRssScheduleView && IsSchedulePageActive())
                {
                    UpdateScheduleViewUi();
                    RenderScheduleEntries();
                }
            }
        }
    }
}
