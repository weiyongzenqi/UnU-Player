using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace UnUPlayer.App;

/// <summary>为 SelectionMode=None 且依赖 ItemClick 的列表提供 Enter/Space 键盘激活。</summary>
internal static class ListKeyboardActivation
{
    public static bool TryGetActivatedItem(ListViewBase list, KeyRoutedEventArgs e, out object item)
    {
        item = null!;
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Space)) return false;
        if (e.OriginalSource is not DependencyObject source) return false;
        DependencyObject? container = null;
        for (var node = source; node is not null && !ReferenceEquals(node, list); node = VisualTreeHelper.GetParent(node))
        {
            if (node is ListViewItem or GridViewItem)
            {
                container = node;
                break;
            }
        }
        if (container is null) return false;
        if (list.ItemFromContainer(container) is not { } value) return false;
        e.Handled = true;
        item = value;
        return true;
    }
}
