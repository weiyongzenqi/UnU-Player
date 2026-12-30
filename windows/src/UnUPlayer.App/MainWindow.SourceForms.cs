using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Data;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _mediaServerFormCts;
    private bool _mediaServerFormBusy;
    private int _mediaServerFormGeneration;
    private WebDavConnectionForm? _webDavForm;
    private CancellationTokenSource? _webDavTestCts;
    private bool _webDavFormBusy;
    private int _webDavFormGeneration;
    private SmbConnectionForm? _smbForm;
    private CancellationTokenSource? _smbTestCts;
    private bool _smbFormBusy;
    private int _smbFormGeneration;

    // 编辑凭据的读取可能晚于下一次列表操作，打开其他表单或来源时同时作废。
    private void CloseSourceForms()
    {
        CloseMediaServerForm();
        CloseWebDavForm();
        CloseSmbForm();
    }

    private bool IsMediaServerFormCurrent(CancellationTokenSource cts, int generation) =>
        CanBrowseSources && generation == _mediaServerFormGeneration &&
        ReferenceEquals(_mediaServerFormCts, cts) && !cts.IsCancellationRequested;

    private void AddMediaServerButton_Click(object sender, RoutedEventArgs e) => OpenMediaServerForm();

    private void OpenMediaServerForm()
    {
        if (!PrepareSourceListAction()) return;
        MediaServerFormTitle.Text = "添加媒体服务器";
        MediaServerVendorCombo.SelectedIndex = 0;
        MediaServerNameBox.Text = string.Empty;
        MediaServerUrlBox.Text = string.Empty;
        MediaServerUsernameBox.Text = string.Empty;
        MediaServerPasswordBox.Password = string.Empty;
        MediaServerAllowCleartextCheckBox.IsChecked = false;
        MediaServerFormStatusText.Text = string.Empty;
        UpdateMediaServerUrlHint();
        SetMediaServerFormBusy(false);
        MediaServerVendorCombo.IsEnabled = true;
        MediaServerFormOverlay.Visibility = Visibility.Visible;
        MediaServerNameBox.Focus(FocusState.Programmatic);
    }

    private void CloseMediaServerForm()
    {
        _mediaServerFormGeneration++;
        var cts = _mediaServerFormCts;
        _mediaServerFormCts = null;
        cts?.Cancel();
        _mediaServerFormBusy = false;
        MediaServerFormOverlay.Visibility = Visibility.Collapsed;
        MediaServerPasswordBox.Password = string.Empty;
        MediaServerFormStatusText.Text = string.Empty;
        SetMediaServerFormBusy(false);
    }

    private void SetMediaServerFormBusy(bool busy)
    {
        _mediaServerFormBusy = busy;
        MediaServerSaveButton.IsEnabled = !busy;
        MediaServerTestButton.IsEnabled = !busy;
        MediaServerCancelButton.IsEnabled = !busy;
        MediaServerVendorCombo.IsEnabled = !busy;
        MediaServerNameBox.IsEnabled = !busy;
        MediaServerUrlBox.IsEnabled = !busy;
        MediaServerUsernameBox.IsEnabled = !busy;
        MediaServerPasswordBox.IsEnabled = !busy;
        MediaServerAllowCleartextCheckBox.IsEnabled = !busy;
    }

    private void MediaServerUrlBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateMediaServerUrlHint();

    private void MediaServerVendorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        UpdateMediaServerUrlHint();
    }

    private MediaServerVendor SelectedMediaServerVendor()
    {
        var tag = MediaServerVendorCombo.SelectedItem is ComboBoxItem { Tag: string value } ? value : "jellyfin";
        return string.Equals(tag, "emby", StringComparison.OrdinalIgnoreCase)
            ? MediaServerVendor.Emby
            : MediaServerVendor.Jellyfin;
    }

    private void UpdateMediaServerUrlHint()
    {
        if (MediaServerUrlHintText is null) return;
        var vendor = SelectedMediaServerVendor();
        var validation = MediaServerUrlPolicy.ValidateBaseUrl(MediaServerUrlBox.Text, vendor);
        if (!validation.IsValid)
        {
            MediaServerUrlHintText.Text = string.IsNullOrWhiteSpace(MediaServerUrlBox.Text)
                ? string.Empty
                : validation.ErrorMessage ?? "服务器地址无效";
            MediaServerUrlHintText.Visibility = string.IsNullOrEmpty(MediaServerUrlHintText.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        else if (validation.RequiresCleartextConfirmation)
        {
            MediaServerUrlHintText.Text = "HTTP 为明文连接，需要勾选“允许明文 HTTP”后才能测试或保存";
            MediaServerUrlHintText.Visibility = Visibility.Visible;
        }
        else
        {
            MediaServerUrlHintText.Text = string.Empty;
            MediaServerUrlHintText.Visibility = Visibility.Collapsed;
        }
    }

    private bool TryReadMediaServerForm(
        bool requireName,
        out MediaServerVendor vendor,
        out string name,
        out string normalizedUrl,
        out string username,
        out string password,
        out bool allowCleartext,
        out string? error)
    {
        vendor = SelectedMediaServerVendor();
        name = MediaServerNameBox.Text.Trim();
        normalizedUrl = string.Empty;
        username = MediaServerUsernameBox.Text.Trim();
        password = MediaServerPasswordBox.Password;
        allowCleartext = false;
        error = null;
        if (requireName && name.Length == 0)
        {
            error = "请输入连接名称";
            return false;
        }
        if (name.Any(char.IsControl))
        {
            error = "连接名称包含非法字符";
            return false;
        }
        if (username.Length == 0)
        {
            error = "请输入用户名";
            return false;
        }
        var validation = MediaServerUrlPolicy.ValidateBaseUrl(MediaServerUrlBox.Text, vendor);
        if (!validation.IsValid)
        {
            error = validation.ErrorMessage ?? "服务器地址无效";
            return false;
        }
        if (validation.RequiresCleartextConfirmation)
        {
            if (MediaServerAllowCleartextCheckBox.IsChecked != true)
            {
                error = "HTTP 连接需要勾选“允许明文 HTTP”后才能继续";
                return false;
            }
            allowCleartext = true;
        }
        normalizedUrl = validation.NormalizedApiBaseUrl!;
        return true;
    }

    private async void MediaServerTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanBrowseSources || _mediaServerFormBusy || MediaServerFormOverlay.Visibility != Visibility.Visible) return;
        if (!TryReadMediaServerForm(
                requireName: false,
                out var vendor,
                out _,
                out var url,
                out var username,
                out var password,
                out var allowCleartext,
                out var error))
        {
            MediaServerFormStatusText.Text = error ?? "请检查输入";
            return;
        }
        var generation = _mediaServerFormGeneration;
        var cts = new CancellationTokenSource();
        _mediaServerFormCts?.Cancel();
        _mediaServerFormCts = cts;
        SetMediaServerFormBusy(true);
        MediaServerCancelButton.IsEnabled = true;
        MediaServerFormStatusText.Text = "正在测试连接…";
        try
        {
            var api = MediaServerApiFactory.Create(vendor, MediaServerHttpTransport.Shared);
            var client = MediaServerClientIdentityProvider.GetOrCreate();
            var session = await api.AuthenticateAsync(url, username, password, client, allowCleartext, cts.Token);
            try
            {
                using var logoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await api.LogoutAsync(session, logoutCts.Token);
            }
            catch (Exception)
            {
                // 测试结束后的注销失败不影响测试结果；即使表单已取消也尽力注销。
            }
            if (IsMediaServerFormCurrent(cts, generation))
            {
                MediaServerFormStatusText.Text = "连接成功";
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 取消或关闭表单时忽略。
        }
        catch (MediaServerException ex)
        {
            if (IsMediaServerFormCurrent(cts, generation))
            {
                MediaServerFormStatusText.Text = ex.Message;
            }
        }
        catch (ArgumentException ex)
        {
            if (IsMediaServerFormCurrent(cts, generation))
            {
                MediaServerFormStatusText.Text = ex.Message;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("测试媒体服务器连接失败", ex);
            if (IsMediaServerFormCurrent(cts, generation))
            {
                MediaServerFormStatusText.Text = "连接失败，请检查服务器地址、用户名与密码";
            }
        }
        finally
        {
            if (ReferenceEquals(_mediaServerFormCts, cts))
            {
                _mediaServerFormCts = null;
                if (CanBrowseSources && generation == _mediaServerFormGeneration && MediaServerFormOverlay.Visibility == Visibility.Visible)
                {
                    SetMediaServerFormBusy(false);
                }
            }
            cts.Dispose();
        }
    }

    private void MediaServerCancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaServerFormCts is not null)
        {
            var cts = _mediaServerFormCts;
            _mediaServerFormCts = null;
            cts.Cancel();
            SetMediaServerFormBusy(false);
            MediaServerFormStatusText.Text = "已取消";
            return;
        }
        if (_mediaServerFormBusy) return;
        CloseMediaServerForm();
    }

    private async void MediaServerSaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanBrowseSources || _mediaServerFormBusy || MediaServerFormOverlay.Visibility != Visibility.Visible) return;
        if (!TryReadMediaServerForm(
                requireName: true,
                out var vendor,
                out var name,
                out var url,
                out var username,
                out var password,
                out var allowCleartext,
                out var error))
        {
            MediaServerFormStatusText.Text = error ?? "请检查输入";
            return;
        }
        var generation = _mediaServerFormGeneration;
        var cts = new CancellationTokenSource();
        _mediaServerFormCts?.Cancel();
        _mediaServerFormCts = cts;
        SetMediaServerFormBusy(true);
        MediaServerCancelButton.IsEnabled = true;
        MediaServerFormStatusText.Text = "正在登录并保存…";
        try
        {
            var summary = await GetMediaServerService().ConnectAsync(
                vendor,
                name,
                url,
                username,
                password,
                allowCleartext,
                cts.Token);
            if (!IsMediaServerFormCurrent(cts, generation))
            {
                // 即使取消前已完成落库，也不能关闭用户重新编辑或再次提交的表单。
                _ = RefreshSourcesAsync(reportFailure: false);
                return;
            }
            AppLog.Info($"已添加媒体服务器影视源: {summary.Name}");
            CloseMediaServerForm();
            SourcesStatusText.Text = $"已添加连接：{summary.BaseUrl}";
            await RefreshSourcesAsync();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 取消时由取消按钮恢复表单状态。
        }
        catch (MediaServerException ex)
        {
            if (IsMediaServerFormCurrent(cts, generation))
            {
                MediaServerFormStatusText.Text = ex.Message;
            }
        }
        catch (ArgumentException ex)
        {
            if (IsMediaServerFormCurrent(cts, generation))
            {
                MediaServerFormStatusText.Text = ex.Message;
            }
        }
        catch (SecretProtectionException ex)
        {
            if (IsMediaServerFormCurrent(cts, generation))
            {
                MediaServerFormStatusText.Text = ex.Message;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("添加媒体服务器失败", ex);
            if (IsMediaServerFormCurrent(cts, generation))
            {
                MediaServerFormStatusText.Text = "连接失败，请检查服务器地址、用户名与密码";
            }
        }
        finally
        {
            if (ReferenceEquals(_mediaServerFormCts, cts))
            {
                _mediaServerFormCts = null;
                if (CanBrowseSources && generation == _mediaServerFormGeneration && MediaServerFormOverlay.Visibility == Visibility.Visible)
                {
                    SetMediaServerFormBusy(false);
                }
            }
            cts.Dispose();
        }
    }

    private void AddWebDavButton_Click(object sender, RoutedEventArgs e)
    {
        _ = OpenWebDavFormAsync(null);
    }

    private async Task OpenWebDavFormAsync(MediaSourceRecord? record)
    {
        if (!PrepareSourceListAction()) return;
        var generation = ++_webDavFormGeneration;
        if (record is null)
        {
            _webDavForm = new WebDavConnectionForm();
            ShowWebDavForm("添加 WebDAV 连接");
            return;
        }
        WebDavSourceCredentials? credentials;
        try
        {
            credentials = await Task.Run(() => SourcesStore.GetWebDavSourceCredentials(record.Id));
        }
        catch (Exception ex)
        {
            if (!CanBrowseSources || generation != _webDavFormGeneration) return;
            AppLog.Error("读取 WebDAV 连接失败", ex);
            SourcesStatusText.Text = "读取连接失败，请重试";
            return;
        }
        if (generation != _webDavFormGeneration ||
            !CanBrowseSources ||
            !_sourceRecords.Any(item => string.Equals(item.Id, record.Id, StringComparison.Ordinal)))
        {
            return;
        }
        if (credentials is null)
        {
            SourcesStatusText.Text = "来源已被移除，请重新选择";
            _ = RefreshSourcesAsync();
            return;
        }
        _webDavForm = new WebDavConnectionForm(
            credentials.Record,
            credentials.Password,
            credentials.CredentialUnavailable);
        ShowWebDavForm("编辑 WebDAV 连接");
    }

    private void ShowWebDavForm(string title)
    {
        var form = _webDavForm;
        if (form is null) return;
        WebDavFormTitle.Text = title;
        WebDavNameBox.Text = form.Name;
        // 切换服务器或账户必须取得新来源 ID，避免旧媒体键、播放队列和索引指向其他文件。
        WebDavUrlBox.IsReadOnly = WebDavUsernameBox.IsReadOnly = form.Id is not null;
        WebDavUrlBox.Header = form.Id is null ? "服务器地址" : "服务器地址（更换地址或账号请新增连接）";
        WebDavUrlBox.Text = form.BaseUrl;
        WebDavUsernameBox.Text = form.Username;
        WebDavPasswordBox.Password = form.Password;
        WebDavCredentialWarningText.Visibility = form.CredentialUnavailable ? Visibility.Visible : Visibility.Collapsed;
        WebDavFormStatusText.Text = string.Empty;
        WebDavCleartextStatusText.Text = string.Empty;
        WebDavCleartextOverlay.Visibility = Visibility.Collapsed;
        SetWebDavFormUnderlyingEnabled(true);
        UpdateWebDavUrlHint();
        SetWebDavFormBusy(false);
        WebDavFormOverlay.Visibility = Visibility.Visible;
        WebDavNameBox.Focus(FocusState.Programmatic);
    }

    private bool IsWebDavFormCurrent(int generation, WebDavConnectionForm form) =>
        generation == _webDavFormGeneration &&
        ReferenceEquals(_webDavForm, form) &&
        CanBrowseSources;

    private bool SyncWebDavFormFromUi()
    {
        if (_webDavForm is null) return false;
        _webDavForm.Name = WebDavNameBox.Text;
        _webDavForm.BaseUrl = WebDavUrlBox.Text;
        _webDavForm.Username = WebDavUsernameBox.Text;
        _webDavForm.Password = WebDavPasswordBox.Password;
        return true;
    }

    private void CloseWebDavForm()
    {
        _webDavFormGeneration++;
        var cts = _webDavTestCts;
        _webDavTestCts = null;
        cts?.Cancel();
        _webDavFormBusy = false;
        _webDavForm = null;
        WebDavFormOverlay.Visibility = Visibility.Collapsed;
        WebDavCleartextOverlay.Visibility = Visibility.Collapsed;
        SetWebDavFormUnderlyingEnabled(true);
        WebDavPasswordBox.Password = string.Empty;
        WebDavFormStatusText.Text = string.Empty;
        WebDavCleartextStatusText.Text = string.Empty;
    }

    private void SetWebDavFormUnderlyingEnabled(bool enabled)
    {
        WebDavSaveButton.IsEnabled = enabled;
        WebDavTestButton.IsEnabled = enabled;
        WebDavCancelButton.IsEnabled = enabled;
        WebDavNameBox.IsEnabled = enabled;
        WebDavUrlBox.IsEnabled = enabled;
        WebDavUsernameBox.IsEnabled = enabled;
        WebDavPasswordBox.IsEnabled = enabled;
    }

    private void SetWebDavFormBusy(bool busy)
    {
        _webDavFormBusy = busy;
        WebDavSaveButton.IsEnabled = !busy;
        WebDavTestButton.IsEnabled = !busy;
        WebDavCancelButton.IsEnabled = !busy;
        WebDavNameBox.IsEnabled = !busy;
        WebDavUrlBox.IsEnabled = !busy;
        WebDavUsernameBox.IsEnabled = !busy;
        WebDavPasswordBox.IsEnabled = !busy;
    }

    private void WebDavUrlBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateWebDavUrlHint();

    private void UpdateWebDavUrlHint()
    {
        var validation = WebDavUrlPolicy.ValidateWebDavBaseUrl(WebDavUrlBox.Text);
        if (!validation.IsValid)
        {
            WebDavUrlHintText.Text = validation.ErrorMessage ?? "WebDAV 服务器地址无效";
            WebDavUrlHintText.Visibility = Visibility.Visible;
        }
        else if (validation.RequiresCleartextConfirmation)
        {
            WebDavUrlHintText.Text = "HTTP 为明文连接，保存或测试前需要单独确认风险";
            WebDavUrlHintText.Visibility = Visibility.Visible;
        }
        else
        {
            WebDavUrlHintText.Text = string.Empty;
            WebDavUrlHintText.Visibility = Visibility.Collapsed;
        }
    }

    private async void WebDavSaveButton_Click(object sender, RoutedEventArgs e) =>
        await HandleWebDavFormActionAsync(WebDavFormAction.Save);

    private async void WebDavTestButton_Click(object sender, RoutedEventArgs e) =>
        await HandleWebDavFormActionAsync(WebDavFormAction.Test);

    private void WebDavCancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_webDavTestCts is not null)
        {
            var cts = _webDavTestCts;
            _webDavTestCts = null;
            cts.Cancel();
            SetWebDavFormBusy(false);
            WebDavFormStatusText.Text = "已取消测试";
            return;
        }
        if (_webDavFormBusy) return;
        CloseWebDavForm();
    }

    private async Task HandleWebDavFormActionAsync(WebDavFormAction action)
    {
        if (_webDavFormBusy || !SyncWebDavFormFromUi() || _webDavForm is null) return;
        var form = _webDavForm;
        var submission = form.Request(action);
        if (submission is null)
        {
            if (form.PendingCleartext is not null)
            {
                WebDavFormStatusText.Text = string.Empty;
                WebDavCleartextStatusText.Text = string.Empty;
                var isEdit = form.Id is not null;
                WebDavCleartextConfirmButton.Content = action == WebDavFormAction.Test
                    ? "仍然测试"
                    : isEdit ? "仍然保存" : "仍然添加";
                SetWebDavFormUnderlyingEnabled(false);
                WebDavCleartextOverlay.Visibility = Visibility.Visible;
                WebDavCleartextConfirmButton.Focus(FocusState.Programmatic);
            }
            else
            {
                WebDavFormStatusText.Text = form.ErrorMessage ?? "请检查输入";
            }
            return;
        }
        await ExecuteWebDavFormActionAsync(submission);
    }

    private void WebDavCleartextBackButton_Click(object sender, RoutedEventArgs e)
    {
        _webDavForm?.CancelCleartext();
        WebDavCleartextOverlay.Visibility = Visibility.Collapsed;
        WebDavCleartextStatusText.Text = string.Empty;
        SetWebDavFormUnderlyingEnabled(true);
    }

    private async void WebDavCleartextConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        if (_webDavFormBusy || _webDavForm is null || !SyncWebDavFormFromUi()) return;
        var form = _webDavForm;
        var submission = form.ConfirmCleartext();
        if (submission is null)
        {
            WebDavCleartextStatusText.Text = form.ErrorMessage ?? "请检查输入";
            WebDavCleartextOverlay.Visibility = Visibility.Visible;
            SetWebDavFormUnderlyingEnabled(false);
            WebDavCleartextConfirmButton.Focus(FocusState.Programmatic);
            return;
        }
        WebDavCleartextOverlay.Visibility = Visibility.Collapsed;
        WebDavCleartextStatusText.Text = string.Empty;
        SetWebDavFormUnderlyingEnabled(true);
        await ExecuteWebDavFormActionAsync(submission);
    }

    private async Task ExecuteWebDavFormActionAsync(WebDavFormSubmission submission)
    {
        if (submission.Action == WebDavFormAction.Test)
        {
            await TestWebDavConnectionAsync(submission);
            return;
        }
        if (_webDavForm is null) return;
        var form = _webDavForm;
        var generation = _webDavFormGeneration;
        SetWebDavFormBusy(true);
        WebDavFormStatusText.Text = "正在保存…";
        try
        {
            if (submission.Id is null)
            {
                var (record, added) = await Task.Run(() => SourcesStore.AddWebDavSource(
                    submission.DisplayName,
                    submission.NormalizedBaseUrl,
                    submission.Username,
                    submission.Password,
                    submission.AllowCleartext));
                if (!IsWebDavFormCurrent(generation, form))
                {
                    if (added) _ = RefreshSourcesAsync(reportFailure: false);
                    return;
                }
                if (!added)
                {
                    WebDavFormStatusText.Text = "已存在相同地址与用户名的连接，请取消后编辑该连接";
                    return;
                }
                AppLog.Info($"已添加 WebDAV 影视源: {record.DisplayName}");
                CloseWebDavForm();
                SourcesStatusText.Text = $"已添加连接：{record.Address}";
                await RefreshSourcesAsync();
            }
            else
            {
                var editingId = submission.Id;
                StopScanForChangedSource(editingId);
                var record = await Task.Run(() => SourcesStore.UpdateWebDavSource(
                    submission.Id,
                    submission.DisplayName,
                    submission.NormalizedBaseUrl,
                    submission.Username,
                    submission.SecretChange,
                    submission.SecretChange == WebDavSecretChange.Replace ? submission.Password : string.Empty,
                    submission.AllowCleartext));
                if (!IsWebDavFormCurrent(generation, form))
                {
                    if (record is not null) _ = RefreshSourcesAsync(reportFailure: false);
                    return;
                }
                if (record is null)
                {
                    WebDavFormStatusText.Text = "来源已不存在，请关闭后刷新";
                    return;
                }
                AppLog.Info($"已更新 WebDAV 影视源: {record.DisplayName}");
                if (_activeSourceRecord is not null &&
                    string.Equals(_activeSourceRecord.Id, editingId, StringComparison.Ordinal))
                {
                    CloseActiveSource();
                }
                CloseWebDavForm();
                SourcesStatusText.Text = $"已更新连接：{record.Address}";
                await RefreshSourcesAsync();
            }
        }
        catch (SecretProtectionException ex)
        {
            if (IsWebDavFormCurrent(generation, form)) WebDavFormStatusText.Text = ex.Message;
        }
        catch (ArgumentException ex)
        {
            if (IsWebDavFormCurrent(generation, form)) WebDavFormStatusText.Text = ex.Message;
        }
        catch (InvalidOperationException ex)
        {
            if (IsWebDavFormCurrent(generation, form)) WebDavFormStatusText.Text = ex.Message;
        }
        catch (Exception ex)
        {
            AppLog.Error("保存 WebDAV 连接失败", ex);
            if (IsWebDavFormCurrent(generation, form))
            {
                WebDavFormStatusText.Text = "保存失败，请重试";
            }
        }
        finally
        {
            if (IsWebDavFormCurrent(generation, form))
            {
                SetWebDavFormBusy(false);
            }
        }
    }

    private async Task TestWebDavConnectionAsync(WebDavFormSubmission submission)
    {
        if (_webDavForm is null) return;
        var form = _webDavForm;
        var generation = _webDavFormGeneration;
        var cts = new CancellationTokenSource();
        _webDavTestCts?.Cancel();
        _webDavTestCts = cts;
        SetWebDavFormBusy(true);
        WebDavCancelButton.IsEnabled = true;
        WebDavFormStatusText.Text = "正在测试连接…";
        try
        {
            var client = new WebDavClient(
                WebDavHttpTransport.Shared,
                submission.NormalizedBaseUrl,
                submission.Username,
                submission.Password);
            var ok = await client.TestConnectionAsync(cts.Token);
            if (!cts.IsCancellationRequested &&
                ReferenceEquals(_webDavTestCts, cts) &&
                IsWebDavFormCurrent(generation, form))
            {
                WebDavFormStatusText.Text = ok ? "连接成功" : "连接失败，请检查地址、网络与凭据";
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 表单关闭或新测试取代时忽略。
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
            {
                AppLog.Error("测试 WebDAV 连接失败", ex);
                if (ReferenceEquals(_webDavTestCts, cts) && IsWebDavFormCurrent(generation, form))
                {
                    WebDavFormStatusText.Text = "连接失败，请检查地址、网络与凭据";
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_webDavTestCts, cts))
            {
                _webDavTestCts = null;
                if (IsWebDavFormCurrent(generation, form) && WebDavFormOverlay.Visibility == Visibility.Visible)
                {
                    SetWebDavFormBusy(false);
                }
            }
            cts.Dispose();
        }
    }

    private void AddSmbButton_Click(object sender, RoutedEventArgs e)
    {
        _ = OpenSmbFormAsync(null);
    }

    private async Task OpenSmbFormAsync(MediaSourceRecord? record)
    {
        if (!PrepareSourceListAction()) return;
        var generation = ++_smbFormGeneration;
        if (record is null)
        {
            _smbForm = new SmbConnectionForm();
            ShowSmbForm("添加 SMB 共享");
            return;
        }
        SmbSourceCredentials? credentials;
        try
        {
            credentials = await Task.Run(() => SourcesStore.GetSmbSourceCredentials(record.Id));
        }
        catch (Exception ex)
        {
            if (!CanBrowseSources || generation != _smbFormGeneration) return;
            AppLog.Error("读取 SMB 连接失败", ex);
            SourcesStatusText.Text = "读取连接失败，请重试";
            return;
        }
        if (generation != _smbFormGeneration ||
            !CanBrowseSources ||
            !_sourceRecords.Any(item => string.Equals(item.Id, record.Id, StringComparison.Ordinal)))
        {
            return;
        }
        if (credentials is null)
        {
            SourcesStatusText.Text = "来源已被移除，请重新选择";
            _ = RefreshSourcesAsync();
            return;
        }
        _smbForm = new SmbConnectionForm(
            credentials.Record,
            credentials.Password,
            credentials.CredentialUnavailable);
        ShowSmbForm("编辑 SMB 共享");
    }

    private void ShowSmbForm(string title)
    {
        var form = _smbForm;
        if (form is null) return;
        SmbFormTitle.Text = title;
        SmbNameBox.Text = form.Name;
        SmbShareBox.IsReadOnly = SmbUsernameBox.IsReadOnly = form.Id is not null;
        SmbShareBox.Header = form.Id is null ? "共享地址" : "共享地址（更换地址或账号请新增连接）";
        SmbShareBox.Text = form.ShareRoot;
        SmbUsernameBox.Text = form.Username;
        SmbPasswordBox.Password = form.Password;
        SmbCredentialWarningText.Visibility = form.CredentialUnavailable ? Visibility.Visible : Visibility.Collapsed;
        SmbFormStatusText.Text = string.Empty;
        UpdateSmbAddressHint();
        SetSmbFormBusy(false);
        SmbFormOverlay.Visibility = Visibility.Visible;
        SmbNameBox.Focus(FocusState.Programmatic);
    }

    private bool IsSmbFormCurrent(int generation, SmbConnectionForm form) =>
        generation == _smbFormGeneration &&
        ReferenceEquals(_smbForm, form) &&
        CanBrowseSources;

    private bool SyncSmbFormFromUi()
    {
        if (_smbForm is null) return false;
        _smbForm.Name = SmbNameBox.Text;
        _smbForm.ShareRoot = SmbShareBox.Text;
        _smbForm.Username = SmbUsernameBox.Text;
        _smbForm.Password = SmbPasswordBox.Password;
        return true;
    }

    private void CloseSmbForm()
    {
        _smbFormGeneration++;
        var cts = _smbTestCts;
        _smbTestCts = null;
        cts?.Cancel();
        _smbFormBusy = false;
        _smbForm = null;
        SmbFormOverlay.Visibility = Visibility.Collapsed;
        SmbPasswordBox.Password = string.Empty;
        SmbFormStatusText.Text = string.Empty;
    }

    private void SetSmbFormBusy(bool busy)
    {
        _smbFormBusy = busy;
        SmbSaveButton.IsEnabled = !busy;
        SmbTestButton.IsEnabled = !busy;
        SmbCancelButton.IsEnabled = !busy;
        SmbNameBox.IsEnabled = !busy;
        SmbShareBox.IsEnabled = !busy;
        SmbUsernameBox.IsEnabled = !busy;
        SmbPasswordBox.IsEnabled = !busy;
    }

    private void SmbShareBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateSmbAddressHint();

    private void UpdateSmbAddressHint()
    {
        var validation = SmbPathPolicy.ValidateShareRoot(SmbShareBox.Text);
        if (!validation.IsValid)
        {
            SmbAddressHintText.Text = validation.ErrorMessage ?? "SMB 共享地址无效";
            SmbAddressHintText.Visibility = Visibility.Visible;
        }
        else
        {
            SmbAddressHintText.Text = string.Empty;
            SmbAddressHintText.Visibility = Visibility.Collapsed;
        }
    }

    private async void SmbSaveButton_Click(object sender, RoutedEventArgs e) =>
        await HandleSmbFormActionAsync(SmbFormAction.Save);

    private async void SmbTestButton_Click(object sender, RoutedEventArgs e) =>
        await HandleSmbFormActionAsync(SmbFormAction.Test);

    private void SmbCancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_smbTestCts is not null)
        {
            var cts = _smbTestCts;
            _smbTestCts = null;
            cts.Cancel();
            SetSmbFormBusy(false);
            SmbFormStatusText.Text = "已取消测试";
            return;
        }
        if (_smbFormBusy) return;
        CloseSmbForm();
    }

    private async Task HandleSmbFormActionAsync(SmbFormAction action)
    {
        if (_smbFormBusy || !SyncSmbFormFromUi() || _smbForm is null) return;
        var form = _smbForm;
        var submission = form.Request(action);
        if (submission is null)
        {
            SmbFormStatusText.Text = form.ErrorMessage ?? "请检查输入";
            return;
        }
        if (submission.Action == SmbFormAction.Test)
        {
            await TestSmbConnectionAsync(submission);
            return;
        }
        var generation = _smbFormGeneration;
        SetSmbFormBusy(true);
        SmbFormStatusText.Text = "正在保存…";
        try
        {
            if (submission.Id is null)
            {
                var (record, added) = await Task.Run(() => SourcesStore.AddSmbSource(
                    submission.DisplayName,
                    submission.NormalizedShareRoot,
                    submission.Username,
                    submission.Password));
                if (!IsSmbFormCurrent(generation, form))
                {
                    if (added) _ = RefreshSourcesAsync(reportFailure: false);
                    return;
                }
                if (!added)
                {
                    SmbFormStatusText.Text = "已存在相同共享地址与用户名的连接，请取消后编辑该连接";
                    return;
                }
                AppLog.Info($"已添加 SMB 影视源: {record.DisplayName}");
                CloseSmbForm();
                SourcesStatusText.Text = $"已添加连接：{record.Address}";
                await RefreshSourcesAsync();
            }
            else
            {
                var editingId = submission.Id;
                var previous = _sourceRecords.FirstOrDefault(item =>
                    string.Equals(item.Id, editingId, StringComparison.Ordinal));
                StopScanForChangedSource(editingId);
                var record = await Task.Run(() => SourcesStore.UpdateSmbSource(
                    submission.Id,
                    submission.DisplayName,
                    submission.NormalizedShareRoot,
                    submission.Username,
                    submission.SecretChange,
                    submission.SecretChange == SmbSecretChange.Replace ? submission.Password : string.Empty));
                // 写库完成后即使表单已被托盘关闭，也必须撤销旧共享凭据。
                if (record is not null)
                {
                    _ = SmbConnectionManager.DisconnectShareAsync(record.Address);
                    if (previous is not null &&
                        !string.Equals(previous.Address, record.Address, StringComparison.OrdinalIgnoreCase))
                    {
                        _ = SmbConnectionManager.DisconnectShareAsync(previous.Address);
                    }
                }
                if (!IsSmbFormCurrent(generation, form))
                {
                    if (record is not null) _ = RefreshSourcesAsync(reportFailure: false);
                    return;
                }
                if (record is null)
                {
                    SmbFormStatusText.Text = "来源已不存在，请关闭后刷新";
                    return;
                }
                AppLog.Info($"已更新 SMB 影视源: {record.DisplayName}");
                if (_activeSourceRecord is not null &&
                    string.Equals(_activeSourceRecord.Id, editingId, StringComparison.Ordinal))
                {
                    CloseActiveSource();
                }
                CloseSmbForm();
                SourcesStatusText.Text = $"已更新连接：{record.Address}";
                await RefreshSourcesAsync();
            }
        }
        catch (SecretProtectionException ex)
        {
            if (IsSmbFormCurrent(generation, form)) SmbFormStatusText.Text = ex.Message;
        }
        catch (ArgumentException ex)
        {
            if (IsSmbFormCurrent(generation, form)) SmbFormStatusText.Text = ex.Message;
        }
        catch (InvalidOperationException ex)
        {
            if (IsSmbFormCurrent(generation, form)) SmbFormStatusText.Text = ex.Message;
        }
        catch (Exception ex)
        {
            AppLog.Error("保存 SMB 连接失败", ex);
            if (IsSmbFormCurrent(generation, form))
            {
                SmbFormStatusText.Text = "保存失败，请重试";
            }
        }
        finally
        {
            if (IsSmbFormCurrent(generation, form))
            {
                SetSmbFormBusy(false);
            }
        }
    }

    private async Task TestSmbConnectionAsync(SmbFormSubmission submission)
    {
        if (_smbForm is null) return;
        var form = _smbForm;
        var generation = _smbFormGeneration;
        var cts = new CancellationTokenSource();
        _smbTestCts?.Cancel();
        _smbTestCts = cts;
        SetSmbFormBusy(true);
        SmbCancelButton.IsEnabled = true;
        SmbFormStatusText.Text = "正在测试连接…";
        SmbMediaSource? source = null;
        try
        {
            source = new SmbMediaSource(
                submission.Id ?? "test",
                submission.DisplayName,
                submission.NormalizedShareRoot,
                submission.Username,
                submission.Password);
            var result = await source.TestConnectionWithErrorAsync(cts.Token);
            if (!cts.IsCancellationRequested &&
                ReferenceEquals(_smbTestCts, cts) &&
                IsSmbFormCurrent(generation, form))
            {
                SmbFormStatusText.Text = result.Success
                    ? "连接成功"
                    : result.ErrorMessage ?? "连接失败，请检查地址、网络与凭据";
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 表单关闭或新测试取代时忽略。
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
            {
                AppLog.Error("测试 SMB 连接失败", ex);
                if (ReferenceEquals(_smbTestCts, cts) && IsSmbFormCurrent(generation, form))
                {
                    SmbFormStatusText.Text = "连接失败，请检查地址、网络与凭据";
                }
            }
        }
        finally
        {
            source?.Dispose();
            if (ReferenceEquals(_smbTestCts, cts))
            {
                _smbTestCts = null;
                if (IsSmbFormCurrent(generation, form) && SmbFormOverlay.Visibility == Visibility.Visible)
                {
                    SetSmbFormBusy(false);
                }
            }
            cts.Dispose();
        }
    }
}
