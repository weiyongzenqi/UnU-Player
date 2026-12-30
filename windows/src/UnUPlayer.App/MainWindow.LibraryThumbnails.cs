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
using UnUPlayer.App.Danmaku;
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
    private void LibraryGenerateThumbnailsButton_Click(object sender, RoutedEventArgs e)
    {
        var show = _activeLibraryShow;
        if (show is null) return;
        var season = SelectedLibrarySeason(show);
        if (season is null) return;
        if (season.Episodes.Count == 0)
        {
            LibraryDetailStatusText.Text = "本季暂无可生成集照的剧集";
            return;
        }
        if (_libraryScrapeBusy)
        {
            LibraryDetailStatusText.Text = "正在在线刮削，请稍候再生成集照。";
            return;
        }
        StartEpisodeThumbnailGeneration(show, season, automatic: false);
    }

    private LibrarySeasonRecord? SelectedLibrarySeason(LibraryShowRecord show)
    {
        if (LibrarySeasonCombo.SelectedItem is ComboBoxItem { Tag: int seasonNumber })
        {
            return show.Seasons.FirstOrDefault(season => season.SeasonNumber == seasonNumber);
        }
        return show.Seasons.FirstOrDefault();
    }

    private void StartAutoEpisodeThumbnailGeneration(LibraryShowRecord show, LibrarySeasonRecord? season)
    {
        if (season is null || season.Episodes.Count == 0) return;
        if (!SettingsStore.Current.Library.AutoGenerateEpisodeThumbnails) return;
        StartEpisodeThumbnailGeneration(show, season, automatic: true);
    }

    private void StartEpisodeThumbnailGeneration(LibraryShowRecord show, LibrarySeasonRecord season, bool automatic)
    {
        if (_disposed || _libraryScrapeBusy || show.SourceKind != "local") return;
        if (season.Episodes.Count == 0)
        {
            if (!automatic) LibraryDetailStatusText.Text = "本季暂无可生成集照的剧集";
            return;
        }
        if (_episodeThumbBusy) CancelEpisodeThumbnailGeneration();
        _episodeThumbRunTasks.RemoveAll(task => task.IsCompleted);
        var library = SettingsStore.Current.Library;
        var mode = EpisodeThumbnailPolicy.NormalizeMode(library.EpisodeThumbnailPositionMode);
        var percent = EpisodeThumbnailPolicy.NormalizePercent(library.EpisodeThumbnailPercent);
        var seconds = EpisodeThumbnailPolicy.NormalizeSeconds(library.EpisodeThumbnailSeconds);
        var detailGeneration = _libraryDetailGeneration;
        var serial = ++_episodeThumbSerial;
        var cts = new CancellationTokenSource();
        _episodeThumbCts = cts;
        _episodeThumbBusy = true;
        UpdateLibraryThumbnailButtonState();
        LibraryDetailStatusText.Text = automatic ? "正在后台生成缺失集照…" : "正在生成本季集照…";
        var runTask = RunEpisodeThumbnailGenerationAsync(
            show,
            season,
            detailGeneration,
            serial,
            mode,
            percent,
            seconds,
            cts);
        _episodeThumbRunTasks.Add(runTask);
    }

    private async Task RunEpisodeThumbnailGenerationAsync(
        LibraryShowRecord show,
        LibrarySeasonRecord season,
        int detailGeneration,
        int serial,
        string mode,
        int percent,
        int seconds,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        var seasonNumber = season.SeasonNumber;
        var episodes = season.Episodes.ToArray();
        var total = episodes.Length;
        var counters = new EpisodeThumbnailCounters();
        var dataRoot = AppPaths.DataRoot;
        bool IsCurrent() =>
            !_disposed &&
            serial == _episodeThumbSerial &&
            detailGeneration == _libraryDetailGeneration &&
            _currentPage == "library" &&
            LibraryDetailView.Visibility == Visibility.Visible &&
            _activeLibraryShow?.Id == show.Id &&
            _libraryEpisodeSeasonNumber == seasonNumber;
        try
        {
            var tasks = new List<Task>(total);
            foreach (var episode in episodes)
            {
                var episodeRecord = episode;
                var videoPath = episodeRecord.VideoPath;
                var plan = EpisodeThumbnailPolicy.Plan(
                    hasStoredThumbPath: !string.IsNullOrWhiteSpace(episodeRecord.ThumbPath) ||
                        !string.IsNullOrWhiteSpace(episodeRecord.TmdbStillPath),
                    hasVideoPath: !string.IsNullOrWhiteSpace(videoPath),
                    cacheFileExists: false);
                if (plan == EpisodeThumbnailPlan.SkipExisting)
                {
                    Interlocked.Increment(ref counters.Skipped);
                    Interlocked.Increment(ref counters.Processed);
                    continue;
                }
                if (plan == EpisodeThumbnailPlan.SkipUnavailable)
                {
                    Interlocked.Increment(ref counters.Unavailable);
                    Interlocked.Increment(ref counters.Processed);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(videoPath)) continue;
                string outputPath;
                try
                {
                    outputPath = EpisodeThumbnailPolicy.BuildCachePath(
                        dataRoot,
                        videoPath,
                        episodeRecord.FileSize,
                        mode,
                        percent,
                        seconds);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"构造集照缓存路径失败: {ex.GetType().Name}");
                    Interlocked.Increment(ref counters.Failed);
                    Interlocked.Increment(ref counters.Processed);
                    continue;
                }
                tasks.Add(Task.Run(async () =>
                {
                    await _episodeThumbSemaphore.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (token.IsCancellationRequested) return;
                        bool alreadyExists;
                        try
                        {
                            alreadyExists = File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
                        }
                        catch (Exception ex)
                        {
                            AppLog.Warn($"检查已有集照失败: {ex.GetType().Name}");
                            alreadyExists = false;
                        }
                        if (EpisodeThumbnailPolicy.Plan(false, true, alreadyExists) == EpisodeThumbnailPlan.SkipExisting)
                        {
                            Interlocked.Increment(ref counters.Skipped);
                            Interlocked.Increment(ref counters.Processed);
                            return;
                        }
                        var result = await LocalEpisodeThumbnailGenerator.GenerateAsync(
                            videoPath,
                            outputPath,
                            mode,
                            percent,
                            seconds,
                            token).ConfigureAwait(false);
                        switch (result.Outcome)
                        {
                            case EpisodeThumbnailOutcome.Generated:
                                Interlocked.Increment(ref counters.Generated);
                                if (result.Path is { } path)
                                {
                                    _uiQueue.TryEnqueue(() =>
                                    {
                                        if (!IsCurrent()) return;
                                        var item = _libraryEpisodeItems.FirstOrDefault(candidate =>
                                            string.Equals(
                                                candidate.Episode.VideoPath,
                                                videoPath,
                                                StringComparison.OrdinalIgnoreCase) &&
                                            candidate.Episode.FileSize == episodeRecord.FileSize);
                                        item?.UpdateThumbnail(path);
                                    });
                                }
                                break;
                            case EpisodeThumbnailOutcome.Failed:
                                Interlocked.Increment(ref counters.Failed);
                                break;
                        }
                        Interlocked.Increment(ref counters.Processed);
                        if (result.Outcome != EpisodeThumbnailOutcome.Canceled)
                        {
                            _uiQueue.TryEnqueue(() =>
                            {
                                if (!IsCurrent() || !_episodeThumbBusy || token.IsCancellationRequested) return;
                                var done = Volatile.Read(ref counters.Processed);
                                LibraryDetailStatusText.Text =
                                    $"正在生成本季集照：{done}/{total}（成功 {Volatile.Read(ref counters.Generated)}，失败 {Volatile.Read(ref counters.Failed)}）";
                            });
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref counters.Failed);
                        Interlocked.Increment(ref counters.Processed);
                        AppLog.Warn($"生成本地集照失败: {ex.GetType().Name}");
                    }
                    finally
                    {
                        _episodeThumbSemaphore.Release();
                    }
                }, token));
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"生成本地集照任务异常: {ex.GetType().Name}");
        }
        finally
        {
            var canceled = token.IsCancellationRequested;
            var finalGenerated = Volatile.Read(ref counters.Generated);
            var finalSkipped = Volatile.Read(ref counters.Skipped);
            var finalUnavailable = Volatile.Read(ref counters.Unavailable);
            var finalFailed = Volatile.Read(ref counters.Failed);
            _uiQueue.TryEnqueue(() =>
            {
                if (_disposed || serial != _episodeThumbSerial) return;
                _episodeThumbBusy = false;
                _episodeThumbCts = null;
                UpdateLibraryThumbnailButtonState();
                if (!IsCurrent()) return;
                if (canceled)
                {
                    if (finalGenerated > 0 || finalFailed > 0)
                    {
                        LibraryDetailStatusText.Text =
                            $"已停止生成集照：成功 {finalGenerated}，失败 {finalFailed}。";
                    }
                    return;
                }
                if (total == 0)
                {
                    LibraryDetailStatusText.Text = "本季暂无剧集";
                }
                else if (finalGenerated > 0 || finalFailed > 0)
                {
                    var unavailablePart = finalUnavailable > 0
                        ? $"无本地视频 {finalUnavailable}，"
                        : string.Empty;
                    LibraryDetailStatusText.Text =
                        $"集照生成完成：成功 {finalGenerated}，已存在 {finalSkipped}，{unavailablePart}失败 {finalFailed}。";
                }
                else if (finalSkipped > 0)
                {
                    var unavailableSuffix = finalUnavailable > 0
                        ? $"另有 {finalUnavailable} 集缺少本地视频信息。"
                        : string.Empty;
                    LibraryDetailStatusText.Text = $"本季集照已存在（{finalSkipped} 集）。{unavailableSuffix}";
                }
                else if (finalUnavailable > 0)
                {
                    LibraryDetailStatusText.Text = $"本季有 {finalUnavailable} 集缺少本地视频信息，无法生成集照。";
                }
                else
                {
                    LibraryDetailStatusText.Text = $"本季有 {total} 集可生成或查看。";
                }
            });
            cts.Dispose();
        }
    }

    private void CancelEpisodeThumbnailGeneration()
    {
        _episodeThumbSerial++;
        var cts = _episodeThumbCts;
        _episodeThumbCts = null;
        _episodeThumbBusy = false;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                AppLog.Warn($"取消集照生成失败: {ex.GetType().Name}");
            }
        }
        UpdateLibraryThumbnailButtonState();
    }

    /// <summary>退出流程调用：取消集照生成并返回所有在途运行任务，供退出阶段有界等待。</summary>
    public Task StopEpisodeThumbnailGenerationForExitAsync()
    {
        CancelEpisodeThumbnailGeneration();
        var pending = _episodeThumbRunTasks.Where(task => !task.IsCompleted).ToArray();
        _episodeThumbRunTasks.RemoveAll(task => task.IsCompleted);
        return pending.Length == 0 ? Task.CompletedTask : Task.WhenAll(pending);
    }

    private void UpdateLibraryThumbnailButtonState()
    {
        if (_disposed) return;
        LibraryGenerateThumbnailsButton.Content = _episodeThumbBusy ? "正在生成集照…" : "生成本季集照";
        var hasEpisodes = _libraryEpisodeItems.Count > 0 && LibraryEpisodesList.ItemsSource is not null;
        var local = _activeLibraryShow is { SourceKind: "local", IsScanPreview: false };
        LibraryGenerateThumbnailsButton.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        LibraryGenerateThumbnailsButton.IsEnabled =
            local && hasEpisodes &&
            !_episodeThumbBusy &&
            !_libraryScrapeBusy &&
            LibraryCommunityOverlay.Visibility != Visibility.Visible;
    }
}
