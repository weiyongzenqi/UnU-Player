using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.AniRss;
using UnUPlayer.App.Library;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

/// <summary>窗口内两类卡片共用磁盘路径。只在界面线程记录失败，不从解码回调删除文件或发起请求。</summary>
internal sealed class AniRssCoverFailures
{
    internal const int Capacity = 128;
    private readonly List<string> _paths = new();

    internal bool ShouldRetry(string path) => _paths.Contains(path, StringComparer.OrdinalIgnoreCase);

    internal void Record(string path)
    {
        Published(path);
        if (_paths.Count == Capacity) _paths.RemoveAt(0);
        _paths.Add(path);
    }

    internal void Published(string path) =>
        _paths.RemoveAll(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Ani-RSS 订阅卡片与 Mikan 候选卡片的封面加载：复用番剧海报缓存目录与 subject key，
/// 磁盘命中直接显示，缺失时经 LibraryPosterCache 限流顺序下载；代次/取消令牌失效后不再触碰已替换的卡片。
/// </summary>
public sealed partial class MainWindow
{
    private sealed record AniRssCoverTarget(string CacheKey, long SubjectId, string PosterUrl, Image Image);

    private readonly Dictionary<string, string> _aniRssSubscriptionCoverMemo = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _aniRssWizardCoverMemo = new(StringComparer.Ordinal);
    private readonly AniRssCoverFailures _aniRssCoverFailures = new();
    private int _aniRssSubscriptionCoverGeneration;
    private CancellationTokenSource? _aniRssSubscriptionCoverCts;
    private int _aniRssWizardCoverGeneration;
    private CancellationTokenSource? _aniRssWizardCoverCts;

    private static string AniRssCoverKey(long subjectId, string posterUrl) =>
        subjectId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + posterUrl;

    private static string AniRssCoverInitial(string? title)
    {
        if (string.IsNullOrEmpty(title)) return "?";
        var element = System.Globalization.StringInfo.GetNextTextElement(title, 0);
        return element.Length is > 0 and <= 2 ? element : "?";
    }

    private Border BuildAniRssCoverPlaceholder(string title, double width, double height, out Image image)
    {
        var placeholder = new TextBlock
        {
            Text = AniRssCoverInitial(title),
            FontSize = 18,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(_themeDimColor),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        image = new Image
        {
            Stretch = Stretch.UniformToFill,
            Visibility = Visibility.Collapsed,
        };
        image.ImageFailed += AniRssCoverImageFailed;
        var grid = new Grid();
        grid.Children.Add(placeholder);
        grid.Children.Add(image);
        return new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(_themeSurface3Color),
            VerticalAlignment = VerticalAlignment.Top,
            Child = grid,
        };
    }

    private void TrySetAniRssCoverImage(Image image, string path, bool refreshed = false)
    {
        try
        {
            // 同名文件可能刚被原子替换，刷新时让 WinUI 重新解码。
            image.Tag = path;
            image.Source = new BitmapImage
            {
                DecodePixelWidth = 120,
                DecodePixelHeight = 168,
                CreateOptions = refreshed ? BitmapCreateOptions.IgnoreImageCache : BitmapCreateOptions.None,
                UriSource = LibraryPosterCard.BuildPosterFileUri(path),
            };
            image.Visibility = Visibility.Visible;
        }
        catch
        {
            MarkAniRssCoverFailed(image);
        }
    }

    private void AniRssCoverImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is Image image) MarkAniRssCoverFailed(image);
    }

    private void MarkAniRssCoverFailed(Image image)
    {
        var failedPath = image.Tag as string;
        image.Tag = null;
        image.Source = null;
        image.Visibility = Visibility.Collapsed;
        if (string.IsNullOrEmpty(failedPath)) return;
        _aniRssCoverFailures.Record(failedPath);
        RemoveAniRssCoverMemoPath(_aniRssSubscriptionCoverMemo, failedPath);
        RemoveAniRssCoverMemoPath(_aniRssWizardCoverMemo, failedPath);
        // 解码失败可能晚于同名缓存替换，界面只撤销引用，磁盘清理由缓存层负责。
    }

    private static void RemoveAniRssCoverMemoPath(Dictionary<string, string> memo, string path)
    {
        foreach (var key in memo
                     .Where(pair => string.Equals(pair.Value, path, StringComparison.OrdinalIgnoreCase))
                     .Select(pair => pair.Key)
                     .ToList())
        {
            memo.Remove(key);
        }
    }

    private List<AniRssCoverTarget> ApplyAniRssCoverMemo(
        IReadOnlyList<AniRssCoverTarget> targets,
        Dictionary<string, string> memo)
    {
        var missing = new List<AniRssCoverTarget>();
        foreach (var target in targets)
        {
            if (memo.TryGetValue(target.CacheKey, out var path) && !_aniRssCoverFailures.ShouldRetry(path))
            {
                TrySetAniRssCoverImage(target.Image, path);
            }
            else
            {
                missing.Add(target);
            }
        }
        return missing;
    }

