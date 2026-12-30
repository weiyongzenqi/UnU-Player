using System.Net;
using System.Text;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiTopicClientTests
{
    [Fact]
    public async Task GetSubjectTopicsSendsExpectedRequestAndParsesPage()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(
                "https://next.bgm.tv/p1/subjects/400602/topics?limit=20&offset=40",
                request.RequestUri!.AbsoluteUri);
            Assert.Contains("application/json", request.Headers.Accept.ToString());
            Assert.StartsWith("UnU-Player/", request.Headers.UserAgent.ToString());
            return JsonResponse("""
                {
                  "data": [
                    {
                      "id": 201,
                      "title": " 讨论\t主题 ",
                      "creatorID": 3,
                      "creator": {
                        "id": 7,
                        "username": "creator",
                        "nickname": "楼主",
                        "sign": "签名",
                        "avatar": { "small": "https://lain.bgm.tv/pic/user/s/7.jpg" }
                      },
                      "replyCount": 5,
                      "createdAt": 1710000000,
                      "updatedAt": 1710000100,
                      "state": 0,
                      "display": 1
                    },
                    { "id": 202, "title": "维护中", "state": 1, "display": 1 },
                    { "id": 203, "title": "隐藏", "state": 0, "display": 0 },
                    { "id": 204, "title": " \r\n ", "state": 0, "display": 1 },
                    {
                      "id": 205,
                      "title": "无作者",
                      "creatorID": 9,
                      "replyCount": -3,
                      "createdAt": -100,
                      "updatedAt": -1
                    },
                    {
                      "id": 206,
                      "title": "TOPIC_TITLE",
                      "creatorID": 12,
                      "creator": { "id": 0, "username": "only" },
                      "replyCount": 999999999999,
                      "updatedAt": 5
                    },
                    { "id": 201, "title": "重复" },
                    { "id": 0, "title": "坏 id" },
                    "bad"
                  ],
                  "total": 80
                }
                """.Replace("TOPIC_TITLE", new string('长', 250)));
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var page = await client.GetSubjectTopicsAsync(400602, 20, 40);

        Assert.Equal(80, page.Total);
        Assert.Equal(40, page.Offset);
        Assert.Equal(20, page.Limit);
        Assert.True(page.HasMore);
        Assert.Equal(60, page.NextOffset);
        Assert.Equal([201, 205, 206], page.Topics.Select(topic => topic.Id));

        var first = page.Topics[0];
        Assert.Equal("讨论主题", first.Title);
        Assert.Equal(7, first.Author.Id);
        Assert.Equal("creator", first.Author.Username);
        Assert.Equal("楼主", first.Author.Nickname);
        Assert.Equal("签名", first.Author.Signature);
        Assert.Equal("https://lain.bgm.tv/pic/user/s/7.jpg", first.Author.AvatarUrl);
        Assert.Equal("楼主", first.Author.DisplayName);
        Assert.Equal(5, first.ReplyCount);
        Assert.Equal(1710000000, first.CreatedAtSeconds);
        Assert.Equal(1710000100, first.UpdatedAtSeconds);

        var noAuthor = page.Topics[1];
        Assert.Equal(9, noAuthor.Author.Id);
        Assert.Equal("Bangumi 用户", noAuthor.Author.DisplayName);
        Assert.Equal(0, noAuthor.ReplyCount);
        Assert.Equal(0, noAuthor.CreatedAtSeconds);
        Assert.Equal(0, noAuthor.UpdatedAtSeconds);

        var second = page.Topics[2];
        Assert.Equal(200, second.Title.Length);
        Assert.Equal(12, second.Author.Id);
        Assert.Equal("only", second.Author.DisplayName);
        Assert.Equal(int.MaxValue, second.ReplyCount);
        Assert.Equal(0, second.CreatedAtSeconds);
        Assert.Equal(5, second.UpdatedAtSeconds);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ClampsTopicPagingAndValidatesPageContracts()
    {
        var handler = new StubHandler(request =>
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            if (path.EndsWith("/subjects/1/topics"))
            {
                Assert.Contains("limit=50&offset=0", uri.Query);
                return JsonResponse("""{ "data": [], "total": 0 }""");
            }
            if (path.EndsWith("/subjects/2/topics")) return JsonResponse("""{ "data": [], "total": -1 }""");
            if (path.EndsWith("/subjects/3/topics"))
            {
                return JsonResponse("""{ "data": [""" +
                    string.Join(',', Enumerable.Repeat("""{"id": 1, "title": "x"}""", 51)) +
                    """], "total": 51 }""");
            }
            if (path.EndsWith("/subjects/4/topics")) return JsonResponse("not json");
            if (path.EndsWith("/subjects/5/topics")) return JsonResponse("""{ "data": [], "total": 1 }""");
            if (path.EndsWith("/subjects/6/topics"))
            {
                return JsonResponse("""
                    {
                      "data": [
                        { "id": 601, "title": "有效", "state": 0, "display": 1 },
                        { "id": 602, "title": "字符串 state", "state": "1", "display": 1 },
                        { "id": 603, "title": "布尔 display", "state": 0, "display": false },
                        { "id": "604", "title": "字符串 id" },
                        { "id": 605, "title": "null state", "state": null },
                        { "id": 606, "title": "缺省 state/display" },
                        { "id": 607, "title": "负数 display", "state": 0, "display": -1 },
                        { "id": 608, "title": "别名字段", "creatorID": null, "creator_id": 42 }
                      ],
                      "total": 3
                    }
                    """);
            }
            if (path.EndsWith("/subjects/7/topics")) return JsonResponse("""{ "data": [], "total": "5" }""");
            return JsonResponse("""{ "data": [], "total": 0 }""");
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetSubjectTopicsAsync(0));
        var clamped = await client.GetSubjectTopicsAsync(1, limit: 999, offset: -5);
        Assert.Empty(clamped.Topics);
        Assert.Equal(0, clamped.Total);

        var invalidTotal = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectTopicsAsync(2));
        Assert.Contains("格式无效", invalidTotal.Message);
        var tooMany = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectTopicsAsync(3));
        Assert.Contains("格式无效", tooMany.Message);
        var invalidJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectTopicsAsync(4));
        Assert.Contains("解析失败", invalidJson.Message);
        var extraFields = await client.GetSubjectTopicsAsync(5);
        Assert.Equal(1, extraFields.Total);
        Assert.Empty(extraFields.Topics);
        var typedFields = await client.GetSubjectTopicsAsync(6);
        Assert.Equal([601L, 606L, 608L], typedFields.Topics.Select(topic => topic.Id));
        Assert.Equal(42, typedFields.Topics[2].Author.Id);
        var stringTotal = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectTopicsAsync(7));
        Assert.Contains("格式无效", stringTotal.Message);
    }

    [Fact]
    public async Task GetTopicDetailParsesNestedTreeAndFallbackRelations()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(
                "https://next.bgm.tv/p1/subjects/-/topics/9001",
                request.RequestUri!.AbsoluteUri);
            return JsonResponse("""
                {
                  "id": 9001,
                  "creator": {
                    "id": 77,
                    "username": "op",
                    "nickname": "楼主",
                    "avatar": { "medium": "https://lain.bgm.tv/pic/user/m/77.jpg" }
                  },
                  "replies": [
                    {
                      "id": 501,
                      "content": "主楼 [spoiler]秘密[/spoiler]",
                      "creatorID": 77,
                      "createdAt": 100,
                      "replies": [
                        {
                          "id": 502,
                          "content": "[b]二楼[/b]",
                          "creator": {
                            "id": 88,
                            "username": "a",
                            "nickname": "甲",
                            "avatar": { "small": "https://lain.bgm.tv/pic/user/s/88.jpg" }
                          },
                          "creatorID": 88,
                          "createdAt": 101,
                          "mainID": 9001,
                          "relatedID": 501,
                          "replies": [
                            {
                              "id": 503,
                              "content": "楼中楼",
                              "user": {
                                "id": 99,
                                "nickname": "乙",
                                "avatar": { "small": "http://lain.bgm.tv/pic/user/s/99.jpg" }
                              },
                              "creatorID": 99,
                              "createdAt": 102,
                              "relatedID": 502
                            }
                          ]
                        },
                        {
                          "id": 504,
                          "content": "坏关联",
                          "user": { "id": 100, "nickname": "丙" },
                          "creatorID": 100,
                          "createdAt": -5,
                          "relatedID": 9999
                        }
                      ]
                    },
                    {
                      "id": 505,
                      "content": "直接回复",
                      "creator": { "id": 101, "username": "d" },
                      "creatorID": 101,
                      "mainID": 9001,
                      "relatedID": 9999
                    }
                  ]
                }
                """);
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var detail = await client.GetTopicDetailAsync(9001);

        Assert.Equal(9001, detail.TopicId);
        Assert.Equal(501, detail.MainReply.Id);
        Assert.Equal(77, detail.MainReply.Author.Id);
        Assert.Equal("楼主", detail.MainReply.Author.DisplayName);
        Assert.Equal("https://lain.bgm.tv/pic/user/m/77.jpg", detail.MainReply.Author.AvatarUrl);
        Assert.Equal("主楼 [剧透内容]", detail.MainReply.Content);
        Assert.NotNull(detail.MainReply.RichContent);
        Assert.True(detail.MainReply.RichContent!.HasSpoiler);
        Assert.Equal(501, detail.MainReply.RelatedCommentId);
        Assert.Null(detail.MainReply.ReplyToAuthorName);
        Assert.Equal([502, 503, 504, 505], detail.Replies.Select(reply => reply.Id));

        var second = detail.Replies[0];
        Assert.Equal("二楼", second.Content);
        Assert.NotNull(second.RichContent);
        Assert.Equal(
            BangumiTextStyle.Bold,
            Assert.IsType<BangumiRichTextNode.Styled>(second.RichContent!.Nodes[0]).Style);
        Assert.Equal("甲", second.Author.DisplayName);
        Assert.Equal("https://lain.bgm.tv/pic/user/s/88.jpg", second.Author.AvatarUrl);
        Assert.Equal(501, second.RelatedCommentId);
        Assert.Null(second.ReplyToAuthorName);

        var nested = detail.Replies[1];
        Assert.Equal("乙", nested.Author.DisplayName);
        Assert.Null(nested.Author.AvatarUrl);
        Assert.Equal(502, nested.RelatedCommentId);
        Assert.Equal("甲", nested.ReplyToAuthorName);

        var badRelation = detail.Replies[2];
        Assert.Equal(501, badRelation.RelatedCommentId);
        Assert.Null(badRelation.ReplyToAuthorName);
        Assert.Equal(0, badRelation.CreatedAtSeconds);

        var direct = detail.Replies[3];
        Assert.Equal("d", direct.Author.DisplayName);
        Assert.Equal(501, direct.RelatedCommentId);
        Assert.Null(direct.ReplyToAuthorName);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TopicDetailRejectsInvalidContractsAndOversizedPayload()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/topics/1"))
            {
                return JsonResponse("""{ "id": 999, "replies": [{ "id": 2, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/2")) return JsonResponse("""{ "id": 2, "replies": [] }""");
            if (path.EndsWith("/topics/3"))
            {
                return JsonResponse("""{ "id": 3, "replies": [{ "id": 4, "mainID": 999, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/4"))
            {
                return JsonResponse("""{ "id": 4, "replies": [{ "id": 0, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/5"))
            {
                return JsonResponse("""
                    {
                      "id": 5,
                      "replies": [
                        { "id": 6, "content": "主楼", "replies": [{ "id": 7, "mainID": 999, "content": "x" }] }
                      ]
                    }
                    """);
            }
            if (path.EndsWith("/topics/6")) return JsonResponse("""{ "id": 6, "replies": {} }""");
            if (path.EndsWith("/topics/7")) return JsonResponse("not json");
            if (path.EndsWith("/topics/8"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new OversizeContent(BangumiCommentClient.MaxTopicDetailResponseBytes + 1),
                };
            }
            if (path.EndsWith("/topics/9"))
            {
                return JsonResponse("""{ "id": "999", "replies": [{ "id": 2, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/10"))
            {
                return JsonResponse("""{ "id": 10, "replies": [{ "id": 2, "mainID": "999", "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/11"))
            {
                return JsonResponse("""{ "id": 11, "replies": [{ "id": 2, "mainID": 9223372036854775808, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/18"))
            {
                return JsonResponse("""{ "replies": [{ "id": 2, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/19"))
            {
                return JsonResponse("""{ "id": 0, "replies": [{ "id": 2, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/20"))
            {
                return JsonResponse("""{ "id": -5, "replies": [{ "id": 2, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/21"))
            {
                return JsonResponse("""{ "id": 21, "replies": [{ "id": 22, "mainID": 0, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/23"))
            {
                return JsonResponse("""{ "id": 23, "replies": [{ "id": 2, "mainID": -1, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/24"))
            {
                return JsonResponse("""
                    {
                      "id": 24,
                      "replies": [
                        {
                          "id": 501,
                          "content": "主楼",
                          "replies": [
                            { "id": 502, "content": "首次" },
                            { "id": 502, "mainID": 999, "content": "重复坏 mainID" }
                          ]
                        }
                      ]
                    }
                    """);
            }
            if (path.EndsWith("/topics/25"))
            {
                return JsonResponse("""{ "id": 25, "replies": [{ "id": 2, "mainID": 9007199254740993.5, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/26"))
            {
                return JsonResponse("""{ "id": 26, "replies": [{ "id": 2, "mainID": -9223372036854775809, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/27"))
            {
                return JsonResponse("""{ "id": 27, "replies": [{ "id": 2, "mainID": -9223372036854775807.0, "content": "x" }] }""");
            }
            if (path.EndsWith("/topics/28"))
            {
                return JsonResponse("""{ "id": 28, "replies": [{ "id": 1, "content": "x", "mainID": null, "main_id": 28 }] }""");
            }
            return JsonResponse("""{ "replies": [] }""");
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetTopicDetailAsync(0));
        var mismatch = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(1));
        Assert.Contains("ID 不一致", mismatch.Message);
        var empty = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(2));
        Assert.Contains("格式无效", empty.Message);
        var mainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(3));
        Assert.Contains("mainID 不一致", mainId.Message);
        var invalidMain = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(4));
        Assert.Contains("格式无效", invalidMain.Message);
        var nestedMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(5));
        Assert.Contains("mainID 不一致", nestedMainId.Message);
        var invalidReplies = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(6));
        Assert.Contains("格式无效", invalidReplies.Message);
        var invalidJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(7));
        Assert.Contains("解析失败", invalidJson.Message);
        var oversized = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(8));
        Assert.Contains("过大", oversized.Message);
        var stringId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(9));
        Assert.Contains("格式无效", stringId.Message);
        var stringMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(10));
        Assert.Contains("格式无效", stringMainId.Message);
        var hugeMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(11));
        Assert.Contains("格式无效", hugeMainId.Message);
        var missingId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(18));
        Assert.Contains("格式无效", missingId.Message);
        var zeroId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(19));
        Assert.Contains("格式无效", zeroId.Message);
        var negativeId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(20));
        Assert.Contains("格式无效", negativeId.Message);
        var zeroMainId = await client.GetTopicDetailAsync(21);
        Assert.Equal(22, zeroMainId.MainReply.Id);
        Assert.Equal(22, zeroMainId.MainReply.RelatedCommentId);
        var negativeMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(23));
        Assert.Contains("格式无效", negativeMainId.Message);
        var duplicateWrongMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(24));
        Assert.Contains("mainID 不一致", duplicateWrongMainId.Message);
        var fractionalMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(25));
        Assert.Contains("格式无效", fractionalMainId.Message);
        var negativeOverflowMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(26));
        Assert.Contains("格式无效", negativeOverflowMainId.Message);
        var negativeDecimalMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(27));
        Assert.Contains("格式无效", negativeDecimalMainId.Message);
        var aliasMainId = await client.GetTopicDetailAsync(28);
        Assert.Equal(28, aliasMainId.TopicId);
        Assert.Equal(1, aliasMainId.MainReply.Id);
    }

    [Fact]
    public async Task TopicDetailAcceptsExactLongMaxIdentity()
    {
        const long maxTopicId = long.MaxValue;
        var decimalId = maxTopicId + ".0";
        var handler = new StubHandler(request => JsonResponse(
            $$"""{"id":{{decimalId}},"replies":[{"id":1,"mainID":{{decimalId}},"content":"x"}]}"""));
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var detail = await client.GetTopicDetailAsync(maxTopicId);
        Assert.Equal(maxTopicId, detail.TopicId);
        Assert.Equal(1, detail.MainReply.Id);
    }

    [Fact]
    public async Task TopicDetailPreservesFlatSiblingRelatedTargetAndAuthor()
    {
        var handler = new StubHandler(_ => JsonResponse("""
            {
              "id": 9001,
              "replies": [
                {
                  "id": 501,
                  "content": "主楼",
                  "replies": [
                    {
                      "id": 502,
                      "content": "回复三楼",
                      "user": { "id": 2, "nickname": "甲" },
                      "relatedID": 503
                    },
                    {
                      "id": 503,
                      "content": "二楼",
                      "user": { "id": 3, "nickname": "乙" }
                    }
                  ]
                }
              ]
            }
            """));
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var detail = await client.GetTopicDetailAsync(9001);

        Assert.Equal([502, 503], detail.Replies.Select(reply => reply.Id));
        Assert.Equal(503, detail.Replies[0].RelatedCommentId);
        Assert.Equal("乙", detail.Replies[0].ReplyToAuthorName);
        Assert.Equal(501, detail.Replies[1].RelatedCommentId);
        Assert.Null(detail.Replies[1].ReplyToAuthorName);
        var tree = BangumiTopicTree.Build(detail.Replies, detail.MainReply.Id);
        var root = Assert.Single(tree);
        Assert.Equal(503, root.Reply.Id);
        Assert.Equal([502L], root.Children.Select(node => node.Reply.Id));
    }

    [Fact]
    public async Task TopicDetailFallsBackForChainIntoCycleAndPreservesDeepMainTarget()
    {
        var handler = new StubHandler(_ => JsonResponse("""
            {
              "id": 9001,
              "replies": [
                {
                  "id": 501,
                  "content": "主楼",
                  "replies": [
                    {
                      "id": 502,
                      "content": "链入环",
                      "user": { "id": 2, "nickname": "甲" },
                      "relatedID": 503
                    },
                    {
                      "id": 503,
                      "content": "环甲",
                      "user": { "id": 3, "nickname": "乙" },
                      "relatedID": 504
                    },
                    {
                      "id": 504,
                      "content": "环乙",
                      "user": { "id": 4, "nickname": "丙" },
                      "relatedID": 503
                    },
                    {
                      "id": 505,
                      "content": "深层指主楼",
                      "user": { "id": 5, "nickname": "丁" },
                      "relatedID": 501,
                      "replies": [
                        {
                          "id": 506,
                          "content": "子楼",
                          "user": { "id": 6, "nickname": "戊" },
                          "relatedID": 505
                        }
                      ]
                    }
                  ]
                }
              ]
            }
            """));
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var detail = await client.GetTopicDetailAsync(9001);

        Assert.Equal([502, 503, 504, 505, 506], detail.Replies.Select(reply => reply.Id));
        for (var index = 0; index < 3; index++)
        {
            Assert.Equal(501, detail.Replies[index].RelatedCommentId);
            Assert.Null(detail.Replies[index].ReplyToAuthorName);
        }
        Assert.Equal(501, detail.Replies[3].RelatedCommentId);
        Assert.Null(detail.Replies[3].ReplyToAuthorName);
        Assert.Equal(505, detail.Replies[4].RelatedCommentId);
        Assert.Equal("丁", detail.Replies[4].ReplyToAuthorName);

        var tree = BangumiTopicTree.Build(detail.Replies, detail.MainReply.Id);
        Assert.Equal([502L, 503L, 504L, 505L], tree.Select(node => node.Reply.Id));
        Assert.Equal([506L], tree[3].Children.Select(node => node.Reply.Id));
    }

    [Fact]
    public async Task TopicDetailPreservesChildrenOfInvalidAndDuplicateContainers()
    {
        var handler = new StubHandler(_ => JsonResponse("""
            {
              "id": 9001,
              "replies": [
                {
                  "id": 501,
                  "content": "主楼",
                  "replies": [
                    {
                      "id": "bad",
                      "content": "坏 id 容器",
                      "replies": [
                        {
                          "id": 503,
                          "content": "坏父楼的子楼",
                          "user": { "id": 3, "nickname": "乙" }
                        }
                      ]
                    },
                    {
                      "id": 502,
                      "content": "首次",
                      "user": { "id": 2, "nickname": "甲" }
                    },
                    {
                      "id": 502,
                      "content": "重复容器",
                      "replies": [
                        {
                          "id": 504,
                          "content": "重复父楼的子楼",
                          "user": { "id": 4, "nickname": "丙" }
                        }
                      ]
                    }
                  ]
                }
              ]
            }
            """));
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var detail = await client.GetTopicDetailAsync(9001);

        Assert.Equal([503, 502, 504], detail.Replies.Select(reply => reply.Id));
        var badParentChild = detail.Replies[0];
        Assert.Equal(501, badParentChild.RelatedCommentId);
        Assert.Null(badParentChild.ReplyToAuthorName);
        var duplicateParentChild = detail.Replies[2];
        Assert.Equal(502, duplicateParentChild.RelatedCommentId);
        Assert.Equal("甲", duplicateParentChild.ReplyToAuthorName);
    }

    [Fact]
    public async Task TopicDetailFallsBackFromSelfCycleAndDescendantRelations()
    {
        var handler = new StubHandler(request => JsonResponse("""
            {
              "id": 9001,
              "replies": [
                {
                  "id": 501,
                  "content": "主楼",
                  "replies": [
                    {
                      "id": 502,
                      "content": "自引用",
                      "user": { "id": 2, "nickname": "甲" },
                      "relatedID": 502,
                      "replies": [
                        {
                          "id": 503,
                          "content": "回复 502",
                          "user": { "id": 3, "nickname": "乙" },
                          "relatedID": 502
                        }
                      ]
                    },
                    {
                      "id": 504,
                      "content": "指向非祖先",
                      "user": { "id": 4, "nickname": "丙" },
                      "relatedID": 503
                    },
                    {
                      "id": 505,
                      "content": "指向后代",
                      "user": { "id": 5, "nickname": "丁" },
                      "relatedID": 506,
                      "replies": [
                        {
                          "id": 506,
                          "content": "回复父楼",
                          "user": { "id": 6, "nickname": "戊" },
                          "relatedID": 505
                        }
                      ]
                    }
                  ]
                }
              ]
            }
            """));
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var detail = await client.GetTopicDetailAsync(9001);

        Assert.Equal(9001, detail.TopicId);
        Assert.Equal([502, 503, 504, 505, 506], detail.Replies.Select(reply => reply.Id));
        Assert.Equal(501, detail.Replies[0].RelatedCommentId);
        Assert.Null(detail.Replies[0].ReplyToAuthorName);
        Assert.Equal(502, detail.Replies[1].RelatedCommentId);
        Assert.Equal("甲", detail.Replies[1].ReplyToAuthorName);
        Assert.Equal(503, detail.Replies[2].RelatedCommentId);
        Assert.Equal("乙", detail.Replies[2].ReplyToAuthorName);
        Assert.Equal(501, detail.Replies[3].RelatedCommentId);
        Assert.Null(detail.Replies[3].ReplyToAuthorName);
        Assert.Equal(505, detail.Replies[4].RelatedCommentId);
        Assert.Equal("丁", detail.Replies[4].ReplyToAuthorName);

        var tree = BangumiTopicTree.Build(detail.Replies, detail.MainReply.Id);
        Assert.Equal([502L, 505L], tree.Select(node => node.Reply.Id));
        Assert.Equal([503L], tree[0].Children.Select(node => node.Reply.Id));
        Assert.Equal([504L], tree[0].Children[0].Children.Select(node => node.Reply.Id));
        Assert.Equal([506L], tree[1].Children.Select(node => node.Reply.Id));
    }

    [Fact]
    public async Task TopicRequestsClassifyHttpStreamingOversizeTimeoutDisposeAndCancellation()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/subjects/11/topics")) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path.EndsWith("/subjects/12/topics")) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (path.EndsWith("/subjects/13/topics"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("plain text", Encoding.UTF8, "text/plain"),
                };
            }
            if (path.EndsWith("/subjects/14/topics"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new OversizeContent(BangumiCommentClient.MaxResponseBytes + 1),
                };
            }
            if (path.EndsWith("/subjects/15/topics"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamOversizeContent(BangumiCommentClient.MaxResponseBytes + 1),
                };
            }
            if (path.EndsWith("/subjects/-/topics/16"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamOversizeContent(BangumiCommentClient.MaxTopicDetailResponseBytes + 1),
                };
            }
            if (path.EndsWith("/subjects/-/topics/17"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "text/plain"),
                };
            }
            return JsonResponse("""{ "data": [], "total": 0 }""");
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);

        var notFound = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectTopicsAsync(11));
        Assert.Equal(404, notFound.StatusCode);
        Assert.Contains("HTTP 404", notFound.Message);
        var serverError = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectTopicsAsync(12));
        Assert.Equal(500, serverError.StatusCode);
        var nonJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectTopicsAsync(13));
        Assert.Contains("非 JSON", nonJson.Message);
        var oversizeLength = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectTopicsAsync(14));
        Assert.Contains("过大", oversizeLength.Message);
        var oversizeStream = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectTopicsAsync(15));
        Assert.Contains("过大", oversizeStream.Message);
        var oversizeDetail = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(16));
        Assert.Contains("过大", oversizeDetail.Message);
        var detailNonJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetTopicDetailAsync(17));
        Assert.Contains("非 JSON", detailNonJson.Message);

        using var canceledClient = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => canceledClient.GetSubjectTopicsAsync(1, ct: cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => canceledClient.GetTopicDetailAsync(1, cts.Token));

        using var timeoutHandler = new BlockingHandler();
        using var timeoutHttp = new HttpClient(timeoutHandler);
        using var timeoutClient = new BangumiCommentClient(
            timeoutHttp,
            BangumiCommentClient.DefaultBaseUrl,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(50));
        var timeout = await Assert.ThrowsAsync<BangumiCommentApiException>(
            () => timeoutClient.GetSubjectTopicsAsync(1));
        Assert.Contains("超时", timeout.Message);

        using var cancelListHandler = new BlockingHandler();
        using var cancelListHttp = new HttpClient(cancelListHandler);
        using var cancelListClient = new BangumiCommentClient(
            cancelListHttp,
            BangumiCommentClient.DefaultBaseUrl,
            TimeSpan.Zero);
        using var cancelListCts = new CancellationTokenSource();
        var pendingList = cancelListClient.GetSubjectTopicsAsync(1, ct: cancelListCts.Token);
        await cancelListHandler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancelListCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingList);

        using var cancelDetailHandler = new BlockingHandler();
        using var cancelDetailHttp = new HttpClient(cancelDetailHandler);
        using var cancelDetailClient = new BangumiCommentClient(
            cancelDetailHttp,
            BangumiCommentClient.DefaultBaseUrl,
            TimeSpan.Zero);
        using var cancelDetailCts = new CancellationTokenSource();
        var pendingDetail = cancelDetailClient.GetTopicDetailAsync(1, cancelDetailCts.Token);
        await cancelDetailHandler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancelDetailCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingDetail);

        using var blockingHandler = new BlockingHandler();
        using var blockingHttp = new HttpClient(blockingHandler);
        var disposeClient = new BangumiCommentClient(blockingHttp, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var pending = disposeClient.GetTopicDetailAsync(1);
        await blockingHandler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        disposeClient.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposeClient.GetSubjectTopicsAsync(1));
    }

    [Fact]
    public async Task SeparateTopicClientsShareRequestThrottle()
    {
        var timestamps = new List<long>();
        var handler = new StubHandler(_ =>
        {
            timestamps.Add(Environment.TickCount64);
            return JsonResponse("""{ "data": [], "total": 0 }""");
        });
        using var handlerScope = handler;
        using var http1 = new HttpClient(handler, disposeHandler: false);
        using var http2 = new HttpClient(handler, disposeHandler: false);
        using var first = new BangumiCommentClient(http1);
        using var second = new BangumiCommentClient(http2);
        await first.GetSubjectTopicsAsync(1);
        await second.GetSubjectTopicsAsync(1);
        await first.GetSubjectTopicsAsync(1);
        Assert.Equal(3, timestamps.Count);
        for (var index = 1; index < timestamps.Count; index++)
        {
            var gap = timestamps[index] - timestamps[index - 1];
            Assert.True(gap >= 150, $"请求间隔过短: {gap}ms");
        }
    }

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

    private sealed class BlockingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return JsonResponse("{}");
        }
    }

    private sealed class OversizeContent : HttpContent
    {
        public OversizeContent(long length)
        {
            Headers.ContentLength = length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = Headers.ContentLength ?? 0;
            return true;
        }
    }

    private sealed class StreamOversizeContent : HttpContent
    {
        private readonly long _length;

        public StreamOversizeContent(long length)
        {
            _length = length;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var buffer = new byte[64 * 1024];
            var remaining = _length;
            while (remaining > 0)
            {
                var count = (int)Math.Min(buffer.Length, remaining);
                await stream.WriteAsync(buffer.AsMemory(0, count));
                remaining -= count;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            return Task.FromResult<Stream>(new OversizeReadStream(_length));
        }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<Stream>(new OversizeReadStream(_length));
        }
    }

    private sealed class OversizeReadStream : Stream
    {
        private long _remaining;

        public OversizeReadStream(long length)
        {
            _remaining = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, _remaining);
            if (read <= 0) return 0;
            Array.Clear(buffer, offset, read);
            _remaining -= read;
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = (int)Math.Min(buffer.Length, _remaining);
            if (read <= 0) return ValueTask.FromResult(0);
            buffer.Span[..read].Clear();
            _remaining -= read;
            return ValueTask.FromResult(read);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
