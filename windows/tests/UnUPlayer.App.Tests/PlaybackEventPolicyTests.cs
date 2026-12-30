using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlaybackEventPolicyTests
{
    [Fact]
    public void RedirectEndFileKeepsGateAndDoesNotReportTerminal()
    {
        var disposition = PlaybackEventPolicy.ClassifyEndFile(
            isRedirect: true,
            endGeneration: 2,
            latestGeneration: 2,
            entryId: 5,
            pendingOrGate: true,
            out var resolved);
        Assert.Equal(EndFileDisposition.Redirect, disposition);
        Assert.Equal(2, resolved);

        // 即使是旧代次重定向，也不应升级为 Terminal。
        var stale = PlaybackEventPolicy.ClassifyEndFile(
            isRedirect: true, endGeneration: 1, latestGeneration: 2, entryId: 3, pendingOrGate: true, out _);
        Assert.Equal(EndFileDisposition.Redirect, stale);
    }

    [Fact]
    public void EndFileIgnoresUnknownOrStaleGeneration()
    {
        Assert.Equal(EndFileDisposition.Ignore, PlaybackEventPolicy.ClassifyEndFile(
            isRedirect: false, endGeneration: 1, latestGeneration: 2, entryId: 1, pendingOrGate: false, out _));
        Assert.Equal(EndFileDisposition.Ignore, PlaybackEventPolicy.ClassifyEndFile(
            isRedirect: false, endGeneration: 0, latestGeneration: 2, entryId: 9, pendingOrGate: false, out _));
        Assert.Equal(EndFileDisposition.Ignore, PlaybackEventPolicy.ClassifyEndFile(
            isRedirect: false, endGeneration: 0, latestGeneration: 2, entryId: 0, pendingOrGate: true, out _));
    }

    [Fact]
    public void EndFileTerminalOnlyForCurrentGeneration()
    {
        var disposition = PlaybackEventPolicy.ClassifyEndFile(
            isRedirect: false, endGeneration: 2, latestGeneration: 2, entryId: 5, pendingOrGate: false, out var resolved);
        Assert.Equal(EndFileDisposition.Terminal, disposition);
        Assert.Equal(2, resolved);

        // 无 entry 映射且无挂起/门控时，归属当前最新代次。
        var fallback = PlaybackEventPolicy.ClassifyEndFile(
            isRedirect: false, endGeneration: 0, latestGeneration: 3, entryId: 0, pendingOrGate: false, out var fallbackGeneration);
        Assert.Equal(EndFileDisposition.Terminal, fallback);
        Assert.Equal(3, fallbackGeneration);
    }

    [Fact]
    public void StartFileResolvesOnlyAwaitingLatestOrCurrentRedirectEntry()
    {
        // redirect 产生的新 entry：确认是当前 playlist 条目后才归属最新代次。
        Assert.Equal(3, PlaybackEventPolicy.ResolveStartGeneration(
            entryId: 7, awaitingGeneration: 0, latestGeneration: 3, activeEntryId: 6, pendingOrGate: true, currentPlaylistEntryId: 7));
        Assert.Equal(0, PlaybackEventPolicy.ResolveStartGeneration(
            entryId: 7, awaitingGeneration: 0, latestGeneration: 3, activeEntryId: 6, pendingOrGate: true, currentPlaylistEntryId: 6));
        Assert.Equal(0, PlaybackEventPolicy.ResolveStartGeneration(
            entryId: 7, awaitingGeneration: 0, latestGeneration: 3, activeEntryId: 6, pendingOrGate: false, currentPlaylistEntryId: 7));

        // QueryCurrentPlaylistEntryId 失败时等待关联最新代次的兜底。
        Assert.Equal(3, PlaybackEventPolicy.ResolveStartGeneration(
            entryId: 0, awaitingGeneration: 3, latestGeneration: 3, activeEntryId: 0, pendingOrGate: true, currentPlaylistEntryId: 0));
        Assert.Equal(3, PlaybackEventPolicy.ResolveStartGeneration(
            entryId: 8, awaitingGeneration: 3, latestGeneration: 3, activeEntryId: 0, pendingOrGate: true, currentPlaylistEntryId: 0));

        // 旧代次等待标记或缺少归属信息时不接受。
        Assert.Equal(0, PlaybackEventPolicy.ResolveStartGeneration(
            entryId: 0, awaitingGeneration: 2, latestGeneration: 3, activeEntryId: 0, pendingOrGate: true, currentPlaylistEntryId: 0));
        Assert.Equal(0, PlaybackEventPolicy.ResolveStartGeneration(
            entryId: 0, awaitingGeneration: 0, latestGeneration: 3, activeEntryId: 0, pendingOrGate: true, currentPlaylistEntryId: 0));
    }
}
