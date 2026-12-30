using System.Security.Cryptography;
using System.Text;
using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

/// <summary>远程扫描图片独立身份，沿用海报缓存的发布、清理与容量锁。界面只接收本地路径。</summary>
internal sealed class RemoteLibraryArtwork(RemoteLibraryRoot root, MediaSource source, string cacheDir,
    bool onDemand = false, RemoteScanPolicy? scan = null)
{
    private readonly PosterCacheDirectory _directory = PosterCacheDirectory.For(cacheDir);
    // 未声明长度的响应在达到单图上限时须再探测一个字节。探测本身也必须计入整库预算。
    private const long TransferAllowance = LibraryPosterCache.MaxPosterBytes + 1;
    private readonly object _budget = new();
    private readonly Dictionary<string, string?> _previewPosters = new(StringComparer.Ordinal);
    private int _requestsLeft = 512;
    private long _bytesLeft = 128L * 1024 * 1024;
    private int _budgetSkipped, _failed, _invalid;
    public bool Missing => _budgetSkipped + _failed + _invalid != 0;

    internal string? Warning
    {
        get
        {
            if (!Missing) return null;
            var reasons = new List<string>();
            if (_budgetSkipped > 0) reasons.Add($"达到扫描流量或请求上限，跳过 {_budgetSkipped} 张");
            if (_failed > 0) reasons.Add($"传输或保存失败 {_failed} 张");
            if (_invalid > 0) reasons.Add($"格式或大小异常 {_invalid} 张");
            return "剧集已入库，图片" + string.Join("、", reasons);
        }
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));

    private static string Prefix(string sourceId, string showPath, string slot) =>
        "source-" + Hash(sourceId + "\n" + showPath + "\n" + slot) + "-";

    internal static bool Owns(string directory, string fullPath, string sourceId, string showPath, string slot)
    {
        var name = Path.GetFileName(fullPath);
        return name.StartsWith(Prefix(sourceId, showPath, slot), StringComparison.Ordinal) &&
            PosterCacheDirectory.IsOwned(name) && Path.IsPathFullyQualified(fullPath) &&
            string.Equals(Path.GetDirectoryName(fullPath), LocalPathUtil.Normalize(directory),
                StringComparison.OrdinalIgnoreCase);
    }

    internal static string? Resolve(string directory, string fullPath, string sourceId, string showPath, string slot)
    {
        if (!Owns(directory, fullPath, sourceId, showPath, slot)) return null;
        try
        {
            PosterCacheDirectory.EnsureSafeDirectory(directory);
            var file = new FileInfo(fullPath);
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                file.Length is > 0 and <= LibraryPosterCache.MaxPosterBytes ? fullPath : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // 打开详情只校验索引归属，避免逐集查盘。候选路径未必仍有文件，显示和另存前必须调用 Resolve。
    internal static LibraryShowRecord FilterThumbnailReferences(LibraryShowRecord show, string directory)
    {
        LibrarySeasonRecord[]? seasons = null;
        for (var i = 0; i < show.Seasons.Count; i++)
        {
            var season = show.Seasons[i];
            LibraryEpisodeRecord[]? episodes = null;
            for (var j = 0; j < season.Episodes.Count; j++)
            {
                var episode = season.Episodes[j];
                if (episode.ThumbPath is not { } path) continue;
                if (season.ShowId == show.Id && episode.SeasonId == season.Id &&
                    episode.SeasonNumber == season.SeasonNumber && Owns(directory, path,
                        show.LibraryId, show.ShowPath, $"s{season.SeasonNumber}e{episode.EpisodeNumber}")) continue;
                episodes ??= season.Episodes.ToArray();
                episodes[j] = episode with { ThumbPath = null };
            }
            if (episodes is null) continue;
            seasons ??= show.Seasons.ToArray();
            seasons[i] = season with { Episodes = episodes };
        }
        return seasons is null ? show : show with { Seasons = seasons };
    }

    /// <summary>删除指定番剧专属的远程缓存文件（海报/头图/季海报/集照槽位），跳过 keepPaths 中的路径。</summary>
    internal static int ClearShowCacheFiles(
        string directory,
        LibraryShowRecord show,
        IReadOnlySet<string> keepPaths,
        out int failed)
    {
        failed = 0;
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) return 0;
        string normalized;
        try
        {
            normalized = LocalPathUtil.Normalize(directory);
            PosterCacheDirectory.EnsureSafeDirectory(normalized);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return 0;
        }
        if (!Directory.Exists(normalized)) return 0;
        var prefixes = new HashSet<string>(StringComparer.Ordinal);
        void AddPrefix(string slot) => prefixes.Add(Prefix(show.LibraryId, show.ShowPath, slot));
        AddPrefix("poster");
        AddPrefix("backdrop");
        foreach (var season in show.Seasons)
        {
            AddPrefix($"s{season.SeasonNumber}");
            foreach (var episode in season.Episodes)
                AddPrefix($"s{season.SeasonNumber}e{episode.EpisodeNumber}");
        }
        var removed = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(normalized, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(path);
                if (!PosterCacheDirectory.IsOwned(name)) continue;
                if (!prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))) continue;
                if (keepPaths.Contains(Path.GetFullPath(path))) continue;
                try
                {
                    var info = new FileInfo(path);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    info.Delete();
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failed++;
        }
        return removed;
    }

    internal async ValueTask PreviewPosterAsync(ScannedShow show, LibraryScanReporter reporter, CancellationToken ct)
    {
        var poster = await GetAsync(show.ShowPath, "poster", show.PosterPath, ct, show.NfoIdentity?.TmdbId)
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // 失败也记一次。最终补图阶段不能重复下载、消耗预算或重复计算失败数。
        _previewPosters[show.ShowPath] = poster;
        if (poster is not null) reporter.PosterCached(show, poster);
    }

    public async Task<IReadOnlyList<ScannedShow>> CacheAsync(IReadOnlyList<ScannedShow> shows, CancellationToken ct,
        LibraryScanReporter? reporter = null, int thumbnailBudget = int.MaxValue, bool retainReferences = false)
    {
        var output = new List<ScannedShow>();
        foreach (var show in shows)
        {
            ct.ThrowIfCancellationRequested();
            if (!show.Seasons.Any(season => season.Episodes.Count != 0)) continue;
            output.Add(show);
        }
        var cached = new Dictionary<(string Show, string Slot), string>();
        void Record(ImageSlot item, string path)
        {
            cached[(item.Show.ShowPath, item.Slot)] = path;
            if (item.Slot == "poster") reporter?.PosterCached(item.Show, path);
        }
        // 先完成墙上可见的总海报，避免第一部长番的数百张集照耗尽预算。
        foreach (var (showPath, poster) in _previewPosters)
            if (poster is not null) cached[(showPath, "poster")] = poster;
        await CacheSlotsAsync(output.Where(show => !_previewPosters.ContainsKey(show.ShowPath))
            .Select(show => new ImageSlot(show, "poster", show.PosterPath)),
            Record, ct).ConfigureAwait(false);
        await CacheSlotsAsync(OtherImages(output, ct), Record, ct).ConfigureAwait(false);
        // 优先补齐整库头图和季海报。大库只预取少量首集，其余集照在进入视口后读取。
        var thumbnails = output.SelectMany(show => show.Seasons.SelectMany(season =>
            season.Episodes.Where(episode => episode.ThumbPath is not null).Select(episode =>
                new ImageSlot(show, $"s{season.SeasonNumber}e{episode.EpisodeNumber}", episode.ThumbPath))));
        await CacheSlotsAsync(thumbnails.Take(thumbnailBudget), Record, ct).ConfigureAwait(false);
        for (var i = 0; i < output.Count; i++)
        {
            var show = output[i];
            string? Cached(string slot) => cached.GetValueOrDefault((show.ShowPath, slot));
            // 只有目录中已实际列出的图片才保留候选键。未下载时不创建占位文件，也不保存远端地址。
            string? Reference(string slot, string? path) => Cached(slot) ??
                (retainReferences && root.Kind == MediaSourceKind.WebDav && path is not null &&
                 RemoteLibraryPath.Contains(root.Kind, show.ShowPath, path)
                    ? Path.Combine(cacheDir, Key(show.ShowPath, slot, path, show.NfoIdentity?.TmdbId) + ".jpg") : null);
            var seasons = new List<ScannedSeason>();
            foreach (var season in show.Seasons)
            {
                ct.ThrowIfCancellationRequested();
                var poster = Reference($"s{season.SeasonNumber}", season.SeasonPosterPath);
                var episodes = new List<ScannedEpisode>();
                foreach (var episode in season.Episodes)
                {
                    ct.ThrowIfCancellationRequested();
                    var slot = $"s{season.SeasonNumber}e{episode.EpisodeNumber}";
                    var local = Cached(slot);
                    if (local is null && episode.ThumbPath is { } thumb && thumbnailBudget != int.MaxValue)
                        local = FindCached(show.ShowPath, slot, Key(show.ShowPath, slot, thumb, show.NfoIdentity?.TmdbId));
                    episodes.Add(episode with { ThumbPath = local });
                }
                seasons.Add(season with { SeasonPosterPath = poster, Episodes = episodes });
            }
            output[i] = show with
            {
                PosterPath = Reference("poster", show.PosterPath), FanartPath = Reference("backdrop", show.FanartPath),
                ClearlogoPath = null, Seasons = seasons,
            };
        }
        return output;
    }

    private readonly record struct ImageSlot(ScannedShow Show, string Slot, string? Path);

    private static IEnumerable<ImageSlot> OtherImages(IEnumerable<ScannedShow> shows, CancellationToken ct)
    {
        foreach (var show in shows)
        {
            yield return new(show, "backdrop", show.FanartPath);
            foreach (var season in show.Seasons)
            {
                ct.ThrowIfCancellationRequested();
                yield return new(show, $"s{season.SeasonNumber}", season.SeasonPosterPath);
            }
        }
    }

    private async Task CacheSlotsAsync(IEnumerable<ImageSlot> slots, Action<ImageSlot, string> onCached, CancellationToken ct)
    {
        var parallel = root.Kind == MediaSourceKind.WebDav && source.Kind == MediaSourceKind.WebDav;
        using var items = slots.Where(item => item.Path is not null).GetEnumerator();
        var limit = parallel ? Math.Min(3, scan?.Concurrency ?? 3) : 1;
        // 慢图不阻塞同一批其余槽位。只允许少量越序完成，仍按节目顺序回报，避免弱网下积压。
        var pending = new Queue<(ImageSlot Slot, Task<string?> Read)>(2 * limit);
        var active = new List<Task<string?>>(limit);
        var exhausted = false;
        try
        {
            while (!exhausted || pending.Count != 0)
            {
                ct.ThrowIfCancellationRequested();
                long remaining;
                lock (_budget) remaining = _bytesLeft;
                // 接近字节预算时收窄窗口，等待已预留的余额退回再复用。
                var width = (int)Math.Clamp(remaining / TransferAllowance, 1, limit);
                while (!exhausted && active.Count < width && pending.Count < 2 * limit)
                {
                    if (!items.MoveNext()) { exhausted = true; break; }
                    var item = items.Current;
                    var read = GetAsync(item.Show.ShowPath, item.Slot, item.Path, ct, item.Show.NfoIdentity?.TmdbId);
                    pending.Enqueue((item, read));
                    active.Add(read);
                }
                if (pending.Count == 0) break;
                if (!pending.Peek().Read.IsCompleted)
                {
                    if (pending.Count == 2 * limit || active.Count == 1)
                        await pending.Peek().Read.ConfigureAwait(false);
                    else
                        await Task.WhenAny(active).ConfigureAwait(false);
                }
                while (pending.TryPeek(out var next) && next.Read.IsCompleted)
                {
                    ct.ThrowIfCancellationRequested();
                    var path = await next.Read.ConfigureAwait(false);
                    pending.Dequeue();
                    if (path is not null) onCached(next.Slot, path);
                }
                active.RemoveAll(static read => read.IsCompleted);
            }
        }
        finally
        {
            if (pending.Count > 0)
                await Task.WhenAll(pending.Select(item => item.Read)).ConfigureAwait(false);
        }
    }

    // 换剧后不能沿用旧图或加入旧下载。前缀仍按来源、目录、用途校验，旧库和无编号节目保留原键。
    internal string Key(string showPath, string slot, string path, long? sourceNfoTmdbId = null)
    {
        var resource = root.RootId + "\n" + path;
        if (sourceNfoTmdbId is > 0)
            resource += "\ntmdb:" + sourceNfoTmdbId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Prefix(root.SourceId, showPath, slot) + Hash(resource);
    }

    private string? FindCached(string showPath, string slot, string key)
    {
        foreach (var extension in LibraryPosterCache.KnownExtensions)
        {
            var file = Path.Combine(cacheDir, $"{key}.{extension}");
            if (File.Exists(file) && Resolve(cacheDir, file, root.SourceId, showPath, slot) is { } cached) return cached;
        }
        return null;
    }

    internal async Task<string?> GetAsync(string showPath, string slot, string? path, CancellationToken ct,
        long? sourceNfoTmdbId = null)
    {
        if (path is null || !RemoteLibraryPath.Contains(root.Kind, showPath, path)) return null;
        ct.ThrowIfCancellationRequested();
        var key = Key(showPath, slot, path, sourceNfoTmdbId);
        var fallback = FindCached(showPath, slot, key);
        if (fallback is not null && File.GetLastWriteTimeUtc(fallback) > DateTime.UtcNow.AddHours(-6)) return fallback;
        try
        {
            // WebDAV 共用传输，最后一名等待者离开才取消。SMB 必须先等下载收尾才能释放本次租约。
            var shared = source is WebDav.WebDavSource;
            var result = await _directory.JoinAsync(key, key, 0,
                flight => TransferAsync(flight, path, shared ? CancellationToken.None : ct),
                shared ? ct : CancellationToken.None).ConfigureAwait(false);
            if (result.Path is not null) return result.Path;
            if (result.Error is "不支持的图片格式" or "远程图片无效") Interlocked.Increment(ref _invalid);
            else if (result.Error == "远程图片预算已用尽") Interlocked.Increment(ref _budgetSkipped);
            else Interlocked.Increment(ref _failed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { Interlocked.Increment(ref _failed); }
        return fallback;
    }

    private async Task<LibraryPosterDownloadResult> TransferAsync(
        PosterCacheDirectory.Flight flight, string path, CancellationToken ct)
    {
        // 共用下载的等待者不重复计次。额度耗尽时直接返回，避免大量无效的线程切换和磁盘检查。
        if (!onDemand)
        {
            lock (_budget)
            {
                if (_requestsLeft <= 0 || _bytesLeft <= 0) return new(null, false, "远程图片预算已用尽");
            }
        }
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, flight.Token);
        var token = timeout.Token;
        var temp = Path.Combine(cacheDir, $"{flight.Key}.{Guid.NewGuid():N}.part");
        PosterCacheDirectory.EnsureSafeDirectory(cacheDir, create: true);
        try
        {
            long reserved;
            lock (_budget)
            {
                // 详情页仅请求已进入视口的图片。滚动取消不应耗尽整季配额，仍受单图和磁盘限额约束。
                reserved = onDemand ? TransferAllowance : Math.Min(_bytesLeft, TransferAllowance);
                if (!onDemand)
                {
                    if (reserved <= 0 || _requestsLeft <= 0) return new(null, false, "远程图片预算已用尽");
                    _requestsLeft--;
                    _bytesLeft -= reserved;
                }
            }
            var info = new FileInfo(temp);
            var limit = Math.Min(reserved, LibraryPosterCache.MaxPosterBytes);
            var meter = new DownloadMeter(reserved);
            try
            {
                using var slot = scan is not null ? await scan.BeginRequestAsync(token).ConfigureAwait(false) : default;
                // 排队时间属于整个扫描的预算，不消耗单张图片的传输时限。
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var success = source is IMeteredDownloadSource measured
                    ? await measured.DownloadMeteredAsync(path, temp, limit, meter, token).ConfigureAwait(false)
                    : await source.DownloadToFileAsync(path, temp, limit, token).ConfigureAwait(false);
                if (!success) return new(null, false, "读取远程图片失败");
            }
            finally
            {
                if (!onDemand)
                {
                    // 404、超长响应头及连接失败只占请求次数，断流和写盘失败按已读字节结算。
                    var received = meter.Received;
                    if (source is not IMeteredDownloadSource && info.Exists &&
                        (info.Attributes & FileAttributes.ReparsePoint) == 0)
                        received = Math.Min(reserved, info.Length);
                    lock (_budget) _bytesLeft += reserved - received;
                }
            }
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > limit || info.Length < 12)
                return new(null, false, "远程图片无效");
            var header = new byte[12];
            using (var stream = File.OpenRead(temp)) stream.ReadExactly(header);
            var extension = ImageExtension(header);
            if (extension is null) return new(null, false, "不支持的图片格式");
            var target = Path.Combine(cacheDir, $"{flight.Key}.{extension}");
            _directory.Publish(flight, temp, target, info.Length,
                static () => SettingsStore.Current.Library.PosterCacheMiB * 1024L * 1024, token);
            return new(target, true, null);
        }
        finally
        {
            PosterCacheDirectory.EnsureSafeDirectory(cacheDir);
            PosterCacheDirectory.TryDeleteRegularFile(temp);
        }
    }

    internal static string? ImageExtension(ReadOnlySpan<byte> header) => header switch
    {
        [0xff, 0xd8, 0xff, ..] => "jpg",
        [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..] => "png",
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "webp",
        _ => null,
    };
}
