using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Player;

/// <summary>
/// 只改变本窗口视频表面的光标，不影响控件、其他窗口或系统光标计数。
/// WinUI 3 的 ProtectedCursor 置空只会恢复默认箭头，隐藏时需要指向入口 exe 内置的透明光标资源。
/// </summary>
public sealed partial class PlaybackCursorHost : Grid
{
    private const uint BlankCursorResourceId = 1000;
    private readonly InputSystemCursor _arrow = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    private InputCursor? _blank;
    private bool _hidden;

    public PlaybackCursorHost() => ProtectedCursor = _arrow;

    internal void SetHidden(bool hidden)
    {
        if (hidden == _hidden) return;
        _hidden = hidden;
        ProtectedCursor = hidden ? BlankCursor() : _arrow;
    }

    private InputCursor BlankCursor()
    {
        if (_blank is not null) return _blank;
        try
        {
            var module = Environment.ProcessPath;
            _blank = string.IsNullOrEmpty(module)
                ? InputDesktopResourceCursor.Create(BlankCursorResourceId)
                : InputDesktopResourceCursor.CreateFromModule(module, BlankCursorResourceId);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"创建透明光标失败: {ex.GetType().Name} hr=0x{ex.HResult:X8}");
        }
        _blank ??= _arrow;
        return _blank;
    }
}
