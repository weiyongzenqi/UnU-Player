using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace UnUPlayer.App.Library;

/// <summary>卡片仅保存文本与来源，位图随虚拟化容器释放。</summary>
public sealed class LibraryPosterCard(LibraryShowSummary summary, IReadOnlyList<LibraryShowSummary>? parts = null)
{
    public LibraryShowSummary Summary { get; } = summary;
    internal IReadOnlyList<LibraryShowSummary>? Parts { get; } = parts;
    // 借用其他分段的封面时，路径验证与补图都必须使用该分段自己的身份。
    internal LibraryShowSummary ArtworkOwner { get; private init; } = parts?.FirstOrDefault(p => !string.IsNullOrEmpty(p.PosterPath)) ?? summary;
    // 补图只改变封面来源，撤销扫描即可恢复原卡片，不改收藏、分段、播放入口或库内数据。
    internal LibraryPosterCard? BeforeScanArtwork { get; private init; }
    internal LibraryPosterCard WithScanArtwork(LibraryShowSummary preview) =>
        new(Summary, Parts) { ArtworkOwner = preview, BeforeScanArtwork = this };
    internal LibraryShowSummary? MatchPart(string query, LibraryShelf shelf)
    {
        bool Accept(LibraryShowSummary item) => (shelf != LibraryShelf.Favorites || item.IsFavorite) &&
            (query.Length == 0 || LibraryWallQuery.Matches(item, query));
        if (Parts is null) return Accept(Summary) ? Summary : null;
        foreach (var part in Parts)
            if (Accept(part)) return part;
        return null;
    }
    public string Title => Summary.Title;
    internal static string Badge(int? number, bool first) => number is int season && season >= (first ? 1 : 2)
        ? $"第{season}季" : "";
    public string SeasonBadge { get; } = Badge(summary.SingleSeason, Services.SettingsStore.Current.Library.BadgeShowSeason1);
    public Visibility BadgeVisibility => SeasonBadge.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility FavoriteVisibility => Summary.IsFavorite ? Visibility.Visible : Visibility.Collapsed;
    public string EpisodeLabel => Summary.IsScanPreview ? "待入库" : Parts is { Count: > 1 }
        ? $"{Parts.Count} 个分段" : $"{Summary.EpisodeCount} 集";
    public string AccessibleTitle => $"{Title}，{EpisodeLabel}" + (Summary.IsFavorite ? "，已收藏" : "");
    public string MetaLine { get; } = string.Join(" · ", new[]
    {
        summary.Year?.ToString(),
        summary.SingleSeason == 0 ? "特别篇" : summary.SeasonCount > 1 ? $"共 {summary.SeasonCount} 季" : null,
        summary.Genres.FirstOrDefault(),
    }.Where(item => !string.IsNullOrWhiteSpace(item)));
    /// <summary>构造按段转义的本地文件 URI，避免目录/文件名中的 #、%、? 被解析为 URI 片段或转义序列。</summary>
    internal static Uri BuildPosterFileUri(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = full[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                var host = parts[0];
                if (host.Length == 0 ||
                    !host.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.' or '_'))
                {
                    throw new UriFormatException("UNC 主机名包含不支持字符");
                }
                var uncPath = "/" + string.Join("/", parts.Skip(1).Select(Uri.EscapeDataString));
                return new Uri($"file://{host}{uncPath}");
            }
        }
        var normalized = full.Replace('\\', '/');
        if (normalized.Length >= 2 && normalized[1] == ':')
        {
            var drive = normalized[..2];
            var escaped = string.Join(
                "/",
                normalized[2..].Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
            return new Uri($"file:///{drive}/{escaped}");
        }
        var rooted = normalized.StartsWith('/') ? normalized : "/" + normalized;
        var escapedPath = string.Join(
            "/",
            rooted.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        return new Uri("file:///" + escapedPath);
    }
}

public sealed class LibraryEpisodeItem : INotifyPropertyChanged
{
    public required LibraryEpisodeRecord Episode { get; init; }
    private string _progressLabel = "";

    internal void UpdateProgress(string label)
    {
        if (_progressLabel == label) return;
        _progressLabel = label;
        OnPropertyChanged(nameof(Subline));
    }

    /// <summary>是否在剧集列表渲染集照区域；关闭时整块隐藏。</summary>
    public bool ShowThumbnail { get; set; } = true;

    /// <summary>当前集照路径（优先在线/刮削路径，其次本地确定性缓存路径）。</summary>
    public string? ThumbnailPath { get; private set; }

    private BitmapImage? _thumbSource;
    private bool _thumbLoaded;
    private bool _thumbnailSuspended;
    private CancellationTokenSource? _thumbnailWait;
    internal RemoteSeasonThumbnails? RemoteThumbnails { get; set; }
    internal Func<LibraryEpisodeRecord, string, string?>? ResolveThumbnail { get; init; }
    // 候选优先级：主集照（源端/NFO）→ 远程目录实图 → TMDB 在线剧照 → 本地抽帧缓存。
    internal string? TmdbStillPath { get; init; }
    internal string? FallbackThumbnailPath { get; init; }

    public BitmapImage? ThumbSource
    {
        get
        {
            if (!ShowThumbnail || _thumbnailSuspended) return null;
            if (!_thumbLoaded)
            {
                _thumbLoaded = true;
                _ = LoadThumbnailAsync();
            }
            return _thumbSource;
        }
    }

    public Visibility ThumbnailVisibility => ShowThumbnail ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetInitialThumbnailPath(string? path)
    {
        ThumbnailPath = string.IsNullOrWhiteSpace(path) ? null : path;
    }

    public string ArtworkAccessibleName => $"播放本集：{Heading}";

    public string EpisodeNumberLabel => $"第 {Episode.EpisodeNumber:00} 集";
    public string ThumbnailHint => RemoteThumbnails?.NoMatchingThumbnails == true
        ? "本季未找到配套集照" : string.Empty;

    internal bool HasLoadedThumbnail => _thumbSource is { PixelWidth: > 0 };
    internal bool IsLoadingThumbnail => _thumbnailWait is not null;

    internal void SuspendThumbnail(bool suspended)
    {
        if (_thumbnailSuspended == suspended) return;
        _thumbnailSuspended = suspended;
        if (suspended) ReleaseThumbnail();
        OnPropertyChanged(nameof(ThumbSource));
    }

    internal void ReleaseThumbnail()
    {
        _thumbnailWait?.Cancel();
        _thumbnailWait = null;
        _thumbLoaded = false;
        _thumbSource = null;
    }

    // 仅已实现的容器启动读取，复用海报的有界解码与方向校验，不依赖未打包应用的 file URI 解析。
    private async Task LoadThumbnailAsync()
    {
        var resolver = ResolveThumbnail;
        if (resolver is null) return;
        using var wait = new CancellationTokenSource();
        _thumbnailWait = wait;
        var token = wait.Token;
        try
        {
            var path = ThumbnailPath;
            var safe = await TryResolveAsync(path);
            if (safe is null && RemoteThumbnails is { } remote)
            {
                // 滚动途经的卡片不发远程请求，取消单项不影响同季复用的目录列表。
                await Task.Delay(70, token);
                var remotePath = await remote.LoadAsync(Episode, token);
                if (remotePath is not null && ReferenceEquals(RemoteThumbnails, remote))
                {
                    path = remotePath;
                    safe = await TryResolveAsync(path);
                }
            }
            if (safe is null && !string.IsNullOrEmpty(TmdbStillPath) && TmdbStillPath != path)
                safe = await TryResolveAsync(TmdbStillPath);
            if (safe is null && !string.IsNullOrEmpty(FallbackThumbnailPath) && FallbackThumbnailPath != path)
                safe = await TryResolveAsync(FallbackThumbnailPath);
            if (safe is null || token.IsCancellationRequested) return;
            var decoded = await LibraryWallPosters.DecodeAsync(safe, false, token, maxDecodeWidth: 320);
            if (decoded is null || token.IsCancellationRequested || !ReferenceEquals(_thumbnailWait, wait)) return;
            _thumbSource = decoded;
            if (ThumbnailPath != safe)
            {
                ThumbnailPath = safe;
                OnPropertyChanged(nameof(ThumbnailPath));
            }
            OnPropertyChanged(nameof(ThumbSource));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { /* 可选集照不可用时仍可直接播放。 */ }
        finally
        {
            if (ReferenceEquals(_thumbnailWait, wait))
            {
                _thumbnailWait = null;
                if (_thumbSource is null && RemoteThumbnails?.NoMatchingThumbnails == true)
                    OnPropertyChanged(nameof(ThumbnailHint));
            }
        }

        async Task<string?> TryResolveAsync(string? candidate)
        {
            if (string.IsNullOrEmpty(candidate)) return null;
            var verified = await Task.Run(() => resolver(Episode, candidate), token);
            return token.IsCancellationRequested ? null : verified;
        }
    }

    public void SetShowThumbnail(bool show)
    {
        if (ShowThumbnail == show) return;
        ShowThumbnail = show;
        ReleaseThumbnail();
        OnPropertyChanged(nameof(ShowThumbnail));
        OnPropertyChanged(nameof(ThumbnailVisibility));
        OnPropertyChanged(nameof(ThumbSource));
    }

    /// <summary>
    /// 集照生成完成后替换路径并重置懒加载状态（须在 UI 线程调用）：
    /// 仅通知绑定源变化，由已实现且可见的条目按需重新创建 BitmapImage，避免批量生成时一次性解码全部条目。
    /// </summary>
    public void UpdateThumbnail(string? path)
    {
        var normalized = string.IsNullOrWhiteSpace(path) ? null : path;
        var changed = !string.Equals(ThumbnailPath, normalized, StringComparison.Ordinal);
        ThumbnailPath = normalized;
        ReleaseThumbnail();
        if (changed) OnPropertyChanged(nameof(ThumbnailPath));
        OnPropertyChanged(nameof(ThumbSource));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public string Heading
    {
        get
        {
            var number = EpisodeNumberLabel;
            return string.IsNullOrWhiteSpace(Episode.Title) ? number : $"{number} · {Episode.Title}";
        }
    }

    public string Subline
    {
        get
        {
            var parts = new List<string>();
            if (_progressLabel.Length > 0) parts.Add(_progressLabel);
            if (Episode.Runtime is int runtime && runtime > 0) parts.Add($"{runtime} 分钟");
            if (!string.IsNullOrWhiteSpace(Episode.Aired)) parts.Add(Episode.Aired!);
            if (parts.Count == 0) parts.Add(Episode.VideoName);
            return string.Join(" · ", parts);
        }
    }
}
