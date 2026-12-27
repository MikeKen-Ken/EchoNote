using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Flora.Tests;

[Collection("ProjectMemory")]
public sealed class Wave4McpTests : IDisposable
{
    private readonly string profile = Directory.CreateTempSubdirectory("echo-w4-mcp-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(profile, true); } catch { }
    }

    private SessionStore OpenStore() => new(Path.Combine(profile, "Sessions"));

    private static MeetingMcp Start(string profileDir)
    {
        var mcp = new MeetingMcp(profileDir);
        var beforePrompt = mcp.Respond("""{"jsonrpc":"2.0","id":1,"method":"prompts/list"}""");
        Assert.Contains("-32600", beforePrompt);
        Assert.Contains("Not initialized", beforePrompt);

        var init = mcp.Respond("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""");
        using var initDoc = JsonDocument.Parse(init!);
        var caps = initDoc.RootElement.GetProperty("result").GetProperty("capabilities");
        Assert.True(caps.TryGetProperty("tools", out _));
        Assert.True(caps.TryGetProperty("prompts", out _));

        Assert.Null(mcp.Respond("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
        return mcp;
    }

    private static (bool IsError, string Text) CallTool(MeetingMcp mcp, string toolName, object? arguments = null)
    {
        var payload = arguments == null
            ? JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 10, method = "tools/call", @params = new { name = toolName } })
            : JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 10, method = "tools/call", @params = new { name = toolName, arguments } });
        var raw = mcp.Respond(payload);
        Assert.NotNull(raw);
        using var doc = JsonDocument.Parse(raw!);
        Assert.False(doc.RootElement.TryGetProperty("error", out _), $"Unexpected JSON-RPC error: {raw}");
        var result = doc.RootElement.GetProperty("result");
        bool isError = result.TryGetProperty("isError", out var err) && err.GetBoolean();
        string text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        return (isError, text);
    }

    private static int CallToolExpectRpcError(MeetingMcp mcp, string toolName, object? arguments)
    {
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 99,
            method = "tools/call",
            @params = new { name = toolName, arguments }
        });
        var raw = mcp.Respond(payload);
        Assert.NotNull(raw);
        using var doc = JsonDocument.Parse(raw!);
        Assert.True(doc.RootElement.TryGetProperty("error", out var error), $"Expected JSON-RPC error, got: {raw}");
        return error.GetProperty("code").GetInt32();
    }

    [Fact]
    public void PromptsListAndGet_ExposeReadOnlyDevPresetsAndValidateArguments()
    {
        var mcp = Start(profile);

        var listRaw = mcp.Respond("""{"jsonrpc":"2.0","id":2,"method":"prompts/list"}""");
        using var listDoc = JsonDocument.Parse(listRaw!);
        var prompts = listDoc.RootElement.GetProperty("result").GetProperty("prompts").EnumerateArray().ToArray();
        Assert.Equal(3, prompts.Length);
        Assert.Equal(
            new[] { "meeting_to_prd", "verify_pr_against_meeting", "extract_action_checklist" },
            prompts.Select(p => p.GetProperty("name").GetString()).ToArray());

        var prdRaw = mcp.Respond(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "prompts/get",
            @params = new { name = "meeting_to_prd", arguments = new { meetingId = "m-100", focus = "auth flow" } }
        }));
        using (var doc = JsonDocument.Parse(prdRaw!))
        {
            var res = doc.RootElement.GetProperty("result");
            var msg = Assert.Single(res.GetProperty("messages").EnumerateArray());
            Assert.Equal("user", msg.GetProperty("role").GetString());
            var text = msg.GetProperty("content").GetProperty("text").GetString()!;
            Assert.Contains("get_dev_spec", text);
            Assert.Contains("m-100", text);
            Assert.Contains("auth flow", text);
        }

        var verifyRaw = mcp.Respond(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 4,
            method = "prompts/get",
            @params = new { name = "verify_pr_against_meeting", arguments = new { meetingId = "m-100", group = "Alpha" } }
        }));
        using (var doc = JsonDocument.Parse(verifyRaw!))
        {
            var text = doc.RootElement.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()!;
            Assert.Contains("get_dev_spec", text);
            Assert.Contains("get_decision_diff", text);
            Assert.Contains("Alpha", text);
        }

        var checklistRaw = mcp.Respond(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 5,
            method = "prompts/get",
            @params = new { name = "extract_action_checklist", arguments = new { group = "Alpha", owner = "发言人 1" } }
        }));
        using (var doc = JsonDocument.Parse(checklistRaw!))
        {
            var text = doc.RootElement.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()!;
            Assert.Contains("get_action_items", text);
            Assert.Contains("Alpha", text);
        }

        // Invalid prompt / missing required arg / traversal id -> -32602
        foreach (var bad in new[]
        {
            """{"jsonrpc":"2.0","id":6,"method":"prompts/get","params":{"name":"unknown_prompt"}}""",
            """{"jsonrpc":"2.0","id":7,"method":"prompts/get","params":{"name":"meeting_to_prd"}}""",
            """{"jsonrpc":"2.0","id":8,"method":"prompts/get","params":{"name":"meeting_to_prd","arguments":{"meetingId":"../evil"}}}""",
            """{"jsonrpc":"2.0","id":9,"method":"prompts/get","params":{"name":"extract_action_checklist","arguments":{"extra":"bad"}}}"""
        })
        {
            using var errDoc = JsonDocument.Parse(mcp.Respond(bad)!);
            Assert.Equal(-32602, errDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    [Fact]
    public void GetActionItems_AggregatesOnlyApprovedMeetingsFiltersAndAppliesNumberOnlyRedaction()
    {
        var store = OpenStore();
        var alpha = store.CreateGroup("Alpha项目");
        var beta = store.CreateGroup("Beta项目");
        var t0 = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);

        var m1 = new Session
        {
            StartedAt = t0,
            EndedAt = t0.AddMinutes(30),
            Title = "网关评审",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 5, Speaker = "them", Voice = 0, Src = "张敏负责限流改造" }],
            VoiceNames = new() { ["0"] = "真实姓名张敏" },
            UserNotes = "SECRET_USER_NOTES_1",
            Notes = new()
            {
                Todos =
                [
                    new() { Text = "完成限流改造", Owner = "真实姓名张敏", Due = "2026-12-15", Done = false, T = 5 },
                    new() { Text = "补充压测脚本", Owner = "真实姓名张敏", Due = "2026-12-25", Done = true, T = 10 }
                ]
            }
        };
        var m2 = new Session
        {
            StartedAt = t0.AddDays(1),
            EndedAt = t0.AddDays(1).AddMinutes(20),
            Title = "Beta同步",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 2, Speaker = "me", Src = "更新Beta文档" }],
            Notes = new()
            {
                Todos = [new() { Text = "更新Beta文档", Owner = "你", Due = "2026-12-14", Done = false, T = 2 }]
            }
        };
        var unapproved = new Session
        {
            StartedAt = t0.AddDays(2),
            EndedAt = t0.AddDays(2).AddMinutes(20),
            Title = "SECRET_UNAPPROVED",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 1, Src = "SECRET_LINE" }],
            Notes = new()
            {
                Todos = [new() { Text = "SECRET_UNAPPROVED_TODO", Owner = "SECRET_OWNER", Due = "2026-12-11", Done = false, T = 1 }]
            }
        };

        var id1 = store.Import(m1);
        var id2 = store.Import(m2);
        var unapprovedId = store.Import(unapproved);
        store.MoveToGroup(id1, alpha.Id);
        store.MoveToGroup(id2, beta.Id);
        store.MoveToGroup(unapprovedId, alpha.Id);

        var mcp = Start(profile);

        // Empty grant -> available = false, 0 items.
        var (emptyErr, emptyText) = CallTool(mcp, "get_action_items", new { });
        Assert.False(emptyErr);
        using (var doc = JsonDocument.Parse(emptyText))
        {
            Assert.False(doc.RootElement.GetProperty("available").GetBoolean());
            Assert.Empty(doc.RootElement.GetProperty("items").EnumerateArray());
        }

        new MeetingAccess(profile).Save([id1, id2]);
        File.WriteAllText(Path.Combine(profile, "settings.json"), """{"speakerDisplay":"NumberOnly"}""");

        var (allErr, allText) = CallTool(mcp, "get_action_items", new { });
        Assert.False(allErr);
        Assert.DoesNotContain("SECRET_UNAPPROVED", allText);
        Assert.DoesNotContain("SECRET_USER_NOTES", allText);
        Assert.DoesNotContain("真实姓名张敏", allText);
        Assert.Contains("发言人 1", allText);

        using (var doc = JsonDocument.Parse(allText))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("totalCount").GetInt32());
        }

        // Filtering by real redacted name must yield 0 items; filtering by anonymized label works.
        var (_, leakedOwnerText) = CallTool(mcp, "get_action_items", new { owner = "真实姓名张敏" });
        using (var doc = JsonDocument.Parse(leakedOwnerText))
            Assert.Empty(doc.RootElement.GetProperty("items").EnumerateArray());

        var (_, openAlphaDueText) = CallTool(mcp, "get_action_items", new
        {
            group = "Alpha项目",
            owner = "发言人 1",
            status = "open",
            dueBefore = "2026-12-20"
        });
        using (var doc = JsonDocument.Parse(openAlphaDueText))
        {
            var single = Assert.Single(doc.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal("完成限流改造", single.GetProperty("text").GetString());
            Assert.Equal("发言人 1", single.GetProperty("owner").GetString());
            Assert.Equal("2026-12-15", single.GetProperty("dueDate").GetString());
            Assert.False(single.GetProperty("done").GetBoolean());
        }

        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_action_items", new { status = "invalid" }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_action_items", new { dueBefore = "not-a-date" }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_action_items", new { extra = true }));
    }

    [Fact]
    public void GetDecisionDiff_TracksChronologicalDecisionsRevisionsAndLatestWinner()
    {
        var store = OpenStore();
        var alpha = store.CreateGroup("Alpha项目");
        var beta = store.CreateGroup("Beta项目");
        var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        var m1 = new Session
        {
            StartedAt = t0,
            EndedAt = t0.AddMinutes(30),
            Title = "网关协议初审",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 10, Speaker = "them", Voice = 0, Src = "网关先采用 HTTP/1.1 协议" }],
            VoiceNames = new() { ["0"] = "真实姓名李敏" },
            UserNotes = "SECRET_USER_NOTES",
            Notes = new()
            {
                Conclusions = [new() { Text = "网关首期采用 HTTP/1.1", T = 10 }],
                Sections =
                [
                    new() { Key = "conclusions", Title = "已经定下的", Style = "check", Items = [new() { Text = "网关首期采用 HTTP/1.1", T = 10 }] },
                    new() { Key = NoteRetention.History, Title = "变更记录", Style = "dot", Items = [new() { Text = "网关协议 HTTP/1.0 → 网关首期采用 HTTP/1.1 · 「改用 HTTP/1.1」", T = 12 }] }
                ]
            }
        };
        var m2 = new Session
        {
            StartedAt = t0.AddDays(5),
            EndedAt = t0.AddDays(5).AddMinutes(25),
            Title = "网关二期升级评审",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 20, Speaker = "them", Voice = 0, Src = "网关统一升级为 gRPC 协议" }],
            VoiceNames = new() { ["0"] = "真实姓名李敏" },
            Notes = new()
            {
                Conclusions = [new() { Text = "网关统一升级为 gRPC", T = 20 }],
                Sections =
                [
                    new() { Key = "conclusions", Title = "已经定下的", Style = "check", Items = [new() { Text = "网关统一升级为 gRPC", T = 20 }] }
                ]
            }
        };
        var m3Unapproved = new Session
        {
            StartedAt = t0.AddDays(10),
            EndedAt = t0.AddDays(10).AddMinutes(15),
            Title = "SECRET_UNAPPROVED_MEETING",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 5, Src = "网关改为 GraphQL" }],
            Notes = new() { Conclusions = [new() { Text = "SECRET_UNAPPROVED_DECISION 网关改为 GraphQL", T = 5 }] }
        };
        var betaMeeting = new Session
        {
            StartedAt = t0.AddDays(6),
            EndedAt = t0.AddDays(6).AddMinutes(15),
            Title = "Beta网关评审",
            Renamed = true,
            Lines = [new() { Id = "b1", T = 5, Src = "Beta网关评审" }],
            Notes = new() { Conclusions = [new() { Text = "SECRET_BETA_DECISION 网关", T = 5 }] }
        };

        var id1 = store.Import(m1);
        var id2 = store.Import(m2);
        var id3 = store.Import(m3Unapproved);
        var betaId = store.Import(betaMeeting);
        store.MoveToGroup(id1, alpha.Id);
        store.MoveToGroup(id2, alpha.Id);
        store.MoveToGroup(id3, alpha.Id);
        store.MoveToGroup(betaId, beta.Id);

        new MeetingAccess(profile).Save([id1, id2, betaId]);
        File.WriteAllText(Path.Combine(profile, "settings.json"), """{"speakerDisplay":"NumberOnly"}""");
        var mcp = Start(profile);

        var (err, text) = CallTool(mcp, "get_decision_diff", new { topic = "网关", group = "Alpha项目" });
        Assert.False(err);
        Assert.DoesNotContain("SECRET_UNAPPROVED", text);
        Assert.DoesNotContain("SECRET_BETA", text);
        Assert.DoesNotContain("SECRET_USER_NOTES", text);
        Assert.DoesNotContain("真实姓名李敏", text);

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("meetingCount").GetInt32());
        Assert.Equal(alpha.Id, root.GetProperty("matchedGroupId").GetString());

        var timeline = root.GetProperty("timeline").EnumerateArray().ToArray();
        Assert.Equal(3, timeline.Length);
        Assert.Equal(id1, timeline[0].GetProperty("meetingId").GetString());
        Assert.Equal("decision", timeline[0].GetProperty("kind").GetString());
        Assert.True(timeline[0].GetProperty("superseded").GetBoolean());
        Assert.False(timeline[0].GetProperty("isLatest").GetBoolean());

        Assert.Equal(id1, timeline[1].GetProperty("meetingId").GetString());
        Assert.Equal("revision", timeline[1].GetProperty("kind").GetString());
        Assert.True(timeline[1].GetProperty("superseded").GetBoolean());
        Assert.False(timeline[1].GetProperty("isLatest").GetBoolean());

        Assert.Equal(id2, timeline[2].GetProperty("meetingId").GetString());
        Assert.Equal("decision", timeline[2].GetProperty("kind").GetString());
        Assert.False(timeline[2].GetProperty("superseded").GetBoolean());
        Assert.True(timeline[2].GetProperty("isLatest").GetBoolean());
        Assert.Contains("gRPC", timeline[2].GetProperty("text").GetString());

        var latest = root.GetProperty("latest");
        Assert.Equal(id2, latest.GetProperty("meetingId").GetString());
        Assert.Contains("gRPC", latest.GetProperty("text").GetString());

        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_decision_diff", new { topic = "网关" }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_decision_diff", new { topic = "", group = "Alpha项目" }));
    }

    [Fact]
    public void GetDevSpec_IsDeterministicZeroAiZeroDiskWritesAndRedactsPrivateData()
    {
        var store = OpenStore();
        var t0 = new DateTime(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
        var session = new Session
        {
            StartedAt = t0,
            EndedAt = t0.AddMinutes(30),
            Title = "权限系统开发规格评审",
            Renamed = true,
            Lines =
            [
                new() { Id = "l1", T = 5, Speaker = "them", Voice = 0, Src = "真实姓名张敏 提出需要支持 RBAC 角色权限控制", Dst = "SECRET_DST_1" },
                new() { Id = "l2", T = 15, Speaker = "me", Src = "确认首期只做管理员和普通成员两级权限", Dst = "SECRET_DST_2" },
                new() { Id = "l3", T = 25, Speaker = "them", Voice = 0, Src = "压测环境并发上限待确认？", Dst = "SECRET_DST_3" }
            ],
            VoiceNames = new() { ["0"] = "真实姓名张敏" },
            VoiceVectors = new() { ["0"] = [0.4321f, 0.8765f] },
            UserNotes = "SECRET_SCRATCHPAD_NOTE",
            Snapshots = [new() { Id = "s1", T = 10, FileName = "secret.png", Caption = "SECRET_CAPTION" }],
            Notes = new()
            {
                Summary = "真实姓名张敏 确认 RBAC 权限模型与两级角色范围。",
                Topics =
                [
                    new()
                    {
                        Start = 5,
                        Title = "RBAC 权限设计",
                        Summary = "确定角色模型",
                        Points = ["支持管理员和普通成员两级权限"],
                        PointTimes = [15.0],
                        Fishbone = new()
                        {
                            Question = "并发上限",
                            Branches = [new() { Label = "压测", Detail = "压测环境并发上限待确认", T = 25.0 }]
                        }
                    }
                ],
                Conclusions = [new() { Text = "首期支持管理员和普通成员两级权限", T = 15.0 }],
                Todos = [new() { Text = "完成 RBAC 接口单测", Owner = "真实姓名张敏", Due = "12月20日", T = 15.0, Done = false }],
                Sections =
                [
                    new() { Key = "conclusions", Title = "已经定下的", Style = "check", Items = [new() { Text = "首期支持管理员和普通成员两级权限", T = 15.0 }] },
                    new() { Key = "todos", Title = "待办事项", Style = "todo", Items = [new() { Text = "完成 RBAC 接口单测", Owner = "真实姓名张敏", Due = "12月20日", T = 15.0 }] },
                    new() { Key = NoteRetention.History, Title = "变更记录", Style = "dot", Items = [new() { Text = "三级权限 → 两级权限 · 「只做管理员和普通成员」", T = 15.0 }] }
                ]
            }
        };

        var id = store.Import(session);
        new MeetingAccess(profile).Save([id]);
        File.WriteAllText(Path.Combine(profile, "settings.json"), """{"speakerDisplay":"NumberOnly"}""");

        var filesBefore = Directory.GetFiles(profile, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f, f => new FileInfo(f).LastWriteTimeUtc, StringComparer.OrdinalIgnoreCase);

        var mcp = Start(profile);
        var (err, text) = CallTool(mcp, "get_dev_spec", new { meetingId = id });
        Assert.False(err);

        var filesAfter = Directory.GetFiles(profile, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f, f => new FileInfo(f).LastWriteTimeUtc, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(filesBefore, filesAfter);

        Assert.DoesNotContain("SECRET_SCRATCHPAD_NOTE", text);
        Assert.DoesNotContain("SECRET_DST", text);
        Assert.DoesNotContain("SECRET_CAPTION", text);
        Assert.DoesNotContain("0.4321", text);
        Assert.DoesNotContain("真实姓名张敏", text);
        Assert.Contains("发言人 1", text);

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert.Equal(id, root.GetProperty("meetingId").GetString());
        Assert.NotEmpty(root.GetProperty("goal").EnumerateArray());
        Assert.NotEmpty(root.GetProperty("confirmed").EnumerateArray());
        Assert.NotEmpty(root.GetProperty("decisions").EnumerateArray());
        Assert.NotEmpty(root.GetProperty("acceptance").EnumerateArray());
        Assert.NotEmpty(root.GetProperty("gaps").EnumerateArray());
        Assert.NotEmpty(root.GetProperty("anchors").EnumerateArray());
        Assert.Contains("L2", root.GetProperty("localDraft").GetString());

        var acceptance = Assert.Single(root.GetProperty("acceptance").EnumerateArray());
        Assert.Equal("发言人 1", acceptance.GetProperty("owner").GetString());
        Assert.NotEmpty(acceptance.GetProperty("lineAnchors").EnumerateArray());
        Assert.Contains(root.GetProperty("decisions").EnumerateArray(),
            d => d.GetProperty("lineAnchors").EnumerateArray().Any(x => x.GetInt32() == 2));

        // Verify source files for MeetingMcp never instantiate or call AiClient.
        var repoRoot = FindRepoRoot();
        foreach (var fileName in new[] { "MeetingMcp.cs", "MeetingMcp.DevTools.cs", "MeetingMcp.Prompts.cs" })
        {
            var src = File.ReadAllText(Path.Combine(repoRoot, "src", "Flora.Core", fileName));
            Assert.DoesNotContain("AiClient", src, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SearchMeetings_UsesBm25RankingAndPreservesScopeAndExactKeywords()
    {
        var store = OpenStore();
        var t0 = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

        var highRelevanceOlder = new Session
        {
            StartedAt = t0,
            EndedAt = t0.AddMinutes(15),
            Title = "网关限流专题评审",
            Renamed = true,
            Lines =
            [
                new() { Id = "l1", T = 5, Src = "网关限流策略需要在网关入口层落地限流规则" },
                new() { Id = "l2", T = 10, Src = "网关限流阈值按每秒一千次配置" }
            ],
            Notes = new() { Conclusions = [new() { Text = "确定网关限流策略", T = 10 }] }
        };
        var lowRelevanceNewer = new Session
        {
            StartedAt = t0.AddDays(3),
            EndedAt = t0.AddDays(3).AddMinutes(40),
            Title = "全员例会",
            Renamed = true,
            Lines = Enumerable.Range(1, 20).Select(i => new TranscriptLine
            {
                Id = $"b{i}",
                T = i * 5.0,
                Src = i == 1 ? "顺便提一句网关和限流后面再看" : $"普通项目进度同步第{i}条日常汇报内容"
            }).ToList()
        };
        var unapproved = new Session
        {
            StartedAt = t0.AddDays(5),
            EndedAt = t0.AddDays(5).AddMinutes(10),
            Title = "网关限流未授权会议",
            Renamed = true,
            Lines = [new() { Id = "u1", T = 1, Src = "SECRET_UNAPPROVED 网关 限流" }]
        };

        var highId = store.Import(highRelevanceOlder);
        var lowId = store.Import(lowRelevanceNewer);
        store.Import(unapproved);
        new MeetingAccess(profile).Save([highId, lowId]);

        var mcp = Start(profile);
        var (err, text) = CallTool(mcp, "search_meetings", new { query = "网关 限流", kind = "Quote", limit = 5 });
        Assert.False(err);
        Assert.DoesNotContain("SECRET_UNAPPROVED", text);

        using var doc = JsonDocument.Parse(text);
        var hits = doc.RootElement.GetProperty("hits").EnumerateArray().ToArray();
        Assert.Equal(3, hits.Length);
        Assert.Equal(highId, hits[0].GetProperty("meetingId").GetString());
        Assert.Equal(lowId, hits[1].GetProperty("meetingId").GetString());
        Assert.Equal(highId, hits[2].GetProperty("meetingId").GetString());
    }

    [Fact]
    public void FailClosed_DeniesUnapprovedRevokedAndReparsePointTargetsWithoutLeakingPaths()
    {
        var store = OpenStore();
        var alpha = store.CreateGroup("Alpha项目");
        var t0 = new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);
        var id = store.Import(new Session
        {
            StartedAt = t0,
            EndedAt = t0.AddMinutes(10),
            Title = "安全测试会议",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 1, Src = "SECRET_LINE_BODY" }],
            Notes = new() { Conclusions = [new() { Text = "SECRET_CONCLUSION", T = 1 }] }
        });
        store.MoveToGroup(id, alpha.Id);

        var mcp = Start(profile);

        // 1. Unapproved get_dev_spec -> access denied, no secret, no profile path.
        var (unErr, unText) = CallTool(mcp, "get_dev_spec", new { meetingId = id });
        Assert.True(unErr);
        Assert.Contains("denied", unText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRET_", unText);
        Assert.DoesNotContain(profile, unText);

        // 2. Grant then revoke mid-call -> immediate denial.
        new MeetingAccess(profile).Save([id]);
        var (okErr, _) = CallTool(mcp, "get_dev_spec", new { meetingId = id });
        Assert.False(okErr);

        new MeetingAccess(profile).Save([]);
        var (revErr, revText) = CallTool(mcp, "get_dev_spec", new { meetingId = id });
        Assert.True(revErr);
        Assert.DoesNotContain("SECRET_", revText);

        var (revActErr, revActText) = CallTool(mcp, "get_action_items", new { });
        Assert.False(revActErr);
        using (var d = JsonDocument.Parse(revActText))
            Assert.Empty(d.RootElement.GetProperty("items").EnumerateArray());

        var (revDiffErr, revDiffText) = CallTool(mcp, "get_decision_diff", new { topic = "SECRET", group = "Alpha项目" });
        Assert.False(revDiffErr);
        using (var d = JsonDocument.Parse(revDiffText))
            Assert.Empty(d.RootElement.GetProperty("timeline").EnumerateArray());

        // 3. ReparsePoint junction / symlink on grant target or session folder fails closed.
        var targetDir = Directory.CreateTempSubdirectory("echo-w4-target-").FullName;
        var junctionProfile = Path.Combine(profile, "reparse-profile");
        try
        {
            if (TryCreateDirectoryJunction(junctionProfile, targetDir))
            {
                File.WriteAllText(Path.Combine(targetDir, "meeting-access.json"), JsonSerializer.Serialize(new[] { id }));
                var jMcp = Start(junctionProfile);
                var (jErr, jText) = CallTool(jMcp, "get_dev_spec", new { meetingId = id });
                Assert.True(jErr);
                Assert.DoesNotContain("SECRET_", jText);
                Assert.DoesNotContain(junctionProfile, jText);
            }
        }
        finally
        {
            try { if (Directory.Exists(junctionProfile)) Directory.Delete(junctionProfile, false); } catch { }
            try { Directory.Delete(targetDir, true); } catch { }
        }
    }

    private static bool TryCreateDirectoryJunction(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                proc?.WaitForExit(5000);
                return proc?.ExitCode == 0 && Directory.Exists(linkPath);
            }
            catch { return false; }
        }

        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch { return false; }
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Flora.sln")))
                return dir.FullName;
        throw new DirectoryNotFoundException("Could not locate Flora.sln");
    }
}