    private void StartAniRssSubscriptionCoverLoading(IReadOnlyList<AniRssCoverTarget> missing)
    {
        CancelAniRssSubscriptionCoverLoading();
        if (missing.Count == 0 || _disposed) return;
        if (!SettingsStore.Current.Library.RecognizeAnime) return;
        if (!AniRssConnectionService.Inspect(SettingsStore.Current.AniRss).State.Configured) return;
        var generation = _aniRssSubscriptionCoverGeneration;
        var cts = new CancellationTokenSource();
        _aniRssSubscriptionCoverCts = cts;
        _ = LoadAniRssSubscriptionCoversAsync(missing, generation, cts);
    }

    private void StartAniRssWizardCoverLoading(IReadOnlyList<AniRssCoverTarget> missing)
    {
        CancelAniRssWizardCoverLoading();
        if (missing.Count == 0 || _disposed || !_aniRssWizardOpen) return;
        var generation = _aniRssWizardCoverGeneration;
        var cts = new CancellationTokenSource();
        _aniRssWizardCoverCts = cts;
        _ = LoadAniRssWizardCoversAsync(missing, generation, cts);
    }

    private void CancelAniRssSubscriptionCoverLoading()
    {
        _aniRssSubscriptionCoverGeneration++;
        var cts = _aniRssSubscriptionCoverCts;
        _aniRssSubscriptionCoverCts = null;
        CancelAniRssToken(cts, "取消 Ani-RSS 订阅封面加载失败");
    }

    private void CancelAniRssWizardCoverLoading()
    {
        _aniRssWizardCoverGeneration++;
        var cts = _aniRssWizardCoverCts;
        _aniRssWizardCoverCts = null;
        CancelAniRssToken(cts, "取消 Ani-RSS 候选封面加载失败");
    }

    private async Task LoadAniRssSubscriptionCoversAsync(
        IReadOnlyList<AniRssCoverTarget> targets,
        int generation,
        CancellationTokenSource cts)
    {
        try
        {
            await LoadAniRssCoversCoreAsync(
                targets,
                _aniRssSubscriptionCoverMemo,
                () => !_disposed &&
                      generation == _aniRssSubscriptionCoverGeneration &&
                      _currentPage == "schedule" &&
                      _scheduleView == AniRssScheduleView &&
                      IsSchedulePageActive(),
                cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"加载 Ani-RSS 订阅封面失败: {ex.GetType().Name}");
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_aniRssSubscriptionCoverCts, cts)) _aniRssSubscriptionCoverCts = null;
        }
    }

    private async Task LoadAniRssWizardCoversAsync(
        IReadOnlyList<AniRssCoverTarget> targets,
        int generation,
        CancellationTokenSource cts)
    {
        try
        {
            await LoadAniRssCoversCoreAsync(
                targets,
                _aniRssWizardCoverMemo,
                () => !_disposed &&
                      _aniRssWizardOpen &&
                      generation == _aniRssWizardCoverGeneration &&
                      IsSchedulePageActive(),
                cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"加载 Ani-RSS 候选封面失败: {ex.GetType().Name}");
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_aniRssWizardCoverCts, cts)) _aniRssWizardCoverCts = null;
        }
    }

    private async Task LoadAniRssCoversCoreAsync(
        IReadOnlyList<AniRssCoverTarget> targets,
        Dictionary<string, string> memo,
        Func<bool> isCurrent,
        CancellationToken ct)
    {
        try
        {
            Dictionary<string, string?> cachedPaths = await Task.Run(() =>
            {
                var result = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var target in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    if (result.ContainsKey(target.CacheKey)) continue;
                    result[target.CacheKey] = LibraryPosterCache.TryGetCachedPath(
                        AppPaths.LibraryPosterCacheDir,
                        target.SubjectId);
                }
                return result;
            }, ct);
            if (!isCurrent()) return;
            // 失败路径在下一批绕过磁盘命中。每批每个条目只绑定一次，解码失败不在本批重试。
            var bound = new HashSet<long>();
            foreach (var target in targets)
            {
                var path = cachedPaths[target.CacheKey];
                if (string.IsNullOrEmpty(path) || _aniRssCoverFailures.ShouldRetry(path)) continue;
                bound.Add(target.SubjectId);
                memo[target.CacheKey] = path;
                TrySetAniRssCoverImage(target.Image, path);
            }
            using var cache = new LibraryPosterCache(AppPaths.LibraryPosterCacheDir);
            // 按 CacheKey 而不是 SubjectId 去重：同一番剧的不同候选/订阅封面 URL 依次尝试，
            // 首个成功后对同一 SubjectId 的全部 target 共享磁盘缓存并写入 memo。
            var attempted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                if (!isCurrent()) return;
                if (bound.Contains(target.SubjectId)) continue;
                if (!attempted.Add(target.CacheKey)) continue;
                var result = await cache.DownloadAsync(target.SubjectId, target.PosterUrl, ct);
                if (!isCurrent()) return;
                if (!result.Downloaded || string.IsNullOrEmpty(result.Path)) continue;
                bound.Add(target.SubjectId);
                _aniRssCoverFailures.Published(result.Path);
                foreach (var item in targets)
                {
                    if (item.SubjectId != target.SubjectId) continue;
                    memo[item.CacheKey] = result.Path!;
                    TrySetAniRssCoverImage(item.Image, result.Path!, refreshed: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }
}
