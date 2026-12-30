namespace UnUPlayer.App.Smb;

/// <summary>SMB 连接或访问失败；消息为固定中文提示，不含密码或凭据。</summary>
public sealed class SmbException : Exception
{
    public int NativeErrorCode { get; }

    public SmbException(string message, int nativeErrorCode = 0, Exception? innerException = null)
        : base(message, innerException)
    {
        NativeErrorCode = nativeErrorCode;
    }
}
