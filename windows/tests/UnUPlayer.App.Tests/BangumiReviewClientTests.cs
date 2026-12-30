using System.Net;
using System.Text;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiReviewClientTests
{
    [Fact]
    public async Task GetSubjectReviewsSendsExpectedRequestAndParsesPage()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(
                "https://next.bgm.tv/p1/subjects/400602/reviews?limit=20&offset=40",
                request.RequestUri!.AbsoluteUri);
            Assert.Contains("application/json", request.Headers.Accept.ToString());
            Assert.StartsWith("UnU-Player/", request.Headers.UserAgent.ToString());
            return JsonResponse("""
                {
                  "data": [
                    {
                      "id": 301,
                      "user": {
                        "id": 7,
                        "username": "u",
                        "nickname": "作者",
                        "avatar": { "small": "https://lain.bgm.tv/pic/user/s/7.jpg" }
                      },
                      "entry": {
                        "id": 9001,
                        "title": "长评\t标题",
                        "summary": "[b]摘要[/b] [spoiler]秘密[/spoiler]",
                        "replies": 12,
                        "createdAt": 1710000000,
                        "updatedAt": 1710000100
                      }
                    },
                    {
                      "id": 302,
                      "user": {
                        "id": 8,
                        "username": "u2",
                        "avatar": { "small": "https://lain.bgm.tv:8443/pic/user/s/8.jpg" }
                      },
                      "entry": {
                        "id": 9002,
                        "title": "REVIEW_TITLE",
                        "summary": "",
                        "replies": -3,
                        "createdAt": -5
                      }
                    },
                    { "id": 303, "entry": null },
                    { "id": 304, "entry": { "id": 0, "title": "坏 blog" } },
                    {
                      "id": 305,
                      "entry": { "id": 9003, "title": "重复" }
                    },
                    {
                      "id": 305,
                      "user": { "id": 9, "nickname": "dup" },
                      "entry": { "id": 9004, "title": "重复 id" }
                    },
                    { "id": 0, "entry": { "id": 9005, "title": "坏 id" } },
                    "bad"
                  ],
                  "total": 80
                }
                """.Replace("REVIEW_TITLE", new string('长', 250)));
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var page = await client.GetSubjectReviewsAsync(400602, 20, 40);

        Assert.Equal(80, page.Total);
        Assert.Equal(40, page.Offset);
        Assert.Equal(20, page.Limit);
        Assert.True(page.HasMore);
        Assert.Equal(60, page.NextOffset);
        Assert.Equal([301, 302, 305], page.Reviews.Select(review => review.Id));

        var first = page.Reviews[0];
        Assert.Equal(9001, first.BlogId);
        Assert.Equal("长评标题", first.Title);
        Assert.Equal("摘要 [剧透内容]", first.Summary);
        Assert.Equal(7, first.Author.Id);
        Assert.Equal("作者", first.Author.DisplayName);
        Assert.Equal("https://lain.bgm.tv/pic/user/s/7.jpg", first.Author.AvatarUrl);
        Assert.Equal(12, first.ReplyCount);
        Assert.Equal(1710000000, first.CreatedAtSeconds);

        var second = page.Reviews[1];
        Assert.Equal(9002, second.BlogId);
        Assert.Equal(200, second.Title.Length);
        Assert.Equal(string.Empty, second.Summary);
        Assert.Equal("u2", second.Author.DisplayName);
        Assert.Null(second.Author.AvatarUrl);
        Assert.Equal(0, second.ReplyCount);
        Assert.Equal(0, second.CreatedAtSeconds);

        var third = page.Reviews[2];
        Assert.Equal(9003, third.BlogId);
        Assert.Equal("Bangumi 用户", third.Author.DisplayName);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ClampsReviewPagingAndValidatesPageContracts()
    {
        var handler = new StubHandler(request =>
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            if (path.EndsWith("/subjects/1/reviews"))
            {
                Assert.Contains("limit=50&offset=0", uri.Query);
                return JsonResponse("""{ "data": [], "total": 0 }""");
            }
            if (path.EndsWith("/subjects/2/reviews")) return JsonResponse("""{ "data": [], "total": "5" }""");
            if (path.EndsWith("/subjects/3/reviews"))
            {
                return JsonResponse("""{ "data": [""" +
                    string.Join(',', Enumerable.Repeat("""{"id": 1, "entry": {"id": 2}}""", 51)) +
                    """], "total": 51 }""");
            }
            if (path.EndsWith("/subjects/4/reviews")) return JsonResponse("not json");
            if (path.EndsWith("/subjects/5/reviews")) return JsonResponse("""{ "data": [], "total": -1 }""");
            return JsonResponse("""{ "data": [], "total": 0 }""");
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetSubjectReviewsAsync(0));
        var clamped = await client.GetSubjectReviewsAsync(1, limit: 999, offset: -5);
        Assert.Empty(clamped.Reviews);
        Assert.False(clamped.HasMore);

        var stringTotal = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectReviewsAsync(2));
        Assert.Contains("格式无效", stringTotal.Message);
        var tooMany = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectReviewsAsync(3));
        Assert.Contains("格式无效", tooMany.Message);
        var invalidJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectReviewsAsync(4));
        Assert.Contains("解析失败", invalidJson.Message);
        var negativeTotal = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectReviewsAsync(5));
        Assert.Contains("格式无效", negativeTotal.Message);
    }

    [Fact]
    public async Task GetReviewDetailFetchesBlogAndRepliesAndBuildsTree()
    {
        var requests = new List<string>();
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add(path);
            if (path.EndsWith("/blogs/378392"))
            {
                return JsonResponse("""
                    {
                      "id": 378392,
                      "type": 1,
                      "uid": 9,
                      "title": "长评\t标题",
                      "content": "正文 [mask]剧透[/mask] [b]结束[/b]",
                      "createdAt": 1710000000,
                      "user": {
                        "id": 88,
                        "username": "author",
                        "nickname": "长评作者",
                        "sign": "签名",
                        "avatar": { "small": "https://lain.bgm.tv/pic/user/s/88.jpg" }
                      }
                    }
                    """);
            }
            if (path.EndsWith("/blogs/378392/comments"))
            {
                return JsonResponse("""
                    [
                      {
                        "id": 601,
                        "mainID": 378392,
                        "content": "回复博客",
                        "user": {
                          "id": 2,
                          "nickname": "甲",
                          "avatar": { "medium": "https://lain.bgm.tv/pic/user/m/2.jpg" }
                        },
                        "relatedID": 0
                      },
                      {
                        "id": 602,
                        "mainID": 378392,
                        "content": "回复 601",
                        "user": { "id": 3, "nickname": "乙" },
                        "relatedID": 601
                      },
                      {
                        "id": 603,
                        "mainID": 378392,
                        "content": "回复 602",
                        "user": { "id": 4, "nickname": "丙" },
                        "relatedID": 602,
                        "replies": [
                          {
                            "id": 604,
                            "mainID": 378392,
                            "content": "嵌套",
                            "creator": {
                              "id": 5,
                              "nickname": "丁",
                              "avatar": { "small": "https://lain.bgm.tv/pic/user/s/5.jpg" }
                            },
                            "relatedID": 603
                          }
                        ]
                      },
                      {
                        "id": 605,
                        "mainID": 0,
                        "content": "指博客",
                        "user": { "id": 6, "nickname": "戊" },
                        "relatedID": 378392
                      }
                    ]
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var detail = await client.GetReviewDetailAsync(378392);

        Assert.Equal(["/p1/blogs/378392", "/p1/blogs/378392/comments"], requests);
        Assert.Equal(378392, detail.ReviewId);
        Assert.Equal("长评标题", detail.Title);
        Assert.Equal(378392, detail.MainPost.Id);
        Assert.Equal("长评作者", detail.MainPost.Author.DisplayName);
        Assert.Equal(88, detail.MainPost.Author.Id);
        Assert.Equal("签名", detail.MainPost.Author.Signature);
        Assert.Equal("https://lain.bgm.tv/pic/user/s/88.jpg", detail.MainPost.Author.AvatarUrl);
        Assert.Equal("正文 [剧透内容] 结束", detail.MainPost.Content);
        Assert.NotNull(detail.MainPost.RichContent);
        Assert.True(detail.MainPost.RichContent!.HasSpoiler);
        Assert.Equal(1710000000, detail.MainPost.CreatedAtSeconds);
        Assert.Equal(378392, detail.MainPost.RelatedCommentId);
        Assert.Null(detail.MainPost.ReplyToAuthorName);

        Assert.Equal([601, 602, 603, 604, 605], detail.Replies.Select(reply => reply.Id));
        Assert.NotNull(detail.Replies[0].RichContent);
        Assert.Equal("回复博客", detail.Replies[0].RichContent!.PlainText());
        Assert.Equal(BangumiTopicTree.RootParentId, detail.Replies[0].RelatedCommentId);
        Assert.Null(detail.Replies[0].ReplyToAuthorName);
        Assert.Equal("https://lain.bgm.tv/pic/user/m/2.jpg", detail.Replies[0].Author.AvatarUrl);
        Assert.Equal(601, detail.Replies[1].RelatedCommentId);
        Assert.Equal("甲", detail.Replies[1].ReplyToAuthorName);
        Assert.Equal(602, detail.Replies[2].RelatedCommentId);
        Assert.Equal("乙", detail.Replies[2].ReplyToAuthorName);
        Assert.Equal(603, detail.Replies[3].RelatedCommentId);
        Assert.Equal("丙", detail.Replies[3].ReplyToAuthorName);
        Assert.Equal("https://lain.bgm.tv/pic/user/s/5.jpg", detail.Replies[3].Author.AvatarUrl);
        Assert.Equal(BangumiTopicTree.RootParentId, detail.Replies[4].RelatedCommentId);
        Assert.Null(detail.Replies[4].ReplyToAuthorName);

        var tree = BangumiTopicTree.Build(detail.Replies, BangumiTopicTree.RootParentId);
        Assert.Equal([601L, 605L], tree.Select(node => node.Reply.Id));
        Assert.Equal([602L], tree[0].Children.Select(node => node.Reply.Id));
        Assert.Equal([603L], tree[0].Children[0].Children.Select(node => node.Reply.Id));
        Assert.Equal([604L], tree[0].Children[0].Children[0].Children.Select(node => node.Reply.Id));
        Assert.Empty(tree[1].Children);
    }

    [Fact]
    public async Task ReviewDetailHandlesEmptyCommentsAndRejectsInvalidContracts()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/blogs/1"))
            {
                return JsonResponse("""{ "id": 1, "uid": 2, "title": "空回帖", "content": "正文", "createdAt": 1 }""");
            }
            if (path.EndsWith("/blogs/1/comments")) return JsonResponse("[]");
            if (path.EndsWith("/blogs/2"))
            {
                return JsonResponse("""{ "id": 2, "title": "第二篇", "content": "正文" }""");
            }
            if (path.EndsWith("/blogs/2/comments"))
            {
                return JsonResponse("""
                    [
                      {
                        "id": "bad",
                        "mainID": 2,
                        "content": "坏容器",
                        "replies": [
                          {
                            "id": "bad2",
                            "mainID": 2,
                            "content": "坏容器二层",
                            "replies": [{ "id": 701, "mainID": 2, "content": "子回帖" }]
                          }
                        ]
                      },
                      { "id": 702, "mainID": 2, "content": "首次" },
                      {
                        "id": 702,
                        "mainID": 2,
                        "content": "重复容器",
                        "replies": [
                          {
                            "id": 703,
                            "mainID": 2,
                            "content": "重复父的子回帖",
                            "replies": [{ "id": 704, "mainID": 2, "content": "重复父的孙回帖" }]
                          }
                        ]
                      }
                    ]
                    """);
            }
            if (path.EndsWith("/blogs/3"))
            {
                return JsonResponse("""{ "id": 999, "title": "错配", "content": "正文" }""");
            }
            if (path.EndsWith("/blogs/4")) return JsonResponse("""{ "title": "缺 id", "content": "正文" }""");
            if (path.EndsWith("/blogs/5")) return JsonResponse("""{ "id": 0, "content": "正文" }""");
            if (path.EndsWith("/blogs/6")) return JsonResponse("not json");
            if (path.EndsWith("/blogs/7")) return JsonResponse("""{ "id": 7, "content": "正文" }""");
            if (path.EndsWith("/blogs/7/comments")) return JsonResponse("""{ "bad": true }""");
            if (path.EndsWith("/blogs/8")) return JsonResponse("""{ "id": 8, "content": "正文" }""");
            if (path.EndsWith("/blogs/8/comments"))
            {
                return JsonResponse("""[{ "id": 1, "mainID": 999, "content": "错 mainID" }]""");
            }
            if (path.EndsWith("/blogs/9")) return JsonResponse("""{ "id": 9, "content": "正文" }""");
            if (path.EndsWith("/blogs/9/comments"))
            {
                return JsonResponse("""[{ "id": 1, "mainID": -1, "content": "负 mainID" }]""");
            }
            if (path.EndsWith("/blogs/10")) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (path.EndsWith("/blogs/11")) return JsonResponse("""{ "id": 11, "content": "正文" }""");
            if (path.EndsWith("/blogs/11/comments")) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path.EndsWith("/blogs/12")) return JsonResponse("""{ "id": 12, "content": "正文" }""");
            if (path.EndsWith("/blogs/12/comments"))
            {
                return JsonResponse("""
                    [
                      { "id": 2, "content": "缺 mainID" },
                      { "id": 3, "main_id": 12, "content": "别名 mainID" }
                    ]
                    """);
            }
            if (path.EndsWith("/blogs/13")) return JsonResponse("""{ "id": 13, "content": "正文" }""");
            if (path.EndsWith("/blogs/13/comments"))
            {
                return JsonResponse("""[{ "id": 1, "mainID": 9007199254740993.5, "content": "小数" }]""");
            }
            if (path.EndsWith("/blogs/14")) return JsonResponse("""{ "id": 14, "content": "正文" }""");
            if (path.EndsWith("/blogs/14/comments"))
            {
                return JsonResponse("""[{ "id": 1, "mainID": -9223372036854775809, "content": "负溢出" }]""");
            }
            if (path.EndsWith("/blogs/15")) return JsonResponse("""{ "id": 15, "content": "正文" }""");
            if (path.EndsWith("/blogs/15/comments")) return JsonResponse("not json");
            if (path.EndsWith("/blogs/16")) return JsonResponse("""{ "id": -5, "content": "正文" }""");
            if (path.EndsWith("/blogs/17")) return JsonResponse("""{ "id": 100.5, "content": "正文" }""");
            if (path.EndsWith("/blogs/18")) return JsonResponse("""{ "id": 9223372036854775808, "content": "正文" }""");
            return JsonResponse("[]");
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetReviewDetailAsync(0));
        var empty = await client.GetReviewDetailAsync(1);
        Assert.Empty(empty.Replies);
        Assert.Equal(1, empty.MainPost.Id);
        Assert.Equal(2, empty.MainPost.Author.Id);

        var containers = await client.GetReviewDetailAsync(2);
        Assert.Equal([701, 702, 703, 704], containers.Replies.Select(reply => reply.Id));
        Assert.Equal(BangumiTopicTree.RootParentId, containers.Replies[0].RelatedCommentId);
        Assert.Equal(BangumiTopicTree.RootParentId, containers.Replies[1].RelatedCommentId);
        Assert.Equal(702, containers.Replies[2].RelatedCommentId);
        Assert.Equal("Bangumi 用户", containers.Replies[2].ReplyToAuthorName);
        Assert.Equal(703, containers.Replies[3].RelatedCommentId);
        Assert.Equal("Bangumi 用户", containers.Replies[3].ReplyToAuthorName);

        var mismatch = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(3));
        Assert.Contains("长评 ID 不一致", mismatch.Message);
        var missingId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(4));
        Assert.Contains("格式无效", missingId.Message);
        var zeroId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(5));
        Assert.Contains("格式无效", zeroId.Message);
        var invalidJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(6));
        Assert.Contains("解析失败", invalidJson.Message);
        var negativeRootId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(16));
        Assert.Contains("格式无效", negativeRootId.Message);
        var fractionalRootId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(17));
        Assert.Contains("格式无效", fractionalRootId.Message);
        var overflowRootId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(18));
        Assert.Contains("格式无效", overflowRootId.Message);
        var invalidComments = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(7));
        Assert.Contains("格式无效", invalidComments.Message);
        var mainIdMismatch = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(8));
        Assert.Contains("mainID 不一致", mainIdMismatch.Message);
        var mainIdNegative = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(9));
        Assert.Contains("格式无效", mainIdNegative.Message);
        var blogServerError = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(10));
        Assert.Equal(500, blogServerError.StatusCode);
        var commentsNotFound = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(11));
        Assert.Equal(404, commentsNotFound.StatusCode);

        var mainIdFallback = await client.GetReviewDetailAsync(12);
        Assert.Equal([2L, 3L], mainIdFallback.Replies.Select(reply => reply.Id));
        Assert.All(mainIdFallback.Replies, reply =>
        {
            Assert.Equal(BangumiTopicTree.RootParentId, reply.RelatedCommentId);
            Assert.Null(reply.ReplyToAuthorName);
        });
        var fractionalMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(13));
        Assert.Contains("格式无效", fractionalMainId.Message);
        var overflowMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(14));
        Assert.Contains("格式无效", overflowMainId.Message);
        var invalidCommentsJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(15));
        Assert.Contains("解析失败", invalidCommentsJson.Message);
    }

    [Fact]
    public async Task ReviewDetailRootSentinelSupportsCommentIdEqualToBlogId()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/blogs/100"))
            {
                return JsonResponse("""{ "id": 100, "uid": 1, "title": "同号", "content": "正文", "createdAt": 1 }""");
            }
            if (path.EndsWith("/blogs/100/comments"))
            {
                return JsonResponse("""
                    [
                      {
                        "id": 100,
                        "mainID": 100,
                        "content": "与 blog 同号的回复",
                        "user": { "id": 2, "nickname": "甲" },
                        "replies": [
                          {
                            "id": 101,
                            "mainID": 100,
                            "content": "显式指同号评论",
                            "user": { "id": 3, "nickname": "乙" },
                            "relatedID": 100
                          },
                          {
                            "id": 102,
                            "mainID": 100,
                            "content": "缺 relatedID 回落到父评论",
                            "user": { "id": 4, "nickname": "丙" }
                          }
                        ]
                      },
                      {
                        "id": 103,
                        "mainID": 100,
                        "content": "顶层回复显式指同号评论",
                        "user": { "id": 5, "nickname": "丁" },
                        "relatedID": 100
                      }
                    ]
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var detail = await client.GetReviewDetailAsync(100);

        Assert.Equal([100, 101, 102, 103], detail.Replies.Select(reply => reply.Id));
        Assert.Equal(BangumiTopicTree.RootParentId, detail.Replies[0].RelatedCommentId);
        Assert.Null(detail.Replies[0].ReplyToAuthorName);
        Assert.Equal(100, detail.Replies[1].RelatedCommentId);
        Assert.Equal("甲", detail.Replies[1].ReplyToAuthorName);
        Assert.Equal(100, detail.Replies[2].RelatedCommentId);
        Assert.Equal("甲", detail.Replies[2].ReplyToAuthorName);
        Assert.Equal(100, detail.Replies[3].RelatedCommentId);
        Assert.Equal("甲", detail.Replies[3].ReplyToAuthorName);
        var tree = BangumiTopicTree.Build(detail.Replies, BangumiTopicTree.RootParentId);
        var root = Assert.Single(tree);
        Assert.Equal(100, root.Reply.Id);
        Assert.Equal([101L, 102L, 103L], root.Children.Select(node => node.Reply.Id));
    }

    [Fact]
    public async Task ReviewDetailPromotesRootTargetsPreservesSiblingsAndBreaksCycles()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/blogs/500"))
            {
                return JsonResponse("""{ "id": 500, "uid": 1, "title": "关系图", "content": "正文" }""");
            }
            if (path.EndsWith("/blogs/500/comments"))
            {
                return JsonResponse("""
                    [
                      {
                        "id": 701,
                        "mainID": 500,
                        "content": "指兄弟",
                        "user": { "id": 1, "nickname": "甲" },
                        "relatedID": 702
                      },
                      {
                        "id": 702,
                        "mainID": 500,
                        "content": "被兄弟指",
                        "user": { "id": 2, "nickname": "乙" }
                      },
                      {
                        "id": 706,
                        "mainID": 500,
                        "content": "嵌套容器",
                        "user": { "id": 3, "nickname": "丙" },
                        "replies": [
                          {
                            "id": 707,
                            "mainID": 500,
                            "content": "嵌套但指博客",
                            "user": { "id": 4, "nickname": "丁" },
                            "relatedID": 500
                          },
                          {
                            "id": 712,
                            "mainID": 500,
                            "content": "跨分支指 702",
                            "user": { "id": 9, "nickname": "壬" },
                            "relatedID": 702
                          }
                        ]
                      },
                      {
                        "id": 703,
                        "mainID": 500,
                        "content": "环容器",
                        "user": { "id": 5, "nickname": "戊" },
                        "replies": [
                          {
                            "id": 704,
                            "mainID": 500,
                            "content": "环甲",
                            "user": { "id": 6, "nickname": "己" },
                            "relatedID": 705,
                            "replies": [
                              {
                                "id": 705,
                                "mainID": 500,
                                "content": "环乙",
                                "user": { "id": 7, "nickname": "庚" },
                                "relatedID": 704
                              }
                            ]
                          },
                          {
                            "id": 708,
                            "mainID": 500,
                            "content": "指不存在",
                            "user": { "id": 8, "nickname": "辛" },
                            "relatedID": 999999
                          }
                        ]
                      },
                      {
                        "id": 709,
                        "mainID": 500,
                        "content": "自指",
                        "user": { "id": 10, "nickname": "子" },
                        "relatedID": 709
                      },
                      {
                        "id": 710,
                        "mainID": 500,
                        "content": "后代成环父",
                        "user": { "id": 11, "nickname": "丑" },
                        "relatedID": 711,
                        "replies": [
                          {
                            "id": 711,
                            "mainID": 500,
                            "content": "后代成环子",
                            "user": { "id": 12, "nickname": "寅" }
                          }
                        ]
                      }
                    ]
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var detail = await client.GetReviewDetailAsync(500);

        Assert.Equal(
            [701, 702, 706, 707, 712, 703, 704, 705, 708, 709, 710, 711],
            detail.Replies.Select(reply => reply.Id));
        Assert.Equal(702, detail.Replies[0].RelatedCommentId);
        Assert.Equal("乙", detail.Replies[0].ReplyToAuthorName);
        Assert.Equal(BangumiTopicTree.RootParentId, detail.Replies[1].RelatedCommentId);
        Assert.Equal(BangumiTopicTree.RootParentId, detail.Replies[3].RelatedCommentId);
        Assert.Null(detail.Replies[3].ReplyToAuthorName);
        Assert.Equal(702, detail.Replies[4].RelatedCommentId);
        Assert.Equal("乙", detail.Replies[4].ReplyToAuthorName);
        Assert.Equal(703, detail.Replies[6].RelatedCommentId);
        Assert.Equal("戊", detail.Replies[6].ReplyToAuthorName);
        Assert.Equal(704, detail.Replies[7].RelatedCommentId);
        Assert.Equal("己", detail.Replies[7].ReplyToAuthorName);
        Assert.Equal(703, detail.Replies[8].RelatedCommentId);
        Assert.Equal("戊", detail.Replies[8].ReplyToAuthorName);
        Assert.Equal(BangumiTopicTree.RootParentId, detail.Replies[9].RelatedCommentId);
        Assert.Null(detail.Replies[9].ReplyToAuthorName);
        Assert.Equal(BangumiTopicTree.RootParentId, detail.Replies[10].RelatedCommentId);
        Assert.Null(detail.Replies[10].ReplyToAuthorName);
        Assert.Equal(710, detail.Replies[11].RelatedCommentId);
        Assert.Equal("丑", detail.Replies[11].ReplyToAuthorName);

        var tree = BangumiTopicTree.Build(detail.Replies, BangumiTopicTree.RootParentId);
        Assert.Equal([702L, 706L, 707L, 703L, 709L, 710L], tree.Select(node => node.Reply.Id));
        Assert.Equal([701L, 712L], tree[0].Children.Select(node => node.Reply.Id));
        Assert.Equal([704L, 708L], tree[3].Children.Select(node => node.Reply.Id));
        Assert.Equal([705L], tree[3].Children[0].Children.Select(node => node.Reply.Id));
        Assert.Equal([711L], tree[5].Children.Select(node => node.Reply.Id));
    }

    [Fact]
    public void AccumulatorMergesPagesDeduplicatesAndCapsLoadedReviews()
    {
        var accumulator = new BangumiReviewAccumulator();
        accumulator.Apply(new BangumiReviewPage([Review(1), Review(2)], 5, 0, 2));
        Assert.Equal([1L, 2L], accumulator.Reviews.Select(review => review.Id));
        Assert.Equal(5, accumulator.Total);
        Assert.Equal(2, accumulator.NextOffset);
        Assert.True(accumulator.HasMore);

        accumulator.Apply(new BangumiReviewPage([Review(2), Review(3)], 5, 2, 2));
        Assert.Equal([1L, 2L, 3L], accumulator.Reviews.Select(review => review.Id));
        Assert.Equal(4, accumulator.NextOffset);
        Assert.True(accumulator.HasMore);

        accumulator.Apply(new BangumiReviewPage([Review(4), Review(5)], 5, 4, 2));
        Assert.Equal(5, accumulator.Reviews.Count);
        Assert.Equal(5, accumulator.NextOffset);
        Assert.False(accumulator.HasMore);

        accumulator.Reset();
        Assert.Empty(accumulator.Reviews);
        Assert.Equal(0, accumulator.Total);
        Assert.False(accumulator.HasMore);
        accumulator.Apply(new BangumiReviewPage([Review(1)], 50, 0, -5));
        Assert.False(accumulator.HasMore);
        Assert.Equal(0, accumulator.NextOffset);

        var extreme = new BangumiReviewPage([Review(1)], int.MaxValue, int.MaxValue - 5, 20);
        Assert.False(extreme.HasMore);
        Assert.Equal(int.MaxValue, extreme.NextOffset);
    }

    [Fact]
    public void AccumulatorStopsAtMaxLoadedReviews()
    {
        var accumulator = new BangumiReviewAccumulator();
        for (var offset = 0; offset < BangumiReviewAccumulator.MaxLoadedReviews; offset += 20)
        {
            var reviews = Enumerable.Range(offset + 1, 20).Select(id => Review(id)).ToList();
            accumulator.Apply(new BangumiReviewPage(reviews, 200, offset, 20));
        }
        Assert.Equal(BangumiReviewAccumulator.MaxLoadedReviews, accumulator.Reviews.Count);
        Assert.False(accumulator.HasMore);
        Assert.Equal(100, accumulator.NextOffset);
        var extra = Enumerable.Range(101, 20).Select(id => Review(id)).ToList();
        accumulator.Apply(new BangumiReviewPage(extra, 200, 100, 20));
        Assert.Equal(BangumiReviewAccumulator.MaxLoadedReviews, accumulator.Reviews.Count);
        Assert.False(accumulator.HasMore);
    }

    private static BangumiReview Review(long id) =>
        new(id, id + 1000, $"长评{id}", new BangumiCommentAuthor(id, "user", $"作者{id}", null), "摘要", 0, 1);

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(_handler(request));
        }
    }
}
