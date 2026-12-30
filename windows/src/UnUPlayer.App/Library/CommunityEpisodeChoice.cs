namespace UnUPlayer.App.Library;

/// <summary>下拉框只绑定文字，按索引取回映射。无需为长篇节目预建每一个选项控件。</summary>
internal sealed record CommunityEpisodeChoice(string Label, BangumiEpisodeMapResult Mapping)
{
    // 在线条目已给出每一集的稳定 ID。同号或分集不能按本地整数集号重新匹配。
    internal static CommunityEpisodeChoice[] ForSchedule(IReadOnlyList<BangumiScrapeEpisode> episodes)
    {
        var choices = episodes.Where(episode => episode.EpisodeId > 0)
            .OrderBy(episode => episode.Sort).ThenBy(episode => episode.EpisodeId)
            .DistinctBy(episode => episode.EpisodeId)
            .Select(episode => new CommunityEpisodeChoice(
                LabelFor(episode.EpisodeNumber ?? episode.Sort, episode.Title),
                new BangumiEpisodeMapResult(BangumiEpisodeMapStatus.Mapped, episode)))
            .ToArray();
        foreach (var group in choices.Index().GroupBy(pair => pair.Item.Label, StringComparer.Ordinal))
        {
            if (group.Count() < 2) continue;
            foreach (var (index, item) in group)
                choices[index] = item with { Label = $"{item.Label} · ID {item.Mapping.Episode!.EpisodeId}" };
        }
        return choices;
    }

    internal static CommunityEpisodeChoice[] ForLibrary(IReadOnlyList<LibraryEpisodeRecord> episodes,
        IReadOnlyList<BangumiScrapeEpisode> online, long offset) =>
        episodes.Select(episode =>
        {
            var mapping = BangumiEpisodeMapper.Map(episode.EpisodeNumber, online, offset);
            var suffix = mapping.Status switch
            {
                BangumiEpisodeMapStatus.Mapped => string.Empty,
                BangumiEpisodeMapStatus.Conflict => "（匹配到多集）",
                BangumiEpisodeMapStatus.InvalidLocalEpisode => "（集号无效）",
                _ => "（未匹配）",
            };
            return new CommunityEpisodeChoice(LabelFor(episode.EpisodeNumber, episode.Title) + suffix, mapping);
        }).ToArray();

    private static string LabelFor(double number, string? title) =>
        $"第 {number:00.##} 集" + (string.IsNullOrWhiteSpace(title) ? string.Empty : $" · {title.Trim()}");
}
