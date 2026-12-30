using UnUPlayer.App.Data;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Services;

public enum WebDavFormAction
{
    Save,
    Test,
}

/// <summary>表单提交快照；ToString 不输出密码，允许密码仅用于本次保存/测试请求。</summary>
public sealed record WebDavFormSubmission(
    string? Id,
    string DisplayName,
    string NormalizedBaseUrl,
    string Username,
    string Password,
    bool AllowCleartext,
    WebDavFormAction Action,
    WebDavSecretChange SecretChange)
{
    public override string ToString() =>
        $"WebDavFormSubmission(Id={Id}, DisplayName={DisplayName}, Url={NormalizedBaseUrl}, " +
        $"Username={Username}, Password=<redacted>, AllowCleartext={AllowCleartext}, " +
        $"Action={Action}, SecretChange={SecretChange})";
}

/// <summary>
/// WebDAV 连接表单状态：负责字段校验、明文 HTTP 独立确认与编辑时的密码操作推断。
/// 与 UI 解耦，便于对新增/编辑流程做纯逻辑测试。
/// </summary>
public sealed class WebDavConnectionForm
{
    private readonly string _initialPassword;
    private WebDavFormSubmission? _pendingCleartext;

    public WebDavConnectionForm(
        MediaSourceRecord? existing = null,
        string existingPassword = "",
        bool credentialUnavailable = false)
    {
        Id = existing?.Id;
        Name = existing?.DisplayName ?? string.Empty;
        BaseUrl = existing?.Address ?? "https://";
        Username = existing?.Username ?? string.Empty;
        CredentialUnavailable = existing is not null && credentialUnavailable;
        _initialPassword = CredentialUnavailable ? string.Empty : existingPassword ?? string.Empty;
        Password = _initialPassword;
    }

    public string? Id { get; }
    public string Name { get; set; }
    public string BaseUrl { get; set; }
    public string Username { get; set; }
    public string Password { get; set; }
    public bool CredentialUnavailable { get; }
    public WebDavUrlValidation UrlValidation => WebDavUrlPolicy.ValidateWebDavBaseUrl(BaseUrl);
    public WebDavFormSubmission? PendingCleartext => _pendingCleartext;
    public string? ErrorMessage { get; private set; }

    /// <summary>校验并要求生成提交；HTTP 地址会先进入明文风险确认状态并返回 null。</summary>
    public WebDavFormSubmission? Request(WebDavFormAction action)
    {
        ErrorMessage = null;
        _pendingCleartext = null;
        if (string.IsNullOrWhiteSpace(Name))
        {
            ErrorMessage = "连接名称不能为空";
            return null;
        }
        if (CredentialUnavailable && Password.Length == 0)
        {
            ErrorMessage = "凭据已失效，请重新输入密码后保存";
            return null;
        }
        var validation = UrlValidation;
        if (!validation.IsValid)
        {
            ErrorMessage = validation.ErrorMessage ?? "WebDAV 服务器地址无效";
            return null;
        }
        var submission = Build(validation.NormalizedUrl!, action);
        if (validation.RequiresCleartextConfirmation)
        {
            _pendingCleartext = submission;
            return null;
        }
        return submission;
    }

    /// <summary>按当前字段重新校验并确认明文 HTTP 提交；字段被改坏时返回 null 并设置错误。</summary>
    public WebDavFormSubmission? ConfirmCleartext()
    {
        var pending = _pendingCleartext;
        _pendingCleartext = null;
        if (pending is null) return null;
        ErrorMessage = null;
        if (string.IsNullOrWhiteSpace(Name))
        {
            ErrorMessage = "连接名称不能为空";
            return null;
        }
        if (CredentialUnavailable && Password.Length == 0)
        {
            ErrorMessage = "凭据已失效，请重新输入密码后保存";
            return null;
        }
        var validation = UrlValidation;
        if (!validation.IsValid)
        {
            ErrorMessage = validation.ErrorMessage ?? "WebDAV 服务器地址无效";
            return null;
        }
        return Build(validation.NormalizedUrl!, pending.Action) with
        {
            AllowCleartext = validation.RequiresCleartextConfirmation,
        };
    }

    public void CancelCleartext() => _pendingCleartext = null;

    private WebDavFormSubmission Build(string normalizedBaseUrl, WebDavFormAction action)
    {
        var secretChange = Id is null
            ? (Password.Length == 0 ? WebDavSecretChange.Clear : WebDavSecretChange.Replace)
            : CredentialUnavailable
                ? WebDavSecretChange.Replace
                : string.Equals(Password, _initialPassword, StringComparison.Ordinal)
                    ? WebDavSecretChange.KeepExisting
                    : Password.Length == 0
                        ? WebDavSecretChange.Clear
                        : WebDavSecretChange.Replace;
        return new WebDavFormSubmission(
            Id: Id,
            DisplayName: Name.Trim(),
            NormalizedBaseUrl: normalizedBaseUrl,
            Username: Username.Trim(),
            Password: Password,
            AllowCleartext: false,
            Action: action,
            SecretChange: secretChange);
    }
}
