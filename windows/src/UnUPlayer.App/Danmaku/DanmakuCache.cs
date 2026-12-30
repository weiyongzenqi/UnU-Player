using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UnUPlayer.App.Danmaku;

/// <summary>
/// 弹幕列表本地缓存：按 key 的 SHA-256 生成文件名，写入同目录 .part 后原子替换；
/// 读取限制 16MiB，损坏/超限缓存按未命中处理，单文件最多 10 万条。
/// </summary>
public sealed class DanmakuCache
{
    public const int MaxCacheBytes = 16 * 1024 * 1024;
    public const int MaxEntries = 100_000;
    private const int MaxTextLength = 2000;
    private readonly string _cacheDir;
    private readonly DanmakuManualMatchCache _hashMatches;

    public DanmakuCache(string cacheDir)
    {
        var normalized = (cacheDir ?? string.Empty).Trim();
        if (normalized.Length == 0) throw new ArgumentException("弹幕缓存目录不能为空", nameof(cacheDir));
        if (normalized.Any(char.IsControl)) throw new ArgumentException("弹幕缓存目录包含非法字符", nameof(cacheDir));
        _cacheDir = Path.GetFullPath(normalized);
        // 只复用小型索引的读写逻辑。自动命中和手动选择分开存放、分开淘汰与清理。
        _hashMatches = new DanmakuManualMatchCache(Path.Combine(_cacheDir, "hash-matches.json"));
    }

    internal DanmakuMatchResult? FindHashMatch(string key)
    {
        var entry = _hashMatches.Load(key);
        if (entry is not { MatchMethod: "hash" }) return null;
        var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - entry.UpdatedAtMs;
        if (age < 0 || age >= TimeSpan.FromHours(24).TotalMilliseconds) return null;
        return new(entry.EpisodeId, entry.AnimeId, entry.AnimeTitle, entry.EpisodeTitle, entry.Shift,
            DanmakuMatchMethod.Hash);
    }

    internal void RememberHashMatch(DanmakuMatchResult match)
    {
        if (match is not { MatchMethod: DanmakuMatchMethod.Hash, NewHashKey: { } key }) return;
        _hashMatches.Save(key, new DanmakuManualMatchCacheEntry
        {
            EpisodeId = match.EpisodeId,
            AnimeId = match.AnimeId,
            AnimeTitle = match.AnimeTitle,
            EpisodeTitle = match.EpisodeTitle,
            Shift = match.Shift,
            MatchMethod = "hash",
            UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });
    }

    public string GetCachePath(string cacheKey)
    {
        var normalized = (cacheKey ?? string.Empty).Trim();
        if (normalized.Length == 0) throw new ArgumentException("弹幕缓存 key 不能为空", nameof(cacheKey));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Path.Combine(_cacheDir, Convert.ToHexString(hash).ToLowerInvariant() + ".json");
    }

