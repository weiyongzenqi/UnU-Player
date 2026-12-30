namespace UnUPlayer.App.Library;

/// <summary>Bangumi 季度关联优先级与取值规则：禁用 > 手动 > 扫描 bangumi.ini > 自动，与 Android 解析语义一致。</summary>
public static class LibrarySeasonBangumiLinkPolicy
{
    public const string SourceManual = "manual";
    public const string SourceAuto = "auto";
    public const string SourceScanned = "scanned";
    public const string SourceDisabled = "disabled";
    public const string SourceNone = "none";

    public const string StateConfirmed = "confirmed";
    public const string StateDisabled = "disabled";

    public const int MinOffset = -10_000;
    public const int MaxOffset = 10_000;

    public static int NormalizeOffset(int offset) => Math.Clamp(offset, MinOffset, MaxOffset);

    /// <summary>解析某季最终生效的 Bangumi 条目与来源；冲突或无效数据一律回退为未关联。</summary>
    public static (long? SubjectId, string Source) Resolve(
        string? state,
        string? source,
        long? overrideSubjectId,
        long? scannedSubjectId)
    {
        if (string.Equals(state, StateDisabled, StringComparison.OrdinalIgnoreCase))
            return (null, SourceDisabled);
        if (string.Equals(state, StateConfirmed, StringComparison.OrdinalIgnoreCase) &&
            overrideSubjectId is > 0 &&
            string.Equals(source, SourceManual, StringComparison.OrdinalIgnoreCase))
            return (overrideSubjectId, SourceManual);
        if (scannedSubjectId is > 0) return (scannedSubjectId, SourceScanned);
        if (string.Equals(state, StateConfirmed, StringComparison.OrdinalIgnoreCase) &&
            overrideSubjectId is > 0)
            return (overrideSubjectId, SourceAuto);
        return (null, SourceNone);
    }

    /// <summary>详情/评论/时间表使用的有效 Bangumi subject：季覆盖优先，未覆盖时回落节目级已匹配条目。</summary>
    public static long? EffectiveSubjectId(LibraryShowRecord show, LibrarySeasonRecord? season)
    {
        ArgumentNullException.ThrowIfNull(show);
        if (season is not null)
        {
            if (string.Equals(season.BangumiLinkSource, SourceDisabled, StringComparison.Ordinal))
                return null;
            if (season.Bangumi is { Id: > 0 } linked) return linked.Id;
        }
        return show.BangumiSubjectId is > 0 ? show.BangumiSubjectId : null;
    }
}
