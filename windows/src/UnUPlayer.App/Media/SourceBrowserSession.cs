using UnUPlayer.App.Services;

namespace UnUPlayer.App.Media;

/// <summary>
/// 在页面线程串行管理影视源请求。后台操作只接收令牌，回到页面线程后以请求身份判定能否提交。
/// 目录与播放探测互斥，来源列表的后台刷新独立于当前目录。
/// </summary>
internal sealed class SourceBrowserSession
{
    internal enum Operation { SourceList, ListAction, Connect, Load, Project, Probe, Search }
    internal enum LibraryRefresh { ShowList, DeferList, DeferDetail }

    public static LibraryRefresh AfterLocalRemoval(bool hidden, string removedId, string? detailLibraryId) =>
        !hidden ? LibraryRefresh.ShowList :
        detailLibraryId is null || detailLibraryId == removedId ? LibraryRefresh.DeferList : LibraryRefresh.DeferDetail;

    private Request? _browser;
    private Request? _search;
    private Request? _sourceList;
    private bool _suspended;
    private bool _refreshOnResume;

    public bool IsLoading => _browser?.Kind is Operation.Connect or Operation.Load;
    public bool IsProjecting => _browser?.Kind == Operation.Project;
    public bool IsProbing => _browser?.Kind == Operation.Probe;
    public bool IsSearching => _search is not null;
    public IReadOnlyList<MediaEntry> Entries { get; private set; } = [];

    public bool TryPublishEntries(Request load, IReadOnlyList<MediaEntry>? entries)
    {
        if (!ReferenceEquals(_browser, load) || load.Kind is not (Operation.Load or Operation.Project)) return false;
        Entries = entries ?? [];
        return true;
    }

    // 排队送达的旧点击必须按实例判断，同一路径重新加载后值可能完全相等。
    public bool ContainsEntry(MediaEntry entry) => Entries.Any(current => ReferenceEquals(current, entry));

    public Request? BeginSourceList()
    {
        if (_suspended)
        {
            // 托盘期间保存、移除来源可能已经落库，唤起时只读一次最新列表。
            _refreshOnResume = true;
            return null;
        }
        _sourceList?.Cancel();
        return _sourceList = new Request(this, Operation.SourceList);
    }

    // 增删来源一旦写库就必须收尾。请求只控制当前提示的归属，不把取消令牌传给事务。
    public Request? BeginListAction() => BeginBrowser(Operation.ListAction);
    public Request? BeginConnection() => BeginBrowser(Operation.Connect);
    public Request? BeginLoad() => BeginBrowser(Operation.Load);
    // 本地筛选可替换先前的筛选或探测，但不能抢占正在读取的目录。
    public Request? BeginProjection() => IsLoading ? null : BeginBrowser(Operation.Project);
    public Request? BeginProbe() => IsLoading || IsProjecting ? null : BeginBrowser(Operation.Probe);

    // 递归搜索的增量列表与当前目录的筛选、播放队列相互独立。
    public Request? BeginSearch()
    {
        if (_suspended || IsLoading) return null;
        CancelSearch();
        CancelProbe();
        return _search = new Request(this, Operation.Search);
    }

    public void CancelSearch() => _search?.Cancel();

    private Request? BeginBrowser(Operation kind)
    {
        if (_suspended) return null;
        if (kind != Operation.Project) CancelSearch();
        _browser?.Cancel();
        return _browser = new Request(this, kind);
    }

    public void CancelProbe()
    {
        if (IsProbing) _browser!.Cancel();
    }

    public void CancelListAction()
    {
        // 新操作接管提示，但之前保存的来源仍需通过在途列表读取显示。
        _sourceList?.SuppressFailure();
        if (_browser?.Kind is Operation.Connect or Operation.ListAction) _browser.Cancel();
    }

    public void ResetBrowser()
    {
        CancelSearch();
        _browser?.Cancel();
        Entries = [];
    }

    public void Reset()
    {
        ResetBrowser();
        _sourceList?.Cancel();
    }

    /// <summary>连接或读取目录被打断时回到来源列表。仅探测播放时保留已加载的目录。</summary>
    public bool Suspend()
    {
        var returnToList = IsLoading || _browser?.Kind == Operation.ListAction;
        _suspended = true;
        CancelSearch();
        _refreshOnResume |= returnToList || _sourceList is not null;
        _browser?.Cancel();
        _sourceList?.Cancel();
        if (returnToList) Entries = [];
        return returnToList;
    }

    public bool Resume()
    {
        _suspended = false;
        var refresh = _refreshOnResume;
        _refreshOnResume = false;
        return refresh;
    }

    internal sealed class Request(SourceBrowserSession owner, Operation kind) : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private Task? _cancellation;
        private bool _disposed;

        internal Operation Kind => kind;
        public CancellationToken Token => _cts.Token;
        public bool IsCurrent => ReferenceEquals(this, owner._browser) || ReferenceEquals(this, owner._sourceList) ||
            ReferenceEquals(this, owner._search);
        public bool ReportFailure { get; private set; } = true;
        internal void SuppressFailure() => ReportFailure = false;

        public bool TryPublishListAction(Action publish)
        {
            if (Kind != Operation.ListAction || !IsCurrent) return false;
            publish();
            return true;
        }

        private void Detach()
        {
            if (ReferenceEquals(this, owner._search)) owner._search = null;
            if (ReferenceEquals(this, owner._browser)) owner._browser = null;
            if (ReferenceEquals(this, owner._sourceList)) owner._sourceList = null;
        }

        internal void Cancel()
        {
            if (!IsCurrent) return;
            Detach();
            // 先失效再通知后台，避免网络取消回调阻塞页面。令牌由原请求在收尾时释放。
            _cancellation = CancelAsync();
        }

        private async Task CancelAsync()
        {
            try
            {
                await _cts.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"取消影视源请求失败: {ex.GetType().Name}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Detach();
            if (_cancellation is { IsCompleted: false } pending)
                _ = DisposeAfterCancellationAsync(pending);
            else
                _cts.Dispose();
        }

        private async Task DisposeAfterCancellationAsync(Task pending)
        {
            await pending.ConfigureAwait(false);
            _cts.Dispose();
        }
    }
}
