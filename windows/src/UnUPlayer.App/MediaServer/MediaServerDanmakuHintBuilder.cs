using UnUPlayer.App.Services;

namespace UnUPlayer.App.MediaServer;

/// <summary>
/// 媒体服务器弹幕提示构建：读取条目详情并提取系列级 TMDB/季/集/番名；
/// 单集条目二次读取剧集条目获取系列 TMDB，无 SeriesId 时保留季/集/番名且不使用单集 ProviderIds。
/// </summary>
internal static class MediaServerDanmakuHintBuilder
{
    public static async Task<MediaServerDanmakuHint?> TryBuildAsync(
        MediaServerApi api,
        MediaServerSession session,
        string itemId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(itemId)) return null;
        try
        {
            var detail = await api.GetItemDetailAsync(session, itemId, ct).ConfigureAwait(false);
            long? tmdbId;
            if (detail.Kind == MediaServerItemKind.Episode)
            {
                // 单集 ProviderIds 通常是集级 TMDB，不能当作系列级 id；
                // 有 SeriesId 时二次读取剧集条目，无 SeriesId 时保留季/集/番名部分提示。
                tmdbId = null;
                if (!string.IsNullOrWhiteSpace(detail.SeriesId))
                {
                    try
                    {
                        var seriesDetail = await api.GetItemDetailAsync(session, detail.SeriesId, ct).ConfigureAwait(false);
                        tmdbId = MediaServerDetailPresenter.ExtractTmdbId(seriesDetail.ProviderIds);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn($"媒体服务器剧集提示构建失败: {ex.GetType().Name}");
                        tmdbId = null;
                    }
                }
            }
            else
            {
                tmdbId = MediaServerDetailPresenter.ExtractTmdbId(detail.ProviderIds);
            }
            var seriesName = SanitizeSeriesName(detail.SeriesName);
            if (tmdbId is null &&
                detail.ParentIndexNumber is null &&
                detail.IndexNumber is null &&
                seriesName is null)
            {
                return null;
            }
            return new MediaServerDanmakuHint(
                tmdbId,
                detail.ParentIndexNumber,
                detail.IndexNumber,
                seriesName);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"媒体服务器弹幕提示构建失败: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>清洗媒体服务器返回的番名：去控制/格式字符并限制长度，空串归一为 null。</summary>
    private static string? SanitizeSeriesName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            var category = System.Text.Rune.GetUnicodeCategory(rune);
            if (category == System.Globalization.UnicodeCategory.Control ||
                category == System.Globalization.UnicodeCategory.Format)
            {
                continue;
            }
            builder.Append(rune.ToString());
        }
        // 统一用 EnumerateRunes 重建输出，同时替换非法 UTF-16 代理项并去控制/格式字符。
        var sanitized = builder.ToString().Trim();
        if (sanitized.Length == 0) return null;
        if (sanitized.Length <= 256) return sanitized;
        var cut = 256;
        if (char.IsHighSurrogate(sanitized[cut - 1])) cut--;
        return sanitized[..cut];
    }

    /// <summary>播放器按播放绑定补取弹幕提示（独立短超时，失败/超时/401 静默降级为 null）。</summary>
    public static async Task<MediaServerDanmakuHint?> TryFetchForBindingAsync(
        MediaServerConnectionService service,
        MediaServerPlaybackBinding binding,
        TimeSpan timeout,
        CancellationToken ct,
        Func<MediaServerVendor, MediaServerApi>? apiFactory = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(binding);
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var token = timeoutCts.Token;
        try
        {
            var session = await service.CreateSessionAsync(binding.ConnectionId, token).ConfigureAwait(false);
            if (session.Vendor != binding.Vendor || session.ConnectionId != binding.ConnectionId ||
                session.ServerId != binding.ServerId || session.UserId != binding.UserId) return null;
            var api = (apiFactory ?? (vendor => MediaServerApiFactory.Create(vendor)))(binding.Vendor);
            if (api.Vendor != binding.Vendor) return null;
            return await TryBuildAsync(api, session, binding.ItemId, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            AppLog.Warn("媒体服务器弹幕提示补取超时");
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"媒体服务器弹幕提示补取失败: {ex.GetType().Name}");
            return null;
        }
    }
}
