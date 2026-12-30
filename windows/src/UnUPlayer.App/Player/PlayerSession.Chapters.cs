using System.Globalization;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Player;

/// <summary>播放器章节读取与跳转：事件线程读取 chapter-list，UI 通过 ChaptersChanged 获取章节列表。</summary>
public sealed partial class PlayerSession
{
    private IReadOnlyList<PlayerChapterInfo> _chapters = Array.Empty<PlayerChapterInfo>();
    private string _lastChapterSignature = string.Empty;
    private long _chaptersGeneration;

    public IReadOnlyList<PlayerChapterInfo> CurrentChapters => _chapters;

    public event Action<IReadOnlyList<PlayerChapterInfo>>? ChaptersChanged;

    /// <summary>跳转到指定 mpv chapter 序号对应的起始时间；捕获点击时的起始时间与加载代次避免跨加载错跳。</summary>
    public void SelectChapter(int chapterIndex)
    {
        var chapter = _chapters.FirstOrDefault(item => item.Index == chapterIndex);
        if (chapter is null) return;
        var generation = Interlocked.Read(ref _chaptersGeneration);
        if (generation == 0) return;
        var startSeconds = Math.Max(0, chapter.StartSeconds);
        QueueCommand(mpv =>
        {
            if (generation != Interlocked.Read(ref _loadGeneration)) return;
            var text = startSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            var result = MpvNative.Command(mpv, "seek", text, "absolute");
            if (result < 0)
            {
                AppLog.Warn($"跳转章节失败: chapter={chapterIndex} -> {MpvNative.ErrorString(result)}");
            }
        });
    }

    /// <summary>事件线程在新文件开始加载时清空上一文件的章节，避免旧章节残留到新文件。</summary>
    private void ResetChaptersForNewLoad()
    {
        if (_chapters.Count == 0 && _lastChapterSignature.Length == 0 && _chaptersGeneration == 0) return;
        _chapters = Array.Empty<PlayerChapterInfo>();
        _lastChapterSignature = string.Empty;
        Interlocked.Exchange(ref _chaptersGeneration, 0);
        RaiseOnUi(() => ChaptersChanged?.Invoke(Array.Empty<PlayerChapterInfo>()));
    }

    /// <summary>事件线程读取 chapter-list 并仅在内容变化时通知 UI。</summary>
    private void RefreshChaptersAndInfo()
    {
        var node = MpvNodeReader.GetProperty(_mpv, "chapter-list");
        if (node is null)
        {
            ResetChaptersForNewLoad();
            return;
        }
        var chapters = PlayerChapterListParser.Parse(node);
        var signature = string.Join("|", chapters.Select(chapter =>
            $"{chapter.Index}:{chapter.StartSeconds.ToString("0.###", CultureInfo.InvariantCulture)}:{chapter.Title}"));
        if (signature == _lastChapterSignature) return;
        _lastChapterSignature = signature;
        _chapters = chapters;
        var generation = _lastStartFileGeneration != 0
            ? _lastStartFileGeneration
            : Interlocked.Read(ref _loadGeneration);
        Interlocked.Exchange(ref _chaptersGeneration, generation);
        AppLog.Info($"章节: count={chapters.Count} sig={signature}");
        RaiseOnUi(() => ChaptersChanged?.Invoke(chapters));
    }
}
