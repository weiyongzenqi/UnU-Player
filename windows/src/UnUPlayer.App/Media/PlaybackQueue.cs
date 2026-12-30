using UnUPlayer.App.Data;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Media;

/// <summary>播放队列只在应用进程内存在；不序列化、不落盘，条目嵌套队列会被剔除。</summary>
public sealed class PlaybackQueue
{
    public const int MaxItems = 500;

    public IReadOnlyList<PlayableMedia> Items { get; }
    public int CurrentIndex { get; }
    /// <summary>可选的就绪准备步骤（例如 WebDAV 播放地址重定向探测），只在真正切换条目时调用。</summary>
    public Func<PlayableMedia, CancellationToken, Task<PlayableMedia>>? PrepareItemAsync { get; }
    // 只在同季分页尚未补齐时保留。补页按调用时的当前媒体定位，不能捕获首播集。
    internal Func<PlayableMedia, CancellationToken, Task<PlaybackQueue?>>? CompleteSeasonAsync { get; init; }

    public bool HasPrevious => CanStep(-1);
    public bool HasNext => CanStep(1);
    public PlayableMedia Current => Items[CurrentIndex];

    // 搜索结果可能只有第 1、3 集。缺口、未知集号和重复集号只能显式点选。
    internal bool CanStep(int delta)
    {
        if (delta is not (-1 or 1)) return false;
        var target = CurrentIndex + delta;
        if (target < 0 || target >= Items.Count) return false;
        return CompleteSeasonAsync is null ||
            Current.EpisodeNumber is >= 0 and var from && Items[target].EpisodeNumber is >= 0 and var to &&
            to - from == delta;
    }

    public PlaybackQueue(
        IReadOnlyList<PlayableMedia> items,
        int currentIndex,
        Func<PlayableMedia, CancellationToken, Task<PlayableMedia>>? prepareItemAsync = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0) throw new ArgumentException("播放队列不能为空", nameof(items));
        if (items.Count > MaxItems) throw new ArgumentException($"播放队列最多 {MaxItems} 项", nameof(items));
        if (currentIndex < 0 || currentIndex >= items.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(currentIndex), "当前播放索引越界");
        }
        var copy = new PlayableMedia[items.Count];
        for (var index = 0; index < copy.Length; index++)
        {
            var item = items[index] ?? throw new ArgumentException("播放队列包含空媒体", nameof(items));
            copy[index] = QueueSnapshot(item);
        }
        Items = copy;
        CurrentIndex = currentIndex;
        PrepareItemAsync = prepareItemAsync;
    }

    /// <summary>以当前索引为中心截取有界窗口，保留当前项附近的上下文（规则与 Android 端一致）。</summary>
    public static PlaybackQueue CreateWindow(
        IReadOnlyList<PlayableMedia> orderedItems,
        int currentIndex,
        Func<PlayableMedia, CancellationToken, Task<PlayableMedia>>? prepareItemAsync = null,
        int maxItems = MaxItems)
    {
        ArgumentNullException.ThrowIfNull(orderedItems);
        if (orderedItems.Count == 0) throw new ArgumentException("播放队列不能为空", nameof(orderedItems));
        if (currentIndex < 0 || currentIndex >= orderedItems.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(currentIndex), "当前播放索引越界");
        }
        if (maxItems < 1 || maxItems > MaxItems)
        {
            throw new ArgumentOutOfRangeException(nameof(maxItems), $"队列窗口大小必须在 1..{MaxItems}");
        }
        var windowStart = Math.Clamp(
            currentIndex - maxItems / 2,
            0,
            Math.Max(0, orderedItems.Count - maxItems));
        var count = Math.Min(orderedItems.Count, maxItems);
        var bounded = new PlayableMedia[count];
        for (var offset = 0; offset < count; offset++)
        {
            var item = orderedItems[windowStart + offset] ??
                throw new ArgumentException("播放队列包含空媒体", nameof(orderedItems));
            bounded[offset] = QueueSnapshot(item);
        }
        return new PlaybackQueue(bounded, currentIndex - windowStart, prepareItemAsync);
    }

    public PlaybackQueue MoveTo(int index)
    {
        if (index < 0 || index >= Items.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index), "播放队列索引越界");
        }
        return new PlaybackQueue(Items, index, PrepareItemAsync) { CompleteSeasonAsync = CompleteSeasonAsync };
    }

    /// <summary>替换指定索引的媒体快照（例如 WebDAV 切换前完成重定向探测），保留队列长度与当前索引。</summary>
    public PlaybackQueue ReplaceItem(int index, PlayableMedia item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (index < 0 || index >= Items.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index), "播放队列索引越界");
        }
        // 远程番剧库的空地址条目只保存媒体身份，重定向地址可能含临时签名，不能写回队列。
        if (PrepareItemAsync is not null && string.IsNullOrEmpty(Items[index].Url) &&
            Items[index].SourceKind is MediaSourceKind.WebDav or MediaSourceKind.Smb or
                MediaSourceKind.Jellyfin or MediaSourceKind.Emby)
            return this;
        var copy = new PlayableMedia[Items.Count];
        for (var current = 0; current < copy.Length; current++)
        {
            copy[current] = current == index ? QueueSnapshot(item) : Items[current];
        }
        return new PlaybackQueue(copy, CurrentIndex, PrepareItemAsync) { CompleteSeasonAsync = CompleteSeasonAsync };
    }

    private static PlayableMedia QueueSnapshot(PlayableMedia item) =>
        item.Queue is null && item.Headers is null && item.ServerFile is null
            ? item
            : item with
            {
                Queue = null, Headers = null, ServerFile = null,
                Url = item.ServerFile?.Origin.Resource.Url ?? item.Url,
                FollowRedirects = item.ServerFile is null && item.FollowRedirects,
            };

    /// <summary>返回绑定到指定索引的当前媒体（携带新队列上下文），供播放器加载。</summary>
    public PlayableMedia Select(int index)
    {
        var moved = MoveTo(index);
        return Items[moved.CurrentIndex] with { Queue = moved };
    }
}

