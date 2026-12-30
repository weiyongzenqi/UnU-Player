using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiTopicTreeTests
{
    [Fact]
    public void BuildsTreeByRelatedIdPreservingOrder()
    {
        var replies = new[]
        {
            Reply(4, 2),
            Reply(2, 1),
            Reply(3, 1),
            Reply(5, 4),
        };
        var tree = BangumiTopicTree.Build(replies, mainId: 1);
        Assert.Equal([2L, 3L], tree.Select(node => node.Reply.Id));
        Assert.Equal([4L], tree[0].Children.Select(node => node.Reply.Id));
        Assert.Equal([5L], tree[0].Children[0].Children.Select(node => node.Reply.Id));
    }

    [Fact]
    public void FlattensDescendantsAtDepthCapWithoutLosingNodes()
    {
        var replies = Enumerable.Range(2, 6)
            .Select(id => Reply(id, id - 1))
            .ToList();
        var tree = BangumiTopicTree.Build(replies, mainId: 1, maxDepth: 4);
        var node = Assert.Single(tree);
        Assert.Equal(2, node.Reply.Id);
        for (var depth = 0; depth < 3; depth++) node = Assert.Single(node.Children);
        Assert.Equal(5, node.Reply.Id);
        Assert.Equal([6L, 7L], node.Children.Select(child => child.Reply.Id));
        Assert.All(node.Children, child => Assert.Empty(child.Children));
    }

    [Fact]
    public void BreaksCyclesAndPreservesUnreachableFallbackRoot()
    {
        // 4→3、3→5、5→4 构成唯一 ID 的环，与主楼 1→2 不可达；环应被切断且全部节点保留为兜底根。
        var replies = new[]
        {
            Reply(2, 1),
            Reply(4, 3),
            Reply(3, 5),
            Reply(5, 4),
        };
        var tree = BangumiTopicTree.Build(replies, mainId: 1);
        Assert.Equal([2L, 4L], tree.Select(node => node.Reply.Id));
        var node4 = tree[1];
        var node5 = Assert.Single(node4.Children);
        Assert.Equal(5, node5.Reply.Id);
        var node3 = Assert.Single(node5.Children);
        Assert.Equal(3, node3.Reply.Id);
        Assert.Empty(node3.Children);
        Assert.Equal([2L, 4L, 5L, 3L], FlattenIds(tree));
    }

    [Fact]
    public void SelfReferenceAndOrphansArePreservedOnce()
    {
        // 2 自引用且带子楼 3；9 指向不存在父楼 77；4 为主楼直属。
        var replies = new[]
        {
            Reply(2, 2),
            Reply(3, 2),
            Reply(4, 1),
            Reply(9, 77),
        };
        var tree = BangumiTopicTree.Build(replies, mainId: 1);
        Assert.Equal([4L, 2L, 9L], tree.Select(node => node.Reply.Id));
        Assert.Empty(tree[0].Children);
        Assert.Equal([3L], tree[1].Children.Select(node => node.Reply.Id));
        Assert.Empty(tree[1].Children[0].Children);
        Assert.Empty(tree[2].Children);
        Assert.Equal([4L, 2L, 3L, 9L], FlattenIds(tree));
    }

    [Fact]
    public void DuplicateReplyIdsAreIgnored()
    {
        var tree = BangumiTopicTree.Build([Reply(2, 1), Reply(2, 2), Reply(3, 2)], mainId: 1);
        var root = Assert.Single(tree);
        Assert.Equal(2, root.Reply.Id);
        Assert.Equal([3L], root.Children.Select(node => node.Reply.Id));
    }

    [Fact]
    public void FallbackRootIsMountedBeforeItsChildrenRegardlessOfInputOrder()
    {
        var tree = BangumiTopicTree.Build([Reply(3, 2), Reply(2, 2), Reply(4, 1)], mainId: 1);
        Assert.Equal([4L, 2L], tree.Select(node => node.Reply.Id));
        Assert.Equal([3L], tree[1].Children.Select(node => node.Reply.Id));
        Assert.Empty(tree[1].Children[0].Children);
    }

    [Fact]
    public void MainIdIsNeverMountedAsAChild()
    {
        var tree = BangumiTopicTree.Build([Reply(2, 1), Reply(1, 2)], mainId: 1);
        var root = Assert.Single(tree);
        Assert.Equal(2, root.Reply.Id);
        Assert.Empty(root.Children);
    }

    [Fact]
    public void AccumulatorMergesPagesByTopicIdAndCapsLoadedTopics()
    {
        var accumulator = new BangumiTopicAccumulator();
        accumulator.Apply(new BangumiTopicPage([Topic(1), Topic(2)], 5, 0, 2));
        Assert.Equal([1L, 2L], accumulator.Topics.Select(topic => topic.Id));
        Assert.Equal(5, accumulator.Total);
        Assert.Equal(2, accumulator.NextOffset);
        Assert.True(accumulator.HasMore);

        accumulator.Apply(new BangumiTopicPage([Topic(2), Topic(3)], 5, 2, 2));
        Assert.Equal([1L, 2L, 3L], accumulator.Topics.Select(topic => topic.Id));
        Assert.Equal(4, accumulator.NextOffset);
        Assert.True(accumulator.HasMore);

        accumulator.Apply(new BangumiTopicPage([Topic(4), Topic(5)], 5, 4, 2));
        Assert.Equal(5, accumulator.Topics.Count);
        Assert.Equal(5, accumulator.NextOffset);
        Assert.False(accumulator.HasMore);

        accumulator.Reset();
        Assert.Empty(accumulator.Topics);
        Assert.Equal(0, accumulator.Total);
        Assert.False(accumulator.HasMore);
    }

    [Fact]
    public void AccumulatorHandlesDuplicateOutOfOrderAndInvalidPages()
    {
        var accumulator = new BangumiTopicAccumulator();
        accumulator.Apply(new BangumiTopicPage([Topic(1), Topic(2)], 50, 0, 2));
        accumulator.Apply(new BangumiTopicPage([Topic(1), Topic(2)], 50, 0, 2));
        Assert.Equal([1L, 2L], accumulator.Topics.Select(topic => topic.Id));
        Assert.Equal(2, accumulator.NextOffset);
        Assert.True(accumulator.HasMore);

        accumulator.Apply(new BangumiTopicPage([Topic(11), Topic(12)], 50, 10, 2));
        Assert.Equal(12, accumulator.NextOffset);
        accumulator.Apply(new BangumiTopicPage([Topic(3), Topic(4)], 50, 2, 2));
        Assert.Equal([1L, 2L, 11L, 12L, 3L, 4L], accumulator.Topics.Select(topic => topic.Id));
        Assert.Equal(12, accumulator.NextOffset);

        accumulator.Reset();
        accumulator.Apply(new BangumiTopicPage([Topic(1)], 50, 0, 0));
        Assert.False(accumulator.HasMore);
        accumulator.Reset();
        accumulator.Apply(new BangumiTopicPage([Topic(1)], 50, 0, -5));
        Assert.False(accumulator.HasMore);
        Assert.Equal(0, accumulator.NextOffset);

        var extreme = new BangumiTopicPage([Topic(1)], int.MaxValue, int.MaxValue - 5, 20);
        Assert.False(extreme.HasMore);
        Assert.Equal(int.MaxValue, extreme.NextOffset);
    }

    [Fact]
    public void AccumulatorStopsAtMaxLoadedTopics()
    {
        var accumulator = new BangumiTopicAccumulator();
        for (var offset = 0; offset < BangumiTopicAccumulator.MaxLoadedTopics; offset += 20)
        {
            var pageTopics = Enumerable.Range(offset + 1, 20).Select(id => Topic(id)).ToList();
            accumulator.Apply(new BangumiTopicPage(pageTopics, 200, offset, 20));
        }
        Assert.Equal(BangumiTopicAccumulator.MaxLoadedTopics, accumulator.Topics.Count);
        Assert.False(accumulator.HasMore);
        Assert.Equal(100, accumulator.NextOffset);
        var extraTopics = Enumerable.Range(101, 20).Select(id => Topic(id)).ToList();
        accumulator.Apply(new BangumiTopicPage(extraTopics, 200, 100, 20));
        Assert.Equal(BangumiTopicAccumulator.MaxLoadedTopics, accumulator.Topics.Count);
        Assert.False(accumulator.HasMore);
    }

    private static IEnumerable<long> FlattenIds(IEnumerable<BangumiTopicReplyNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node.Reply.Id;
            foreach (var child in FlattenIds(node.Children)) yield return child;
        }
    }

    private static BangumiTopicReply Reply(long id, long related) =>
        new(id, new BangumiCommentAuthor(id, "user", $"用户{id}", null), 1, "内容", related, null);

    private static BangumiTopic Topic(long id) =>
        new(id, $"话题{id}", new BangumiCommentAuthor(id, "user", $"用户{id}", null), 0, 1, 1);
}
