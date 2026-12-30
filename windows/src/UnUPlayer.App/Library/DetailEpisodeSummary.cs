using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace UnUPlayer.App.Library;

/// <summary>
/// 时间表详情放送列表行：文本在加载剧集后固定，TMDB 在线剧照/番剧图片补位按行懒加载。
/// </summary>
public sealed class DetailEpisodeSummary : INotifyPropertyChanged
{
    public DetailEpisodeSummary(string number, string title, string airDate, string plot)
    {
        Number = number;
        Title = title;
        AirDate = airDate;
        Plot = plot;
    }

    public string Number { get; }
    public string Title { get; }
    public string AirDate { get; }
    public string Plot { get; }
    public Visibility DateVisibility => AirDate.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility PlotVisibility => Plot.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>可选集照加载器（返回已解码位图）；为空时该行只显示集号徽标。</summary>
    internal Func<CancellationToken, Task<BitmapImage?>>? ThumbnailLoader { get; init; }
    public Visibility ThumbnailVisibility => ThumbnailLoader is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility NumberVisibility => ThumbnailLoader is null ? Visibility.Visible : Visibility.Collapsed;

    private BitmapImage? _thumbSource;
    private bool _thumbLoaded;
    private bool _thumbSuspended;
    private CancellationTokenSource? _thumbWait;

    public BitmapImage? ThumbSource
    {
        get
        {
            if (ThumbnailLoader is null || _thumbSuspended) return null;
            if (!_thumbLoaded)
            {
                _thumbLoaded = true;
                _ = LoadThumbnailAsync();
            }
            return _thumbSource;
        }
    }

    internal void SuspendThumbnail(bool suspended)
    {
        if (_thumbSuspended == suspended) return;
        _thumbSuspended = suspended;
        if (suspended) ReleaseThumbnail();
        OnPropertyChanged(nameof(ThumbSource));
    }

    internal void ReleaseThumbnail()
    {
        _thumbWait?.Cancel();
        _thumbWait = null;
        _thumbLoaded = false;
        _thumbSource = null;
    }

    private async Task LoadThumbnailAsync()
    {
        var loader = ThumbnailLoader;
        if (loader is null) return;
        using var wait = new CancellationTokenSource();
        _thumbWait = wait;
        try
        {
            var bitmap = await loader(wait.Token);
            if (bitmap is null || wait.IsCancellationRequested || !ReferenceEquals(_thumbWait, wait)) return;
            _thumbSource = bitmap;
            OnPropertyChanged(nameof(ThumbSource));
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
        catch (Exception) { /* 可选在线剧照不可用时保留补位图或集号徽标。 */ }
        finally
        {
            if (ReferenceEquals(_thumbWait, wait)) _thumbWait = null;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public static List<DetailEpisodeSummary> From(IReadOnlyList<BangumiScrapeEpisode> episodes) =>
        episodes.OrderBy(episode => episode.Sort).ThenBy(episode => episode.EpisodeId)
            .Select(episode => new DetailEpisodeSummary(
                $"{episode.EpisodeNumber ?? episode.Sort:00.##}",
                string.IsNullOrWhiteSpace(episode.Title) ? "未命名" : episode.Title.Trim(),
                episode.AirDate?.Trim() ?? string.Empty,
                episode.Plot?.Trim() ?? string.Empty))
            .ToList();
}
