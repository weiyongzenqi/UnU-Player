using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using UnUPlayer.App.Library;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;
using Windows.Storage.Streams;

namespace UnUPlayer.App;

public sealed partial class MainWindow
{
    private const int MaxRenderedReplies = 200;
    private const int EpisodeCommentBatchSize = 20;
    private const int CollapsedEpisodeReplyCount = 3;

    private enum LibraryEpisodeViewState
    {
        None,
        IndexLoading,
        IndexError,
        Unavailable,
        CommentsLoading,
        CommentsLoaded,
        CommentsError,
    }

    private readonly BangumiCommentAccumulator _libraryComments = new();
    private readonly BangumiTopicAccumulator _libraryTopics = new();
    private readonly BangumiReviewAccumulator _libraryReviews = new();
    private readonly OverlayBackgroundSuppression<Control> _libraryCommunitySuppression = new();
    private BangumiCommunityTab _libraryCommunityTab = BangumiCommunityTab.Comments;
    private BangumiCommunityHost _libraryCommunityHost = BangumiCommunityHost.Library;
    private long _libraryCommunitySubjectId;
    private string _libraryCommunityShowTitle = string.Empty;
    private int _libraryCommentsGeneration;
    private CancellationTokenSource? _libraryCommentsCts;
    private bool _libraryCommentsLoading;
    private int _libraryTopicsGeneration;
    private CancellationTokenSource? _libraryTopicsCts;
    private bool _libraryTopicsLoading;
    private long _libraryTopicDetailId;
    private string _libraryTopicDetailTitle = string.Empty;
    private BangumiTopicDetail? _libraryTopicDetail;
    private IReadOnlyList<BangumiTopicReplyNode> _libraryTopicTree = [];
    private double _libraryTopicListScrollOffset;
    private int _libraryReviewsGeneration;
    private CancellationTokenSource? _libraryReviewsCts;
    private bool _libraryReviewsLoading;
    private long _libraryReviewDetailId;
    private string _libraryReviewDetailTitle = string.Empty;
    private BangumiReviewDetail? _libraryReviewDetail;
    private IReadOnlyList<BangumiTopicReplyNode> _libraryReviewTree = [];
    private double _libraryReviewListScrollOffset;
    private LibrarySeasonRecord? _libraryCommunitySeason;
    private int _libraryCommunityBangumiOffset;
    private int _libraryEpisodesGeneration;
    private CancellationTokenSource? _libraryEpisodesCts;
    private bool _libraryEpisodesLoading;
    private bool _libraryEpisodeIndexLoaded;
    private long _libraryEpisodeCommentEpisodeId;
    private CommunityEpisodeChoice[] _libraryEpisodePickerItems = [];
    private IReadOnlyList<BangumiEpisodeCommentThread> _libraryEpisodeThreads = [];
    private int _libraryEpisodeShownCount;
    private readonly HashSet<long> _libraryExpandedEpisodeThreads = [];
    private readonly Dictionary<long, Button> _libraryEpisodeReplyToggleButtons = new();
    private LibraryEpisodeViewState _libraryEpisodeViewState = LibraryEpisodeViewState.None;
    private string _libraryEpisodeMessage = string.Empty;
    private BangumiAvatarCache? _libraryAvatarCache;
    private CancellationTokenSource? _libraryImageCts;
    private int _libraryImageGeneration;

    private bool IsBangumiCommunityHostActive(BangumiCommunityHost host) =>
        !_hiddenToTray &&
        !App.Instance.IsExiting &&
        _currentPage == BangumiCommunityNavigation.HostPageName(host);

    private bool IsLibraryCommunityHostActive() =>
        IsBangumiCommunityHostActive(_libraryCommunityHost);

    private void LibraryCommunityButton_Click(object sender, RoutedEventArgs e)
    {
        var show = _activeLibraryShow;
        if (show is null) return;
        var season = ResolveCurrentLibrarySeason(show);
        var subjectId = LibrarySeasonBangumiLinkPolicy.EffectiveSubjectId(show, season);
        if (subjectId is not > 0) return;
        if (!SettingsStore.Current.Library.RecognizeAnime)
        {
            LibraryDetailStatusText.Text = "已在设置中关闭番剧识别与在线刮削，请先在「设置 → 番剧识别与在线刮削」开启。";
            return;
        }
        OpenLibraryCommunity(show, season, subjectId.Value, BangumiCommunityTab.Comments);
    }

    private void UpdateLibraryCommunityButtonState()
    {
        if (_disposed) return;
        var show = _activeLibraryShow;
        var allow = show is { IsScanPreview: false } && !_libraryMaintenanceBusy && !_libraryScrapeBusy &&
            !_changingLibraryPreference && LibraryCommunityOverlay.Visibility != Visibility.Visible;
        LibraryCommunityButton.IsEnabled = allow &&
            LibrarySeasonBangumiLinkPolicy.EffectiveSubjectId(show!, ResolveCurrentLibrarySeason(show!)) is > 0;
    }

    private LibrarySeasonRecord? ResolveCurrentLibrarySeason(LibraryShowRecord show)
    {
        if (LibrarySeasonCombo.SelectedItem is ComboBoxItem { Tag: int selectedNumber })
        {
            var selectedSeason = show.Seasons.FirstOrDefault(season => season.SeasonNumber == selectedNumber);
            if (selectedSeason is not null) return selectedSeason;
        }
        return show.Seasons.Count > 0 ? show.Seasons[0] : null;
    }

    private void OpenLibraryCommunity(
        LibraryShowRecord show,
        LibrarySeasonRecord? season,
        long subjectId,
        BangumiCommunityTab tab) =>
        OpenLibraryCommunityCore(BangumiCommunityHost.Library, show.Title, season, subjectId, tab);

    private void OpenScheduleCommunity(long subjectId, string title, BangumiCommunityTab tab)
    {
        if (subjectId <= 0) return;
        OpenLibraryCommunityCore(
            BangumiCommunityHost.Schedule,
            title,
            season: null,
            subjectId,
            BangumiCommunityNavigation.ResolveInitialTab(BangumiCommunityHost.Schedule, tab));
    }

