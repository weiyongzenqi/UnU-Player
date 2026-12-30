namespace UnUPlayer.App.AniRss;

/// <summary>Ani-RSS 封面加载请求：按 Bangumi subject 复用番剧海报缓存目录与 key。</summary>
public readonly record struct AniRssCoverRequest(long SubjectId, string PosterUrl);

/// <summary>
/// Ani-RSS 订阅/候选封面选择规则：仅接受 http(s) 图片地址，拒绝 userInfo、控制字符与超长地址；
/// 候选未核对 Bangumi 身份时不使用候选封面，避免错误缓存到当前番剧。
/// </summary>
public static class AniRssCoverPolicy
{
    public const int MaxCoverUrlChars = 2048;

    public static AniRssCoverRequest? ForSubscription(AniRssSubscription subscription, string? fallbackPosterUrl)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        return subscription.SubjectId is long subjectId and > 0
            ? Resolve(subjectId, subscription.PosterUrl, fallbackPosterUrl)
            : null;
    }

    public static AniRssCoverRequest? ForCandidate(
        long entrySubjectId,
        AniRssMikanCandidate candidate,
        string? fallbackPosterUrl,
        bool fallbackAllowed)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (entrySubjectId <= 0) return null;
        var primary = candidate.IdentityVerified ? candidate.CoverUrl : null;
        var fallback = fallbackAllowed ? fallbackPosterUrl : null;
        return Resolve(entrySubjectId, primary, fallback);
    }

    public static AniRssCoverRequest? Resolve(long subjectId, string? primaryPosterUrl, string? fallbackPosterUrl)
    {
        if (subjectId <= 0) return null;
        if (IsSafeCoverUrl(primaryPosterUrl, out var primary))
        {
            return new AniRssCoverRequest(subjectId, primary);
        }
        if (IsSafeCoverUrl(fallbackPosterUrl, out var fallback))
        {
            return new AniRssCoverRequest(subjectId, fallback);
        }
        return null;
    }

    private static bool IsSafeCoverUrl(string? value, out string normalized)
    {
        normalized = string.Empty;
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0 ||
            trimmed.Length > MaxCoverUrlChars ||
            trimmed.Any(char.IsControl))
        {
            return false;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }
        normalized = trimmed;
        return true;
    }
}
