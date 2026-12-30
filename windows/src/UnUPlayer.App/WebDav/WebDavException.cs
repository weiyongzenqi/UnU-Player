namespace UnUPlayer.App.WebDav;

/// <summary>WebDAV 请求/协议失败；状态码可用于区分认证失败与目录不存在等场景，错误文案不含敏感地址。</summary>
public sealed class WebDavException : Exception
{
    public WebDavException(string message, Exception? innerException = null, int? statusCode = null, bool securityViolation = false)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        IsSecurityViolation = securityViolation;
    }

    public int? StatusCode { get; }

    /// <summary>跨源/userinfo/非 HTTP(S) 绝对地址等安全校验失败，调用方不得静默忽略。</summary>
    public bool IsSecurityViolation { get; }
}
