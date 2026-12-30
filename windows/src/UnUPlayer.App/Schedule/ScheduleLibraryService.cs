using UnUPlayer.App.Data;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Schedule;

/// <summary>从本地 library.db 读取时间表匹配索引；读取失败降级为空索引且不影响时间表网络流程。</summary>
public static class ScheduleLibraryService
{
    public static ScheduleLibraryIndex LoadIndexSafe()
    {
        TryLoadIndex(out var index);
        return index;
    }

    public static bool TryLoadIndex(out ScheduleLibraryIndex index)
    {
        try
        {
            var shows = SourcesStore.ListLibraryShows();
            var links = SourcesStore.ListLibrarySeasonBangumiLinks();
            var disabledShows = SourcesStore.ListLibraryDisabledBangumiSeasonShowIds();
            index = ScheduleLibraryIndex.Build(shows, links, disabledShows);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取时间表本地库匹配失败: {ex.GetType().Name}");
            index = ScheduleLibraryIndex.Empty;
            return false;
        }
    }
}
