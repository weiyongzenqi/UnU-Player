using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using UnUPlayer.App.Library;
using UnUPlayer.App.Services;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private Action? _cancelLibraryPlayback;

    private void CancelPendingLibraryPlayback()
    {
        var cancel = _cancelLibraryPlayback;
        _cancelLibraryPlayback = null;
        cancel?.Invoke();
    }

    private async Task OpenLibraryEpisodeAsync(LibraryShowRecord show, LibraryEpisodeRecord episode, bool fromSchedule)
    {
        var generation = fromSchedule ? _scheduleDetailGeneration : _libraryDetailGeneration;
        var subjectId = _scheduleDetailSubjectId;
        bool IsCurrent() => !_disposed && !_hiddenToTray && !App.Instance.IsExiting && (fromSchedule
            ? IsScheduleDetailCurrent(subjectId, generation) && ReferenceEquals(show, _scheduleDetailLocalShow) &&
              _scheduleDetailLocalSeason?.Id == episode.SeasonId
            : _currentPage == "library" && _libraryDetailGeneration == generation &&
              LibraryDetailView.Visibility == Visibility.Visible && ReferenceEquals(show, _activeLibraryShow) &&
              _libraryEpisodeSeasonNumber == episode.SeasonNumber);

        if (!IsCurrent()) return;
        CancelPendingRecentWebDavOpen();
        using var cts = new CancellationTokenSource();
        var status = fromSchedule ? ScheduleDetailLocalStatusText : LibraryDetailStatusText;
        var selector = fromSchedule ? ScheduleDetailLocalSeasonCombo : LibrarySeasonCombo;
        var previous = status.Text;
        const string pending = "正在准备远程剧集…";
        void RestoreStatus()
        {
            if (IsCurrent() && status.Text == pending) status.Text = previous;
        }
        void Cancel()
        {
            RestoreStatus();
            _ = cts.CancelAsync();
        }
        void OnSeasonChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_cancelLibraryPlayback == Cancel) CancelPendingLibraryPlayback();
        }

        _cancelLibraryPlayback = Cancel;
        selector.SelectionChanged += OnSeasonChanged;
        try
        {
            if (show.SourceKind != "local") status.Text = pending;
            var playable = await LibraryPlaybackQueue.PrepareCurrentAsync(show, episode, cts.Token);
            if (cts.IsCancellationRequested || !IsCurrent()) return;
            RestoreStatus();
            _cancelLibraryPlayback = null;
            App.Instance.OpenPlayable(playable);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || !IsCurrent()) return;
            AppLog.Warn($"准备番剧播放失败：{ex.GetType().Name}");
            status.Text = "无法打开剧集，请检查来源连接或刷新番剧库。";
        }
        finally
        {
            selector.SelectionChanged -= OnSeasonChanged;
            if (_cancelLibraryPlayback == Cancel) _cancelLibraryPlayback = null;
        }
    }
}
