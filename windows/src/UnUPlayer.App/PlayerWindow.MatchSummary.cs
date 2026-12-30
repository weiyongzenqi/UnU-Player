using Microsoft.UI.Xaml;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class PlayerWindow
{
    private DanmakuMatchResult? _matchedEpisode;
    private string _episodeSummary = string.Empty;

    private void ShowMatchSummary(string message, bool retry = false)
    {
        _matchedEpisode = null;
        RefreshComments.Visibility = Visibility.Collapsed;
        MatchSummary.Text = _episodeSummary = message;
        MatchRetry.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowMatchedEpisode(DanmakuLoadResult result, string? anime, string? episode, bool manual)
    {
        var match = result.Match;
        var method = manual ? "手动选择" : match?.MatchMethod switch
        {
            DanmakuMatchMethod.Hash => "文件哈希",
            DanmakuMatchMethod.TmdbDatabase => "TMDB 数据库",
            DanmakuMatchMethod.TmdbPath => "TMDB 路径",
            _ => "自动匹配",
        };
        var title = string.Join(" · ", new[] { anime ?? match?.AnimeTitle, episode ?? match?.EpisodeTitle }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => SanitizeManualMatchText(s!, 80)));
        var origin = result.FromCache ? "本地缓存" : "在线获取";
        var status = $"{method} · {origin} · {result.Entries.Count} 条";
        ShowMatchSummary(title.Length > 0 ? $"{status}\n{title}" : status);
        if (match is null) return;
        _matchedEpisode = match with
        {
            AnimeTitle = anime ?? match.AnimeTitle,
            EpisodeTitle = episode ?? match.EpisodeTitle,
            MatchMethod = manual ? DanmakuMatchMethod.Manual : match.MatchMethod,
        };
        RefreshComments.Visibility = Visibility.Visible;
        RefreshComments.IsEnabled = true;
    }

    private void RefreshComments_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || _ended || _session is null || _matchedEpisode is not { } episode || _danmakuLoadCts is not null) return;
        var cts = new CancellationTokenSource();
        _danmakuLoadCts = cts;
        RefreshComments.IsEnabled = false;
        var task = RefreshCommentsAsync(episode, _session.LoadGeneration, cts);
        _danmakuLoadTask = task;
        TrackDanmakuLoadTask(task);
    }

    // 仅更新已确认的剧集，不改写匹配方式、手动选择。成功后再交换当前画面。
    private async Task RefreshCommentsAsync(DanmakuMatchResult episode, long generation, CancellationTokenSource cts)
    {
        bool Current() => !_closed && !_ended && ReferenceEquals(cts, _danmakuLoadCts)
            && generation == _session?.LoadGeneration && !cts.IsCancellationRequested;
        var previous = _episodeSummary;
        MatchSummary.Text = "正在更新弹幕…";
        try
        {
            var settings = SnapshotDanmakuSettings();
            var result = await Task.Run(() => new DanmakuPlaybackLoader(AppPaths.DanmakuCacheDir)
                .LoadManualAsync(settings, episode.EpisodeId, cts.Token, refresh: true), cts.Token);
            if (!Current()) return;
            if (result.Failure is not null || result.Entries.Count == 0)
            {
                MatchSummary.Text = "未获取到新弹幕，保留原内容\n" + previous;
                return;
            }
            _currentDanmakuEntries = result.Entries;
            _session!.SetDanmaku(result.Entries, SnapshotDanmakuSettings().ToRenderConfig());
            ShowMatchedEpisode(result with { Match = episode }, null, null, episode.MatchMethod == DanmakuMatchMethod.Manual);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (Current()) MatchSummary.Text = "更新失败，保留原内容\n" + previous;
            AppLog.Warn($"更新弹幕失败: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_danmakuLoadCts, cts))
            {
                _danmakuLoadCts = null;
                if (!_closed) RefreshComments.IsEnabled = true;
            }
            cts.Dispose();
        }
    }

    private void MatchRetry_Click(object sender, RoutedEventArgs e)
    {
        if (!SnapshotDanmakuSettings().Enabled)
        {
            ShowMatchSummary("请先开启弹幕显示", retry: true);
            return;
        }
        TryAutoLoadDanmakuForCurrentSource();
    }
}
