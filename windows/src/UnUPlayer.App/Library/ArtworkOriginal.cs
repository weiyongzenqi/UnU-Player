using UnUPlayer.App.Media;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace UnUPlayer.App.Library;

// 预览和保存使用同一个已打开的文件。即使缓存键后来被复用，也不重新按路径取图。
internal sealed class ArtworkOriginal(
    StorageFile file, IRandomAccessStream stream, uint width, uint height,
    int decodeWidth, int decodeHeight, string extension) : IDisposable
{
    internal IRandomAccessStream Stream { get; } = stream;
    internal string Dimensions => $"{width} × {height}";
    internal int DecodeWidth { get; } = decodeWidth;
    internal int DecodeHeight { get; } = decodeHeight;
    internal string Extension { get; } = extension;

    internal static (int Width, int Height)? DecodeSize(uint width, uint height)
    {
        // 限制解码位图约 32 MiB。显示缩放不反复解码，保存原文件不受这个尺寸限制。
        if (width == 0 || height == 0 || (ulong)width * height > 64_000_000) return null;
        var scale = Math.Min(1, Math.Min(4096d / Math.Max(width, height), Math.Sqrt(8_388_608d / width / height)));
        return (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
    }

    internal static string? ImageExtension(IEnumerable<string> types)
    {
        foreach (var type in types)
        {
            var extension = type.ToLowerInvariant() switch
            {
                "image/jpeg" or "image/jpg" => ".jpg",
                "image/png" => ".png",
                "image/webp" => ".webp",
                "image/gif" => ".gif",
                "image/bmp" or "image/x-ms-bmp" => ".bmp",
                _ => null,
            };
            if (extension is not null) return extension;
        }
        return null;
    }

    internal static string SuggestedName(string caption)
    {
        var invalid = Path.GetInvalidFileNameChars();
        // 来自 NFO 或服务器的标题可能带方向覆盖符，避免另存对话框中的扩展名显示顺序被改变。
        var name = new string(caption.Take(96).Select(c =>
            char.IsControl(c) || invalid.Contains(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'
                ? '_' : c).ToArray());
        if (name.Length > 0 && char.IsHighSurrogate(name[^1])) name = name[..^1];
        name = name.Trim().TrimEnd('.', ' ');
        return name.Length == 0 ? "UnU-图片" : $"UnU-{name}";
    }

    internal static async Task<ArtworkOriginal> OpenAsync(string validatedPath, CancellationToken ct)
    {
        // 不跟随缩略图显示后才出现的重解析点，且绝不将网络地址交给图片解码器。
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(validatedPath) || Path.GetPathRoot(validatedPath) is not { Length: 3 } drive ||
            !char.IsAsciiLetter(drive[0]) || drive[1] != ':' || validatedPath.AsSpan(3).Contains(':'))
            throw new InvalidDataException();
        using var local = new LocalMediaSource(drive);
        var path = local.SafeExistingPath(validatedPath) ?? throw new InvalidDataException();
        var file = await StorageFile.GetFileFromPathAsync(path).AsTask(ct).ConfigureAwait(false);
        var opened = await file.OpenReadAsync().AsTask(ct).ConfigureAwait(false);
        try
        {
            if (opened.Size is 0 or > 32UL * 1024 * 1024) throw new InvalidDataException();
            var decoder = await BitmapDecoder.CreateAsync(opened).AsTask(ct).ConfigureAwait(false);
            var ext = ImageExtension(decoder.DecoderInformation.MimeTypes) ?? throw new InvalidDataException();
            var w = decoder.OrientedPixelWidth;
            var h = decoder.OrientedPixelHeight;
            var size = DecodeSize(w, h) ?? throw new InvalidDataException();
            opened.Seek(0);
            return new(file, opened, w, h, size.Width, size.Height, ext);
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    internal async Task SaveAsync(StorageFile destination)
    {
        if (file.IsEqual(destination)) return;
        if (!destination.FileType.Equals(Extension, StringComparison.OrdinalIgnoreCase) &&
            !(Extension == ".jpg" && destination.FileType.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException();
        using var source = Stream.GetInputStreamAt(0);
        var size = Stream.Size;
        using var transaction = await destination.OpenTransactedWriteAsync();
        transaction.Stream.Size = 0;
        var bytes = await RandomAccessStream.CopyAsync(source, transaction.Stream);
        if (bytes != size || !await transaction.Stream.FlushAsync()) throw new IOException();
        await transaction.CommitAsync();
    }

    public void Dispose() => Stream.Dispose();
}
