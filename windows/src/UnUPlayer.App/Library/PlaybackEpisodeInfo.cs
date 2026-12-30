using UnUPlayer.App.Media;

namespace UnUPlayer.App.Library;

internal sealed record PlaybackEpisodeInfo(int Season, int Episode, string? Title, string? Plot, string? Aired,
    BangumiIni? SeasonBinding, long? ShowSubjectId)
{
    // 剧级条目不能把续作的 E01 误映射到第一季，也不能用正片接口查询特典。
    internal BangumiIni? Binding => Season <= 0 || Episode <= 0 ? null
        : SeasonBinding is { Id: > 0 } ? SeasonBinding
        : Season == 1 && ShowSubjectId is > 0 ? new BangumiIni(ShowSubjectId.Value) : null;

    internal static string? MediaKey(PlayableMedia? media, string? localFile)
    {
        if (media is null or { SourceKind: MediaSourceKind.Local })
        {
            var path = media?.Url ?? localFile;
            return !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) ? MediaKeys.Local(path) : null;
        }
        return media.SourceKind switch
        {
            MediaSourceKind.WebDav when MediaKeys.TryParseWebDav(media.MediaKey, out _, out _) => media.MediaKey,
            MediaSourceKind.Smb when MediaKeys.TryParseSmb(media.MediaKey, out _, out _) => media.MediaKey,
            _ => null,
        };
    }

    internal BangumiScrapeEpisode? Resolve(IReadOnlyList<BangumiScrapeEpisode> episodes) =>
        Binding is { } binding ? BangumiEpisodeMapper.Map(Episode, episodes, binding.Offset).Episode : null;
}

public sealed record PlaybackCommentRow(string Author, string Body)
{
    internal static IEnumerable<PlaybackCommentRow> FromThreads(IReadOnlyList<BangumiEpisodeCommentThread> threads)
    {
        foreach (var thread in threads)
        {
            yield return new(thread.Author.DisplayName, thread.Content);
            foreach (var reply in thread.Replies)
            {
                var target = string.IsNullOrWhiteSpace(reply.ReplyToAuthorName)
                    ? thread.Author.DisplayName : reply.ReplyToAuthorName;
                yield return new($"{reply.Author.DisplayName}  回复  {target}", reply.Content);
            }
        }
    }
}
