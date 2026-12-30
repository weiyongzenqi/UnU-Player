using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SourceBrowserSessionTests
{
    [Fact]
    public void LateRemovalRefreshCannotEraseCommittedAddFeedback()
    {
        var session = new SourceBrowserSession();
        using var removal = session.BeginListAction()!;
        using var add = session.BeginListAction()!;
        var status = "正在添加";
        Assert.True(add.TryPublishListAction(() => status = "已添加"));
        using var firstRead = session.BeginSourceList()!;
        add.Dispose();
        Assert.False(removal.TryPublishListAction(() => status = "已移除"));
        using var secondRead = session.BeginSourceList()!;
        Assert.False(firstRead.IsCurrent);
        Assert.True(secondRead.IsCurrent);
        Assert.Equal("已添加", status);
    }

    [Fact]
    public void FailedConnectionPreservesIndependentSourceListReadButNotItsError()
    {
        var session = new SourceBrowserSession();
        using var read = session.BeginSourceList()!;
        Assert.True(read.ReportFailure);
        session.CancelListAction();
        session.ResetBrowser();
        using var connection = session.BeginConnection()!;
        session.ResetBrowser();
        Assert.False(connection.IsCurrent);
        Assert.True(read.IsCurrent);
        Assert.False(read.Token.IsCancellationRequested);
        Assert.False(read.ReportFailure);
        session.Reset();
        Assert.True(read.Token.IsCancellationRequested);
    }

    [Fact]
    public void HiddenLibraryDefersRefreshAndDiscardsRemovedOrPendingDetails()
    {
        Assert.Equal(SourceBrowserSession.LibraryRefresh.DeferList,
            SourceBrowserSession.AfterLocalRemoval(true, "A", "A"));
        Assert.Equal(SourceBrowserSession.LibraryRefresh.DeferList,
            SourceBrowserSession.AfterLocalRemoval(true, "A", null));
        Assert.Equal(SourceBrowserSession.LibraryRefresh.DeferDetail,
            SourceBrowserSession.AfterLocalRemoval(true, "A", "B"));
        Assert.Equal(SourceBrowserSession.LibraryRefresh.ShowList,
            SourceBrowserSession.AfterLocalRemoval(false, "A", "A"));
    }

    [Fact]
    public void LateListMutationCannotReplaceConnectionOrDirectory()
    {
        var session = new SourceBrowserSession();
        using var save = session.BeginListAction()!;
        using var refresh = session.BeginSourceList()!;
        Assert.True(save.IsCurrent);
        session.CancelListAction();
        Assert.True(refresh.IsCurrent);
        using var connection = session.BeginConnection()!;
        save.Dispose();
        Assert.True(connection.IsCurrent);
        using var load = session.BeginLoad()!;
        Assert.True(connection.Token.IsCancellationRequested);
        session.CancelListAction();
        connection.Dispose();
        Assert.True(load.IsCurrent);
        Assert.False(load.Token.IsCancellationRequested);
    }

    [Fact]
    public void SuspendedListActionLosesStatusAndRequiresOneRefresh()
    {
        var session = new SourceBrowserSession();
        using var remove = session.BeginListAction()!;
        Assert.True(session.Suspend());
        Assert.False(remove.IsCurrent);
        Assert.Null(session.BeginListAction());
        Assert.Null(session.BeginSourceList());
        Assert.True(session.Resume());
        Assert.False(session.Resume());
    }

    [Fact]
    public void OnlyCurrentFolderCanPublishOrClearEntries()
    {
        var session = new SourceBrowserSession();
        var oldEntry = new MediaEntry("片名", "/episode.mp4", false);
        var newEntry = oldEntry with { };
        using var oldLoad = session.BeginLoad()!;
        using var current = session.BeginLoad()!;
        Assert.True(session.TryPublishEntries(current, [newEntry]));
        Assert.False(session.TryPublishEntries(oldLoad, [oldEntry]));
        Assert.False(session.TryPublishEntries(oldLoad, null));
        current.Dispose();
        Assert.False(session.ContainsEntry(oldEntry));
        Assert.True(session.ContainsEntry(newEntry));
        Assert.False(session.Suspend());
        session.Resume();
        Assert.True(session.ContainsEntry(newEntry));
        session.Reset();
        Assert.Empty(session.Entries);
    }

    [Fact]
    public void LateCompletionCannotClearNewConnectionOrDirectory()
    {
        var session = new SourceBrowserSession();
        using var first = session.BeginConnection()!;
        using var second = session.BeginConnection()!;
        Assert.True(first.Token.IsCancellationRequested);
        first.Dispose();
        Assert.True(second.IsCurrent);

        using var oldFolder = session.BeginLoad()!;
        using var newFolder = session.BeginLoad()!;
        Assert.False(second.IsCurrent);
        Assert.False(oldFolder.IsCurrent);
        Assert.True(oldFolder.Token.IsCancellationRequested);
        second.Dispose();
        oldFolder.Dispose();
        Assert.True(newFolder.IsCurrent);
        Assert.True(session.IsLoading);
        Assert.Null(session.BeginProbe());
        Assert.False(newFolder.Token.IsCancellationRequested);
    }

    [Fact]
    public void LoadingAnotherFolderInvalidatesPendingPlayback()
    {
        var session = new SourceBrowserSession();
        using var first = session.BeginProbe()!;
        using var second = session.BeginProbe()!;
        Assert.False(first.IsCurrent);
        Assert.True(first.Token.IsCancellationRequested);
        using var directory = session.BeginLoad()!;
        Assert.False(second.IsCurrent);
        Assert.True(second.Token.IsCancellationRequested);
        session.CancelProbe();
        Assert.True(directory.IsCurrent);
        directory.Dispose();
        Assert.False(session.IsLoading);
        using var next = session.BeginProbe()!;
        second.Dispose();
        Assert.True(next.IsCurrent);
        session.CancelProbe();
        Assert.False(next.IsCurrent);
        Assert.False(session.IsProbing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SuspendedNavigationReturnsToListAndRefreshesOnce(bool connecting)
    {
        var session = new SourceBrowserSession();
        using var interrupted = (connecting ? session.BeginConnection() : session.BeginLoad())!;
        Assert.True(session.Suspend());
        session.Reset();
        Assert.True(interrupted.Token.IsCancellationRequested);
        Assert.False(interrupted.IsCurrent);
        Assert.Null(session.BeginConnection());
        Assert.Null(session.BeginLoad());
        Assert.Null(session.BeginProbe());
        Assert.True(session.Resume());
        Assert.False(session.Resume());
        using var next = session.BeginConnection()!;
        interrupted.Dispose();
        Assert.True(next.IsCurrent);
    }

    [Fact]
    public void SuspendPreservesIdleDirectoryAndCancelsOnlyPlaybackProbe()
    {
        var session = new SourceBrowserSession();
        session.BeginLoad()!.Dispose();
        Assert.False(session.Suspend());
        Assert.False(session.Resume());
        using var probe = session.BeginProbe()!;
        Assert.False(session.Suspend());
        Assert.True(probe.Token.IsCancellationRequested);
        Assert.False(session.Resume());
        Assert.False(probe.IsCurrent);
    }

    [Fact]
    public void ListRefreshIsIndependentAndDeferredWhileSuspended()
    {
        var session = new SourceBrowserSession();
        using var listing = session.BeginSourceList()!;
        using var probe = session.BeginProbe()!;
        using var replacement = session.BeginSourceList()!;
        Assert.True(listing.Token.IsCancellationRequested);
        Assert.True(probe.IsCurrent);
        Assert.False(session.Suspend());
        Assert.False(replacement.IsCurrent);
        Assert.True(session.Resume());
        Assert.False(session.Suspend());
        Assert.Null(session.BeginSourceList());
        Assert.Null(session.BeginSourceList());
        Assert.True(session.Resume());
        Assert.False(session.Resume());
    }

    [Fact]
    public async Task LateResultAndLateFailureCannotPublishAfterReset()
    {
        var session = new SourceBrowserSession();
        var result = new TaskCompletionSource<string>();
        var failure = new TaskCompletionSource<string>();
        var status = "新目录";
        async Task ReadAsync(Task<string> response)
        {
            using var load = session.BeginLoad()!;
            try
            {
                var value = await response;
                if (load.IsCurrent) status = value;
            }
            catch (IOException ex)
            {
                if (load.IsCurrent) status = ex.Message;
            }
        }

        var first = ReadAsync(result.Task);
        var second = ReadAsync(failure.Task);
        session.Reset();
        using var next = session.BeginLoad()!;
        failure.SetException(new IOException("旧错误"));
        await second;
        result.SetResult("旧目录");
        await first;
        Assert.Equal("新目录", status);
        Assert.True(next.IsCurrent);
    }
}
