using Microsoft.UI.Xaml;
using UnUPlayer.App.Data;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private LibraryPresentation? _libraryPresentation;
    private bool _changingLibraryPreference;

    private void UpdateLibraryPreferenceButtons()
    {
        var favorite = _libraryPresentation?.Favorite == true;
        var label = favorite ? "取消收藏此条目" : "收藏此条目";
        LibraryFavoriteIcon.Glyph = favorite ? "\uE735" : "\uE734";
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(LibraryFavoriteButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LibraryFavoriteButton, label);
        LibraryHiddenMenu.Text = _libraryPresentation?.Hidden == true ? "恢复到海报墙" : "隐藏此条目";
        LibraryHiddenMenu.IsEnabled = LibraryFavoriteButton.IsEnabled =
            !_changingLibraryPreference && !_libraryMaintenanceBusy;
    }

    private async void LibraryFavorite_Click(object sender, RoutedEventArgs e) =>
        await ChangeLibraryPreferenceAsync(LibraryPreference.Favorite);

    private async void LibraryHidden_Click(object sender, RoutedEventArgs e) =>
        await ChangeLibraryPreferenceAsync(LibraryPreference.Hidden);

    private async Task ChangeLibraryPreferenceAsync(LibraryPreference field)
    {
        if (_changingLibraryPreference || _libraryMaintenanceBusy || _activeLibraryShow is not { IsScanPreview: false } show ||
            _libraryPresentation is not { } state) return;
        var generation = _libraryDetailGeneration;
        var value = !(field == LibraryPreference.Hidden ? state.Hidden : state.Favorite);
        _changingLibraryPreference = true;
        UpdateLibraryPreferenceButtons();
        try
        {
            var saved = await Task.Run(() => SourcesStore.SetLibraryPreference(
                [new(show.Id, show.LibraryId, show.ShowPath)], field, value));
            if (_disposed) return;
            if (LibraryListVisible) { await RefreshLibraryAsync(); return; }
            if (generation != _libraryDetailGeneration || _activeLibraryShow?.Id != show.Id)
            {
                if (_hiddenToTray) _libraryRefreshPendingOnShow = true;
                return;
            }
            if (!saved) { LibraryDetailStatusText.Text = "节目已变更，请返回海报墙刷新。"; return; }
            if (field == LibraryPreference.Hidden)
            {
                _pendingScanNotice = value ? "已隐藏此条目，可在筛选中的「已隐藏」恢复。" : "已恢复到海报墙。";
                ReturnToLibraryWall();
            }
            else _libraryPresentation = state with { Favorite = value };
        }
        catch (Exception ex)
        {
            AppLog.Warn($"保存节目显示偏好失败（{ex.GetType().Name}）");
            if (!_disposed && generation == _libraryDetailGeneration) LibraryDetailStatusText.Text = "保存失败，请重试。";
        }
        finally
        {
            _changingLibraryPreference = false;
            if (!_disposed) UpdateLibraryPreferenceButtons();
        }
    }
}
