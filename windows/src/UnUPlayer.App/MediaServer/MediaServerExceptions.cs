namespace UnUPlayer.App.MediaServer;

public class MediaServerException : Exception
{
    public MediaServerException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

public sealed class MediaServerHttpException : MediaServerException
{
    public MediaServerHttpException(string operation, int statusCode)
        : base($"媒体服务器请求失败: operation={operation}, status={statusCode}")
    {
        Operation = operation;
        StatusCode = statusCode;
    }

    public string Operation { get; }
    public int StatusCode { get; }
}

public sealed class MediaServerEmptyResponseException : MediaServerException
{
    public MediaServerEmptyResponseException(string operation)
        : base($"媒体服务器响应为空: operation={operation}")
    {
        Operation = operation;
    }

    public string Operation { get; }
}

public sealed class MediaServerProtocolException : MediaServerException
{
    public MediaServerProtocolException(string operation)
        : base($"媒体服务器响应格式无效: operation={operation}")
    {
        Operation = operation;
    }

    public string Operation { get; }
}

public sealed class MediaServerPlaybackUnavailableException : MediaServerException
{
    public MediaServerPlaybackUnavailableException(string? errorCode)
        : base("媒体服务器未返回可直放版本")
    {
        ErrorCode = errorCode;
    }

    public string? ErrorCode { get; }
}

/// <summary>401 后刷新会话未取得新访问令牌（本应用不保存密码，无法自动重新登录）。</summary>
public sealed class MediaServerSessionRefreshUnavailableException : MediaServerException
{
    public MediaServerSessionRefreshUnavailableException()
        : base("媒体服务器访问令牌已失效且未更新")
    {
    }
}

/// <summary>会话身份/字段或 API 厂商与播放绑定不匹配，属于不可重试的配置错误。</summary>
public sealed class MediaServerPlaybackBindingException : MediaServerException
{
    public MediaServerPlaybackBindingException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
