using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Player;
using UnUPlayer.App.Schedule;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _recentOpenCts;
    private int _recentOpenGeneration;
    private int _recentPageIndex;
    private string _recentQuery = string.Empty;
    private bool _recentDetailMode;
    private DispatcherQueueTimer? _recentSearchTimer;

    private void RecentPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 矮窗时整页滚动，避免工具栏和分页挤掉记录；始终只启用一个纵向滚动区。
        var shortWindow = e.NewSize.Height < 360;
        RecentPageScroll.VerticalScrollBarVisibility = shortWindow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        RecentHistoryScroll.VerticalScrollBarVisibility = shortWindow ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
    }

    private void ResetRecentScroll()
    {
        var scroll = RecentPageScroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto
            ? RecentPageScroll : RecentHistoryScroll;
        scroll.ChangeView(null, 0, null, true);
    }

    private async Task ExerciseRecentSearchAsync()
    {
        var seededPaths = new List<string>();
        if (PlaybackHistoryStore.Snapshot().Count == 0)
        {
            var directory = Directory.CreateDirectory(Path.Combine(AppPaths.DataRoot, "最近播放样本")).FullName;
            var key = ShowOverrideIdentity.Tmdb(900001);
            var first = Path.Combine(directory, "第01话.mkv");
            var second = Path.Combine(directory, "第02话.mkv");
            var other = Path.Combine(directory, "独立影片.mkv");
            seededPaths.AddRange([first, second, other]);
            PlaybackHistoryStore.Record(first, 30, 100, key);
            await Task.Delay(2);
            PlaybackHistoryStore.Record(second, 60, 100, key);
            await Task.Delay(2);
            PlaybackHistoryStore.Record(other, 45, 100);
            RefreshRecentList();
        }
        var hasRecords = PlaybackHistoryStore.Snapshot().Count > 0;
        if (_recentDetailMode || RecentClearButton.Visibility == Visibility.Visible ||
            RecentHistoryModeLabel.Text != "播放记录")
            throw new InvalidOperationException("最近播放默认未处于番剧合并模式。");
        if (seededPaths.Count > 0) CheckRecentRowShapes(grouped: true);
        var probe = Guid.NewGuid().ToString("N");
        RecentHistoryModeButton_Click(RecentHistoryModeButton, new RoutedEventArgs());
        await WaitAsync(() => _recentDetailMode);
        if (RecentClearButton.Visibility != Visibility.Visible || RecentHistoryModeLabel.Text != "返回最近播放")
            throw new InvalidOperationException("切换具体播放记录失败。");
        if (seededPaths.Count > 0) CheckRecentRowShapes(grouped: false);
        RecentSearchBox.Text = "测试";
        RecentSearchBox.Text = $"  {probe}  ";
        await WaitAsync(() => _recentQuery == probe);
        if (_recentSearchTimer?.IsRunning != true || RecentClearButton.IsEnabled || _recentPageIndex != 0)
            throw new InvalidOperationException("搜索输入未触发防抖、页码复位或清空保护。");
        await WaitAsync(() => _recentSearchTimer?.IsRunning == false);
        if (RecentClearButton.IsEnabled || RecentHistoryPanel.Children.Count != 0 ||
            RecentEmptyText.Visibility != Visibility.Visible || !RecentEmptyText.Text.Contains("没有匹配"))
            throw new InvalidOperationException("搜索空态或清空保护异常。");
        RecentSearchBox.Text = string.Empty;
        await WaitAsync(() => _recentQuery.Length == 0 && _recentSearchTimer?.IsRunning == false);
        if (RecentClearButton.IsEnabled != PlaybackHistoryStore.HasHistory || (RecentHistoryPanel.Children.Count > 0) != hasRecords)
            throw new InvalidOperationException("清空关键词后未恢复最近播放。");
        RecentHistoryModeButton_Click(RecentHistoryModeButton, new RoutedEventArgs());
        await WaitAsync(() => !_recentDetailMode);
        if (RecentClearButton.Visibility != Visibility.Collapsed || RecentHistoryModeLabel.Text != "播放记录")
            throw new InvalidOperationException("返回最近播放番剧合并视图失败。");
        if (seededPaths.Count > 0) CheckRecentRowShapes(grouped: true);
        if (seededPaths.Count > 0)
        {
            RecentSearchBox.Text = probe;
            await WaitAsync(() => _recentQuery == probe && _recentSearchTimer?.IsRunning == false);
            await WaitAsync(() => RecentEmptyText.Visibility == Visibility.Visible &&
                RecentEmptyText.Text.Contains("没有匹配"));
            if (RecentHistoryPanel.Children.Count != 0 || RecentHistoryModeLabel.Text != "播放记录" ||
                RecentClearButton.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("番剧合并模式搜索状态异常。");
            RecentSearchBox.Text = string.Empty;
            await WaitAsync(() => _recentQuery.Length == 0 && _recentSearchTimer?.IsRunning == false &&
                RecentHistoryPanel.Children.Count == 2 && RecentEmptyText.Visibility == Visibility.Collapsed);
            foreach (var path in seededPaths) PlaybackHistoryStore.Remove(path);
            await PlaybackHistoryStore.SaveNowAsync();
            RefreshRecentList();
            try { Directory.Delete(Path.GetDirectoryName(seededPaths[0])!, recursive: false); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static async Task WaitAsync(Func<bool> ready)
        {
            for (var i = 0; i < 100 && !ready(); i++) await Task.Delay(20);
            if (!ready()) throw new InvalidOperationException("等待最近播放搜索响应超时。");
        }
    }

    private void CheckRecentRowShapes(bool grouped)
    {
        var expected = grouped ? 2 : 3;
        if (RecentHistoryPanel.Children.Count != expected)
            throw new InvalidOperationException($"最近播放{(grouped ? "番剧合并" : "具体记录")}行数异常：{RecentHistoryPanel.Children.Count}。");
        foreach (var child in RecentHistoryPanel.Children)
        {
            if (child is not Grid row) throw new InvalidOperationException("最近播放行容器类型异常。");
            var open = row.Children.OfType<Button>().FirstOrDefault();
            if (grouped)
            {
                if (open is null || row.Children.Count != 1 || open.Content is not Grid { Children.Count: 2 } panel ||
                    panel.Children[0] is not Border cover || !(cover.Child is FontIcon || cover.Child is null && cover.Background is ImageBrush) ||
                    panel.Children[1] is not StackPanel { Children.Count: 1 } titleStack ||
                    titleStack.Children[0] is not TextBlock || ToolTipService.GetToolTip(open) is null)
                    throw new InvalidOperationException("最近播放合并行未只显示封面图标与番剧标题。");
            }
            else if (open?.Content is not StackPanel stack ||
                     stack.Children.OfType<ProgressBar>().Count() != 1 ||
                     row.Children.OfType<Button>().Count() != 2)
            {
                throw new InvalidOperationException("最近播放具体记录行缺少进度或移除入口。");
            }
        }
    }

    private void RecentSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_disposed || sender is not TextBox box) return;
        var query = box.Text.Trim();
        if (string.Equals(query, _recentQuery, StringComparison.OrdinalIgnoreCase)) return;

        _recentQuery = query;
        _recentPageIndex = 0;
        if (_currentPage != "recent") return;
        CancelPendingRecentWebDavOpen();
        ReleaseRecentArtwork();
        RecentClearButton.IsEnabled = false;
        RecentPager.Visibility = Visibility.Collapsed;
        ResetRecentScroll();
        if (_recentSearchTimer is null)
        {
            _recentSearchTimer = DispatcherQueue.CreateTimer();
            _recentSearchTimer.Interval = TimeSpan.FromMilliseconds(160);
            _recentSearchTimer.IsRepeating = false;
            _recentSearchTimer.Tick += (_, _) => RefreshRecentList();
        }
        _recentSearchTimer.Stop();
        _recentSearchTimer.Start();
    }

    // ---------------- 最近播放 ----------------

    private void RefreshRecentList()
    {
        _recentSearchTimer?.Stop();
        if (_disposed || _hiddenToTray || _currentPage != "recent") return;
        ReleaseRecentArtwork();
        if (_recentOpenCts is null)
        {
            RecentStatusText.Text = string.Empty;
        }
        var history = PlaybackHistoryStore.Snapshot();
        if (!_recentDetailMode && _recentQuery.Length > 0 && history.Count > 0)
        {
            _ = SearchRecentLibraryAsync(history);
            return;
        }
        RenderRecentList(history);
    }

    private void RenderRecentList(IReadOnlyList<PlaybackHistoryEntry> history,
        Dictionary<PlaybackHistoryEntry, RecentLibraryMatch>? matches = null)
    {
        var byShow = !_recentDetailMode;
        var searching = _recentQuery.Length > 0;
        ApplyRecentModeChrome(byShow, searching);
        var entries = RecentHistoryPage.Rows(history, byShow, _recentQuery,
            entry => matches?.GetValueOrDefault(entry)?.Show.Title);
        var page = RecentHistoryPage.For(entries.Count, _recentPageIndex);
        _recentPageIndex = page.Index;
        RecentHistoryHeading.Text = entries.Count == 0 ? (byShow ? "最近播放" : "播放记录") :
            byShow ? $"最近播放 · {entries.Count} 项" : $"播放记录 · {entries.Count} 条";
        RecentEmptyText.Text = searching
            ? (byShow ? "没有匹配的最近播放番剧，请更换关键词或清空搜索框。" : "没有匹配的播放记录，请更换关键词或清空搜索框。")
            : entries.Count == 0 && PlaybackHistoryStore.HasHistory
            ? (byShow ? "最近列表已空。可切换“播放记录”查看明细，并在其中清空全部。"
                : "最近列表已空。番剧库仍有观看进度，可用“清空全部”一并删除。")
            : byShow
                ? "还没有最近播放。播放本地、WebDAV、SMB 或 Jellyfin/Emby 视频后，会在这里按番剧显示。"
                : "还没有播放记录。播放本地、WebDAV、SMB 或 Jellyfin/Emby 视频后，可在这里继续观看。";
        RecentPager.Visibility = page.PageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        RecentPreviousButton.IsEnabled = page.Index > 0;
        RecentNextButton.IsEnabled = page.Index + 1 < page.PageCount;
        RecentPageText.Text = page.PageCount > 0 ? $"{page.Index + 1} / {page.PageCount}" : string.Empty;
        RecentEmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var libraryRows = new List<RecentLibraryRow>();
        foreach (var recentRow in entries.Skip(page.Offset).Take(page.Count))
        {
            var entry = recentRow.Latest;
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var openButton = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = byShow ? new Thickness(10) : new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(_themeStrokeColor),
                Background = new SolidColorBrush(_themeCardColor),
            };
            openButton.Click += (_, _) => OpenRecentEntry(entry);
            if (byShow)
            {
                // 默认按番剧合并：只显示封面图标与番剧标题，不展开集数。
                var panel = new Grid { ColumnSpacing = 12 };
                panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var cover = new Border
                {
                    Width = 44, Height = 60, CornerRadius = new CornerRadius(8),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = new SolidColorBrush(_themeSurface2Color),
                    Child = new FontIcon
                    {
                        Glyph = "\uE8B2", FontSize = 18, Opacity = 0.55,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                var headline = new TextBlock
                {
                    Text = entry.Title,
                    FontSize = 15,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { headline } };
                Grid.SetColumn(textStack, 1);
                panel.Children.Add(cover);
                panel.Children.Add(textStack);
                openButton.Content = panel;
                ToolTipService.SetToolTip(openButton, $"继续播放：{entry.Title}");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(openButton, $"继续播放 {entry.Title}");
                row.Children.Add(openButton);
                if (RecentShowIdentity.GroupKey(entry, entry.ShowOverrideKey) is not null)
                    libraryRows.Add(new(entry, openButton, cover, headline));
            }
            else
            {
                var textStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                var headline = new TextBlock
                {
                    Text = entry.Title,
                    FontSize = 14,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                textStack.Children.Add(headline);
                var progress = FormatHistoryTime(entry.Position);
                if (RecentHistoryPage.ProgressPercent(entry.Position, entry.Duration) is { } percent)
                {
                    progress += $" / {FormatHistoryTime(entry.Duration)}";
                    textStack.Children.Add(new ProgressBar
                    {
                        Value = percent,
                        Maximum = 100,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                    });
                }
                var lastPlayed = RecentHistoryPage.LastPlayed(entry.UpdatedAtMs);
                if (lastPlayed.Length > 0) progress += $"    ·    {lastPlayed}";
                textStack.Children.Add(new TextBlock
                {
                    Text = progress, FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
                });
                openButton.Content = textStack;
                row.Children.Add(openButton);

                var removeButton = new Button
                {
                    Content = "移除",
                    Padding = new Thickness(10, 5, 10, 5),
                    VerticalAlignment = VerticalAlignment.Center,
                    BorderThickness = new Thickness(0),
                    Background = new SolidColorBrush(Colors.Transparent),
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(removeButton, $"移除播放记录 {entry.Title}");
                removeButton.Click += async (_, _) => await ConfirmRemoveHistoryAsync(entry, headline.Text);
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(removeButton, 1);
                row.Children.Add(removeButton);
            }
            RecentHistoryPanel.Children.Add(row);
        }
        if (libraryRows.Count > 0) _ = FillRecentLibraryRowsAsync(libraryRows, matches);
    }

    private void ApplyRecentModeChrome(bool byShow, bool searching)
    {
        RecentHistoryModeLabel.Text = byShow ? "播放记录" : "返回最近播放";
        RecentHistoryModeIcon.Glyph = byShow ? "\uE81C" : "\uE72B";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RecentHistoryModeButton,
            byShow ? "查看具体播放记录" : "返回最近播放番剧列表");
        ToolTipService.SetToolTip(RecentHistoryModeButton,
            byShow ? "查看每条具体播放记录" : "返回按番剧合并的最近播放");
        RecentClearButton.Visibility = byShow ? Visibility.Collapsed : Visibility.Visible;
        RecentClearButton.IsEnabled = !searching && PlaybackHistoryStore.HasHistory;
        RecentSearchBox.PlaceholderText = byShow ? "搜索最近播放的番剧" : "搜索播放记录中的标题";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RecentSearchBox,
            byShow ? "按番剧名称搜索最近播放" : "按标题搜索播放记录");
    }

    private void OpenRecentEntry(PlaybackHistoryEntry entry)
    {
        if (_disposed || _recentSearchTimer?.IsRunning == true) return;
        if (entry.IsWebDav)
        {
            _ = OpenRecentWebDavAsync(entry);
        }
        else if (entry.IsSmb)
        {
            _ = OpenRecentSmbAsync(entry);
        }
        else if (entry.IsMediaServer)
        {
            _ = OpenRecentMediaServerAsync(entry);
        }
        else if (!string.IsNullOrWhiteSpace(entry.ShowOverrideKey))
        {
            App.Instance.OpenPlayable(new PlayableMedia(
                Url: entry.Path,
                Title: string.IsNullOrWhiteSpace(entry.Title) ? entry.Path : entry.Title,
                SourceKind: MediaSourceKind.Local,
                MediaKey: MediaKeys.Local(entry.Path),
                TmdbId: entry.EpisodeKey?.TmdbId,
                SeasonNumber: entry.EpisodeKey?.Season,
                EpisodeNumber: entry.EpisodeKey?.Episode,
                ShowOverrideKey: entry.ShowOverrideKey));
        }
        else
        {
            App.Instance.OpenPlayer(entry.Path);
        }
    }

    private void RecentHistoryModeButton_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingRecentWebDavOpen();
        _recentDetailMode = !_recentDetailMode;
        _recentPageIndex = 0;
        RefreshRecentList();
        ResetRecentScroll();
    }

    private void RecentPageButton_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingRecentWebDavOpen();
        _recentPageIndex += ReferenceEquals(sender, RecentNextButton) ? 1 : -1;
        RefreshRecentList();
        ResetRecentScroll();
    }

    private static string FormatHistoryTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) seconds = 0;
        var total = (int)Math.Min(seconds, int.MaxValue);
        return total >= 3600
            ? $"{total / 3600:00}:{total % 3600 / 60:00}:{total % 60:00}"
            : $"{total / 60:00}:{total % 60:00}";
    }

    private async void ClearHistoryButton_Click(object sender, RoutedEventArgs e) =>
        await ConfirmRemoveHistoryAsync(null);

    private async Task ConfirmRemoveHistoryAsync(PlaybackHistoryEntry? entry, string? displayTitle = null)
    {
        if (_disposed || _currentPage != "recent" || _recentSearchTimer?.IsRunning == true ||
            (entry is null && _recentQuery.Length > 0)) return;
        var recordName = string.IsNullOrWhiteSpace(displayTitle) || displayTitle == entry?.Title
            ? entry?.Title : $"{displayTitle}（{entry?.Title}）";
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = entry is null ? "清空全部播放记录？" : "移除这条播放记录？",
            Content = entry is null
                ? "将清空本机所有页面的播放记录和续播进度。视频文件和服务器上的记录不受影响。"
                : $"将移除《{recordName}》在本机的播放记录和续播进度。视频文件和服务器上的记录不受影响。",
            PrimaryButtonText = entry is null ? "清空全部" : "移除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"打开播放记录确认框失败：{ex.GetType().Name}");
            return;
        }
        if (_disposed || _currentPage != "recent" || App.Instance.IsExiting ||
            (entry is null && _recentQuery.Length > 0)) return;
        CancelPendingRecentWebDavOpen();
        if (entry is null) PlaybackHistoryStore.Clear();
        else PlaybackHistoryStore.Remove(entry.Path);
        RefreshRecentList();
    }

    public void CancelPendingRecentWebDavOpen()
    {
        CancelPendingLibraryPlayback();
        _recentOpenGeneration++;
        var cts = _recentOpenCts;
        _recentOpenCts = null;
        cts?.Cancel();
        if (cts is not null)
        {
            RecentStatusText.Text = string.Empty;
        }
    }

    private bool IsRecentWebDavOpenCurrent(int generation, CancellationTokenSource cts) =>
        generation == _recentOpenGeneration &&
        ReferenceEquals(_recentOpenCts, cts) &&
        !cts.IsCancellationRequested &&
        _currentPage == "recent" &&
        !App.Instance.IsExiting;

    private async Task OpenRecentWebDavAsync(PlaybackHistoryEntry entry)
    {
        CancelPendingRecentWebDavOpen();
        var generation = _recentOpenGeneration;
        if (!entry.IsWebDav ||
            !MediaKeys.TryParseWebDav(entry.Path, out var connectionId, out var entryPath) ||
            !string.Equals(entry.ConnectionId, connectionId, StringComparison.Ordinal) ||
            !string.Equals(entry.EntryPath, entryPath, StringComparison.Ordinal))
        {
            RecentStatusText.Text = "播放记录已失效，请移除后重新打开";
            return;
        }
        var cts = new CancellationTokenSource();
        _recentOpenCts = cts;
        RecentStatusText.Text = $"正在打开：{entry.Title}…";
        try
        {
            var credentials = await Task.Run(
                () => SourcesStore.GetWebDavSourceCredentials(connectionId),
                cts.Token);
            if (!IsRecentWebDavOpenCurrent(generation, cts)) return;
            if (credentials is null)
            {
                RecentStatusText.Text = "来源已不存在，请移除该播放记录";
                return;
            }
            if (credentials.CredentialUnavailable)
            {
                RecentStatusText.Text = "凭据失效，请先在影视源页编辑并重新输入密码";
                return;
            }
            var record = credentials.Record;
            using var source = new WebDavSource(
                record.Id,
                record.DisplayName,
                record.Address,
                record.Username,
                credentials.Password,
                WebDavHttpTransport.Shared);
            var mediaEntry = new MediaEntry(
                string.IsNullOrWhiteSpace(entry.Title) ? entryPath : entry.Title,
                entryPath,
                IsDirectory: false);
            var playable = await source.ResolvePreparedPlayMediaAsync(mediaEntry, cts.Token);
            if (!IsRecentWebDavOpenCurrent(generation, cts)) return;
            RecentStatusText.Text = string.Empty;
            App.Instance.OpenPlayable(playable with { ShowOverrideKey = entry.ShowOverrideKey });
        }
        catch (OperationCanceledException)
        {
            // 切换页面、发起新的打开/清理请求或退出时忽略。
        }
        catch (Exception ex)
        {
            AppLog.Error("打开最近 WebDAV 播放记录失败", ex);
            if (IsRecentWebDavOpenCurrent(generation, cts))
            {
                RecentStatusText.Text = "无法打开：来源不可用或凭据已变更";
            }
        }
        finally
        {
            if (ReferenceEquals(_recentOpenCts, cts))
            {
                _recentOpenCts = null;
            }
            cts.Dispose();
        }
    }

    private async Task OpenRecentSmbAsync(PlaybackHistoryEntry entry)
    {
        CancelPendingRecentWebDavOpen();
        var generation = _recentOpenGeneration;
        if (!entry.IsSmb ||
            !MediaKeys.TryParseSmb(entry.Path, out var connectionId, out var entryPath) ||
            !string.Equals(entry.ConnectionId, connectionId, StringComparison.Ordinal) ||
            !string.Equals(entry.EntryPath, entryPath, StringComparison.Ordinal))
        {
            RecentStatusText.Text = "播放记录已失效，请移除后重新打开";
            return;
        }
        var cts = new CancellationTokenSource();
        _recentOpenCts = cts;
        RecentStatusText.Text = $"正在打开：{entry.Title}…";
        try
        {
            var credentials = await Task.Run(
                () => SourcesStore.GetSmbSourceCredentials(connectionId),
                cts.Token);
            if (!IsRecentWebDavOpenCurrent(generation, cts)) return;
            if (credentials is null)
            {
                RecentStatusText.Text = "来源已不存在，请移除该播放记录";
                return;
            }
            if (credentials.CredentialUnavailable)
            {
                RecentStatusText.Text = "凭据失效，请先在影视源页编辑并重新输入密码";
                return;
            }
            var record = credentials.Record;
            using var source = new SmbMediaSource(
                record.Id,
                record.DisplayName,
                record.Address,
                record.Username,
                credentials.Password);
            var mediaEntry = new MediaEntry(
                string.IsNullOrWhiteSpace(entry.Title) ? entryPath : entry.Title,
                entryPath,
                IsDirectory: false);
            var playable = await source.ResolvePlayMediaAsync(mediaEntry, cts.Token);
            if (!IsRecentWebDavOpenCurrent(generation, cts)) return;
            RecentStatusText.Text = string.Empty;
            App.Instance.OpenPlayable(playable with { ShowOverrideKey = entry.ShowOverrideKey });
        }
        catch (OperationCanceledException)
        {
            // 切换页面、发起新的打开/清理请求或退出时忽略。
        }
        catch (Exception ex)
        {
            AppLog.Error("打开最近 SMB 播放记录失败", ex);
            if (IsRecentWebDavOpenCurrent(generation, cts))
            {
                RecentStatusText.Text = ex is SmbException ? ex.Message : "无法打开：来源不可用或凭据已变更";
            }
        }
        finally
        {
            if (ReferenceEquals(_recentOpenCts, cts))
            {
                _recentOpenCts = null;
            }
            cts.Dispose();
        }
    }

    private async Task OpenRecentMediaServerAsync(PlaybackHistoryEntry entry)
    {
        CancelPendingRecentWebDavOpen();
        var generation = _recentOpenGeneration;
        if (!PlaybackHistoryStore.TryParseRecentMediaServerEntry(entry, out var historyKey))
        {
            RecentStatusText.Text = "播放记录已失效，请移除后重新打开";
            return;
        }
        var cts = new CancellationTokenSource();
        _recentOpenCts = cts;
        RecentStatusText.Text = $"正在打开：{entry.Title}…";
        try
        {
            var service = GetMediaServerService();
            var summaries = await service.ListConnectionsAsync(cts.Token);
            if (!IsRecentWebDavOpenCurrent(generation, cts)) return;
            var identities = summaries
                .Select(item => new MediaServerConnectionIdentity(
                    item.Id,
                    item.Vendor,
                    item.ServerId,
                    item.UserId,
                    item.CredentialUnavailable))
                .ToList();
            var connectionId = MediaServerHistoryKeys.ResolveConnectionId(historyKey, identities);
            if (string.IsNullOrEmpty(connectionId))
            {
                RecentStatusText.Text = "来源已不存在，请移除该播放记录";
                return;
            }
            var summary = summaries.FirstOrDefault(item => string.Equals(item.Id, connectionId, StringComparison.Ordinal));
            if (summary is null)
            {
                RecentStatusText.Text = "来源已不存在，请移除该播放记录";
                return;
            }
            if (summary.CredentialUnavailable)
            {
                RecentStatusText.Text = "凭据已失效，请先在影视源页移除并重新添加";
                return;
            }
            using var catalog = new StoredMediaServerCatalogSource(
                summary,
                service,
                MediaServerApiFactory.Create(summary.Vendor, MediaServerHttpTransport.Shared),
                MediaServerHttpTransport.Shared,
                shouldBuildDanmakuHint: static () => false);
            var plan = await catalog.PreparePlaybackAsync(
                new MediaServerPlaybackRequest(historyKey.ItemId),
                cts.Token);
            if (!IsRecentWebDavOpenCurrent(generation, cts)) return;
            var playable = MediaServerPlayableFactory.CreatePlaybackMedia(
                plan,
                string.IsNullOrWhiteSpace(entry.Title) ? historyKey.ItemId : entry.Title,
                summary.Vendor.SourceKind(),
                entry.Path);
            var queue = new MediaServerEpisodeQueue(summary, service);
            playable = await queue.PrepareAsync(plan, playable, cts.Token);
            if (!IsRecentWebDavOpenCurrent(generation, cts)) return;
            RecentStatusText.Text = string.Empty;
            App.Instance.OpenPlayable(playable with { Queue = queue.Create(playable) });
        }
        catch (OperationCanceledException)
        {
            // 切换页面、发起新的打开/清理请求或退出时忽略。
        }
        catch (Exception ex)
        {
            AppLog.Error("打开最近媒体服务器播放记录失败", ex);
            if (IsRecentWebDavOpenCurrent(generation, cts))
            {
                RecentStatusText.Text = "无法打开：来源不可用或凭据已变更";
            }
        }
        finally
        {
            if (ReferenceEquals(_recentOpenCts, cts))
            {
                _recentOpenCts = null;
            }
            cts.Dispose();
        }
    }
}
