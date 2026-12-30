using UnUPlayer.App.Data;
using UnUPlayer.App.Smb;

namespace UnUPlayer.App.Services;

public enum SmbFormAction
{
    Save,
    Test,
}

/// <summary>SMB 表单提交快照；ToString 不输出密码，允许密码仅用于本次保存/测试请求。</summary>
public sealed record SmbFormSubmission(
    string? Id,
    string DisplayName,
    string NormalizedShareRoot,
    string Username,
    string Password,
    SmbFormAction Action,
    SmbSecretChange SecretChange)
{
    public override string ToString() =>
        $"SmbFormSubmission(Id={Id}, DisplayName={DisplayName}, ShareRoot={NormalizedShareRoot}, " +
        $"Username={Username}, Password=<redacted>, Action={Action}, SecretChange={SecretChange})";
}

/// <summary>SMB 连接表单状态：字段校验与编辑时的密码操作推断，与 UI 解耦便于单测。</summary>
public sealed class SmbConnectionForm
{
    private readonly string _initialPassword;

    public SmbConnectionForm(
        MediaSourceRecord? existing = null,
        string existingPassword = "",
        bool credentialUnavailable = false)
    {
        Id = existing?.Id;
        Name = existing?.DisplayName ?? string.Empty;
        ShareRoot = existing?.Address ?? "\\\\";
        Username = existing?.Username ?? string.Empty;
        CredentialUnavailable = existing is not null && credentialUnavailable;
        _initialPassword = CredentialUnavailable ? string.Empty : existingPassword ?? string.Empty;
        Password = _initialPassword;
    }

    public string? Id { get; }
    public string Name { get; set; }
    public string ShareRoot { get; set; }
    public string Username { get; set; }
    public string Password { get; set; }
    public bool CredentialUnavailable { get; }
    public SmbAddressValidation AddressValidation => SmbPathPolicy.ValidateShareRoot(ShareRoot);
    public string? ErrorMessage { get; private set; }

    public SmbFormSubmission? Request(SmbFormAction action)
    {
        ErrorMessage = null;
        var nameError = SmbPathPolicy.ValidateDisplayName(Name, out var normalizedName);
        if (nameError is not null)
        {
            ErrorMessage = nameError;
            return null;
        }
        if (CredentialUnavailable && Password.Length == 0)
        {
            ErrorMessage = "凭据已失效，请重新输入密码后保存";
            return null;
        }
        var validation = AddressValidation;
        if (!validation.IsValid)
        {
            ErrorMessage = validation.ErrorMessage ?? "SMB 共享地址无效";
            return null;
        }
        var usernameError = SmbPathPolicy.ValidateUsername(Username, out var normalizedUsername);
        if (usernameError is not null)
        {
            ErrorMessage = usernameError;
            return null;
        }
        var passwordError = SmbPathPolicy.ValidatePassword(Password, out _);
        if (passwordError is not null)
        {
            ErrorMessage = passwordError;
            return null;
        }
        var secretChange = Id is null
            ? (Password.Length == 0 ? SmbSecretChange.Clear : SmbSecretChange.Replace)
            : CredentialUnavailable
                ? SmbSecretChange.Replace
                : string.Equals(Password, _initialPassword, StringComparison.Ordinal)
                    ? SmbSecretChange.KeepExisting
                    : Password.Length == 0
                        ? SmbSecretChange.Clear
                        : SmbSecretChange.Replace;
        return new SmbFormSubmission(
            Id: Id,
            DisplayName: normalizedName,
            NormalizedShareRoot: validation.NormalizedRoot!,
            Username: normalizedUsername,
            Password: Password,
            Action: action,
            SecretChange: secretChange);
    }
}
