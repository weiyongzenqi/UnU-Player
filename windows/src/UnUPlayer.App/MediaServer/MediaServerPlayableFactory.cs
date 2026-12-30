using System.Text;
using UnUPlayer.App.Media;
using UnUPlayer.App.Player;

namespace UnUPlayer.App.MediaServer;

/// <summary>把媒体服务器 DirectPlay 计划转换为播放器可播放模型，包含外部字幕默认标记与播放绑定。</summary>
public static class MediaServerPlayableFactory
{
    public const int MaxExternalSubtitles = 8;

    internal static Task<PlayableMedia> PrepareAsync(
        MediaServerPlaybackPlan plan, PlayableMedia item, CancellationToken ct) =>
        (plan.FileOrigin ?? throw new MediaServerException("直放计划缺少已验证的源站")).PrepareAsync(item, ct);

    public static PlayableMedia CreatePlaybackMedia(
        MediaServerPlaybackPlan plan,
        string? title,
        MediaSourceKind sourceKind,
        string mediaKey,
        long? tmdbId = null,
        long? seasonNumber = null,
        long? episodeNumber = null,
        double? initialPositionSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var defaultStreamIndex = plan.DefaultSubtitleStreamIndex;
        var defaultIsExternal = defaultStreamIndex is int preferredExternalIndex &&
            plan.ExternalSubtitles.Any(item => item.StreamIndex == preferredExternalIndex);
        var mediaUri = ResolveHttpUri(plan.Url);
        var subtitles = new List<PlayableExternalSubtitle>();
        if (mediaUri is not null)
        {
            var candidates = new List<(int StreamIndex, PlayableExternalSubtitle Subtitle)>();
            var seenIndices = new HashSet<int>();
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var subtitle in plan.ExternalSubtitles.OrderBy(item => item.StreamIndex))
            {
                if (!MediaServerExternalSubtitleLoader.IsValidSubtitleUrl(subtitle.Url)) continue;
                var subtitleUri = ResolveHttpUri(subtitle.Url);
                if (subtitleUri is null || !MediaServerUrlPolicy.HasSameOrigin(mediaUri, subtitleUri)) continue;
                if (!seenUrls.Add(subtitle.Url) || !seenIndices.Add(subtitle.StreamIndex)) continue;
                candidates.Add((subtitle.StreamIndex, new PlayableExternalSubtitle(
                    subtitle.Url,
                    SanitizeLabel(subtitle.Title, PlayerSubtitleCommand.MaxTitleLength) ?? "外挂字幕",
                    SanitizeLabel(subtitle.Language, PlayerSubtitleCommand.MaxLanguageLength),
                    SanitizeLabel(subtitle.Codec, 32),
                    IsDefault: defaultStreamIndex is int defaultIndex && defaultIndex == subtitle.StreamIndex)
                    {
                        ApiBaseUrl = plan.FileOrigin?.Resource.ApiBaseUrl,
                        ServerStreamIndex = subtitle.StreamIndex,
                    }));
            }
            if (candidates.Count > 0)
            {
                var selected = new List<(int StreamIndex, PlayableExternalSubtitle Subtitle)>();
                var defaultCandidate = candidates.FirstOrDefault(item => item.Subtitle.IsDefault);
                if (defaultCandidate.Subtitle is not null) selected.Add(defaultCandidate);
                foreach (var candidate in candidates)
                {
                    if (selected.Count >= MaxExternalSubtitles) break;
                    if (defaultCandidate.Subtitle is not null && ReferenceEquals(candidate.Subtitle, defaultCandidate.Subtitle))
                    {
                        continue;
                    }
                    selected.Add(candidate);
                }
                selected.Sort(static (left, right) => left.StreamIndex.CompareTo(right.StreamIndex));
                subtitles.AddRange(selected.Select(item => item.Subtitle));
            }
        }
        return new PlayableMedia(
            Url: plan.Url,
            Title: string.IsNullOrWhiteSpace(title) ? plan.ItemId : title.Trim(),
            SourceKind: sourceKind,
            MediaKey: mediaKey,
            Headers: plan.Headers,
            TmdbId: tmdbId,
            SeasonNumber: seasonNumber,
            EpisodeNumber: episodeNumber,
            InitialPositionSeconds: initialPositionSeconds,
            MediaServerPlayback: new MediaServerPlaybackBinding(
                plan.Vendor,
                plan.ConnectionId,
                plan.ServerId,
                plan.UserId,
                plan.ItemId,
                plan.MediaSourceId,
                plan.PlaySessionId,
                plan.PlayMethod) { TrackMap = plan.TrackMap },
            ExternalSubtitles: subtitles.Count == 0 ? null : subtitles,
            // 默认流属于外挂字幕时不能用 ff-index 映射内嵌字幕，交回默认外挂字幕选中逻辑。
            PreferredSubtitleStreamIndex: defaultIsExternal ? null : defaultStreamIndex,
            DanmakuFileName: BuildDanmakuFileName(title, plan.DanmakuHint),
            DanmakuHint: plan.DanmakuHint);
    }

    /// <summary>媒体服务器 DirectPlay URL 只有合成 stream 路径，弹幕匹配文件名需由番名/集标题构造。</summary>
    internal static string? BuildDanmakuFileName(string? title, MediaServerDanmakuHint? hint)
    {
        var trimmedTitle = (title ?? string.Empty).Trim();
        var series = (hint?.SeriesName ?? string.Empty).Trim();
        if (series.Length == 0) return trimmedTitle.Length == 0 ? null : trimmedTitle;
        if (trimmedTitle.Length == 0) return series;
        if (trimmedTitle.Contains(series, StringComparison.OrdinalIgnoreCase)) return trimmedTitle;
        if (hint is { SeasonNumber: > 0, EpisodeNumber: > 0 } &&
            !trimmedTitle.Contains($"S{hint.SeasonNumber:00}E{hint.EpisodeNumber:00}", StringComparison.OrdinalIgnoreCase))
        {
            return $"{series} S{hint.SeasonNumber:00}E{hint.EpisodeNumber:00} {trimmedTitle}";
        }
        return $"{series} {trimmedTitle}";
    }

    private static Uri? ResolveHttpUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        string.IsNullOrEmpty(uri.UserInfo)
            ? uri
            : null;

    private static string? SanitizeLabel(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (!char.IsControl(ch)) builder.Append(ch);
        }
        var trimmed = builder.ToString().Trim();
        if (trimmed.Length == 0) return null;
        return trimmed.Length > maxLength ? trimmed[..maxLength] : trimmed;
    }
}
