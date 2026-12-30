using Microsoft.UI.Xaml;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class PlayerWindow
{
    private PlaybackEpisodeInfo? _episodeInfo;
    private CancellationTokenSource? _episodeRequest;
    private bool _episodeAccessEnabled;

    private void CloseEpisodeInfo()
    {
        if (EpisodeInfoPanel.Visibility != Visibility.Visible) return;
        EpisodeInfoPanel.Visibility = Visibility.Collapsed;
        _episodeRequest?.Cancel();
        _episodeRequest = null;
        _episodeInfo = null;
        EpisodeComments.ItemsSource = null;
        EpisodeHeading.Text = EpisodePlot.Text = EpisodeCommentStatus.Text = string.Empty;
    }

    private async void EpisodeInfo_Click(object sender, RoutedEventArgs args) => await ToggleEpisodeInfoAsync();

    private async Task ToggleEpisodeInfoAsync()
    {
        var opening = EpisodeInfoPanel.Visibility != Visibility.Visible;
        ClosePanels();
        if (!opening || _closed) return;
        EpisodeInfoPanel.Visibility = Visibility.Visible;
        LoadEpisodeComments.Visibility = Visibility.Collapsed;
        EpisodeHeading.Text = _currentTitle;
        EpisodeCommentStatus.Text = "正在读取媒体库…";
        var playable = _currentPlayable;
        if (playable is { SourceKind: MediaSourceKind.Jellyfin or MediaSourceKind.Emby })
        {
            var current = _playbackQueue?.Current;
            var overview = current?.MediaKey == playable.MediaKey ? current?.ServerOverview : null;
            var text = MediaServerDetailPresenter.NormalizeMultiline(playable.ServerOverview ?? overview);
            EpisodePlot.Text = text.Length == 0 ? "媒体服务器未提供本集简介" : text;
            EpisodeCommentStatus.Text = "媒体服务器条目暂不支持 Bangumi 单集评论。";
            return;
        }
        var localFile = _currentFile;
        using var request = new CancellationTokenSource();
        _episodeRequest = request;
        try
        {
            var info = await Task.Run(() => SourcesStore.FindPlaybackEpisode(
                PlaybackEpisodeInfo.MediaKey(playable, localFile), request.Token), request.Token);
            if (request.IsCancellationRequested || _closed) return;
            if (info is null)
            {
                EpisodeCommentStatus.Text = "未找到唯一对应的剧集。请确认此视频已入库，且没有被多个库重复收录。";
                return;
            }
            _episodeInfo = info;
            ShowEpisodeSummary(info);
            UpdateCommentAvailability(info);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested || _closed) return;
            AppLog.Warn($"读取本集简介失败（{ex.GetType().Name}）");
            EpisodeCommentStatus.Text = "暂时无法读取媒体库，请重新打开面板。";
        }
        finally
        {
            if (ReferenceEquals(_episodeRequest, request)) _episodeRequest = null;
        }
    }

    private void ShowEpisodeSummary(PlaybackEpisodeInfo info, BangumiScrapeEpisode? remote = null)
    {
        string?[] labels = [$"S{info.Season:00}E{info.Episode:00}", info.Title ?? remote?.Title, info.Aired ?? remote?.AirDate];
        EpisodeHeading.Text = string.Join(" · ", labels.Where(label => !string.IsNullOrWhiteSpace(label)));
        var plot = !string.IsNullOrWhiteSpace(info.Plot) ? info.Plot : remote?.Plot;
        EpisodePlot.Text = string.IsNullOrWhiteSpace(plot) ? "暂无本集简介" : plot;
    }

    private void RefreshEpisodeAccess()
    {
        if (_closed || _episodeInfo is not { } info ||
            _episodeAccessEnabled == SettingsStore.Current.Library.RecognizeAnime) return;
        _episodeRequest?.Cancel();
        _episodeRequest = null;
        EpisodeComments.ItemsSource = null;
        ShowEpisodeSummary(info);
        UpdateCommentAvailability(info);
    }

    private void UpdateCommentAvailability(PlaybackEpisodeInfo info)
    {
        _episodeAccessEnabled = SettingsStore.Current.Library.RecognizeAnime;
        LoadEpisodeComments.Visibility = VisibleWhen(_episodeAccessEnabled && info.Binding is not null);
        LoadEpisodeComments.Content = "查看 Bangumi 单集评论";
        LoadEpisodeComments.IsEnabled = true;
        EpisodeCommentStatus.Text = !_episodeAccessEnabled ? "已关闭“在线番剧识别与时间表”，仅显示本地简介。"
            : info.Binding is null ? "本集没有明确对应的 Bangumi 正片条目，暂时无法读取评论。"
            : "点击后将联网读取本集资料与评论，内容可能包含剧透。";
    }

    private async void LoadEpisodeComments_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || _episodeRequest is not null || _episodeInfo is not { Binding: { } binding } info ||
            !SettingsStore.Current.Library.RecognizeAnime) return;
        using var request = new CancellationTokenSource();
        _episodeRequest = request;
        bool Active() => !_closed && !request.IsCancellationRequested && SettingsStore.Current.Library.RecognizeAnime;
        LoadEpisodeComments.IsEnabled = false;
        EpisodeCommentStatus.Text = "正在核对 Bangumi 剧集…";
        try
        {
            using var episodes = new BangumiScrapeClient();
            var list = await episodes.GetEpisodesAsync(binding.Id, request.Token);
            if (!Active()) return;
            if (info.Resolve(list) is not { } episode)
            {
                EpisodeCommentStatus.Text = "未找到唯一对应的正片集号，请检查本季条目与集号偏移。";
                LoadEpisodeComments.Content = "重试";
                return;
            }
            ShowEpisodeSummary(info, episode);
            EpisodeCommentStatus.Text = "正在读取单集评论…";
            using var comments = new BangumiCommentClient();
            var threads = await comments.GetEpisodeCommentsAsync(episode.EpisodeId, request.Token);
            if (!Active()) return;
            EpisodeComments.ItemsSource = PlaybackCommentRow.FromThreads(threads).ToArray();
            EpisodeCommentStatus.Text = threads.Count == 0 ? "暂无单集评论" : $"Bangumi · {threads.Count} 条主评论";
            LoadEpisodeComments.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!Active()) return;
            AppLog.Warn($"读取单集评论失败（{ex.GetType().Name}）");
            EpisodeCommentStatus.Text = "暂时无法读取单集评论，请检查网络后重试。";
            LoadEpisodeComments.Content = "重试";
        }
        finally
        {
            if (ReferenceEquals(_episodeRequest, request))
            {
                _episodeRequest = null;
                LoadEpisodeComments.IsEnabled = true;
            }
        }
    }
}
