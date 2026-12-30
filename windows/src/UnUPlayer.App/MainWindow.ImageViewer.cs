namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private bool ArtworkViewerOpen => ImageViewer?.IsOpen == true;

    // 调用端按当前节目的来源和图片用途核对路径，此处不解析 URL、不重新请求服务器。
    private void OpenArtworkViewer(string? validatedPath, string? caption = null)
    {
        if (_disposed || _hiddenToTray || string.IsNullOrWhiteSpace(validatedPath)) return;
        ImageViewer.Show(validatedPath, caption, _hwnd);
    }

    private bool CloseArtworkViewer()
    {
        if (!ArtworkViewerOpen) return false;
        ImageViewer.Dismiss();
        return true;
    }
}
