namespace UnUPlayer.App.Library;

/// <summary>社区富文本页面级渲染预算：跨卡片共享表情控件、正文图片块、换行与富文本节点上限，防止构造内容放大界面任务。</summary>
public sealed class BangumiRichTextPageBudget
{
    public const int MaxEmojiWidgets = 120;
    public const int MaxContentImages = 24;
    public const int MaxLineBreaks = 1200;
    public const int MaxRichNodes = 4096;

    private int _emojiWidgets;
    private int _contentImages;
    private int _lineBreaks;
    private int _richNodes;

    public int EmojiWidgetsUsed => _emojiWidgets;
    public int ContentImagesUsed => _contentImages;
    public int LineBreaksUsed => _lineBreaks;
    public int RichNodesUsed => _richNodes;

    public bool TryConsumeEmojiWidget()
    {
        if (_emojiWidgets >= MaxEmojiWidgets) return false;
        _emojiWidgets++;
        return true;
    }

    public bool TryConsumeContentImage()
    {
        if (_contentImages >= MaxContentImages) return false;
        _contentImages++;
        return true;
    }

    public bool TryConsumeLineBreak()
    {
        if (_lineBreaks >= MaxLineBreaks) return false;
        _lineBreaks++;
        return true;
    }

    public bool TryReserveRichNodes(int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count > MaxRichNodes - _richNodes) return false;
        _richNodes += count;
        return true;
    }
}

/// <summary>单条社区内容渲染预算：在页面预算之内再限制单卡片的表情控件、正文图片块与换行数量。</summary>
public sealed class BangumiRichTextContentBudget
{
    public const int MaxEmojiWidgets = 24;
    public const int MaxContentImages = 4;
    public const int MaxLineBreaks = 80;

    private readonly BangumiRichTextPageBudget _page;
    private int _emojiWidgets;
    private int _contentImages;
    private int _lineBreaks;

    public BangumiRichTextContentBudget(BangumiRichTextPageBudget page)
    {
        _page = page ?? throw new ArgumentNullException(nameof(page));
    }

    public bool TryConsumeEmojiWidget()
    {
        if (_emojiWidgets >= MaxEmojiWidgets) return false;
        if (!_page.TryConsumeEmojiWidget()) return false;
        _emojiWidgets++;
        return true;
    }

    public bool TryConsumeContentImage()
    {
        if (_contentImages >= MaxContentImages) return false;
        if (!_page.TryConsumeContentImage()) return false;
        _contentImages++;
        return true;
    }

    public bool TryConsumeLineBreak()
    {
        if (_lineBreaks >= MaxLineBreaks) return false;
        if (!_page.TryConsumeLineBreak()) return false;
        _lineBreaks++;
        return true;
    }
}
