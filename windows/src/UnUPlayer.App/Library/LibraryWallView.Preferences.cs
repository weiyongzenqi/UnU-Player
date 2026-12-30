using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using UnUPlayer.App.Data;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

public sealed partial class LibraryWallView
{
    private bool _savingPreference;

    private void Shelf_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        void Add(LibraryShelf shelf, string text)
        {
            var item = new ToggleMenuFlyoutItem { IsChecked = shelf == _state.Shelf, Text = text };
            item.Click += async (_, _) => await ChangeShelfAsync(shelf);
            menu.Items.Add(item);
        }
        Add(LibraryShelf.All, "全部番剧");
        Add(LibraryShelf.Favorites, $"我的收藏   {_state.FavoriteCount}");
        Add(LibraryShelf.Hidden, $"已隐藏   {_state.HiddenCount}");
        menu.ShowAt(ShelfButton);
    }

    private async Task ChangeShelfAsync(LibraryShelf shelf)
    {
        if (!_active) return;
        _returnAnchor = null;
        if (await _state.ChangeShelfAsync(shelf)) ApplyItems();
    }

    private void Card_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (!_active || sender is not FrameworkElement { DataContext: LibraryPosterCard card } element ||
            card.Summary.IsScanPreview) return;
        var menu = new MenuFlyout();
        void Add(string text, LibraryPreference field, bool value)
        {
            var item = new MenuFlyoutItem { Text = text + (card.Parts is null ? "" : "（全部分段）") };
            item.Click += async (_, _) => await SavePreferenceAsync(card, field, value);
            menu.Items.Add(item);
        }
        Add(card.Summary.IsFavorite ? "取消收藏" : "加入收藏", LibraryPreference.Favorite, !card.Summary.IsFavorite);
        Add(card.Summary.IsHidden ? "恢复到海报墙" : "隐藏", LibraryPreference.Hidden, !card.Summary.IsHidden);
        args.Handled = true;
        if (args.TryGetPosition(element, out var point)) menu.ShowAt(element, point);
        else menu.ShowAt(element);
    }

    private async Task SavePreferenceAsync(LibraryPosterCard card, LibraryPreference field, bool value)
    {
        if (_savingPreference || !_active || !_state.Items.Contains(card)) return;
        _savingPreference = true;
        try
        {
            var rows = (card.Parts ?? [card.Summary]).Select(s => new LibraryEntryKey(s.Id, s.LibraryId, s.ShowPath!)).ToArray();
            var saved = await Task.Run(() => SourcesStore.SetLibraryPreference(rows, field, value));
            if (_active) await RefreshAsync(!saved ? "节目已变更，已刷新海报墙。" :
                field == LibraryPreference.Hidden && value ? "已隐藏，可通过筛选中的「已隐藏」恢复。" : null);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"更改海报标记失败（{ex.GetType().Name}）");
            if (_active) { _state.Notice = "保存失败，请重试。"; UpdateStatus(); }
        }
        finally { _savingPreference = false; }
    }
}
