using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using UnUPlayer.App.Media;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class PlayerWindow
{
    private readonly List<Task> _siblingPickerTasks = [];
    private SiblingSubtitleSelection? _siblingPicker;
    private long _siblingPickerGeneration;
    private long _siblingTabToken;
    private long _siblingOptionsToken;

    private void SiblingPickerButton_Click(object sender, RoutedEventArgs args)
    {
        if (_siblingPicker is not null)
        {
            CancelSiblingPicker();
            return;
        }
        if (_closed || _ended || _session is not { IsStopping: false } session ||
            session.LoadGeneration != _siblingPickerGeneration || !HasCurrentMedia()) return;
        var request = new SiblingSubtitleSelection(_siblingPickerGeneration);
        _siblingPicker = request;
        _siblingTabToken = SubtitlePage.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, OnSiblingPickerVisibilityChanged);
        _siblingOptionsToken = PlaybackOptions.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, OnSiblingPickerVisibilityChanged);
        SiblingPickerButton.Content = "取消选择";
        SiblingPickerPanel.Visibility = Visibility.Visible;
        SiblingPickerHint.Text = "正在读取同目录字幕…";
        _siblingPickerTasks.RemoveAll(task => task.IsCompleted);
        _siblingPickerTasks.Add(PickSiblingSubtitleAsync(request, session, _currentPlayable, _currentFile));
    }

    // 收起选项时释放未选定文件的目录连接。已选定的下载仍可继续，切集时会取消。
    private void OnSiblingPickerVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        if (!_closed && _siblingPicker is { IsSelected: false } &&
            (SubtitlePage.Visibility != Visibility.Visible || PlaybackOptions.Visibility != Visibility.Visible))
            CancelSiblingPicker();
    }

    private void CancelSiblingPicker()
    {
        if (_siblingPicker is not { } request) return;
        _siblingPicker = null;
        request.Cancel();
        SubtitlePage.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _siblingTabToken);
        PlaybackOptions.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _siblingOptionsToken);
        if (_closed) return;
        SiblingPickerButton.Content = "从同目录选择";
        SiblingPickerPanel.Visibility = Visibility.Collapsed;
        SiblingPickerList.ItemsSource = null;
    }

    private void SiblingPickerList_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is SiblingSubtitleCandidate candidate) SelectSiblingCandidate(candidate);
    }

    private void SiblingPickerList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is ListViewBase list &&
            ListKeyboardActivation.TryGetActivatedItem(list, e, out var item) &&
            item is SiblingSubtitleCandidate candidate)
        {
            SelectSiblingCandidate(candidate);
        }
    }

    private void SelectSiblingCandidate(SiblingSubtitleCandidate candidate)
    {
        if (_closed || _ended || _session is not { IsStopping: false } session ||
            _siblingPicker?.TrySelect(session.LoadGeneration, candidate) != true) return;
        CancelAutomaticSiblingLoading();
        SiblingPickerList.ItemsSource = null;
        SiblingPickerHint.Text = candidate.IsRemote ? "正在下载字幕…" : "正在加载字幕…";
    }

    private async Task PickSiblingSubtitleAsync(
        SiblingSubtitleSelection request, PlayerSession session, PlayableMedia? playable, string? file)
    {
        bool Current() => !_closed && !_ended && !session.IsStopping && ReferenceEquals(session, _session) &&
            ReferenceEquals(request, _siblingPicker) && request.IsCurrent(session.LoadGeneration);
        var token = request.Token;
        SiblingSubtitleLoader? loader = null;
        try
        {
            // 同一个来源实例从列举持有到物化，避免用户选择期间连接配置变更导致下载自其他服务器。
            var candidates = await Task.Run(async () =>
            {
                loader = playable is not null
                    ? await SiblingSubtitleLoader.CreateAsync(playable, token).ConfigureAwait(false)
                    : SiblingSubtitleLoader.CreateLocal(file ?? "");
                return loader is null ? null : await loader.ListAllSubtitlesAsync(token).ConfigureAwait(false);
            }, token);
            if (!Current()) return;
            if (loader is null || candidates is null || candidates.Count == 0)
            {
                StatusText.Text = loader is null ? "无法访问视频所在目录" : "同目录没有可用字幕";
                return;
            }
            var choice = request.ChooseAsync(candidates);
            SiblingPickerHint.Text = $"共 {candidates.Count} 个字幕文件，单个文件上限 {SiblingSubtitleLoader.MaxSubtitleBytes / 1024 / 1024} MiB";
            SiblingPickerList.ItemsSource = candidates;
            var selected = await choice;
            if (!Current()) return;
            var result = await Task.Run(() => loader.MaterializeAsync(selected, token), token);
            if (!Current())
            {
                if (result is not null) QueueMaterializedSubtitleDeletion(result);
                return;
            }
            if (result is null)
            {
                StatusText.Text = "字幕不可用，请检查文件大小、权限或配套文件";
                return;
            }
            AddMaterializedSubtitle(session, session.LoadGeneration, result);
            StatusText.Text = "正在加载同目录字幕…";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (Current()) StatusText.Text = "无法读取同目录字幕，请检查连接或文件权限";
            AppLog.Warn($"手选同目录字幕失败: {ex.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(request, _siblingPicker)) CancelSiblingPicker();
            try
            {
                await request.DisposeAsync();
            }
            catch (Exception ex) { AppLog.Warn($"取消手选字幕失败: {ex.GetType().Name}"); }
            if (loader is not null)
            {
                try { await Task.Run(loader.Dispose); }
                catch (Exception ex) { AppLog.Warn($"释放手选字幕来源失败: {ex.GetType().Name}"); }
            }
        }
    }

    private void AddMaterializedSubtitle(PlayerSession session, long generation, SiblingSubtitleMaterialized materialized)
    {
        if (materialized.IsTemporary)
        {
            _externalSubtitleFiles.Add((generation, materialized.Path));
            if (!string.IsNullOrWhiteSpace(materialized.CompanionPath))
                _externalSubtitleFiles.Add((generation, materialized.CompanionPath));
        }
        session.AddSubtitleFile(materialized.Path, materialized.Title, select: true);
    }
}