/// <summary>自然播完（EOF）时是否自动继续下一集的纯策略，供播放器与测试共用。</summary>
public static class PlaybackQueueAutoAdvance
{
    // 片尾计时期间补齐了队列。允许索引平移，不能把已计划的目标换成另一集。
    internal static int? RemapPending(PlaybackQueue before, int target, PlaybackQueue after) =>
        before.HasNext && after.HasNext && target == before.CurrentIndex + 1 &&
        before.Current.MediaKey is { Length: > 0 } current && current == after.Current.MediaKey &&
        before.Items[target].MediaKey is { Length: > 0 } next && next == after.Items[after.CurrentIndex + 1].MediaKey
            ? after.CurrentIndex + 1 : null;

    internal static int? ResolveNextIndex(
        string? endReason, PlaybackQueue? queue, int currentIndex, string? endBehavior, bool transitionInFlight) =>
        queue is { HasNext: true } && currentIndex == queue.CurrentIndex
            ? ResolveNextIndex(endReason, currentIndex, queue.Items.Count, endBehavior, transitionInFlight)
            : null;

    public static int? ResolveNextIndex(
        string? endReason,
        int currentIndex,
        int itemCount,
        string? endBehavior,
        bool transitionInFlight)
    {
        if (!string.Equals(endReason, "EOF", StringComparison.Ordinal)) return null;
        if (transitionInFlight) return null;
        if (!PlaybackEndBehaviors.IsAutoNext(endBehavior)) return null;
        if (itemCount <= 0 || currentIndex < 0 || currentIndex + 1 >= itemCount) return null;
        return currentIndex + 1;
    }

    /// <summary>自动下一集在准备期间若用户已把结束行为改为播完暂停，应放弃本次自动切换。</summary>
    public static bool ShouldAbortAutomaticTransition(bool automatic, string? endBehavior) =>
        automatic && !PlaybackEndBehaviors.IsAutoNext(endBehavior);
}

/// <summary>选集面板列表视图模型（列表通过 x:Bind 编译绑定）。</summary>
public sealed class PlaybackQueueItemView
{
    internal PlayableMedia? Entry { get; init; }
    public int Index { get; init; }
    public required string IndexLabel { get; init; }
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public required string CurrentLabel { get; init; }
}

