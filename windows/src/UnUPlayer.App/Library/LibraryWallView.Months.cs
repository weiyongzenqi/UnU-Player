using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace UnUPlayer.App.Library;

public sealed class LibraryMonthGroup(int month, IEnumerable<LibraryPosterCard> items)
    : ObservableCollection<LibraryPosterCard>(items)
{
    internal int Month => month;
    public string Label { get; } = month == 0 ? "日期未知" : $"{month / 100}-{month % 100}月";
}

public sealed partial class LibraryWallView
{
    private void MonthHeader_Changed(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is TextBlock header) header.Text = (args.NewValue as LibraryMonthGroup)?.Label ?? "";
    }

    private ScrollViewer? WallScroller()
    {
        for (DependencyObject? node = Shows.ItemsPanelRoot; node is not null && node != Shows;
             node = VisualTreeHelper.GetParent(node))
            if (node is ScrollViewer scroll) return scroll;
        return null;
    }

    // 全墙共用一个虚拟化 GridView。扫描补图时只更新受影响的分组，保留其他月份的容器和滚动位置。
    private void ApplyMonthGroups(bool consecutive)
    {
        _displayed = null;
        var groups = _state.Months;
        // 收藏筛选跨越多个大分组时，逐一替换会让同一批容器在一次布局中反复进出回收队列。
        // 对整页重排只提交最后一个视图，扫描更新和分组内的小改动仍保留当前滚动位置。
        if (_months is null || !_scanning && _months.Count > 0 &&
            groups.Count(group => group.Edits is null) > 1)
        {
            _months = new(groups.Select(g => new LibraryMonthGroup(g.Month, g.Cards)));
            _grouped = new CollectionViewSource { IsSourceGrouped = true, Source = _months };
            Shows.ItemsSource = _grouped.View;
            return;
        }
        // WinUI 会锚定旧首项，导致新月份插到视口上方。只在更新前确实置顶、且旧首项
        // 仍在列表中但向后移动时指定新首项。稍微滚动过的视口仍由系统保持原位置。
        var keepTop = _active && _scanning && _returnAnchor is null &&
            _months.Count > 0 && _months[0].Count > 0 && groups.Count > 0 &&
            _months[0][0].Summary.Id != groups[0].Cards[0].Summary.Id &&
            WallScroller() is { VerticalOffset: <= 0.5 } &&
            (groups[0].Month > _months[0].Month || groups[0].Month == _months[0].Month &&
                groups[0].Cards.Skip(1).Any(card => card.Summary.Id == _months[0][0].Summary.Id));
        var i = 0;
        foreach (var group in groups)
        {
            while (i < _months.Count && _months[i].Month > group.Month) _months.RemoveAt(i);
            if (i >= _months.Count || _months[i].Month != group.Month)
                _months.Insert(i, new(group.Month, group.Cards));
            else
            {
                var current = _months[i];
                if (consecutive && group.Edits is { } edits)
                {
                    foreach (var edit in edits)
                    {
                        if (edit.Card is null) current.RemoveAt(edit.Index);
                        else if (edit.Replace) current[edit.Index] = edit.Card;
                        else current.Insert(edit.Index, edit.Card);
                    }
                }
                else _months[i] = new(group.Month, group.Cards);
            }
            i++;
        }
        while (_months.Count > i) _months.RemoveAt(_months.Count - 1);
        // 在这次集合变动里交给原生布局，不强刷布局，也不跨帧派发可能覆盖用户输入的滚动。
        if (keepTop) Shows.ScrollIntoView(groups[0].Cards[0], ScrollIntoViewAlignment.Leading);
    }
}