    public async Task<IReadOnlyList<DanmakuEntry>?> TryReadAsync(string cacheKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cacheKey)) return null;
        var path = GetCachePath(cacheKey);
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxCacheBytes) return null;
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                32 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var bytes = await ReadLimitedAsync(stream, ct).ConfigureAwait(false);
            if (bytes is null) return null;
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("entries", out var entriesElement) ||
                entriesElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            var entries = new List<DanmakuEntry>();
            foreach (var item in entriesElement.EnumerateArray())
            {
                if (entries.Count >= MaxEntries) break;
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("timeSec", out var timeProperty) ||
                    timeProperty.ValueKind != JsonValueKind.Number ||
                    !timeProperty.TryGetDouble(out var time) ||
                    !double.IsFinite(time) || time < 0)
                {
                    continue;
                }
                if (!item.TryGetProperty("mode", out var modeProperty) ||
                    modeProperty.ValueKind != JsonValueKind.Number ||
                    !modeProperty.TryGetInt32(out var mode))
                {
                    mode = 1;
                }
                if (!item.TryGetProperty("color", out var colorProperty) ||
                    colorProperty.ValueKind != JsonValueKind.Number ||
                    !colorProperty.TryGetInt32(out var color) ||
                    color is < 0 or > 0xFFFFFF)
                {
                    color = 0xFFFFFF;
                }
                if (!item.TryGetProperty("text", out var textProperty) ||
                    textProperty.ValueKind != JsonValueKind.String)
                {
                    continue;
                }
                var text = textProperty.GetString();
                if (string.IsNullOrWhiteSpace(text)) continue;
                if (text.Length > MaxTextLength) text = text[..MaxTextLength];
                var source = DanmakuSource.Local;
                if (item.TryGetProperty("source", out var sourceProperty) &&
                    sourceProperty.ValueKind == JsonValueKind.String &&
                    Enum.TryParse(sourceProperty.GetString(), ignoreCase: true, out DanmakuSource parsedSource))
                {
                    source = parsedSource;
                }
                int? fontSize = null;
                if (item.TryGetProperty("fontSize", out var fontProperty) &&
                    fontProperty.ValueKind == JsonValueKind.Number &&
                    fontProperty.TryGetInt32(out var font) && font is > 0 and <= 200)
                {
                    fontSize = font;
                }
                entries.Add(new DanmakuEntry(
                    time,
                    DanmakuModeExtensions.FromCode(mode),
                    color,
                    text,
                    source,
                    fontSize));
            }
            return entries.OrderBy(static entry => entry.TimeSec).ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task WriteAsync(string cacheKey, IReadOnlyList<DanmakuEntry> entries, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var destination = GetCachePath(cacheKey);
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_cacheDir);
        var tempPath = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                32 * 1024,
                FileOptions.Asynchronous))
            {
                var bounded = new BoundedWriteStream(stream, MaxCacheBytes);
                using (var writer = new Utf8JsonWriter(bounded))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version", 1);
                    writer.WriteStartArray("entries");
                    var count = 0;
                    foreach (var entry in entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (entry is null || string.IsNullOrWhiteSpace(entry.Text)) continue;
                        if (count >= MaxEntries) break;
                        var text = entry.Text.Length > MaxTextLength ? entry.Text[..MaxTextLength] : entry.Text;
                        writer.WriteStartObject();
                        writer.WriteNumber("timeSec", entry.TimeSec);
                        writer.WriteNumber("mode", (int)entry.Mode);
                        writer.WriteNumber("color", entry.Color is >= 0 and <= 0xFFFFFF ? entry.Color : 0xFFFFFF);
                        writer.WriteString("text", text);
                        writer.WriteString("source", entry.Source.ToString());
                        if (entry.FontSize is int font && font is > 0 and <= 200)
                        {
                            writer.WriteNumber("fontSize", font);
                        }
                        writer.WriteEndObject();
                        count++;
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, destination, overwrite: true);
            tempPath = null;
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                    // 临时文件清理失败不覆盖主错误。
                }
            }
        }
    }

    private static async Task<byte[]?> ReadLimitedAsync(Stream stream, CancellationToken ct)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > MaxCacheBytes) return null;
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    /// <summary>写入计数上限流：超过缓存字节上限时在落盘前立即抛出，避免先生成超大临时文件。</summary>
    private sealed class BoundedWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _limit;
        private long _written;

        public BoundedWriteStream(Stream inner, long limit)
        {
            _inner = inner;
            _limit = limit;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position
        {
            get => _written;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureWithinLimit(buffer.Length);
            _inner.Write(buffer);
            _written += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (buffer.Length > _limit - _written)
            {
                return ValueTask.FromException(new IOException("弹幕缓存文件过大"));
            }
            _written += buffer.Length;
            return _inner.WriteAsync(buffer, cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        private void EnsureWithinLimit(int count)
        {
            if (count > _limit - _written)
            {
                throw new IOException("弹幕缓存文件过大");
            }
        }
    }
}