/// <summary>从已经确定的来源顺序构造播放队列，单个兄弟条目失效只跳过该项。</summary>
public static class PlaybackQueueBuilder
{
    /// <summary>按调用方顺序保留视频文件、按路径去重；当前项缺失时追加到末尾。</summary>
    public static IReadOnlyList<MediaEntry> SelectQueueEntries(
        MediaEntry current,
        IEnumerable<MediaEntry> entries,
        StringComparer? pathComparer = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(entries);
        if (current.IsDirectory) throw new ArgumentException("当前播放项必须是文件", nameof(current));
        pathComparer ??= StringComparer.OrdinalIgnoreCase;
        var result = new List<MediaEntry>();
        var seen = new HashSet<string>(pathComparer);
        var currentIncluded = false;
        foreach (var entry in entries)
        {
            if (entry is null || entry.IsDirectory) continue;
            if (string.IsNullOrWhiteSpace(entry.Path)) continue;
            if (!VideoFileFilter.IsVideoFile(entry.Name)) continue;
            if (!seen.Add(entry.Path)) continue;
            if (pathComparer.Equals(entry.Path, current.Path))
            {
                result.Add(current);
                currentIncluded = true;
            }
            else
            {
                result.Add(entry);
            }
        }
        if (!currentIncluded && !string.IsNullOrWhiteSpace(current.Path))
        {
            result.Add(current);
        }
        return result;
    }

