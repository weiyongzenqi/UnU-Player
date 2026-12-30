using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class WebDavConnectionFormTests
{
    [Fact]
    public void HttpsFormSubmitsTrimmedFieldsAndHidesPasswordInToString()
    {
        var form = new WebDavConnectionForm();
        Assert.Equal("https://", form.BaseUrl);
        Assert.Null(form.Request(WebDavFormAction.Save));
        Assert.Equal("连接名称不能为空", form.ErrorMessage);

        form.Name = "  My Server  ";
        form.BaseUrl = "  https://example.invalid/dav/  ";
        form.Username = " user ";
        form.Password = "secret-pass";
        var submission = form.Request(WebDavFormAction.Save);

        Assert.NotNull(submission);
        Assert.Null(submission!.Id);
        Assert.Equal("My Server", submission.DisplayName);
        Assert.Equal("https://example.invalid/dav", submission.NormalizedBaseUrl);
        Assert.Equal("user", submission.Username);
        Assert.Equal("secret-pass", submission.Password);
        Assert.False(submission.AllowCleartext);
        Assert.Equal(WebDavFormAction.Save, submission.Action);
        Assert.Equal(WebDavSecretChange.Replace, submission.SecretChange);
        Assert.DoesNotContain("secret-pass", submission.ToString());
    }

    [Fact]
    public void HttpFormRequiresCleartextConfirmationForSaveAndTest()
    {
        var form = new WebDavConnectionForm
        {
            Name = "NAS",
            BaseUrl = "HTTP://example.invalid/dav",
            Username = "u",
            Password = "p",
        };

        Assert.Null(form.Request(WebDavFormAction.Save));
        Assert.Null(form.ErrorMessage);
        Assert.NotNull(form.PendingCleartext);
        Assert.False(form.PendingCleartext!.AllowCleartext);
        Assert.Equal(WebDavFormAction.Save, form.PendingCleartext.Action);

        var confirmed = form.ConfirmCleartext();
        Assert.NotNull(confirmed);
        Assert.True(confirmed!.AllowCleartext);
        Assert.Equal(WebDavFormAction.Save, confirmed.Action);
        Assert.Null(form.PendingCleartext);

        Assert.Null(form.Request(WebDavFormAction.Test));
        Assert.Equal(WebDavFormAction.Test, form.PendingCleartext!.Action);
        form.CancelCleartext();
        Assert.Null(form.PendingCleartext);
        Assert.Null(form.ConfirmCleartext());
    }

    [Fact]
    public void CleartextConfirmationRevalidatesEditedFields()
    {
        var form = new WebDavConnectionForm
        {
            Name = "NAS",
            BaseUrl = "http://example.invalid/dav",
            Username = "u",
            Password = "p",
        };
        Assert.Null(form.Request(WebDavFormAction.Test));
        Assert.NotNull(form.PendingCleartext);

        form.Name = "  ";
        Assert.Null(form.ConfirmCleartext());
        Assert.Equal("连接名称不能为空", form.ErrorMessage);
        Assert.Null(form.PendingCleartext);

        form.Name = "Renamed";
        Assert.Null(form.Request(WebDavFormAction.Save));
        form.BaseUrl = "http://example.invalid/dav2";
        form.Username = "u2";
        form.Password = "p2";
        var confirmed = form.ConfirmCleartext();
        Assert.NotNull(confirmed);
        Assert.Equal("Renamed", confirmed!.DisplayName);
        Assert.Equal("http://example.invalid/dav2", confirmed.NormalizedBaseUrl);
        Assert.Equal("u2", confirmed.Username);
        Assert.Equal("p2", confirmed.Password);
        Assert.True(confirmed.AllowCleartext);
        Assert.Equal(WebDavFormAction.Save, confirmed.Action);

        Assert.Null(form.Request(WebDavFormAction.Save));
        form.BaseUrl = "https://example.invalid/dav";
        var https = form.ConfirmCleartext();
        Assert.NotNull(https);
        Assert.False(https!.AllowCleartext);
    }

    [Fact]
    public void FormValidatesUrlAndRequiresNewPasswordWhenCredentialUnavailable()
    {
        var form = new WebDavConnectionForm
        {
            Name = "NAS",
            BaseUrl = "ftp://example.invalid/dav",
        };
        Assert.Null(form.Request(WebDavFormAction.Save));
        Assert.Contains("http://", form.ErrorMessage ?? string.Empty);

        var record = new MediaSourceRecord(
            "conn-1",
            MediaSourceKind.WebDav,
            "NAS",
            "https://example.invalid/dav",
            "u",
            SecretVault.ProtectedPrefix + "AAAA");
        var unavailable = new WebDavConnectionForm(record, "ignored", credentialUnavailable: true);
        Assert.True(unavailable.CredentialUnavailable);
        Assert.Equal(string.Empty, unavailable.Password);
        Assert.Null(unavailable.Request(WebDavFormAction.Save));
        Assert.Contains("凭据已失效", unavailable.ErrorMessage ?? string.Empty);

        unavailable.Password = "new-secret";
        var submission = unavailable.Request(WebDavFormAction.Save);
        Assert.NotNull(submission);
        Assert.Equal("conn-1", submission!.Id);
        Assert.Equal(WebDavSecretChange.Replace, submission.SecretChange);
    }

    [Fact]
    public void EditFormInfersKeepReplaceAndClearSecretChanges()
    {
        var record = new MediaSourceRecord(
            "conn-1",
            MediaSourceKind.WebDav,
            "NAS",
            "https://example.invalid/dav",
            "u",
            "cipher");
        var form = new WebDavConnectionForm(record, "old-secret");
        Assert.Equal("old-secret", form.Password);
        Assert.Equal(WebDavSecretChange.KeepExisting, form.Request(WebDavFormAction.Save)?.SecretChange);

        form.Password = "new-secret";
        Assert.Equal(WebDavSecretChange.Replace, form.Request(WebDavFormAction.Save)?.SecretChange);

        form.Password = string.Empty;
        Assert.Equal(WebDavSecretChange.Clear, form.Request(WebDavFormAction.Save)?.SecretChange);

        var anonymous = new WebDavConnectionForm(
            record with { SecretProtected = string.Empty },
            string.Empty);
        Assert.Equal(WebDavSecretChange.KeepExisting, anonymous.Request(WebDavFormAction.Save)?.SecretChange);
        anonymous.Password = "added";
        Assert.Equal(WebDavSecretChange.Replace, anonymous.Request(WebDavFormAction.Save)?.SecretChange);

        var httpRecord = record with { Address = "http://example.invalid/dav" };
        var httpEdit = new WebDavConnectionForm(httpRecord, "old-secret");
        Assert.Null(httpEdit.Request(WebDavFormAction.Save));
        Assert.NotNull(httpEdit.PendingCleartext);
        var confirmed = httpEdit.ConfirmCleartext();
        Assert.NotNull(confirmed);
        Assert.Equal("conn-1", confirmed!.Id);
        Assert.True(confirmed.AllowCleartext);
        Assert.Equal(WebDavSecretChange.KeepExisting, confirmed.SecretChange);
    }
}
