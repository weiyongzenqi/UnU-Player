namespace UnUPlayer.App.Danmaku;

public sealed record DanmakuRequest(
    string FileName,
    string UrlOrPath,
    DanmakuMatchConfig Config,
    Func<CancellationToken, Task<(long FileSize, string FileHash)?>>? HashProvider = null,
    long? DatabaseTmdbId = null,
    int? SeasonHint = null,
    int? EpisodeHint = null,
    int? EpisodeOrdinalHint = null,
    long BangumiEpisodeOffset = 0,
    bool PreferHash = false,
    long? ManualEpisodeId = null,
    string? CacheKey = null,
    bool RefreshComments = false);

public sealed record DanmakuLoadFailure(string Message, int? StatusCode = null);

public sealed record DanmakuLoadResult(
    DanmakuMatchResult? Match,
    IReadOnlyList<DanmakuEntry> Entries,
    bool FromCache,
    DanmakuLoadFailure? Failure = null);

/// <summary>
/// 弹幕加载编排：匹配（或手动指定 episodeId）→ 读取本地缓存 → 未命中则拉取弹幕并原子写回缓存。
/// 网络与缓存失败不抛出（取消向上传播）：匹配或拉取请求失败返回带 Failure 的空结果，
/// 调用方据此区分“接口失败”与“该条目确实无弹幕”。
/// </summary>
public sealed class DanmakuService
{
    private readonly DandanplayClient _client;
    private readonly DanmakuCache _cache;

    public DanmakuService(DandanplayClient client, DanmakuCache cache)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(cache);
        _client = client;
        _cache = cache;
    }

    public async Task<DanmakuLoadResult> LoadAsync(DanmakuRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        DanmakuMatchResult? match;
        if (request.ManualEpisodeId is long manualEpisodeId)
        {
            if (manualEpisodeId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(request), "手动弹幕条目 Id 无效");
            }
            match = new DanmakuMatchResult(
                manualEpisodeId,
                0,
                string.Empty,
                string.Empty,
                0,
                DanmakuMatchMethod.Manual);
        }
        else
        {
            // 与 Android 播放器一致，仅使用已启用的方式，不能拿文件名搜索首条代替匹配结果。
            // 失败信息只属于本次调用。备用方式命中时丢弃前序错误，同一个服务并发加载时互不干扰。
            DanmakuLoadFailure? failure = null;
            var matcher = new DanmakuMatcher(_client, _cache) { ReportFailure = error => failure = error };
            match = await matcher.MatchByPriorityAsync(
                request.FileName,
                request.UrlOrPath,
                request.Config,
                request.HashProvider,
                request.DatabaseTmdbId,
                request.SeasonHint,
                request.EpisodeHint,
                request.EpisodeOrdinalHint,
                request.BangumiEpisodeOffset,
                request.PreferHash,
                ct).ConfigureAwait(false);
            if (match is null) return new DanmakuLoadResult(null, [], false, failure);
        }

        var cacheKey = string.IsNullOrWhiteSpace(request.CacheKey)
            ? $"dd:{match.EpisodeId}"
            : request.CacheKey!;
        var cached = request.RefreshComments ? null : await _cache.TryReadAsync(cacheKey, ct).ConfigureAwait(false);
        if (cached is { Count: > 0 })
        {
            ct.ThrowIfCancellationRequested();
            _cache.RememberHashMatch(match);
            return new DanmakuLoadResult(match, cached, true);
        }

        IReadOnlyList<DanmakuEntry> entries;
        try
        {
            entries = await _client.GetCommentsAsync(match.EpisodeId, withRelated: true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DandanplayApiException ex)
        {
            return new DanmakuLoadResult(
                match,
                [],
                false,
                new DanmakuLoadFailure(ex.Message, ex.StatusCode));
        }
        if (entries.Count > 0)
        {
            try
            {
                await _cache.WriteAsync(cacheKey, entries, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                _cache.RememberHashMatch(match);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 缓存写入失败不影响本次弹幕加载。
            }
        }
        return new DanmakuLoadResult(match, entries, false);
    }
}