    /// <summary>
    /// 从已经排好序的条目构建有界浏览器队列：兄弟项只做无 IO/无网络请求的轻量构造，
    /// 认证头与嵌套队列在入队时剔除；切换条目时由 prepareItemAsync 再解析认证/重定向/存在性。
    /// </summary>
    public static PlaybackQueue BuildBrowserQueue(
        MediaSource source,
        IReadOnlyList<MediaEntry> entries,
        MediaEntry currentEntry,
        PlayableMedia preparedCurrent,
        Func<PlayableMedia, CancellationToken, Task<PlayableMedia>>? prepareItemAsync = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(currentEntry);
        ArgumentNullException.ThrowIfNull(preparedCurrent);
        ct.ThrowIfCancellationRequested();
        var pathComparer = source.Kind == MediaSourceKind.WebDav
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;
        var candidates = SelectQueueEntries(currentEntry, entries, pathComparer);
        var currentCandidateIndex = -1;
        for (var index = 0; index < candidates.Count; index++)
        {
            if (pathComparer.Equals(candidates[index].Path, currentEntry.Path))
            {
                currentCandidateIndex = index;
                break;
            }
        }
        if (currentCandidateIndex >= 0 && candidates.Count > PlaybackQueue.MaxItems)
        {
            var windowStart = Math.Clamp(
                currentCandidateIndex - PlaybackQueue.MaxItems / 2,
                0,
                candidates.Count - PlaybackQueue.MaxItems);
            candidates = candidates.Skip(windowStart).Take(PlaybackQueue.MaxItems).ToList();
        }
        var resolved = new List<PlayableMedia>(candidates.Count);
        var currentIndex = -1;
        var preparedItem = SanitizeQueueItem(preparedCurrent);
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var isCurrent = pathComparer.Equals(candidate.Path, currentEntry.Path);
            PlayableMedia? media;
            if (isCurrent)
            {
                media = preparedItem;
            }
            else
            {
                try
                {
                    media = source.CreateQueueItem(candidate);
                }
                catch (Exception)
                {
                    // 轻量队列构造不因单个非法兄弟条目阻塞当前媒体；切换时仍会重新校验。
                    continue;
                }
            }
            if (media is null) continue;
            if (isCurrent) currentIndex = resolved.Count;
            resolved.Add(SanitizeQueueItem(media));
        }
        if (currentIndex < 0)
        {
            // 当前项必在 SelectQueueEntries 结果中；保留兜底避免异常调用方得到无效队列。
            currentIndex = resolved.Count;
            resolved.Add(preparedItem);
        }
        return PlaybackQueue.CreateWindow(resolved, currentIndex, prepareItemAsync);
    }

    /// <summary>浏览结束后队列仍可存活。WebDAV 使用独立委托目标，避免闭包延长明文凭据的寿命。</summary>
    public static Func<PlayableMedia, CancellationToken, Task<PlayableMedia>> CreateBrowserPreparer(MediaSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source is WebDavSource webDav)
        {
            var (id, address, username) = webDav.QueueIdentity;
            return new WebDavQueuePreparer(id, address, username).PrepareAsync;
        }
        return (item, ct) => PrepareBrowserQueueItemAsync(source, item, ct);
    }

    /// <summary>远程库没有常驻浏览器连接。只按已确认的来源身份取本次凭据，逐集重建播放地址。</summary>
    internal static async Task<PlayableMedia> PrepareRemoteLibraryItemAsync(
        MediaSourceRecord expected, PlayableMedia item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (expected.Kind == MediaSourceKind.WebDav)
        {
            return await new WebDavQueuePreparer(expected.Id, expected.Address, expected.Username)
                .PrepareAsync(item, ct).ConfigureAwait(false);
        }
        if (expected.Kind != MediaSourceKind.Smb || item.SourceKind != MediaSourceKind.Smb ||
            !MediaKeys.TryParseSmb(item.MediaKey, out var id, out var path) || id != expected.Id || path == "/")
            throw new ArgumentException("SMB 队列条目无效", nameof(item));

        var credentials = await Task.Run(() => SourcesStore.GetSmbSourceCredentials(id), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (credentials is null || credentials.CredentialUnavailable ||
            credentials.Record.Address != expected.Address || credentials.Record.Username != expected.Username)
            throw new InvalidOperationException("SMB 来源或凭据已变更，请重新打开来源");

        using var source = new SmbMediaSource(id, credentials.Record.DisplayName, expected.Address,
            expected.Username, credentials.Password);
        var entry = new MediaEntry(QueueDisplayName(item, path), path, false);
        var prepared = await source.ResolvePlayMediaAsync(entry, ct).ConfigureAwait(false);
        var latest = await Task.Run(() => SourcesStore.GetSource(id), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (latest is null || latest.Kind != expected.Kind || latest.Address != expected.Address ||
            latest.Username != expected.Username || latest.SecretProtected != credentials.Record.SecretProtected)
            throw new InvalidOperationException("SMB 连接配置已变更，请重新准备播放");
        return PreserveQueueIdentity(prepared, item);
    }

    private sealed class WebDavQueuePreparer(string id, string address, string username)
    {
        private bool Matches(MediaSourceRecord record) =>
            record.Kind == MediaSourceKind.WebDav &&
            record.Id == id && record.Address == address && record.Username == username;

        public async Task<PlayableMedia> PrepareAsync(PlayableMedia item, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(item);
            ct.ThrowIfCancellationRequested();
            if (!TryBuildWebDavQueueEntry(item, out var entry, id))
                throw new ArgumentException("WebDAV 队列条目的媒体键无效", nameof(item));

            var credentials = await Task.Run(() => SourcesStore.GetWebDavSourceCredentials(id), ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (credentials is null || credentials.CredentialUnavailable || !Matches(credentials.Record))
                throw new WebDavException("WebDAV 来源已移除、目标已变更或凭据已失效，请重新打开来源");

            // 允许同目标换密；每次仅用当前共享传输，不能复用 TLS 策略切换前的连接池。
            var transport = WebDavHttpTransport.Shared;
            using var source = new WebDavSource(id, credentials.Record.DisplayName, address, username,
                credentials.Password, transport);
            var prepared = await source.ResolvePreparedPlayMediaAsync(entry, ct).ConfigureAwait(false);

            // 网络探测期间可能改密、换服或删除。只复查密文，不再解密，也不因显示名/最近访问时间变化中断。
            var latest = await Task.Run(() => SourcesStore.GetSource(id), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (transport.IsDisposed || latest is null || !Matches(latest) ||
                latest.SecretProtected != credentials.Record.SecretProtected)
                throw new WebDavException("WebDAV 连接配置已变更，请重新准备播放");
            return PreserveQueueIdentity(prepared, item);
        }
    }

    /// <summary>
    /// 真正切换到队列条目时准备媒体：WebDAV 先解析重定向并生成本次认证头，
    /// 本地/SMB 重新校验路径存在性与安全边界；保留原队列条目的标题、媒体键与元数据。
    /// </summary>
    public static async Task<PlayableMedia> PrepareBrowserQueueItemAsync(
        MediaSource source,
        PlayableMedia item,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(item);
        ct.ThrowIfCancellationRequested();
        if (source is WebDavSource webDav)
        {
            return await CreateBrowserPreparer(webDav)(item, ct).ConfigureAwait(false);
        }
        if (source is SmbMediaSource smb && item.SourceKind == MediaSourceKind.Smb)
        {
            // SMB 来源可能已被主窗口关闭释放；队列准备不依赖该实例存活。
            return await smb.PrepareQueuedItemAsync(item, ct).ConfigureAwait(false);
        }
        if (item.SourceKind == MediaSourceKind.Smb && source.Kind == MediaSourceKind.Smb)
        {
            if (!MediaKeys.TryParseSmb(item.MediaKey, out _, out var mountPath)) return item;
            var smbEntry = new MediaEntry(
                QueueDisplayName(item, mountPath),
                mountPath,
                false,
                TmdbId: item.TmdbId,
                SeasonNumber: item.SeasonNumber,
                EpisodeNumber: item.EpisodeNumber);
            var resolvedSmb = await source.ResolvePlayMediaAsync(smbEntry, ct).ConfigureAwait(false);
            return PreserveQueueIdentity(resolvedSmb, item);
        }
        if (item.SourceKind == MediaSourceKind.Local && source.Kind == MediaSourceKind.Local)
        {
            if (string.IsNullOrWhiteSpace(item.Url)) return item;
            var localEntry = new MediaEntry(
                QueueDisplayName(item, item.Url),
                item.Url,
                false,
                TmdbId: item.TmdbId,
                SeasonNumber: item.SeasonNumber,
                EpisodeNumber: item.EpisodeNumber);
            var resolvedLocal = await source.ResolvePlayMediaAsync(localEntry, ct).ConfigureAwait(false);
            return PreserveQueueIdentity(resolvedLocal, item);
        }
        return item;
    }

    internal static bool TryBuildWebDavQueueEntry(
        PlayableMedia item, out MediaEntry entry, string? expectedConnectionId = null)
    {
        entry = null!;
        if (item.SourceKind != MediaSourceKind.WebDav) return false;
        if (!MediaKeys.TryParseWebDav(item.MediaKey, out var id, out var path) ||
            (expectedConnectionId is not null && id != expectedConnectionId) ||
            path.EndsWith('/') || path.StartsWith("//", StringComparison.Ordinal) ||
            path.Contains('?') || path.Contains('#')) return false;
        entry = new MediaEntry(
            QueueDisplayName(item, path),
            path,
            false,
            TmdbId: item.TmdbId,
            SeasonNumber: item.SeasonNumber,
            EpisodeNumber: item.EpisodeNumber);
        return true;
    }

    internal static string QueueDisplayName(PlayableMedia item, string fallbackPath)
    {
        var title = (item.Title ?? string.Empty).Trim();
        if (title.Length > 0 && !string.Equals(title, fallbackPath, StringComparison.Ordinal))
        {
            return title;
        }
        var slash = fallbackPath.LastIndexOfAny(['/', '\\']);
        var raw = slash >= 0 && slash + 1 < fallbackPath.Length
            ? fallbackPath[(slash + 1)..]
            : fallbackPath;
        if (raw.Length > 0)
        {
            try
            {
                var decoded = Uri.UnescapeDataString(raw);
                if (decoded.Length > 0) return decoded;
            }
            catch (UriFormatException)
            {
                // 编码异常时保留原始末段。
            }
        }
        return title.Length > 0 ? title : fallbackPath;
    }

    private static PlayableMedia SanitizeQueueItem(PlayableMedia item) =>
        item.Queue is null && item.Headers is null ? item : item with { Queue = null, Headers = null };

    private static PlayableMedia PreserveQueueIdentity(PlayableMedia resolved, PlayableMedia original) =>
        resolved with
        {
            Title = string.IsNullOrWhiteSpace(original.Title) ? resolved.Title : original.Title,
            MediaKey = original.MediaKey ?? resolved.MediaKey,
            TmdbId = original.TmdbId ?? resolved.TmdbId,
            SeasonNumber = original.SeasonNumber ?? resolved.SeasonNumber,
            EpisodeNumber = original.EpisodeNumber ?? resolved.EpisodeNumber,
            DanmakuFileName = original.DanmakuFileName ?? resolved.DanmakuFileName,
            ShowOverrideKey = original.ShowOverrideKey ?? resolved.ShowOverrideKey,
        };
}
