using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private sealed record RecentLibraryRow(PlaybackHistoryEntry Entry, Button Resume, Border Cover, TextBlock Title);
    private CancellationTokenSource? _recentArtwork;

    private void ReleaseRecentArtwork()
    {
        var previous = _recentArtwork;
        _recentArtwork = null;
        previous?.Cancel();
        RecentHistoryPanel.Children.Clear();
    }

    private async Task SearchRecentLibraryAsync(IReadOnlyList<PlaybackHistoryEntry> history)
    {
        using var owner = _recentArtwork = new CancellationTokenSource();
        ApplyRecentModeChrome(byShow: true, searching: true);
        RecentHistoryHeading.Text = "最近播放";
        RecentEmptyText.Visibility = RecentPager.Visibility = Visibility.Collapsed;
        Dictionary<PlaybackHistoryEntry, RecentLibraryMatch> matches;
        try
        {
            matches = await Task.Run(() => SourcesStore.MatchRecentLibrary(history, owner.Token), owner.Token);
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            // 索引不可用时仍可按原文件名搜索。
            AppLog.Warn($"查询最近番剧标题失败（{ex.GetType().Name}）");
            matches = [];
        }
        finally
        {
            if (ReferenceEquals(_recentArtwork, owner)) _recentArtwork = null;
        }
        if (!owner.IsCancellationRequested && !_hiddenToTray && !_disposed && _currentPage == "recent")
            RenderRecentList(history, matches);
    }

    private async Task FillRecentLibraryRowsAsync(List<RecentLibraryRow> rows,
        Dictionary<PlaybackHistoryEntry, RecentLibraryMatch>? preloaded)
    {
        using var owner = _recentArtwork = new CancellationTokenSource();
        var token = owner.Token;
        var detailMode = _recentDetailMode;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(owner, _recentArtwork)
            && _recentDetailMode == detailMode && _currentPage == "recent" && !_hiddenToTray && !_disposed;
        try
        {
            var entries = rows.Select(row => row.Entry).ToArray();
            var matches = preloaded ?? await Task.Run(() => SourcesStore.MatchRecentLibrary(entries, token), token);
            if (!Current()) return;

            // 合并视图只显示封面与番剧标题；具体集数放在“播放记录”明细中。
            foreach (var item in rows)
            {
                if (!matches.TryGetValue(item.Entry, out var match)) continue;
                item.Title.Text = match.Show.Title;
                ToolTipService.SetToolTip(item.Resume, $"继续播放《{match.Show.Title}》");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item.Resume, $"继续播放《{match.Show.Title}》");
            }

            // 每次只解码当前页的一张小图，不联网补图。离页、隐藏、翻页时中止并释放引用。
            foreach (var item in rows)
            {
                if (!Current()) return;
                if (!matches.TryGetValue(item.Entry, out var match) || string.IsNullOrEmpty(match.Show.PosterPath)) continue;
                try
                {
                    var path = await Task.Run(() => LibraryWallPosters.FindAsync(match.Show,
                        AppPaths.LibraryPosterCacheDir, null, token), token);
                    if (!Current()) return;
                    var bitmap = await LibraryWallPosters.DecodeAsync(path, false, token, maxDecodeWidth: 96);
                    if (!Current()) return;
                    if (bitmap is null) continue;
                    item.Cover.Background = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.UniformToFill };
                    item.Cover.Child = null;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception ex) { AppLog.Warn($"读取最近番剧封面失败（{ex.GetType().Name}）"); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { AppLog.Warn($"读取最近番剧信息失败（{ex.GetType().Name}）"); }
        finally
        {
            if (ReferenceEquals(_recentArtwork, owner)) _recentArtwork = null;
        }
    }
}
