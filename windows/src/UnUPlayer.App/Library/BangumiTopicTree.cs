namespace UnUPlayer.App.Library;

public sealed record BangumiTopicReplyNode(
    BangumiTopicReply Reply,
    IReadOnlyList<BangumiTopicReplyNode> Children);

/// <summary>Bangumi 讨论版与长评共享的回帖树组装：按 relatedCommentId 分组保序，visited 防止环引用重复挂载，深度封顶时后代拍平收纳；无法从主楼到达的节点优先按根节点挂载并保留全部节点。</summary>
public static class BangumiTopicTree
{
    /// <summary>无主楼回帖场景（长评）的虚拟根父 ID，与正整数评论/回帖 ID 空间隔离。</summary>
    public const long RootParentId = 0;
    public const int DefaultMaxDepth = 4;

    public static IReadOnlyList<BangumiTopicReplyNode> Build(
        IReadOnlyList<BangumiTopicReply> replies,
        long mainId,
        int maxDepth = DefaultMaxDepth)
    {
        ArgumentNullException.ThrowIfNull(replies);
        if (maxDepth < 1) maxDepth = 1;
        var byParent = new Dictionary<long, List<BangumiTopicReply>>();
        var byId = new Dictionary<long, BangumiTopicReply>();
        foreach (var reply in replies)
        {
            if (reply is null || reply.Id <= 0) continue;
            if (!byId.TryAdd(reply.Id, reply)) continue;
            if (!byParent.TryGetValue(reply.RelatedCommentId, out var children))
            {
                children = [];
                byParent[reply.RelatedCommentId] = children;
            }
            children.Add(reply);
        }
        var visited = new HashSet<long> { mainId };

        BangumiTopicReplyNode BuildNode(BangumiTopicReply reply, int depth)
        {
            IReadOnlyList<BangumiTopicReplyNode> children;
            if (depth >= maxDepth)
            {
                children = CollectDescendants(reply.Id)
                    .Select(descendant => new BangumiTopicReplyNode(descendant, []))
                    .ToList();
            }
            else
            {
                children = BuildChildren(reply.Id, depth + 1);
            }
            return new BangumiTopicReplyNode(reply, children);
        }

        List<BangumiTopicReplyNode> BuildChildren(long parentId, int depth)
        {
            var result = new List<BangumiTopicReplyNode>();
            if (!byParent.TryGetValue(parentId, out var siblings)) return result;
            foreach (var reply in siblings)
            {
                if (!visited.Add(reply.Id)) continue;
                result.Add(BuildNode(reply, depth));
            }
            return result;
        }

        List<BangumiTopicReply> CollectDescendants(long rootId)
        {
            var result = new List<BangumiTopicReply>();
            var stack = new Stack<long>();
            if (byParent.TryGetValue(rootId, out var direct))
            {
                for (var index = direct.Count - 1; index >= 0; index--) stack.Push(direct[index].Id);
            }
            while (stack.Count > 0)
            {
                var id = stack.Pop();
                if (!visited.Add(id)) continue;
                if (!byId.TryGetValue(id, out var reply)) continue;
                result.Add(reply);
                if (!byParent.TryGetValue(id, out var children)) continue;
                for (var index = children.Count - 1; index >= 0; index--)
                {
                    stack.Push(children[index].Id);
                }
            }
            return result;
        }

        BangumiTopicReply? FindCycleRoot(BangumiTopicReply start)
        {
            var path = new List<BangumiTopicReply>();
            var indexById = new Dictionary<long, int>();
            var current = start;
            while (true)
            {
                if (visited.Contains(current.Id)) return null;
                if (indexById.TryGetValue(current.Id, out var cycleStart)) return path[cycleStart];
                indexById[current.Id] = path.Count;
                path.Add(current);
                var parentId = current.RelatedCommentId;
                if (parentId == current.Id || !byId.TryGetValue(parentId, out var parent))
                {
                    return current;
                }
                current = parent;
            }
        }

        var roots = BuildChildren(mainId, 1);

        void AttachFallbackRoot(BangumiTopicReply reply)
        {
            if (reply is null || reply.Id <= 0 || !byId.ContainsKey(reply.Id)) return;
            if (!visited.Add(reply.Id)) return;
            roots.Add(BuildNode(reply, 1));
        }

        // 先挂载自引用/父楼缺失或已访问的节点，保证子楼不会先于其父楼成为兜底根。
        foreach (var reply in replies)
        {
            if (reply is null || reply.Id <= 0 || visited.Contains(reply.Id) || !byId.ContainsKey(reply.Id))
            {
                continue;
            }
            var parentId = reply.RelatedCommentId;
            var parentIsUnvisitedNode = parentId != reply.Id &&
                byId.ContainsKey(parentId) &&
                !visited.Contains(parentId);
            if (parentIsUnvisitedNode) continue;
            AttachFallbackRoot(reply);
        }
        // 剩余无根环路：从环上节点破环挂载，保证全部节点保留且只挂一次。
        foreach (var reply in replies)
        {
            if (reply is null || reply.Id <= 0 || visited.Contains(reply.Id) || !byId.ContainsKey(reply.Id))
            {
                continue;
            }
            var root = FindCycleRoot(reply) ?? reply;
            AttachFallbackRoot(root);
        }
        return roots;
    }
}
