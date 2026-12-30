using UnUPlayer.App.Services;
using Windows.Media.Editing;
using Windows.Storage;
using Windows.Storage.Streams;

namespace UnUPlayer.App.Library;

/// <summary>单集本地集照生成结果。</summary>
public enum EpisodeThumbnailOutcome
{
    Generated,
    Canceled,
    Failed,
}

public sealed record EpisodeThumbnailGenerationResult(EpisodeThumbnailOutcome Outcome, string? Path);

/// <summary>
/// 使用 Windows MediaComposition 从本地视频抽一帧（320x180 JPEG），先写同目录 .part 成功后再原子替换目标文件。
/// 仅处理本地存在的视频文件；不访问网络，不读写来源凭据，也不依赖播放器窗口。
/// </summary>
public static class LocalEpisodeThumbnailGenerator
{
    private const int ThumbnailWidth = 320;
    private const int ThumbnailHeight = 180;
    private const long MaxThumbnailBytes = 4 * 1024 * 1024;

    public static async Task<EpisodeThumbnailGenerationResult> GenerateAsync(
        string videoPath,
        string outputPath,
        string? positionMode,
        int percent,
        int seconds,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || string.IsNullOrWhiteSpace(outputPath))
        {
            return new EpisodeThumbnailGenerationResult(EpisodeThumbnailOutcome.Failed, null);
        }
        if (cancellationToken.IsCancellationRequested)
        {
            return new EpisodeThumbnailGenerationResult(EpisodeThumbnailOutcome.Canceled, null);
        }
        string? partPath = null;
        try
        {
            var fullVideoPath = Path.GetFullPath(videoPath);
            if (!File.Exists(fullVideoPath))
            {
                return new EpisodeThumbnailGenerationResult(EpisodeThumbnailOutcome.Failed, null);
            }
            var fullOutputPath = Path.GetFullPath(outputPath);
            var directory = Path.GetDirectoryName(fullOutputPath);
            if (string.IsNullOrEmpty(directory))
            {
                return new EpisodeThumbnailGenerationResult(EpisodeThumbnailOutcome.Failed, null);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var file = await StorageFile.GetFileFromPathAsync(fullVideoPath);
            cancellationToken.ThrowIfCancellationRequested();
            var clip = await MediaClip.CreateFromFileAsync(file);
            cancellationToken.ThrowIfCancellationRequested();
            var composition = new MediaComposition();
            composition.Clips.Add(clip);
            var durationSeconds = clip.OriginalDuration.TotalSeconds;
            var atSeconds = EpisodeThumbnailPolicy.ResolveSeconds(durationSeconds, positionMode, percent, seconds);
            var thumbnail = await composition.GetThumbnailAsync(
                TimeSpan.FromSeconds(atSeconds),
                ThumbnailWidth,
                ThumbnailHeight,
                VideoFramePrecision.NearestFrame);
            if (thumbnail is null)
            {
                return new EpisodeThumbnailGenerationResult(EpisodeThumbnailOutcome.Failed, null);
            }
            using var thumbnailLifetime = thumbnail;
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory);
            partPath = Path.Combine(
                directory,
                $".{Path.GetFileName(fullOutputPath)}.{Guid.NewGuid():N}.part");
            using (var input = thumbnail.GetInputStreamAt(0))
            using (var source = input.AsStreamForRead())
            using (var target = new FileStream(
                       partPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       81920,
                       FileOptions.Asynchronous))
            {
                await source.CopyToAsync(target, cancellationToken);
                await target.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(partPath);
            if (info.Length <= 0 || info.Length > MaxThumbnailBytes)
            {
                return new EpisodeThumbnailGenerationResult(EpisodeThumbnailOutcome.Failed, null);
            }
            File.Move(partPath, fullOutputPath, overwrite: true);
            partPath = null;
            return new EpisodeThumbnailGenerationResult(
                EpisodeThumbnailOutcome.Generated,
                fullOutputPath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new EpisodeThumbnailGenerationResult(EpisodeThumbnailOutcome.Canceled, null);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"生成集照失败: {SafeFileName(videoPath)} {ex.GetType().Name}");
            return new EpisodeThumbnailGenerationResult(EpisodeThumbnailOutcome.Failed, null);
        }
        finally
        {
            if (partPath is not null)
            {
                try
                {
                    if (File.Exists(partPath)) File.Delete(partPath);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"清理集照临时文件失败: {ex.GetType().Name}");
                }
            }
        }
    }

    private static string SafeFileName(string path)
    {
        try
        {
            return Path.GetFileName(path);
        }
        catch
        {
            return "video";
        }
    }
}