    private void OpenLibraryCommunityCore(
        BangumiCommunityHost host,
        string showTitle,
        LibrarySeasonRecord? season,
        long subjectId,
        BangumiCommunityTab requestedTab)
    {
        if (subjectId <= 0) return;
        CancelLibraryCommunityLoads();
        ResetLibraryImageLifetime();
        _libraryCommunityHost = host;
        _libraryCommunitySeason = host == BangumiCommunityHost.Library ? season : null;
        _libraryCommunityBangumiOffset = host == BangumiCommunityHost.Library ? season?.BangumiLinkOffset ?? 0 : 0;
        _libraryCommunityShowTitle = showTitle?.Trim() ?? string.Empty;
        _libraryCommunitySubjectId = subjectId;
        _libraryCommunityTab = BangumiCommunityNavigation.ResolveInitialTab(host, requestedTab);
        _libraryComments.Reset();
        _libraryTopics.Reset();
        _libraryReviews.Reset();
        ResetLibraryCommunityDetailState();
        ResetLibraryEpisodeTabState();
        LibraryCommunityEpisodesTabButton.Visibility =
            BangumiCommunityNavigation.IsTabAvailable(host, BangumiCommunityTab.Episodes)
                ? Visibility.Visible
                : Visibility.Collapsed;
        if (LibraryCommunityOverlay.Visibility != Visibility.Visible)
        {
            // 防御上一会话异常遗留的登记列表，避免旧控件在新会话中失去恢复机会。
            RestoreLibraryCommunityBackgroundControls();
        }
        LibraryCommunityOverlay.Visibility = Visibility.Visible;
        _libraryCommunitySuppression.Begin();
        ResetLibraryCommunityContentView();
        UpdateLibraryCommunityListTitle();
        StyleLibraryCommunityUi();
        SuppressLibraryCommunityBackgroundControls();
        LibraryCommunityCloseButton.Focus(FocusState.Programmatic);
        StartLibraryCommunityTabLoad();
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (LibraryCommunityOverlay.Visibility == Visibility.Visible &&
                _libraryCommunitySubjectId == subjectId &&
                _libraryCommunityHost == host &&
                IsLibraryCommunityHostActive())
            {
                LibraryCommunityCloseButton.Focus(FocusState.Programmatic);
            }
        });
    }

    private void LibraryCommunityCloseButton_Click(object sender, RoutedEventArgs e) => CloseLibraryCommunity();

    private void LibraryCommunityOverlay_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape) return;
        CloseLibraryCommunity();
        e.Handled = true;
    }

    private void LibraryCommunityBackButton_Click(object sender, RoutedEventArgs e) => ReturnToLibraryCommunityList();

    private void LibraryCommunityCommentsTabButton_Click(object sender, RoutedEventArgs e) =>
        SwitchLibraryCommunityTab(BangumiCommunityTab.Comments);

    private void LibraryCommunityTopicsTabButton_Click(object sender, RoutedEventArgs e) =>
        SwitchLibraryCommunityTab(BangumiCommunityTab.Topics);

    private void LibraryCommunityReviewsTabButton_Click(object sender, RoutedEventArgs e) =>
        SwitchLibraryCommunityTab(BangumiCommunityTab.Reviews);

    private void LibraryCommunityEpisodesTabButton_Click(object sender, RoutedEventArgs e) =>
        SwitchLibraryCommunityTab(BangumiCommunityTab.Episodes);

    private void SwitchLibraryCommunityTab(BangumiCommunityTab tab)
    {
        if (_libraryCommunitySubjectId <= 0 || LibraryCommunityOverlay.Visibility != Visibility.Visible) return;
        if (!BangumiCommunityNavigation.IsTabAvailable(_libraryCommunityHost, tab)) return;
        if (_libraryCommunityTab == tab)
        {
            if ((tab == BangumiCommunityTab.Topics && _libraryTopicDetailId > 0) ||
                (tab == BangumiCommunityTab.Reviews && _libraryReviewDetailId > 0))
            {
                ReturnToLibraryCommunityList();
            }
            return;
        }
        CancelLibraryCommunityLoads();
        ResetLibraryImageLifetime();
        _libraryCommunityTab = tab;
        _libraryComments.Reset();
        _libraryTopics.Reset();
        _libraryReviews.Reset();
        ResetLibraryCommunityDetailState();
        ResetLibraryEpisodeTabState();
        ResetLibraryCommunityContentView();
        UpdateLibraryCommunityListTitle();
        StyleLibraryCommunityUi();
        LibraryCommunityScroll.ChangeView(null, 0, null, true);
        StartLibraryCommunityTabLoad();
    }

    private void ReturnToLibraryCommunityList()
    {
        if (_libraryCommunitySubjectId <= 0 ||
            LibraryCommunityOverlay.Visibility != Visibility.Visible)
        {
            return;
        }
        if (_libraryCommunityTab == BangumiCommunityTab.Topics && _libraryTopicDetailId > 0)
        {
            var savedOffset = _libraryTopicListScrollOffset;
            CancelLibraryTopicsLoad();
            ResetLibraryImageLifetime();
            ResetLibraryTopicDetailState();
            UpdateLibraryCommunityListTitle();
            LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
            LibraryCommunityRefreshButton.IsEnabled = true;
            LibraryCommunityMoreButton.IsEnabled = true;
            UpdateLibraryTopicsUi();
            LibraryCommunityScroll.UpdateLayout();
            _ = DispatcherQueue.TryEnqueue(() =>
            {
                if (IsLibraryTopicsListVisible())
                {
                    LibraryCommunityScroll.UpdateLayout();
                    LibraryCommunityScroll.ChangeView(null, savedOffset, null, true);
                }
            });
            LibraryCommunityTopicsTabButton.Focus(FocusState.Programmatic);
            return;
        }
        if (_libraryCommunityTab == BangumiCommunityTab.Reviews && _libraryReviewDetailId > 0)
        {
            var savedOffset = _libraryReviewListScrollOffset;
            CancelLibraryReviewsLoad();
            ResetLibraryImageLifetime();
            ResetLibraryReviewDetailState();
            UpdateLibraryCommunityListTitle();
            LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
            LibraryCommunityRefreshButton.IsEnabled = true;
            LibraryCommunityMoreButton.IsEnabled = true;
            UpdateLibraryReviewsUi();
            LibraryCommunityScroll.UpdateLayout();
            _ = DispatcherQueue.TryEnqueue(() =>
            {
                if (IsLibraryReviewsListVisible())
                {
                    LibraryCommunityScroll.UpdateLayout();
                    LibraryCommunityScroll.ChangeView(null, savedOffset, null, true);
                }
            });
            LibraryCommunityReviewsTabButton.Focus(FocusState.Programmatic);
        }
    }

    private void LibraryCommunityRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_libraryCommunitySubjectId <= 0) return;
        LibraryCommunityCloseButton.Focus(FocusState.Programmatic);
        if (_libraryCommunityTab == BangumiCommunityTab.Comments)
        {
            if (_libraryCommentsLoading) return;
            ResetLibraryImageLifetime();
            CancelLibraryCommentsLoad();
            _libraryComments.Reset();
            LibraryCommunityPanel.Children.Clear();
            LibraryCommunitySummaryText.Text = string.Empty;
            LibraryCommunityStatusText.Text = string.Empty;
            LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
            _ = LoadLibraryCommentsAsync(_libraryCommunitySubjectId, 0, _libraryCommentsGeneration, replace: true);
            return;
        }
        if (_libraryCommunityTab == BangumiCommunityTab.Topics)
        {
            if (_libraryTopicsLoading) return;
            ResetLibraryImageLifetime();
            if (_libraryTopicDetailId > 0)
            {
                var topicId = _libraryTopicDetailId;
                CancelLibraryTopicsLoad();
                _libraryTopicDetail = null;
                _libraryTopicTree = [];
                LibraryCommunityPanel.Children.Clear();
                LibraryCommunitySummaryText.Text = string.Empty;
                LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
                _ = LoadLibraryTopicDetailAsync(_libraryCommunitySubjectId, topicId, _libraryTopicsGeneration);
                return;
            }
            CancelLibraryTopicsLoad();
            _libraryTopics.Reset();
            LibraryCommunityPanel.Children.Clear();
            LibraryCommunitySummaryText.Text = string.Empty;
            LibraryCommunityStatusText.Text = string.Empty;
            LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
            _ = LoadLibraryTopicsAsync(_libraryCommunitySubjectId, 0, _libraryTopicsGeneration, replace: true);
            return;
        }
        if (_libraryCommunityTab == BangumiCommunityTab.Episodes)
        {
            if (_libraryEpisodesLoading) return;
            ResetLibraryImageLifetime();
            CancelLibraryEpisodesLoad();
            if (!_libraryEpisodeIndexLoaded)
            {
                ResetLibraryEpisodeTabState();
                _ = LoadLibraryEpisodeIndexAsync(_libraryCommunitySubjectId, _libraryEpisodesGeneration);
                return;
            }
            RefreshLibraryEpisodeSelection();
            return;
        }
        if (_libraryReviewsLoading) return;
        ResetLibraryImageLifetime();
        if (_libraryReviewDetailId > 0)
        {
            var blogId = _libraryReviewDetailId;
            CancelLibraryReviewsLoad();
            _libraryReviewDetail = null;
            _libraryReviewTree = [];
            LibraryCommunityPanel.Children.Clear();
            LibraryCommunitySummaryText.Text = string.Empty;
            LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
            _ = LoadLibraryReviewDetailAsync(_libraryCommunitySubjectId, blogId, _libraryReviewsGeneration);
            return;
        }
        CancelLibraryReviewsLoad();
        _libraryReviews.Reset();
        LibraryCommunityPanel.Children.Clear();
        LibraryCommunitySummaryText.Text = string.Empty;
        LibraryCommunityStatusText.Text = string.Empty;
        LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
        _ = LoadLibraryReviewsAsync(_libraryCommunitySubjectId, 0, _libraryReviewsGeneration, replace: true);
    }

    private void LibraryCommunityMoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (_libraryCommunitySubjectId <= 0) return;
        if (_libraryCommunityTab == BangumiCommunityTab.Comments)
        {
            if (_libraryCommentsLoading || !_libraryComments.HasMore) return;
            LibraryCommunityCloseButton.Focus(FocusState.Programmatic);
            _ = LoadLibraryCommentsAsync(
                _libraryCommunitySubjectId,
                _libraryComments.NextOffset,
                _libraryCommentsGeneration,
                replace: false);
            return;
        }
        if (_libraryCommunityTab == BangumiCommunityTab.Topics)
        {
            if (_libraryTopicsLoading || _libraryTopicDetailId > 0 || !_libraryTopics.HasMore) return;
            LibraryCommunityCloseButton.Focus(FocusState.Programmatic);
            _ = LoadLibraryTopicsAsync(
                _libraryCommunitySubjectId,
                _libraryTopics.NextOffset,
                _libraryTopicsGeneration,
                replace: false);
            return;
        }
        if (_libraryCommunityTab == BangumiCommunityTab.Episodes)
        {
            if (_libraryEpisodesLoading || _libraryEpisodeShownCount >= _libraryEpisodeThreads.Count) return;
            LibraryCommunityCloseButton.Focus(FocusState.Programmatic);
            var savedOffset = LibraryCommunityScroll.VerticalOffset;
            var episodeId = _libraryEpisodeCommentEpisodeId;
            var generation = _libraryEpisodesGeneration;
            _libraryEpisodeShownCount = Math.Min(
                _libraryEpisodeShownCount + EpisodeCommentBatchSize,
                _libraryEpisodeThreads.Count);
            RenderLibraryEpisodeComments();
            LibraryCommunityScroll.UpdateLayout();
            _ = DispatcherQueue.TryEnqueue(() =>
            {
                if (_libraryCommunityTab == BangumiCommunityTab.Episodes &&
                    LibraryCommunityOverlay.Visibility == Visibility.Visible &&
                    IsLibraryCommunityHostActive() &&
                    _libraryEpisodeCommentEpisodeId == episodeId &&
                    _libraryEpisodesGeneration == generation)
                {
                    LibraryCommunityScroll.UpdateLayout();
                    LibraryCommunityScroll.ChangeView(null, savedOffset, null, true);
                }
            });
            return;
        }
        if (_libraryReviewsLoading || _libraryReviewDetailId > 0 || !_libraryReviews.HasMore) return;
        LibraryCommunityCloseButton.Focus(FocusState.Programmatic);
        _ = LoadLibraryReviewsAsync(
            _libraryCommunitySubjectId,
            _libraryReviews.NextOffset,
            _libraryReviewsGeneration,
            replace: false);
    }

    private void CloseLibraryCommunity(bool restoreFocus = true)
    {
        var wasVisible = LibraryCommunityOverlay.Visibility == Visibility.Visible;
        var host = _libraryCommunityHost;
        CancelLibraryCommunityLoads();
        _libraryCommunitySeason = null;
        _libraryCommunityBangumiOffset = 0;
        _libraryCommunitySubjectId = 0;
        _libraryCommunityShowTitle = string.Empty;
        _libraryCommunityTab = BangumiCommunityTab.Comments;
        _libraryCommunityHost = BangumiCommunityHost.Library;
        _libraryComments.Reset();
        _libraryTopics.Reset();
        _libraryReviews.Reset();
        ResetLibraryCommunityDetailState();
        ResetLibraryEpisodeTabState();
        RestoreLibraryCommunityBackgroundControls();
        LibraryCommunityOverlay.Visibility = Visibility.Collapsed;
        ResetLibraryCommunityContentView();
        LibraryCommunityTitle.Text = string.Empty;
        if (wasVisible && host == BangumiCommunityHost.Library)
        {
            SetLibraryScrapeButtonsEnabled(!_libraryScrapeBusy);
            LibraryWall.CanScan = !_libraryScanning && _libraryLocalRemoving == 0;
        }
        if (!restoreFocus || !wasVisible) return;
        if (host == BangumiCommunityHost.Schedule)
        {
            if (IsBangumiCommunityHostActive(BangumiCommunityHost.Schedule) &&
                ScheduleDetailOverlay.Visibility == Visibility.Visible)
            {
                if (ScheduleDetailCommunityButton.IsEnabled &&
                    ScheduleDetailCommunityButton.XamlRoot is not null &&
                    ScheduleDetailCommunityButton.Focus(FocusState.Programmatic))
                {
                    return;
                }
                if (ScheduleDetailCloseButton.IsEnabled && ScheduleDetailCloseButton.XamlRoot is not null)
                {
                    ScheduleDetailCloseButton.Focus(FocusState.Programmatic);
                }
            }
            return;
        }
        if (IsBangumiCommunityHostActive(BangumiCommunityHost.Library) &&
            LibraryDetailView.Visibility == Visibility.Visible &&
            LibraryCommunityButton.IsEnabled)
        {
            LibraryCommunityButton.Focus(FocusState.Programmatic);
        }
    }

    private void ResetLibraryCommunityContentView()
    {
        LibraryCommunityPanel.Children.Clear();
        LibraryCommunitySummaryText.Text = string.Empty;
        LibraryCommunityStatusText.Text = string.Empty;
        LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
        LibraryCommunityMoreButton.IsEnabled = true;
        LibraryCommunityRefreshButton.IsEnabled = true;
        LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
        LibraryCommunityEpisodeCombo.Visibility = Visibility.Collapsed;
    }

    private void ResetLibraryEpisodeTabState()
    {
        ResetLibraryEpisodeCommentsState();
        _libraryEpisodeIndexLoaded = false;
        _libraryEpisodePickerItems = [];
        _librarySyncingUi = true;
        try
        {
            LibraryCommunityEpisodeCombo.ItemsSource = null;
            LibraryCommunityEpisodeCombo.SelectedIndex = -1;
        }
        finally
        {
            _librarySyncingUi = false;
        }
        LibraryCommunityEpisodeCombo.IsEnabled = true;
        LibraryCommunityEpisodeCombo.Visibility = Visibility.Collapsed;
    }

    private void ResetLibraryEpisodeCommentsState()
    {
        _libraryEpisodeCommentEpisodeId = 0;
        _libraryEpisodeThreads = [];
        _libraryEpisodeShownCount = 0;
        _libraryExpandedEpisodeThreads.Clear();
        _libraryEpisodeReplyToggleButtons.Clear();
        _libraryEpisodeViewState = LibraryEpisodeViewState.None;
        _libraryEpisodeMessage = string.Empty;
    }

    private void ResetLibraryCommunityDetailState()
    {
        ResetLibraryTopicDetailState();
        ResetLibraryReviewDetailState();
    }

    private void ResetLibraryTopicDetailState()
    {
        _libraryTopicDetailId = 0;
        _libraryTopicDetailTitle = string.Empty;
        _libraryTopicDetail = null;
        _libraryTopicTree = [];
        _libraryTopicListScrollOffset = 0;
    }

    private void ResetLibraryReviewDetailState()
    {
        _libraryReviewDetailId = 0;
        _libraryReviewDetailTitle = string.Empty;
        _libraryReviewDetail = null;
        _libraryReviewTree = [];
        _libraryReviewListScrollOffset = 0;
    }

    private void UpdateLibraryCommunityListTitle()
    {
        LibraryCommunityTitle.Text = BangumiCommunityNavigation.BuildTitle(
            _libraryCommunityTab,
            _libraryCommunityShowTitle);
    }

    private void StartLibraryCommunityTabLoad()
    {
        if (_libraryCommunitySubjectId <= 0) return;
        if (_libraryCommunityTab == BangumiCommunityTab.Comments)
        {
            _ = LoadLibraryCommentsAsync(_libraryCommunitySubjectId, 0, _libraryCommentsGeneration, replace: true);
        }
        else if (_libraryCommunityTab == BangumiCommunityTab.Topics)
        {
            _ = LoadLibraryTopicsAsync(_libraryCommunitySubjectId, 0, _libraryTopicsGeneration, replace: true);
        }
        else if (_libraryCommunityTab == BangumiCommunityTab.Reviews)
        {
            _ = LoadLibraryReviewsAsync(_libraryCommunitySubjectId, 0, _libraryReviewsGeneration, replace: true);
        }
        else
        {
            _ = LoadLibraryEpisodeIndexAsync(_libraryCommunitySubjectId, _libraryEpisodesGeneration);
        }
    }

    private void SuppressLibraryCommunityBackgroundControls()
    {
        SuppressLibraryCommunityBackgroundControlsIn(RootGrid);
    }

    private void SuppressLibraryCommunityBackgroundControlsIn(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (ReferenceEquals(child, LibraryCommunityOverlay) || ReferenceEquals(child, ImageViewer)) continue;
            if (child is Control control &&
                control.IsEnabled &&
                _libraryCommunitySuppression.Track(control))
            {
                // 幂等：即使之前已登记，异步回调重新启用后也必须再次禁用。
                control.IsEnabled = false;
            }
            SuppressLibraryCommunityBackgroundControlsIn(child);
        }
    }

    private void ApplyLibraryCommunityBackgroundEnabled(Control control, bool desiredEnabled)
    {
        var action = _libraryCommunitySuppression.Apply(control, desiredEnabled);
        control.IsEnabled = action == BackgroundControlAction.SetDesiredState && desiredEnabled;
    }

    private void ForgetLibraryCommunityBackgroundControls(Panel panel)
    {
        foreach (var child in panel.Children)
        {
            if (child is Control control)
            {
                _libraryCommunitySuppression.Forget(control);
            }
        }
    }

    private void ReapplyLibraryCommunityBackgroundSuppressionIfOpen()
    {
        if (LibraryCommunityOverlay.Visibility == Visibility.Visible)
        {
            SuppressLibraryCommunityBackgroundControls();
        }
    }

    private void RestoreLibraryCommunityBackgroundControls()
    {
        foreach (var control in _libraryCommunitySuppression.End())
        {
            control.IsEnabled = true;
        }
    }

    private void CancelLibraryCommunityLoads()
    {
        CancelLibraryCommentsLoad();
        CancelLibraryTopicsLoad();
        CancelLibraryReviewsLoad();
        CancelLibraryEpisodesLoad();
        CancelLibraryImageLoads();
    }

    private void CancelLibraryImageLoads()
    {
        _libraryImageGeneration++;
        var cts = _libraryImageCts;
        _libraryImageCts = null;
        ReleaseLibraryAvatarCts(cts);
    }

    private void ResetLibraryImageLifetime()
    {
        _libraryImageGeneration++;
        var previous = _libraryImageCts;
        _libraryImageCts = new CancellationTokenSource();
        ReleaseLibraryAvatarCts(previous);
    }

    private static void ReleaseLibraryAvatarCts(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        cts.Dispose();
    }

    private void CancelLibraryCommentsLoad()
    {
        _libraryCommentsGeneration++;
        _libraryCommentsLoading = false;
        var cts = _libraryCommentsCts;
        _libraryCommentsCts = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void CancelLibraryTopicsLoad()
    {
        _libraryTopicsGeneration++;
        _libraryTopicsLoading = false;
        var cts = _libraryTopicsCts;
        _libraryTopicsCts = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void CancelLibraryReviewsLoad()
    {
        _libraryReviewsGeneration++;
        _libraryReviewsLoading = false;
        var cts = _libraryReviewsCts;
        _libraryReviewsCts = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void CancelLibraryEpisodesLoad()
    {
        _libraryEpisodesGeneration++;
        _libraryEpisodesLoading = false;
        var cts = _libraryEpisodesCts;
        _libraryEpisodesCts = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool IsLibraryCommunityCurrent(long subjectId) =>
        subjectId == _libraryCommunitySubjectId &&
        LibraryCommunityOverlay.Visibility == Visibility.Visible &&
        IsLibraryCommunityHostActive();

    private bool IsLibraryCommentsCurrent(int generation, long subjectId) =>
        generation == _libraryCommentsGeneration &&
        _libraryCommunityTab == BangumiCommunityTab.Comments &&
        IsLibraryCommunityCurrent(subjectId);

    private bool IsLibraryTopicsListCurrent(int generation, long subjectId) =>
        generation == _libraryTopicsGeneration &&
        _libraryCommunityTab == BangumiCommunityTab.Topics &&
        _libraryTopicDetailId == 0 &&
        IsLibraryCommunityCurrent(subjectId);

    private bool IsLibraryTopicsListVisible() =>
        _libraryCommunityTab == BangumiCommunityTab.Topics &&
        _libraryTopicDetailId == 0 &&
        LibraryCommunityOverlay.Visibility == Visibility.Visible &&
        IsLibraryCommunityHostActive();

    private bool IsLibraryTopicDetailCurrent(int generation, long subjectId, long topicId) =>
        generation == _libraryTopicsGeneration &&
        _libraryCommunityTab == BangumiCommunityTab.Topics &&
        _libraryTopicDetailId == topicId &&
        IsLibraryCommunityCurrent(subjectId);

    private bool IsLibraryReviewsListCurrent(int generation, long subjectId) =>
        generation == _libraryReviewsGeneration &&
        _libraryCommunityTab == BangumiCommunityTab.Reviews &&
        _libraryReviewDetailId == 0 &&
        IsLibraryCommunityCurrent(subjectId);

    private bool IsLibraryReviewsListVisible() =>
        _libraryCommunityTab == BangumiCommunityTab.Reviews &&
        _libraryReviewDetailId == 0 &&
        LibraryCommunityOverlay.Visibility == Visibility.Visible &&
        IsLibraryCommunityHostActive();

    private bool IsLibraryReviewDetailCurrent(int generation, long subjectId, long blogId) =>
        generation == _libraryReviewsGeneration &&
        _libraryCommunityTab == BangumiCommunityTab.Reviews &&
        _libraryReviewDetailId == blogId &&
        IsLibraryCommunityCurrent(subjectId);

    private bool IsLibraryEpisodeTabCurrent(int generation, long subjectId) =>
        generation == _libraryEpisodesGeneration &&
        _libraryCommunityTab == BangumiCommunityTab.Episodes &&
        IsLibraryCommunityCurrent(subjectId);

    private bool IsLibraryEpisodeCommentsCurrent(int generation, long subjectId, long episodeId) =>
        IsLibraryEpisodeTabCurrent(generation, subjectId) &&
        _libraryEpisodeCommentEpisodeId == episodeId;

    private async Task LoadLibraryCommentsAsync(long subjectId, int offset, int generation, bool replace)
    {
        if (_libraryCommentsLoading) return;
        _libraryCommentsLoading = true;
        var cts = new CancellationTokenSource();
        _libraryCommentsCts = cts;
        LibraryCommunityRefreshButton.IsEnabled = false;
        LibraryCommunityMoreButton.IsEnabled = false;
        if (replace)
        {
            LibraryCommunityStatusText.Text = "正在读取吐槽箱…";
        }
        else
        {
            LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
            LibraryCommunityStatusText.Text = "正在加载更多…";
        }
        var applied = false;
        try
        {
            using var client = new BangumiCommentClient();
            var page = await client.GetSubjectCommentsAsync(
                subjectId,
                BangumiCommentAccumulator.PageSize,
                offset,
                cts.Token);
            if (!IsLibraryCommentsCurrent(generation, subjectId) || cts.IsCancellationRequested) return;
            if (replace)
            {
                _libraryComments.Reset();
                LibraryCommunityPanel.Children.Clear();
            }
            _libraryComments.Apply(page);
            applied = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLibraryCommentsCurrent(generation, subjectId))
            {
                AppLog.Warn($"加载 Bangumi 吐槽箱失败: {ex.GetType().Name}");
                LibraryCommunityStatusText.Text = "加载失败：" + ex.Message;
                LibraryCommunityMoreButton.Visibility = _libraryComments.Comments.Count > 0 && _libraryComments.HasMore
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
        finally
        {
            if (ReferenceEquals(_libraryCommentsCts, cts)) _libraryCommentsCts = null;
            cts.Dispose();
            if (generation == _libraryCommentsGeneration)
            {
                _libraryCommentsLoading = false;
                LibraryCommunityRefreshButton.IsEnabled = true;
                LibraryCommunityMoreButton.IsEnabled = true;
                if (applied && IsLibraryCommentsCurrent(generation, subjectId))
                {
                    UpdateLibraryCommentsUi();
                    if (replace) LibraryCommunityScroll.ChangeView(null, 0, null, true);
                }
            }
        }
    }

    private async Task LoadLibraryTopicsAsync(long subjectId, int offset, int generation, bool replace)
    {
        if (_libraryTopicsLoading) return;
        _libraryTopicsLoading = true;
        var cts = new CancellationTokenSource();
        _libraryTopicsCts = cts;
        LibraryCommunityRefreshButton.IsEnabled = false;
        LibraryCommunityMoreButton.IsEnabled = false;
        if (replace)
        {
            LibraryCommunityStatusText.Text = "正在读取讨论版…";
        }
        else
        {
            LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
            LibraryCommunityStatusText.Text = "正在加载更多…";
        }
        var applied = false;
        try
        {
            using var client = new BangumiCommentClient();
            var page = await client.GetSubjectTopicsAsync(
                subjectId,
                BangumiTopicAccumulator.PageSize,
                offset,
                cts.Token);
            if (!IsLibraryTopicsListCurrent(generation, subjectId) || cts.IsCancellationRequested) return;
            if (replace)
            {
                _libraryTopics.Reset();
                LibraryCommunityPanel.Children.Clear();
            }
            _libraryTopics.Apply(page);
            applied = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLibraryTopicsListCurrent(generation, subjectId))
            {
                AppLog.Warn($"加载 Bangumi 讨论版失败: {ex.GetType().Name}");
                LibraryCommunityStatusText.Text = "加载失败：" + ex.Message;
                LibraryCommunityMoreButton.Visibility = _libraryTopics.Topics.Count > 0 && _libraryTopics.HasMore
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
        finally
        {
            if (ReferenceEquals(_libraryTopicsCts, cts)) _libraryTopicsCts = null;
            cts.Dispose();
            if (generation == _libraryTopicsGeneration)
            {
                _libraryTopicsLoading = false;
                LibraryCommunityRefreshButton.IsEnabled = true;
                LibraryCommunityMoreButton.IsEnabled = true;
                if (applied && IsLibraryTopicsListCurrent(generation, subjectId))
                {
                    UpdateLibraryTopicsUi();
                    if (replace) LibraryCommunityScroll.ChangeView(null, 0, null, true);
                }
            }
        }
    }

    private async Task LoadLibraryTopicDetailAsync(long subjectId, long topicId, int generation)
    {
        if (_libraryTopicsLoading) return;
        _libraryTopicsLoading = true;
        var cts = new CancellationTokenSource();
        _libraryTopicsCts = cts;
        LibraryCommunityRefreshButton.IsEnabled = false;
        LibraryCommunityStatusText.Text = "正在读取讨论详情…";
        var applied = false;
        try
        {
            using var client = new BangumiCommentClient();
            var detail = await client.GetTopicDetailAsync(topicId, cts.Token);
            if (!IsLibraryTopicDetailCurrent(generation, subjectId, topicId) || cts.IsCancellationRequested) return;
            var tree = detail.Replies.Count == 0
                ? Array.Empty<BangumiTopicReplyNode>()
                : await Task.Run(
                    () => BangumiTopicTree.Build(detail.Replies, detail.MainReply.Id),
                    cts.Token);
            if (!IsLibraryTopicDetailCurrent(generation, subjectId, topicId) || cts.IsCancellationRequested) return;
            _libraryTopicDetail = detail;
            _libraryTopicTree = tree;
            applied = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLibraryTopicDetailCurrent(generation, subjectId, topicId))
            {
                AppLog.Warn($"加载 Bangumi 讨论详情失败: {ex.GetType().Name}");
                LibraryCommunityStatusText.Text = "加载失败：" + ex.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_libraryTopicsCts, cts)) _libraryTopicsCts = null;
            cts.Dispose();
            if (generation == _libraryTopicsGeneration)
            {
                _libraryTopicsLoading = false;
                LibraryCommunityRefreshButton.IsEnabled = true;
                if (applied && IsLibraryTopicDetailCurrent(generation, subjectId, topicId))
                {
                    RenderLibraryTopicDetail();
                    LibraryCommunityStatusText.Text = string.Empty;
                }
            }
        }
    }

    private async Task LoadLibraryReviewsAsync(long subjectId, int offset, int generation, bool replace)
    {
        if (_libraryReviewsLoading) return;
        _libraryReviewsLoading = true;
        var cts = new CancellationTokenSource();
        _libraryReviewsCts = cts;
        LibraryCommunityRefreshButton.IsEnabled = false;
        LibraryCommunityMoreButton.IsEnabled = false;
        if (replace)
        {
            LibraryCommunityStatusText.Text = "正在读取长评…";
        }
        else
        {
            LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
            LibraryCommunityStatusText.Text = "正在加载更多…";
        }
        var applied = false;
        try
        {
            using var client = new BangumiCommentClient();
            var page = await client.GetSubjectReviewsAsync(
                subjectId,
                BangumiReviewAccumulator.PageSize,
                offset,
                cts.Token);
            if (!IsLibraryReviewsListCurrent(generation, subjectId) || cts.IsCancellationRequested) return;
            if (replace)
            {
                _libraryReviews.Reset();
                LibraryCommunityPanel.Children.Clear();
            }
            _libraryReviews.Apply(page);
            applied = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLibraryReviewsListCurrent(generation, subjectId))
            {
                AppLog.Warn($"加载 Bangumi 长评失败: {ex.GetType().Name}");
                LibraryCommunityStatusText.Text = "加载失败：" + ex.Message;
                LibraryCommunityMoreButton.Visibility = _libraryReviews.Reviews.Count > 0 && _libraryReviews.HasMore
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
        finally
        {
            if (ReferenceEquals(_libraryReviewsCts, cts)) _libraryReviewsCts = null;
            cts.Dispose();
            if (generation == _libraryReviewsGeneration)
            {
                _libraryReviewsLoading = false;
                LibraryCommunityRefreshButton.IsEnabled = true;
                LibraryCommunityMoreButton.IsEnabled = true;
                if (applied && IsLibraryReviewsListCurrent(generation, subjectId))
                {
                    UpdateLibraryReviewsUi();
                    if (replace) LibraryCommunityScroll.ChangeView(null, 0, null, true);
                }
            }
        }
    }

    private async Task LoadLibraryReviewDetailAsync(long subjectId, long blogId, int generation)
    {
        if (_libraryReviewsLoading) return;
        _libraryReviewsLoading = true;
        var cts = new CancellationTokenSource();
        _libraryReviewsCts = cts;
        LibraryCommunityRefreshButton.IsEnabled = false;
        LibraryCommunityStatusText.Text = "正在读取长评详情…";
        var applied = false;
        try
        {
            using var client = new BangumiCommentClient();
            var detail = await client.GetReviewDetailAsync(blogId, cts.Token);
            if (!IsLibraryReviewDetailCurrent(generation, subjectId, blogId) || cts.IsCancellationRequested) return;
            var tree = detail.Replies.Count == 0
                ? Array.Empty<BangumiTopicReplyNode>()
                : await Task.Run(
                    () => BangumiTopicTree.Build(detail.Replies, BangumiTopicTree.RootParentId),
                    cts.Token);
            if (!IsLibraryReviewDetailCurrent(generation, subjectId, blogId) || cts.IsCancellationRequested) return;
            if (!string.IsNullOrWhiteSpace(detail.Title)) _libraryReviewDetailTitle = detail.Title;
            _libraryReviewDetail = detail;
            _libraryReviewTree = tree;
            applied = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLibraryReviewDetailCurrent(generation, subjectId, blogId))
            {
                AppLog.Warn($"加载 Bangumi 长评详情失败: {ex.GetType().Name}");
                LibraryCommunityStatusText.Text = "加载失败：" + ex.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_libraryReviewsCts, cts)) _libraryReviewsCts = null;
            cts.Dispose();
            if (generation == _libraryReviewsGeneration)
            {
                _libraryReviewsLoading = false;
                LibraryCommunityRefreshButton.IsEnabled = true;
                if (applied && IsLibraryReviewDetailCurrent(generation, subjectId, blogId))
                {
                    RenderLibraryReviewDetail();
                    LibraryCommunityStatusText.Text = string.Empty;
                }
            }
        }
    }

    private async Task LoadLibraryEpisodeIndexAsync(long subjectId, int generation)
    {
        if (_libraryEpisodesLoading) return;
        ResetLibraryEpisodeCommentsState();
        _libraryEpisodesLoading = true;
        var cts = new CancellationTokenSource();
        _libraryEpisodesCts = cts;
        LibraryCommunityRefreshButton.IsEnabled = false;
        LibraryCommunityMoreButton.IsEnabled = false;
        LibraryCommunityEpisodeCombo.IsEnabled = false;
        LibraryCommunityEpisodeCombo.Visibility = Visibility.Collapsed;
        LibraryCommunityPanel.Children.Clear();
        LibraryCommunitySummaryText.Text = string.Empty;
        LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
        LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
        LibraryCommunityStatusText.Text = "正在读取 Bangumi 剧集列表…";
        _libraryEpisodeViewState = LibraryEpisodeViewState.IndexLoading;
        _libraryEpisodeMessage = string.Empty;
        var localEpisodes = _libraryCommunitySeason?.Episodes ?? [];
        var schedule = _libraryCommunityHost == BangumiCommunityHost.Schedule;
        var emptyLocal = !schedule && localEpisodes.Count == 0;
        var applied = false;
        long? selectedRemoteEpisodeId = null;
        try
        {
            if (!emptyLocal)
            {
                IReadOnlyList<BangumiScrapeEpisode> remoteEpisodes;
                if (schedule && _scheduleDetailSubjectId == subjectId && _scheduleEpisodeRequest is { } pending)
                {
                    remoteEpisodes = await pending.WaitAsync(cts.Token);
                }
                else if (schedule && _scheduleDetailSubjectId == subjectId && _scheduleDetailEpisodesLoaded &&
                    !_scheduleDetailEpisodesFailed && _scheduleDetailEpisodes.Count > 0)
                {
                    remoteEpisodes = _scheduleDetailEpisodes;
                }
                else
                {
                    using var client = new BangumiScrapeClient();
                    remoteEpisodes = await client.GetEpisodesAsync(subjectId, cts.Token);
                }
                if (!IsLibraryEpisodeTabCurrent(generation, subjectId) || cts.IsCancellationRequested) return;
                var offset = _libraryCommunityBangumiOffset;
                BindCommunityEpisodes(schedule
                    ? CommunityEpisodeChoice.ForSchedule(remoteEpisodes)
                    : CommunityEpisodeChoice.ForLibrary(localEpisodes, remoteEpisodes, offset));
                _libraryEpisodeIndexLoaded = _libraryEpisodePickerItems.Length > 0;
                var selected = GetSelectedLibraryEpisode();
                if (selected?.Mapping is { IsMapped: true, Episode: { } mapped })
                {
                    selectedRemoteEpisodeId = mapped.EpisodeId;
                }
                applied = true;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (IsLibraryEpisodeTabCurrent(generation, subjectId))
            {
                _libraryEpisodeMessage = "加载剧集列表失败，请稍后刷新";
                _libraryEpisodeViewState = LibraryEpisodeViewState.IndexError;
                AppLog.Warn($"加载 Bangumi 剧集列表失败: {ex.GetType().Name}");
                LibraryCommunityStatusText.Text = _libraryEpisodeMessage;
                LibraryCommunitySummaryText.Text = "单集吐槽";
            }
        }
        finally
        {
            if (ReferenceEquals(_libraryEpisodesCts, cts)) _libraryEpisodesCts = null;
            cts.Dispose();
            if (generation == _libraryEpisodesGeneration)
            {
                _libraryEpisodesLoading = false;
                LibraryCommunityRefreshButton.IsEnabled = true;
                LibraryCommunityMoreButton.IsEnabled = true;
                LibraryCommunityEpisodeCombo.IsEnabled = true;
                if (IsLibraryEpisodeTabCurrent(generation, subjectId))
                {
                    if (emptyLocal)
                    {
                        RenderLibraryEpisodeUnavailable("当前季度没有本地剧集，无法匹配 Bangumi 单集评论");
                    }
                    else if (applied)
                    {
                        if (selectedRemoteEpisodeId is long remoteEpisodeId)
                        {
                            _ = LoadLibraryEpisodeCommentsAsync(subjectId, remoteEpisodeId, generation);
                        }
                        else
                        {
                            var selected = GetSelectedLibraryEpisode();
                            var message = selected is not null
                                ? DescribeLibraryEpisodeMappingFailure(selected.Mapping.Status)
                                : schedule ? "暂无可查看评论的正片剧集，请稍后刷新"
                                    : "未找到对应的 Bangumi 正片剧集，请确认本地集号与当前条目关联";
                            RenderLibraryEpisodeUnavailable(message);
                        }
                    }
                }
            }
        }
    }

    private async Task LoadLibraryEpisodeCommentsAsync(long subjectId, long episodeId, int generation)
    {
        if (_libraryEpisodesLoading) return;
        _libraryEpisodesLoading = true;
        _libraryEpisodeCommentEpisodeId = episodeId;
        var cts = new CancellationTokenSource();
        _libraryEpisodesCts = cts;
        LibraryCommunityRefreshButton.IsEnabled = false;
        LibraryCommunityMoreButton.IsEnabled = false;
        LibraryCommunityPanel.Children.Clear();
        LibraryCommunitySummaryText.Text = string.Empty;
        LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
        LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
        LibraryCommunityStatusText.Text = "正在读取单集评论…";
        _libraryEpisodeViewState = LibraryEpisodeViewState.CommentsLoading;
        _libraryEpisodeMessage = string.Empty;
        var applied = false;
        try
        {
            using var client = new BangumiCommentClient();
            var threads = await client.GetEpisodeCommentsAsync(episodeId, cts.Token);
            if (!IsLibraryEpisodeCommentsCurrent(generation, subjectId, episodeId) || cts.IsCancellationRequested) return;
            _libraryEpisodeThreads = threads;
            _libraryEpisodeShownCount = Math.Min(threads.Count, EpisodeCommentBatchSize);
            _libraryExpandedEpisodeThreads.Clear();
            applied = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLibraryEpisodeCommentsCurrent(generation, subjectId, episodeId))
            {
                _libraryEpisodeMessage = "加载失败：" + ex.Message;
                _libraryEpisodeViewState = LibraryEpisodeViewState.CommentsError;
                AppLog.Warn($"加载 Bangumi 单集评论失败: {ex.GetType().Name}");
                LibraryCommunityStatusText.Text = _libraryEpisodeMessage;
                LibraryCommunitySummaryText.Text = "单集吐槽";
            }
        }
        finally
        {
            if (ReferenceEquals(_libraryEpisodesCts, cts)) _libraryEpisodesCts = null;
            cts.Dispose();
            if (generation == _libraryEpisodesGeneration)
            {
                _libraryEpisodesLoading = false;
                LibraryCommunityRefreshButton.IsEnabled = true;
                LibraryCommunityMoreButton.IsEnabled = true;
                if (applied && IsLibraryEpisodeCommentsCurrent(generation, subjectId, episodeId))
                {
                    _libraryEpisodeViewState = LibraryEpisodeViewState.CommentsLoaded;
                    _libraryEpisodeMessage = string.Empty;
                    RenderLibraryEpisodeComments();
                    LibraryCommunityStatusText.Text = string.Empty;
                }
            }
        }
    }

    private void RefreshLibraryEpisodeSelection()
    {
        var selected = GetSelectedLibraryEpisode();
        if (selected is null)
        {
            RenderLibraryEpisodeUnavailable("请选择剧集");
            return;
        }
        if (!selected.Mapping.IsMapped || selected.Mapping.Episode is not { } mapped)
        {
            RenderLibraryEpisodeUnavailable(DescribeLibraryEpisodeMappingFailure(selected.Mapping.Status));
            return;
        }
        ResetLibraryEpisodeCommentsState();
        LibraryCommunityPanel.Children.Clear();
        LibraryCommunitySummaryText.Text = string.Empty;
        LibraryCommunityStatusText.Text = string.Empty;
        LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
        _ = LoadLibraryEpisodeCommentsAsync(
            _libraryCommunitySubjectId,
            mapped.EpisodeId,
            _libraryEpisodesGeneration);
    }

    private void LibraryCommunityEpisodeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_librarySyncingUi ||
            _libraryCommunityTab != BangumiCommunityTab.Episodes ||
            !_libraryEpisodeIndexLoaded ||
            _libraryCommunitySubjectId <= 0 ||
            LibraryCommunityOverlay.Visibility != Visibility.Visible)
        {
            return;
        }
        CancelLibraryEpisodesLoad();
        ResetLibraryImageLifetime();
        LibraryCommunityRefreshButton.IsEnabled = true;
        LibraryCommunityMoreButton.IsEnabled = true;
        LibraryCommunityEpisodeCombo.IsEnabled = true;
        ResetLibraryEpisodeCommentsState();
        LibraryCommunityPanel.Children.Clear();
        LibraryCommunitySummaryText.Text = string.Empty;
        LibraryCommunityStatusText.Text = string.Empty;
        LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
        LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
        var selected = GetSelectedLibraryEpisode();
        if (selected is null)
        {
            RenderLibraryEpisodeUnavailable("请选择剧集");
            return;
        }
        if (!selected.Mapping.IsMapped || selected.Mapping.Episode is not { } mapped)
        {
            RenderLibraryEpisodeUnavailable(DescribeLibraryEpisodeMappingFailure(selected.Mapping.Status));
            return;
        }
        _ = LoadLibraryEpisodeCommentsAsync(
            _libraryCommunitySubjectId,
            mapped.EpisodeId,
            _libraryEpisodesGeneration);
    }

    private void BindCommunityEpisodes(CommunityEpisodeChoice[] choices)
    {
        _libraryEpisodePickerItems = choices;
        _librarySyncingUi = true;
        try
        {
            LibraryCommunityEpisodeCombo.ItemsSource = choices.Select(item => item.Label).ToArray();
            var selectedIndex = Array.FindIndex(choices, item => item.Mapping.IsMapped);
            LibraryCommunityEpisodeCombo.SelectedIndex = selectedIndex < 0 && choices.Length > 0 ? 0 : selectedIndex;
            LibraryCommunityEpisodeCombo.Visibility = choices.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _librarySyncingUi = false;
        }
    }

    private CommunityEpisodeChoice? GetSelectedLibraryEpisode()
    {
        var index = LibraryCommunityEpisodeCombo.SelectedIndex;
        return (uint)index < (uint)_libraryEpisodePickerItems.Length ? _libraryEpisodePickerItems[index] : null;
    }

    private static string DescribeLibraryEpisodeMappingFailure(BangumiEpisodeMapStatus status) => status switch
    {
        BangumiEpisodeMapStatus.Conflict => "该集匹配到多个 Bangumi 正片剧集，无法确定单集评论",
        BangumiEpisodeMapStatus.InvalidLocalEpisode => "本地集号无效，无法匹配 Bangumi 剧集",
        _ => "未找到对应的 Bangumi 正片剧集",
    };

    private void RenderLibraryEpisodeUnavailable(string message)
    {
        _libraryEpisodeViewState = LibraryEpisodeViewState.Unavailable;
        _libraryEpisodeMessage = message;
        LibraryCommunityPanel.Children.Clear();
        LibraryCommunityPanel.Children.Add(CreateLibraryCommunityEmptyText(message));
        LibraryCommunitySummaryText.Text = "单集吐槽";
        LibraryCommunityStatusText.Text = string.Empty;
        LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
        LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
    }

    private void RenderLibraryEpisodeView()
    {
        LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
        switch (_libraryEpisodeViewState)
        {
            case LibraryEpisodeViewState.IndexLoading:
                LibraryCommunityPanel.Children.Clear();
                LibraryCommunitySummaryText.Text = string.Empty;
                LibraryCommunityStatusText.Text = "正在读取 Bangumi 剧集列表…";
                LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
                break;
            case LibraryEpisodeViewState.CommentsLoading:
                LibraryCommunityPanel.Children.Clear();
                LibraryCommunitySummaryText.Text = string.Empty;
                LibraryCommunityStatusText.Text = "正在读取单集评论…";
                LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
                break;
            case LibraryEpisodeViewState.IndexError:
            case LibraryEpisodeViewState.CommentsError:
                LibraryCommunityPanel.Children.Clear();
                LibraryCommunitySummaryText.Text = "单集吐槽";
                LibraryCommunityStatusText.Text = _libraryEpisodeMessage;
                LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
                break;
            case LibraryEpisodeViewState.Unavailable:
                RenderLibraryEpisodeUnavailable(_libraryEpisodeMessage);
                break;
            case LibraryEpisodeViewState.CommentsLoaded:
                LibraryCommunityStatusText.Text = string.Empty;
                RenderLibraryEpisodeComments();
                break;
            default:
                LibraryCommunityPanel.Children.Clear();
                LibraryCommunitySummaryText.Text = string.Empty;
                LibraryCommunityStatusText.Text = string.Empty;
                LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void UpdateLibraryCommentsUi()
    {
        RenderLibraryComments();
        var loaded = _libraryComments.Comments.Count;
        var total = _libraryComments.Total;
        if (loaded == 0)
        {
            if (total <= 0)
            {
                LibraryCommunitySummaryText.Text = "暂无吐槽";
            }
            else
            {
                LibraryCommunitySummaryText.Text = _libraryComments.HasMore
                    ? $"共 {total} 条吐槽"
                    : $"共 {total} 条吐槽 · 暂无可显示内容";
            }
        }
        else if (total <= loaded)
        {
            LibraryCommunitySummaryText.Text = $"共 {loaded} 条吐槽";
        }
        else if (!_libraryComments.HasMore)
        {
            LibraryCommunitySummaryText.Text = loaded >= BangumiCommentAccumulator.MaxLoadedComments
                ? $"共 {total} 条吐槽 · 已显示前 {loaded} 条"
                : $"共 {total} 条吐槽 · 已显示 {loaded} 条";
        }
        else
        {
            LibraryCommunitySummaryText.Text = $"共 {total} 条吐槽 · 已加载 {loaded} 条";
        }
        LibraryCommunityStatusText.Text = string.Empty;
        LibraryCommunityMoreButton.Visibility = _libraryComments.HasMore ? Visibility.Visible : Visibility.Collapsed;
        LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
    }

    private void UpdateLibraryTopicsUi()
    {
        RenderLibraryTopicsList();
        var loaded = _libraryTopics.Topics.Count;
        var total = _libraryTopics.Total;
        if (loaded == 0)
        {
            if (total <= 0)
            {
                LibraryCommunitySummaryText.Text = "暂无讨论";
            }
            else
            {
                LibraryCommunitySummaryText.Text = _libraryTopics.HasMore
                    ? $"共 {total} 条讨论"
                    : $"共 {total} 条讨论 · 暂无可显示内容";
            }
        }
        else if (total <= loaded)
        {
            LibraryCommunitySummaryText.Text = $"共 {loaded} 条讨论";
        }
        else if (!_libraryTopics.HasMore)
        {
            LibraryCommunitySummaryText.Text = loaded >= BangumiTopicAccumulator.MaxLoadedTopics
                ? $"共 {total} 条讨论 · 已显示前 {loaded} 条"
                : $"共 {total} 条讨论 · 已显示 {loaded} 条";
        }
        else
        {
            LibraryCommunitySummaryText.Text = $"共 {total} 条讨论 · 已加载 {loaded} 条";
        }
        LibraryCommunityStatusText.Text = string.Empty;
        LibraryCommunityMoreButton.Visibility = _libraryTopics.HasMore ? Visibility.Visible : Visibility.Collapsed;
        LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
    }

    private void UpdateLibraryReviewsUi()
    {
        RenderLibraryReviewsList();
        var loaded = _libraryReviews.Reviews.Count;
        var total = _libraryReviews.Total;
        if (loaded == 0)
        {
            if (total <= 0)
            {
                LibraryCommunitySummaryText.Text = "暂无长评";
            }
            else
            {
                LibraryCommunitySummaryText.Text = _libraryReviews.HasMore
                    ? $"共 {total} 条长评"
                    : $"共 {total} 条长评 · 暂无可显示内容";
            }
        }
        else if (total <= loaded)
        {
            LibraryCommunitySummaryText.Text = $"共 {loaded} 条长评";
        }
        else if (!_libraryReviews.HasMore)
        {
            LibraryCommunitySummaryText.Text = loaded >= BangumiReviewAccumulator.MaxLoadedReviews
                ? $"共 {total} 条长评 · 已显示前 {loaded} 条"
                : $"共 {total} 条长评 · 已显示 {loaded} 条";
        }
        else
        {
            LibraryCommunitySummaryText.Text = $"共 {total} 条长评 · 已加载 {loaded} 条";
        }
        LibraryCommunityStatusText.Text = string.Empty;
        LibraryCommunityMoreButton.Visibility = _libraryReviews.HasMore ? Visibility.Visible : Visibility.Collapsed;
        LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
    }

    private void RenderLibraryCommunity()
    {
        if (LibraryCommunityOverlay.Visibility != Visibility.Visible) return;
        if (_libraryCommunityTab == BangumiCommunityTab.Comments)
        {
            RenderLibraryComments();
        }
        else if (_libraryCommunityTab == BangumiCommunityTab.Topics)
        {
            if (_libraryTopicDetailId > 0) RenderLibraryTopicDetail();
            else RenderLibraryTopicsList();
        }
        else if (_libraryCommunityTab == BangumiCommunityTab.Reviews)
        {
            if (_libraryReviewDetailId > 0) RenderLibraryReviewDetail();
            else RenderLibraryReviewsList();
        }
        else
        {
            RenderLibraryEpisodeView();
        }
    }

    private void RenderLibraryComments()
    {
        LibraryCommunityPanel.Children.Clear();
        if (_libraryComments.Comments.Count == 0)
        {
            if (_libraryCommentsLoading) return;
            LibraryCommunityPanel.Children.Add(CreateLibraryCommunityEmptyText("暂无吐槽内容"));
            return;
        }
        var pageBudget = new BangumiRichTextPageBudget();
        foreach (var comment in _libraryComments.Comments)
        {
            LibraryCommunityPanel.Children.Add(CreateLibraryCommentCard(comment, pageBudget));
        }
    }

    private void RenderLibraryTopicsList()
    {
        LibraryCommunityPanel.Children.Clear();
        if (_libraryTopics.Topics.Count == 0)
        {
            if (_libraryTopicsLoading) return;
            LibraryCommunityPanel.Children.Add(CreateLibraryCommunityEmptyText("暂无讨论主题"));
            return;
        }
        foreach (var topic in _libraryTopics.Topics)
        {
            LibraryCommunityPanel.Children.Add(CreateLibraryTopicCard(topic));
        }
    }

    private void RenderLibraryTopicDetail()
    {
        LibraryCommunityPanel.Children.Clear();
        if (_libraryTopicDetail is not { } detail) return;
        var totalReplies = detail.Replies.Count;
        LibraryCommunitySummaryText.Text = $"共 {totalReplies} 条回复";
        var pageBudget = new BangumiRichTextPageBudget();
        LibraryCommunityPanel.Children.Add(CreateLibraryReplyCard(detail.MainReply, depth: 0, isMain: true, pageBudget));
        RenderLibraryReplyTree(_libraryTopicTree, totalReplies, pageBudget);
    }

    private void RenderLibraryReplyTree(
        IReadOnlyList<BangumiTopicReplyNode> tree,
        int totalReplies,
        BangumiRichTextPageBudget pageBudget)
    {
        if (totalReplies == 0)
        {
            LibraryCommunityPanel.Children.Add(CreateLibraryCommunityEmptyText("暂无回复"));
            return;
        }
        var renderedCount = 0;
        RenderNodes(tree, depth: 1);
        if (renderedCount < totalReplies)
        {
            LibraryCommunityPanel.Children.Add(CreateLibraryCommunityEmptyText(
                $"仅显示前 {renderedCount} 条回复（共 {totalReplies} 条）"));
        }

        void RenderNodes(IEnumerable<BangumiTopicReplyNode> nodes, int depth)
        {
            foreach (var node in nodes)
            {
                if (renderedCount >= MaxRenderedReplies) return;
                LibraryCommunityPanel.Children.Add(CreateLibraryReplyCard(node.Reply, depth, isMain: false, pageBudget));
                renderedCount++;
                if (renderedCount >= MaxRenderedReplies) return;
                RenderNodes(node.Children, depth + 1);
            }
        }
    }

    private void RenderLibraryReviewsList()
    {
        LibraryCommunityPanel.Children.Clear();
        if (_libraryReviews.Reviews.Count == 0)
        {
            if (_libraryReviewsLoading) return;
            LibraryCommunityPanel.Children.Add(CreateLibraryCommunityEmptyText("暂无长评"));
            return;
        }
        foreach (var review in _libraryReviews.Reviews)
        {
            LibraryCommunityPanel.Children.Add(CreateLibraryReviewCard(review));
        }
    }

    private void RenderLibraryReviewDetail()
    {
        LibraryCommunityPanel.Children.Clear();
        if (_libraryReviewDetail is not { } detail) return;
        var totalReplies = detail.Replies.Count;
        var displayTitle = DisplayLibraryReviewTitle(
            string.IsNullOrWhiteSpace(detail.Title) ? _libraryReviewDetailTitle : detail.Title);
        LibraryCommunityTitle.Text = $"长评 · {displayTitle}";
        LibraryCommunitySummaryText.Text = $"共 {totalReplies} 条回复";
        if (!string.IsNullOrWhiteSpace(detail.Title))
        {
            LibraryCommunityPanel.Children.Add(new TextBlock
            {
                Text = detail.Title,
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(_textColor),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 0, 2, 2),
            });
        }
        var pageBudget = new BangumiRichTextPageBudget();
        LibraryCommunityPanel.Children.Add(CreateLibraryReplyCard(detail.MainPost, depth: 0, isMain: true, pageBudget));
        RenderLibraryReplyTree(_libraryReviewTree, totalReplies, pageBudget);
    }

    private static string DisplayLibraryReviewTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) ? "（无标题）" : title.Trim();

    private void RenderLibraryEpisodeComments()
    {
        LibraryCommunityPanel.Children.Clear();
        _libraryEpisodeReplyToggleButtons.Clear();
        var total = _libraryEpisodeThreads.Count;
        var shown = Math.Min(_libraryEpisodeShownCount, total);
        if (total == 0)
        {
            LibraryCommunitySummaryText.Text = "共 0 条评论";
            LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
            LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
            if (!_libraryEpisodesLoading)
            {
                LibraryCommunityPanel.Children.Add(CreateLibraryCommunityEmptyText("该集暂时没有评论"));
            }
            return;
        }
        LibraryCommunitySummaryText.Text = shown < total
            ? $"共 {total} 条评论 · 已显示 {shown} 条"
            : $"共 {total} 条评论";
        var pageBudget = new BangumiRichTextPageBudget();
        for (var index = 0; index < shown; index++)
        {
            LibraryCommunityPanel.Children.Add(
                CreateLibraryEpisodeThreadCard(_libraryEpisodeThreads[index], pageBudget));
        }
        LibraryCommunityMoreButton.Visibility = shown < total ? Visibility.Visible : Visibility.Collapsed;
        LibraryCommunityBackButton.Visibility = Visibility.Collapsed;
    }

    private Border CreateLibraryEpisodeThreadCard(
        BangumiEpisodeCommentThread thread,
        BangumiRichTextPageBudget pageBudget)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Background = new SolidColorBrush(LibraryCommentCardColor()),
            BorderBrush = new SolidColorBrush(_themeStrokeColor),
            BorderThickness = new Thickness(1),
        };
        var panel = new StackPanel { Spacing = 5 };
        var metaParts = new List<string> { thread.Author.DisplayName };
        var timestamp = BangumiCommentFormat.TimestampLabel(thread.CreatedAtSeconds);
        if (timestamp.Length > 0) metaParts.Add(timestamp);
        if (thread.ReactionCount > 0) metaParts.Add($"赞 {thread.ReactionCount}");
        panel.Children.Add(CreateLibraryAuthorMetaRow(
            thread.Author,
            string.Join(" · ", metaParts),
            12.5,
            Microsoft.UI.Text.FontWeights.SemiBold,
            _textColor,
            28));
        panel.Children.Add(CreateLibraryRichTextContent(
            thread.RichContent,
            thread.Content,
            13,
            "（无内容）",
            pageBudget));
        if (thread.Replies.Count > 0)
        {
            var expanded = _libraryExpandedEpisodeThreads.Contains(thread.Id);
            var renderedReplies = expanded
                ? Math.Min(thread.Replies.Count, MaxRenderedReplies)
                : Math.Min(thread.Replies.Count, CollapsedEpisodeReplyCount);
            var repliesBox = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 4, 0, 0),
                Background = new SolidColorBrush(_themeSurface2Color),
                BorderBrush = new SolidColorBrush(_themeStrokeColor),
                BorderThickness = new Thickness(1),
            };
            var repliesPanel = new StackPanel { Spacing = 6 };
            for (var index = 0; index < renderedReplies; index++)
            {
                repliesPanel.Children.Add(
                    CreateLibraryEpisodeReplyRow(thread.Replies[index], pageBudget));
            }
            if (expanded && thread.Replies.Count > MaxRenderedReplies)
            {
                repliesPanel.Children.Add(CreateLibraryCommunityEmptyText(
                    $"仅显示前 {MaxRenderedReplies} 条回复（共 {thread.Replies.Count} 条）"));
            }
            if (thread.Replies.Count > CollapsedEpisodeReplyCount)
            {
                var toggle = new Button
                {
                    Content = expanded
                        ? "收起回复"
                        : $"展开 {thread.Replies.Count - CollapsedEpisodeReplyCount} 条回复",
                    Padding = new Thickness(8, 3, 8, 3),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Tag = thread.Id,
                    Background = new SolidColorBrush(Colors.Transparent),
                    Foreground = new SolidColorBrush(_accentColor),
                    BorderBrush = new SolidColorBrush(_themeStrokeColor),
                };
                toggle.Click += LibraryEpisodeRepliesToggle_Click;
                _libraryEpisodeReplyToggleButtons[thread.Id] = toggle;
                repliesPanel.Children.Add(toggle);
            }
            repliesBox.Child = repliesPanel;
            panel.Children.Add(repliesBox);
        }
        card.Child = panel;
        return card;
    }

    private StackPanel CreateLibraryEpisodeReplyRow(
        BangumiEpisodeCommentReply reply,
        BangumiRichTextPageBudget pageBudget)
    {
        var row = new StackPanel { Spacing = 2 };
        var metaParts = new List<string> { reply.Author.DisplayName };
        var timestamp = BangumiCommentFormat.TimestampLabel(reply.CreatedAtSeconds);
        if (timestamp.Length > 0) metaParts.Add(timestamp);
        if (!string.IsNullOrWhiteSpace(reply.ReplyToAuthorName))
        {
            metaParts.Add($"回复 {reply.ReplyToAuthorName}");
        }
        row.Children.Add(CreateLibraryAuthorMetaRow(
            reply.Author,
            string.Join(" · ", metaParts),
            11.5,
            Microsoft.UI.Text.FontWeights.Normal,
            _themeDimColor,
            20));
        row.Children.Add(CreateLibraryRichTextContent(
            reply.RichContent,
            reply.Content,
            12.5,
            "（无内容）",
            pageBudget));
        return row;
    }

    private void LibraryEpisodeRepliesToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: long threadId }) return;
        if (!_libraryExpandedEpisodeThreads.Add(threadId))
        {
            _libraryExpandedEpisodeThreads.Remove(threadId);
        }
        var savedOffset = LibraryCommunityScroll.VerticalOffset;
        var episodeId = _libraryEpisodeCommentEpisodeId;
        var generation = _libraryEpisodesGeneration;
        RenderLibraryEpisodeComments();
        LibraryCommunityScroll.UpdateLayout();
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (_libraryCommunityTab == BangumiCommunityTab.Episodes &&
                LibraryCommunityOverlay.Visibility == Visibility.Visible &&
                IsLibraryCommunityHostActive() &&
                _libraryEpisodeCommentEpisodeId == episodeId &&
                _libraryEpisodesGeneration == generation)
            {
                LibraryCommunityScroll.UpdateLayout();
                // 先恢复按钮焦点，再还原滚动位置，避免 Focus 触发的 BringIntoView 覆盖保存的偏移。
                if (_libraryEpisodeReplyToggleButtons.TryGetValue(threadId, out var toggle))
                {
                    toggle.Focus(FocusState.Programmatic);
                }
                LibraryCommunityScroll.ChangeView(null, savedOffset, null, true);
            }
        });
    }

    private Button CreateLibraryReviewCard(BangumiReview review)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Background = new SolidColorBrush(LibraryCommentCardColor()),
            BorderBrush = new SolidColorBrush(_themeStrokeColor),
            BorderThickness = new Thickness(1),
        };
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = DisplayLibraryReviewTitle(review.Title),
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(_textColor),
            TextWrapping = TextWrapping.Wrap,
        });
        var metaParts = new List<string>
        {
            review.Author.DisplayName,
            $"{review.ReplyCount} 条回复",
        };
        var timestamp = BangumiCommentFormat.TimestampLabel(review.CreatedAtSeconds);
        if (timestamp.Length > 0) metaParts.Add(timestamp);
        panel.Children.Add(CreateLibraryAuthorMetaRow(
            review.Author,
            string.Join(" · ", metaParts),
            11,
            Microsoft.UI.Text.FontWeights.Normal,
            _themeDimColor,
            28));
        if (!string.IsNullOrWhiteSpace(review.Summary))
        {
            panel.Children.Add(new TextBlock
            {
                Text = review.Summary,
                FontSize = 12,
                Foreground = new SolidColorBrush(_themeDimColor),
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        card.Child = panel;
        var button = new Button
        {
            Tag = review,
            Content = card,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8),
        };
        button.Click += LibraryReviewCard_Click;
        return button;
    }

    private void LibraryReviewCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: BangumiReview review }) return;
        OpenLibraryReviewDetail(review);
    }

    private void OpenLibraryReviewDetail(BangumiReview review)
    {
        if (_libraryCommunitySubjectId <= 0 ||
            _libraryCommunityTab != BangumiCommunityTab.Reviews ||
            review.BlogId <= 0)
        {
            return;
        }
        CancelLibraryReviewsLoad();
        ResetLibraryImageLifetime();
        _libraryReviewListScrollOffset = LibraryCommunityScroll.VerticalOffset;
        _libraryReviewDetailId = review.BlogId;
        _libraryReviewDetailTitle = review.Title;
        _libraryReviewDetail = null;
        _libraryReviewTree = [];
        LibraryCommunityTitle.Text = $"长评 · {DisplayLibraryReviewTitle(review.Title)}";
        LibraryCommunitySummaryText.Text = string.Empty;
        LibraryCommunityStatusText.Text = "正在读取长评详情…";
        LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
        LibraryCommunityBackButton.Visibility = Visibility.Visible;
        LibraryCommunityPanel.Children.Clear();
        LibraryCommunityRefreshButton.IsEnabled = false;
        LibraryCommunityScroll.ChangeView(null, 0, null, true);
        LibraryCommunityBackButton.Focus(FocusState.Programmatic);
        _ = LoadLibraryReviewDetailAsync(_libraryCommunitySubjectId, review.BlogId, _libraryReviewsGeneration);
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (_libraryCommunityTab == BangumiCommunityTab.Reviews &&
                _libraryReviewDetailId == review.BlogId &&
                LibraryCommunityOverlay.Visibility == Visibility.Visible &&
                IsLibraryCommunityHostActive())
            {
                LibraryCommunityBackButton.Focus(FocusState.Programmatic);
            }
        });
    }

    private BangumiAvatarCache EnsureLibraryAvatarCache() =>
        _libraryAvatarCache ??= new BangumiAvatarCache();

    private Border CreateLibraryAvatar(BangumiCommentAuthor author, double size)
    {
        var placeholder = new TextBlock
        {
            Text = LibraryAvatarInitial(author.DisplayName),
            FontSize = Math.Max(10, Math.Round(size * 0.42)),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(_themeDimColor),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var host = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = new SolidColorBrush(_themeSurface2Color),
            BorderBrush = new SolidColorBrush(_themeStrokeColor),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Child = placeholder,
        };
        var snapshot = GatewayConnectionPolicy.Snapshot;
        var endpoints = BangumiEndpointPolicy.Current;
        var mappedAvatarUrl = BangumiEndpointPolicy.MapImageUrl(author.AvatarUrl, endpoints, snapshot);
        if (BangumiAvatarPolicy.Normalize(mappedAvatarUrl, snapshot, endpoints) is { } url &&
            _libraryImageCts is { } cts)
        {
            _ = LoadLibraryAvatarAsync(
                host,
                placeholder,
                url,
                size,
                cts.Token,
                _libraryImageGeneration);
        }
        return host;
    }

    private static string LibraryAvatarInitial(string displayName)
    {
        var trimmed = displayName.Trim();
        if (trimmed.Length == 0) return "?";
        return StringInfo.GetNextTextElement(trimmed).ToUpperInvariant();
    }

    private async Task LoadLibraryAvatarAsync(
        Border host,
        TextBlock placeholder,
        string url,
        double size,
        CancellationToken token,
        int generation)
    {
        try
        {
            var bytes = await EnsureLibraryAvatarCache().LoadAsync(url, token);
            if (bytes is null ||
                token.IsCancellationRequested ||
                generation != _libraryImageGeneration)
            {
                return;
            }
            var bitmap = await DecodeLibraryAvatarAsync(bytes, size);
            if (bitmap is null ||
                token.IsCancellationRequested ||
                generation != _libraryImageGeneration)
            {
                return;
            }
            host.Background = new ImageBrush
            {
                ImageSource = bitmap,
                Stretch = Stretch.UniformToFill,
            };
            placeholder.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"加载 Bangumi 头像失败: {ex.GetType().Name}");
        }
    }

    private static async Task<BitmapImage?> DecodeLibraryAvatarAsync(byte[] bytes, double size)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var decodeSide = (int)Math.Ceiling(Math.Clamp(size * 2, 24, 128));
        var bitmap = new BitmapImage
        {
            DecodePixelWidth = decodeSide,
            DecodePixelHeight = decodeSide,
        };
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    private Grid CreateLibraryAuthorMetaRow(
        BangumiCommentAuthor author,
        string metaText,
        double fontSize,
        Windows.UI.Text.FontWeight fontWeight,
        Windows.UI.Color foreground,
        double avatarSize)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(CreateLibraryAvatar(author, avatarSize));
        var meta = new TextBlock
        {
            Text = metaText,
            FontSize = fontSize,
            FontWeight = fontWeight,
            Foreground = new SolidColorBrush(foreground),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(meta, 1);
        row.Children.Add(meta);
        return row;
    }

    private TextBlock CreateLibraryCommunityEmptyText(string text) =>
        new()
        {
            Text = text,
            FontSize = 12,
            Foreground = new SolidColorBrush(_themeDimColor),
            Margin = new Thickness(2, 8, 2, 8),
        };

    private Border CreateLibraryCommentCard(
        BangumiSubjectComment comment,
        BangumiRichTextPageBudget pageBudget)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Background = new SolidColorBrush(LibraryCommentCardColor()),
            BorderBrush = new SolidColorBrush(_themeStrokeColor),
            BorderThickness = new Thickness(1),
        };
        var panel = new StackPanel { Spacing = 4 };
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(CreateLibraryAvatar(comment.Author, 28));
        var authorName = new TextBlock
        {
            Text = comment.Author.DisplayName,
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(_textColor),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(authorName, 1);
        header.Children.Add(authorName);
        var metaText = BangumiCommentFormat.MetaLine(comment);
        var meta = new TextBlock
        {
            Text = metaText,
            FontSize = 11,
            Foreground = new SolidColorBrush(_themeDimColor),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = metaText.Length > 0 ? Visibility.Visible : Visibility.Collapsed,
        };
        Grid.SetColumn(meta, 2);
        header.Children.Add(meta);
        panel.Children.Add(header);
        panel.Children.Add(CreateLibraryRichTextContent(
            comment.RichContent,
            comment.Content,
            12.5,
            pageBudget: pageBudget));
        if (!string.IsNullOrWhiteSpace(comment.Author.Signature))
        {
            panel.Children.Add(new TextBlock
            {
                Text = comment.Author.Signature!,
                FontSize = 11,
                Foreground = new SolidColorBrush(_themeDimColor),
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        card.Child = panel;
        return card;
    }

    private Button CreateLibraryTopicCard(BangumiTopic topic)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Background = new SolidColorBrush(LibraryCommentCardColor()),
            BorderBrush = new SolidColorBrush(_themeStrokeColor),
            BorderThickness = new Thickness(1),
        };
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = topic.Title,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(_textColor),
            TextWrapping = TextWrapping.Wrap,
        });
        var metaParts = new List<string>
        {
            topic.Author.DisplayName,
            $"{topic.ReplyCount} 条回复",
        };
        var timestamp = BangumiCommentFormat.TimestampLabel(
            topic.UpdatedAtSeconds > 0 ? topic.UpdatedAtSeconds : topic.CreatedAtSeconds);
        if (timestamp.Length > 0) metaParts.Add(timestamp);
        panel.Children.Add(CreateLibraryAuthorMetaRow(
            topic.Author,
            string.Join(" · ", metaParts),
            11,
            Microsoft.UI.Text.FontWeights.Normal,
            _themeDimColor,
            28));
        card.Child = panel;
        var button = new Button
        {
            Tag = topic,
            Content = card,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8),
        };
        button.Click += LibraryTopicCard_Click;
        return button;
    }

    private void LibraryTopicCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: BangumiTopic topic }) return;
        OpenLibraryTopicDetail(topic);
    }

    private void OpenLibraryTopicDetail(BangumiTopic topic)
    {
        if (_libraryCommunitySubjectId <= 0 ||
            _libraryCommunityTab != BangumiCommunityTab.Topics ||
            topic.Id <= 0)
        {
            return;
        }
        CancelLibraryTopicsLoad();
        ResetLibraryImageLifetime();
        _libraryTopicListScrollOffset = LibraryCommunityScroll.VerticalOffset;
        _libraryTopicDetailId = topic.Id;
        _libraryTopicDetailTitle = topic.Title;
        _libraryTopicDetail = null;
        _libraryTopicTree = [];
        LibraryCommunityTitle.Text = $"讨论主题 · {topic.Title}";
        LibraryCommunitySummaryText.Text = string.Empty;
        LibraryCommunityStatusText.Text = "正在读取讨论详情…";
        LibraryCommunityMoreButton.Visibility = Visibility.Collapsed;
        LibraryCommunityBackButton.Visibility = Visibility.Visible;
        LibraryCommunityPanel.Children.Clear();
        LibraryCommunityRefreshButton.IsEnabled = false;
        LibraryCommunityScroll.ChangeView(null, 0, null, true);
        LibraryCommunityBackButton.Focus(FocusState.Programmatic);
        _ = LoadLibraryTopicDetailAsync(_libraryCommunitySubjectId, topic.Id, _libraryTopicsGeneration);
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (_libraryCommunityTab == BangumiCommunityTab.Topics &&
                _libraryTopicDetailId == topic.Id &&
                LibraryCommunityOverlay.Visibility == Visibility.Visible &&
                IsLibraryCommunityHostActive())
            {
                LibraryCommunityBackButton.Focus(FocusState.Programmatic);
            }
        });
    }

    private Border CreateLibraryReplyCard(
        BangumiTopicReply reply,
        int depth,
        bool isMain,
        BangumiRichTextPageBudget pageBudget)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(Math.Min(depth, 6) * 14, 0, 0, 0),
            Background = new SolidColorBrush(LibraryCommentCardColor()),
            BorderBrush = new SolidColorBrush(_themeStrokeColor),
            BorderThickness = new Thickness(1),
        };
        var panel = new StackPanel { Spacing = 4 };
        var metaParts = new List<string> { reply.Author.DisplayName };
        var timestamp = BangumiCommentFormat.TimestampLabel(reply.CreatedAtSeconds);
        if (timestamp.Length > 0) metaParts.Add(timestamp);
        if (!string.IsNullOrWhiteSpace(reply.ReplyToAuthorName))
        {
            metaParts.Add($"回复 {reply.ReplyToAuthorName}");
        }
        panel.Children.Add(CreateLibraryAuthorMetaRow(
            reply.Author,
            string.Join(" · ", metaParts),
            isMain ? 12.5 : 12,
            Microsoft.UI.Text.FontWeights.SemiBold,
            isMain ? _textColor : _themeDimColor,
            isMain ? 28 : 20));
        panel.Children.Add(CreateLibraryRichTextContent(
            reply.RichContent,
            reply.Content,
            isMain ? 13 : 12.5,
            "（无内容）",
            pageBudget));
        if (isMain && !string.IsNullOrWhiteSpace(reply.Author.Signature))
        {
            panel.Children.Add(new TextBlock
            {
                Text = reply.Author.Signature!,
                FontSize = 11,
                Foreground = new SolidColorBrush(_themeDimColor),
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        card.Child = panel;
        return card;
    }

    private Windows.UI.Color LibraryCommentCardColor() =>
        string.Equals(SettingsStore.Current.Theme.Card, "outline", StringComparison.OrdinalIgnoreCase)
            ? _themeSurface2Color
            : _themeSurface3Color;

    private void StyleLibraryCommunityUi()
    {
        var theme = SettingsStore.Current.Theme;
        var opaqueOverlayCard = string.Equals(theme.Card, "outline", StringComparison.OrdinalIgnoreCase) ||
            theme.Card == "glass" ||
            theme.Material is "mica" or "acrylic" or "gradient";
        LibraryCommunityCard.Background = new SolidColorBrush(opaqueOverlayCard ? _themeSurface2Color : _themeCardColor);
        LibraryCommunityCard.BorderBrush = new SolidColorBrush(_themeStrokeColor);
        LibraryCommunityTitle.Foreground = new SolidColorBrush(_textColor);
        LibraryCommunitySummaryText.Foreground = new SolidColorBrush(_themeDimColor);
        LibraryCommunityStatusText.Foreground = new SolidColorBrush(_themeDimColor);
        LibraryCommunityRefreshButton.Foreground = new SolidColorBrush(_textColor);
        LibraryCommunityCloseButton.Foreground = new SolidColorBrush(_textColor);
        LibraryCommunityMoreButton.Foreground = new SolidColorBrush(_textColor);
        LibraryCommunityBackButton.Foreground = new SolidColorBrush(_textColor);
        LibraryCommunitySummaryText.Opacity = 1;
        LibraryCommunityStatusText.Opacity = 1;
        StyleLibraryCommunityTabButton(
            LibraryCommunityCommentsTabButton,
            _libraryCommunityTab == BangumiCommunityTab.Comments);
        StyleLibraryCommunityTabButton(
            LibraryCommunityTopicsTabButton,
            _libraryCommunityTab == BangumiCommunityTab.Topics);
        StyleLibraryCommunityTabButton(
            LibraryCommunityReviewsTabButton,
            _libraryCommunityTab == BangumiCommunityTab.Reviews);
        StyleLibraryCommunityTabButton(
            LibraryCommunityEpisodesTabButton,
            _libraryCommunityTab == BangumiCommunityTab.Episodes);
        LibraryCommunityEpisodeCombo.Foreground = new SolidColorBrush(_textColor);
        LibraryCommunityEpisodeCombo.Background = new SolidColorBrush(LibraryCommentCardColor());
        LibraryCommunityEpisodeCombo.BorderBrush = new SolidColorBrush(_themeStrokeColor);
        if (_libraryCommunityTab == BangumiCommunityTab.Topics && _libraryTopicDetailId > 0)
        {
            LibraryCommunityTitle.Text = $"讨论主题 · {_libraryTopicDetailTitle}";
        }
        else if (_libraryCommunityTab == BangumiCommunityTab.Reviews && _libraryReviewDetailId > 0)
        {
            LibraryCommunityTitle.Text = $"长评 · {DisplayLibraryReviewTitle(_libraryReviewDetailTitle)}";
        }
    }

    private void StyleLibraryCommunityTabButton(Button button, bool selected)
    {
        button.Background = selected
            ? new SolidColorBrush(ThemePresets.WithAlpha(SettingsStore.Current.Theme.Accent, 0x33))
            : new SolidColorBrush(Colors.Transparent);
        button.Foreground = new SolidColorBrush(selected ? _accentColor : _textColor);
        button.BorderBrush = new SolidColorBrush(_themeStrokeColor);
    }
}
