using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private enum LibraryBangumiLinkActionKind
    {
        Link,
        Disable,
        Restore,
        Offset,
    }

    private sealed record LibraryBangumiLinkAction(LibraryBangumiLinkActionKind Kind, long SubjectId = 0, int Offset = 0);

    private ContentDialog? _libraryBangumiLinkDialog;

    private void LibraryBangumiLinkMenu_Click(object sender, RoutedEventArgs e) =>
        _ = ShowLibraryBangumiLinkDialogAsync();

    private async Task ShowLibraryBangumiLinkDialogAsync()
    {
        if (_disposed || _libraryBangumiLinkDialog is not null || _libraryMaintenanceBusy || _libraryScrapeBusy) return;
        if (_activeLibraryShow is not { IsScanPreview: false } show) return;
        if (!SettingsStore.Current.Library.RecognizeAnime)
        {
            LibraryDetailStatusText.Text = "已在设置中关闭番剧识别与在线刮削，请先在「设置 → 番剧识别与在线刮削」开启。";
            return;
        }
        var season = ResolveCurrentLibrarySeason(show);
        if (season is null)
        {
            LibraryDetailStatusText.Text = "该番剧暂无季度，无法设置 Bangumi 关联。";
            return;
        }
        var seasonLabel = season.SeasonNumber == 0 ? "特别篇" : $"第 {season.SeasonNumber} 季";
        var summaryText = new TextBlock
        {
            Text = DescribeLibrarySeasonBangumiLink(season),
            FontSize = 12,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap,
        };
        var offsetBox = new TextBox
        {
            Text = season.BangumiLinkOffset.ToString(CultureInfo.InvariantCulture),
            Width = 120,
            PlaceholderText = "如 0、-11",
            Header = "集数漂移",
        };
        var saveOffsetButton = new Button
        {
            Content = "保存偏移",
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(8, 0, 0, 0),
        };
        var offsetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        offsetRow.Children.Add(offsetBox);
        offsetRow.Children.Add(saveOffsetButton);
        var offsetHint = new TextBlock
        {
            Text = "分段番剧用：本地集号 - 漂移 = 全系列集号（如第二季 E1 对应全系列 E12 填 -11）。" +
                "保存后会同步弹幕、评论与 TMDB 剧照判断；重新扫描会按 bangumi.ini 恢复偏移。",
            FontSize = 11.5,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
        };
        var searchBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(show.OriginalTitle) ? show.Title : show.OriginalTitle,
            PlaceholderText = "输入标题或 Bangumi ID 搜索",
            VerticalAlignment = VerticalAlignment.Center,
        };
        var searchButton = new Button
        {
            Content = "搜索",
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var searchRow = new Grid();
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchRow.Children.Add(searchBox);
        searchRow.Children.Add(searchButton);
        Grid.SetColumn(searchButton, 1);
        var statusText = new TextBlock
        {
            Text = "搜索 Bangumi 条目，选择候选后保存；也可直接输入 Bangumi ID。",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        };
        var resultList = new ListView
        {
            Height = 220,
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = false,
        };
        var linkButton = new Button { Content = "保存关联", IsEnabled = false };
        var disableButton = new Button
        {
            Content = "停止自动匹配",
            IsEnabled = !string.Equals(season.BangumiLinkSource, LibrarySeasonBangumiLinkPolicy.SourceNone,
                StringComparison.Ordinal),
        };
        var restoreButton = new Button
        {
            Content = "恢复 bangumi.ini 关联",
            IsEnabled = season.HasBangumiLinkOverride,
        };
        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actionRow.Children.Add(linkButton);
        actionRow.Children.Add(disableButton);
        actionRow.Children.Add(restoreButton);

        var panel = new StackPanel { Spacing = 10, MinWidth = 480 };
        panel.Children.Add(summaryText);
        panel.Children.Add(offsetRow);
        panel.Children.Add(offsetHint);
        panel.Children.Add(searchRow);
        panel.Children.Add(statusText);
        panel.Children.Add(resultList);
        panel.Children.Add(actionRow);

        var dialog = new ContentDialog
        {
            Title = $"Bangumi 关联 · {seasonLabel}",
            Content = panel,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = RootGrid.RequestedTheme,
        };
        var results = new List<BangumiScrapeSubject>();
        LibraryBangumiLinkAction? action = null;
        var searchCts = new CancellationTokenSource();
        var dialogClosed = false;
        var searchActive = false;
        var searchCtsDisposed = false;
        void DisposeSearchCtsIfIdle()
        {
            if (!dialogClosed || searchActive || searchCtsDisposed) return;
            searchCtsDisposed = true;
            try
            {
                searchCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        void UpdateLinkButton() =>
            linkButton.IsEnabled = !searchActive && resultList.SelectedIndex >= 0 &&
                resultList.SelectedIndex < results.Count;
        _libraryBangumiLinkDialog = dialog;
        dialog.Closing += (_, _) =>
        {
            dialogClosed = true;
            if (!searchCtsDisposed)
            {
                try
                {
                    searchCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            DisposeSearchCtsIfIdle();
        };
        resultList.SelectionChanged += (_, _) => UpdateLinkButton();
        searchButton.Click += async (_, _) =>
        {
            if (searchActive) return;
            var keyword = (searchBox.Text ?? string.Empty).Trim();
            if (keyword.Length == 0)
            {
                statusText.Text = "请输入搜索关键词或 Bangumi ID";
                return;
            }
            searchActive = true;
            searchButton.IsEnabled = false;
            resultList.IsEnabled = false;
            results.Clear();
            resultList.Items.Clear();
            UpdateLinkButton();
            statusText.Text = "正在搜索 Bangumi…";
            try
            {
                using var api = new BangumiScrapeClient();
                IReadOnlyList<BangumiScrapeSubject> found;
                if (long.TryParse(keyword, NumberStyles.None, CultureInfo.InvariantCulture, out var subjectId) &&
                    subjectId > 0)
                {
                    var subject = await api.GetSubjectAsync(subjectId, searchCts.Token);
                    found = subject is null ? [] : [subject];
                }
                else
                {
                    found = await api.SearchAsync(keyword, 10, searchCts.Token);
                }
                if (searchCts.IsCancellationRequested) return;
                foreach (var subject in found)
                {
                    results.Add(subject);
                    resultList.Items.Add(FormatBangumiCandidate(subject));
                }
                statusText.Text = found.Count == 0
                    ? "未找到相关动画条目，可尝试更换关键词或直接输入 Bangumi ID。"
                    : $"找到 {found.Count} 个候选，选择一个后点击「保存关联」。";
            }
            catch (OperationCanceledException)
            {
                // 对话框关闭时取消搜索。
            }
            catch (BangumiApiException ex)
            {
                if (!searchCts.IsCancellationRequested) statusText.Text = "搜索失败：" + ex.Message;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Bangumi 关联搜索失败: {ex.GetType().Name}");
                if (!searchCts.IsCancellationRequested) statusText.Text = "搜索失败，请稍后重试。";
            }
            finally
            {
                searchActive = false;
                if (!searchCtsDisposed && !searchCts.IsCancellationRequested)
                {
                    searchButton.IsEnabled = true;
                    resultList.IsEnabled = true;
                    UpdateLinkButton();
                }
                DisposeSearchCtsIfIdle();
            }
        };
        saveOffsetButton.Click += (_, _) =>
        {
            var text = (offsetBox.Text ?? string.Empty).Trim();
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawOffset))
            {
                statusText.Text = "漂移值无效，请输入整数（如 0、-11）";
                return;
            }
            var normalized = LibrarySeasonBangumiLinkPolicy.NormalizeOffset(rawOffset);
            if (normalized == season.BangumiLinkOffset)
            {
                statusText.Text = "漂移与当前值相同，未修改";
                return;
            }
            action = new LibraryBangumiLinkAction(LibraryBangumiLinkActionKind.Offset, Offset: normalized);
            dialog.Hide();
        };
        linkButton.Click += (_, _) =>
        {
            var index = resultList.SelectedIndex;
            if (index < 0 || index >= results.Count) return;
            action = new LibraryBangumiLinkAction(
                LibraryBangumiLinkActionKind.Link,
                SubjectId: results[index].SubjectId);
            dialog.Hide();
        };
        disableButton.Click += (_, _) =>
        {
            action = new LibraryBangumiLinkAction(LibraryBangumiLinkActionKind.Disable);
            dialog.Hide();
        };
        restoreButton.Click += (_, _) =>
        {
            action = new LibraryBangumiLinkAction(LibraryBangumiLinkActionKind.Restore);
            dialog.Hide();
        };

        try
        {
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"打开 Bangumi 关联对话框失败: {ex.GetType().Name}");
        }
        finally
        {
            dialogClosed = true;
            if (!searchCtsDisposed)
            {
                try
                {
                    searchCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            DisposeSearchCtsIfIdle();
            if (ReferenceEquals(_libraryBangumiLinkDialog, dialog)) _libraryBangumiLinkDialog = null;
        }
        if (action is null || _disposed || _currentPage != "library" || _activeLibraryShow?.Id != show.Id) return;
        var pending = action;
        var (ok, message) = await Task.Run(() => ApplyLibrarySeasonBangumiLinkChange(show.Id, season.SeasonNumber, pending));
        if (_disposed || _currentPage != "library" || _activeLibraryShow?.Id != show.Id) return;
        if (!ok)
        {
            LibraryDetailStatusText.Text = message;
            return;
        }
        AppLog.Info($"Bangumi 季关联已更新: show={show.Id} season={season.SeasonNumber} kind={pending.Kind}");
        await OpenLibraryShowAsync(show.Id, season.SeasonNumber);
        if (!_disposed && _currentPage == "library" && _activeLibraryShow?.Id == show.Id)
            LibraryDetailStatusText.Text = message;
    }

    private static string DescribeLibrarySeasonBangumiLink(LibrarySeasonRecord season)
    {
        var offset = season.BangumiLinkOffset;
        return season.BangumiLinkSource switch
        {
            LibrarySeasonBangumiLinkPolicy.SourceManual =>
                $"当前：手动关联 #{season.Bangumi?.Id} · 集数漂移 {offset}",
            LibrarySeasonBangumiLinkPolicy.SourceAuto =>
                $"当前：自动关联 #{season.Bangumi?.Id} · 集数漂移 {offset}",
            LibrarySeasonBangumiLinkPolicy.SourceScanned =>
                $"当前：bangumi.ini #{season.Bangumi?.Id} · 集数漂移 {offset}",
            LibrarySeasonBangumiLinkPolicy.SourceDisabled =>
                $"当前：已停止自动匹配 Bangumi 关联 · 集数漂移 {offset}",
            _ => $"当前：未关联 · 集数漂移 {offset}",
        };
    }

    private static (bool Ok, string Message) ApplyLibrarySeasonBangumiLinkChange(
        string showId, int seasonNumber, LibraryBangumiLinkAction action)
    {
        switch (action.Kind)
        {
            case LibraryBangumiLinkActionKind.Link:
                return SourcesStore.SetLibrarySeasonBangumiLink(showId, seasonNumber, action.SubjectId)
                    ? (true, $"已关联 Bangumi #{action.SubjectId}")
                    : (false, "番剧数据已变化，请关闭后重试。");
            case LibraryBangumiLinkActionKind.Disable:
                return SourcesStore.DisableLibrarySeasonBangumiLink(showId, seasonNumber)
                    ? (true, "已停止本季的 Bangumi 自动匹配。")
                    : (false, "番剧数据已变化，请关闭后重试。");
            case LibraryBangumiLinkActionKind.Restore:
                return SourcesStore.ClearLibrarySeasonBangumiLink(showId, seasonNumber)
                    ? (true, "已恢复 bangumi.ini 关联。")
                    : (false, "关联已变化，请重新打开详情后再试。");
            case LibraryBangumiLinkActionKind.Offset:
                return SourcesStore.UpdateLibrarySeasonBangumiOffset(showId, seasonNumber, action.Offset)
                    ? (true, $"集数漂移已更新为 {action.Offset}（本地集号 - 漂移 = 全系列集号）")
                    : (false, "番剧数据已变化，请关闭后重试。");
            default:
                return (false, "不支持的关联操作。");
        }
    }
}
