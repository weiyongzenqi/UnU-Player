namespace UnUPlayer.App.Library;

/// <summary>
/// 详情页的两路图片各自取消。切季只换海报，换番或离页清空两路。
/// 调用和回调均在 UI 线程；若头图缺失，与竖版共用同一张已解码海报。
/// </summary>
internal sealed class LibraryDetailArtwork<T>(
    Action<T?, T?> display,
    Action<Exception> onFailure) where T : class
{
    private readonly ImageSlot _poster = new();
    private readonly ImageSlot _backdrop = new();

    public void Clear()
    {
        _poster.Reset();
        _backdrop.Reset();
        display(null, null);
    }

    public Task LoadBackdropAsync(string? path, Func<string, CancellationToken, Task<T?>> load) =>
        LoadAsync(_backdrop, string.IsNullOrWhiteSpace(path) ? [] : [path.Trim()], load);

    public Task LoadPosterAsync(IReadOnlyList<string> paths, Func<string, CancellationToken, Task<T?>> load) =>
        LoadAsync(_poster, paths, load);

    private async Task LoadAsync(
        ImageSlot slot, IReadOnlyList<string> paths, Func<string, CancellationToken, Task<T?>> load)
    {
        var wasVisible = slot.Value is not null;
        // 等替换图解码完再一次提交，避免先清空再回填造成白闪。
        slot.Reset(keepValue: paths.Count > 0);
        if (paths.Count == 0)
        {
            if (wasVisible) display(_poster.Value, _backdrop.Value ?? _poster.Value);
            return;
        }
        using var request = new CancellationTokenSource();
        slot.Pending = request;
        try
        {
            var token = request.Token;
            var value = await LibraryDetailPosterResolver.LoadFirstAvailableAsync(
                paths, path => load(path, token), () => !token.IsCancellationRequested, onFailure);
            if (token.IsCancellationRequested) return;
            slot.Value = value;
            display(_poster.Value, _backdrop.Value ?? _poster.Value);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // 换季、切页或隐藏时，旧结果和旧错误都不再影响界面。
        }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested) return;
            slot.Value = null;
            display(_poster.Value, _backdrop.Value ?? _poster.Value);
            onFailure(ex);
        }
        finally
        {
            if (slot.Pending == request) slot.Pending = null;
        }
    }

    private sealed class ImageSlot
    {
        public T? Value;
        public CancellationTokenSource? Pending;

        public void Reset(bool keepValue = false)
        {
            if (!keepValue) Value = null;
            var previous = Pending;
            Pending = null;
            previous?.Cancel();
        }
    }
}
