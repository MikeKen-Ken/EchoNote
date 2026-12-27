using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace Flora.Tests;

[Collection("ProjectMemory")]
public sealed class Wave2AMcpTests : IDisposable
{
    private readonly string profile = Directory.CreateTempSubdirectory("echo-w2a-mcp-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(profile, true); } catch { }
    }

    private SessionStore OpenStore() => new(Path.Combine(profile, "Sessions"));

    private static MeetingMcp Start(string profileDir)
    {
        var mcp = new MeetingMcp(profileDir);
        var beforeInit = mcp.Respond("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        Assert.Contains("-32600", beforeInit);
        Assert.Contains("Not initialized", beforeInit);

        var init = mcp.Respond("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""");
        using var initDoc = JsonDocument.Parse(init!);
        Assert.Equal("2025-11-25", initDoc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.Equal("EchoNote", initDoc.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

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
    public void HandshakeAndToolsList_ExposesFiveReadOnlyToolsWithStrictSchemasAndStdioRun()
    {
        var mcp = Start(profile);
        var ping = mcp.Respond("""{"jsonrpc":"2.0","id":"p1","method":"ping"}""");
        Assert.Contains("\"result\":{}", ping);

        var listRaw = mcp.Respond("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        using var doc = JsonDocument.Parse(listRaw!);
        var tools = doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(8, tools.Length);

        var names = tools.Select(t => t.GetProperty("name").GetString()).ToArray();
        Assert.Equal(
            new[]
            {
                "list_meetings", "search_meetings", "get_meeting_notes", "get_transcript_window",
                "get_project_memory", "get_action_items", "get_decision_diff", "get_dev_spec"
            },
            names);

        var promptsRaw = mcp.Respond("""{"jsonrpc":"2.0","id":3,"method":"prompts/list"}""");
        using var promptsDoc = JsonDocument.Parse(promptsRaw!);
        var promptNames = promptsDoc.RootElement.GetProperty("result").GetProperty("prompts")
            .EnumerateArray().Select(p => p.GetProperty("name").GetString()).ToArray();
        Assert.Equal(new[] { "meeting_to_prd", "verify_pr_against_meeting", "extract_action_checklist" }, promptNames);

        foreach (var tool in tools)
        {
            var ann = tool.GetProperty("annotations");
            Assert.True(ann.GetProperty("readOnlyHint").GetBoolean());
            Assert.False(ann.GetProperty("destructiveHint").GetBoolean());
            Assert.False(ann.GetProperty("openWorldHint").GetBoolean());

            var schema = tool.GetProperty("inputSchema");
            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        }

        // Verify Run(Stream, Stream) newline-delimited JSON-RPC over stdio.
        var lines = string.Join("\n", new[]
        {
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""
        }) + "\n";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(lines));
        using var output = new MemoryStream();
        new MeetingMcp(profile).Run(input, output);
        var responses = Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, responses.Length);
        Assert.Contains("list_meetings", responses[1]);
        Assert.Contains("get_project_memory", responses[1]);
    }

    [Fact]
    public void ListMeetings_ReturnsOnlyApprovedCompletedMeetingsAndMetadata()
    {
        var store = OpenStore();
        var alpha = store.CreateGroup("Alpha项目");
        var beta = store.CreateGroup("Beta项目");

        var t0 = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        var m1 = new Session
        {
            StartedAt = t0,
            EndedAt = t0.AddMinutes(30),
            Title = "网关架构评审",
            Renamed = true,
            Lines =
            [
                new() { Id = "l1", T = 1, Speaker = "me", Src = "PRIVATE_LINE_BODY_1" },
                new() { Id = "l2", T = 5, Speaker = "them", Voice = 0, Src = "PRIVATE_LINE_BODY_2" },
            ],
            VoiceVectors = new() { ["0"] = [0.7777f, 0.2222f] },
            UserNotes = "PRIVATE_USER_NOTES",
            Snapshots = [new() { Id = "snap1", T = 2, FileName = "s.png", Caption = "PRIVATE_CAPTION" }],
            Notes = new() { Summary = "确定网关限流策略" }
        };
        var m2 = new Session
        {
            StartedAt = t0.AddHours(2),
            EndedAt = t0.AddHours(2).AddMinutes(20),
            Title = "发布计划同步",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 2, Speaker = "them", Src = "明天发版" }]
        };
        var unapproved = new Session
        {
            StartedAt = t0.AddHours(3),
            EndedAt = t0.AddHours(3).AddMinutes(15),
            Title = "SECRET_UNAPPROVED_MEETING",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 1, Speaker = "them", Src = "SECRET_TEXT" }]
        };

        var id1 = store.Import(m1);
        var id2 = store.Import(m2);
        var unapprovedId = store.Import(unapproved);
        store.MoveToGroup(id1, alpha.Id);
        store.MoveToGroup(id2, beta.Id);
        store.MoveToGroup(unapprovedId, alpha.Id);

        // Live (not ended) meeting on disk must never be returned even if granted.
        var liveId = "live-session-1";
        var liveFolder = Path.Combine(profile, "Sessions", liveId);
        Directory.CreateDirectory(liveFolder);
        File.WriteAllText(Path.Combine(liveFolder, "session.json"), JsonSerializer.Serialize(new Session
        {
            Id = liveId,
            Title = "IN_PROGRESS_MEETING",
            Renamed = true,
            StartedAt = t0.AddHours(4),
            EndedAt = null,
            Lines = [new() { Id = "l1", T = 1, Src = "live speech" }]
        }, Json.Options));

        var mcp = Start(profile);

        // Default empty grant returns available = false and 0 meetings.
        var (emptyErr, emptyText) = CallTool(mcp, "list_meetings");
        Assert.False(emptyErr);
        using (var emptyDoc = JsonDocument.Parse(emptyText))
        {
            Assert.False(emptyDoc.RootElement.GetProperty("available").GetBoolean());
            Assert.Empty(emptyDoc.RootElement.GetProperty("meetings").EnumerateArray());
        }

        new MeetingAccess(profile).Save([id1, id2, liveId]);

        var (err, allText) = CallTool(mcp, "list_meetings", new { });
        Assert.False(err);
        Assert.DoesNotContain(unapprovedId, allText);
        Assert.DoesNotContain("SECRET_UNAPPROVED_MEETING", allText);
        Assert.DoesNotContain("IN_PROGRESS_MEETING", allText);
        Assert.DoesNotContain("PRIVATE_LINE_BODY", allText);
        Assert.DoesNotContain("PRIVATE_USER_NOTES", allText);
        Assert.DoesNotContain("PRIVATE_CAPTION", allText);
        Assert.DoesNotContain("0.7777", allText);

        using (var doc = JsonDocument.Parse(allText))
        {
            Assert.True(doc.RootElement.GetProperty("available").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("unavailable").GetInt32());
            var meetings = doc.RootElement.GetProperty("meetings").EnumerateArray().ToArray();
            Assert.Equal(2, meetings.Length);

            // Newest first: id2 then id1.
            Assert.Equal(id2, meetings[0].GetProperty("meetingId").GetString());
            Assert.Equal("Beta项目", meetings[0].GetProperty("groupName").GetString());
            Assert.False(meetings[0].GetProperty("hasNotes").GetBoolean());
            Assert.Equal(1, meetings[0].GetProperty("lineCount").GetInt32());
            Assert.Equal(1, meetings[0].GetProperty("speakersCount").GetInt32());

            Assert.Equal(id1, meetings[1].GetProperty("meetingId").GetString());
            Assert.Equal("网关架构评审", meetings[1].GetProperty("title").GetString());
            Assert.Equal("Alpha项目", meetings[1].GetProperty("groupName").GetString());
            Assert.True(meetings[1].GetProperty("hasNotes").GetBoolean());
            Assert.Equal(2, meetings[1].GetProperty("lineCount").GetInt32());
            Assert.Equal(2, meetings[1].GetProperty("speakersCount").GetInt32());
            Assert.Equal(t0, meetings[1].GetProperty("startedAtUtc").GetDateTime().ToUniversalTime());
            Assert.Equal(t0.AddMinutes(30), meetings[1].GetProperty("endedAtUtc").GetDateTime().ToUniversalTime());
        }

        // Group filter and multi-keyword query filter.
        var (gErr, gText) = CallTool(mcp, "list_meetings", new { group = "Alpha项目", query = "网关 评审", limit = 5 });
        Assert.False(gErr);
        using (var gDoc = JsonDocument.Parse(gText))
        {
            var single = Assert.Single(gDoc.RootElement.GetProperty("meetings").EnumerateArray());
            Assert.Equal(id1, single.GetProperty("meetingId").GetString());
        }
    }

    [Fact]
    public void SearchMeetings_SupportsMultiKeywordKindAndDateRange()
    {
        var store = OpenStore();
        var dec01 = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var dec15 = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);

        var oldMeeting = new Session
        {
            StartedAt = dec01,
            EndedAt = dec01.AddMinutes(15),
            Title = "十二月初周会",
            Renamed = true,
            Lines =
            [
                new() { Id = "l1", T = 10, Src = "网关性能压测需要补充场景" },
                new() { Id = "l2", T = 20, Src = "网关灰度发布计划定在月底" }
            ],
            Notes = new()
            {
                Conclusions = [new() { Text = "确认网关灰度发布方案", T = 20 }],
                Todos = [new() { Text = "完成网关发布脚本检查", T = 25, Owner = "张三" }]
            }
        };
        var newMeeting = new Session
        {
            StartedAt = dec15,
            EndedAt = dec15.AddMinutes(15),
            Title = "十二月中复盘",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 12, Src = "网关发布时间改为周五" }],
            Notes = new()
            {
                Conclusions = [new() { Text = "网关发布延期到周五", T = 12 }],
                Todos = [new() { Text = "更新网关发布公告", T = 15 }]
            }
        };

        var oldId = store.Import(oldMeeting);
        var newId = store.Import(newMeeting);
        new MeetingAccess(profile).Save([oldId, newId]);

        var mcp = Start(profile);

        // Multi-keyword AND: both "网关" and "发布" must match (line 1 of oldMeeting only has "网关").
        var (mErr, mText) = CallTool(mcp, "search_meetings", new { query = "网关 发布", kind = "Quote", limit = 10 });
        Assert.False(mErr);
        using (var mDoc = JsonDocument.Parse(mText))
        {
            var hits = mDoc.RootElement.GetProperty("hits").EnumerateArray().ToArray();
            Assert.Equal(2, hits.Length);
            Assert.All(hits, h => Assert.Equal("Quote", h.GetProperty("kind").GetString()));
            Assert.DoesNotContain("压测", mText);
        }

        // Kind filter: Decision only.
        var (dErr, dText) = CallTool(mcp, "search_meetings", new { query = "网关 发布", kind = "Decision", limit = 10 });
        Assert.False(dErr);
        using (var dDoc = JsonDocument.Parse(dText))
        {
            var hits = dDoc.RootElement.GetProperty("hits").EnumerateArray().ToArray();
            Assert.Equal(2, hits.Length);
            Assert.All(hits, h => Assert.Equal("Decision", h.GetProperty("kind").GetString()));
        }

        // Date range filter + Task kind: only dec15 meeting falls in [2026-12-10, 2026-12-20].
        var (rErr, rText) = CallTool(mcp, "search_meetings", new
        {
            query = "网关 发布",
            kind = "Task",
            fromUtc = "2026-12-10T00:00:00Z",
            toUtc = "2026-12-20T00:00:00Z",
            limit = 10
        });
        Assert.False(rErr);
        using (var rDoc = JsonDocument.Parse(rText))
        {
            var hit = Assert.Single(rDoc.RootElement.GetProperty("hits").EnumerateArray());
            Assert.Equal(newId, hit.GetProperty("meetingId").GetString());
            Assert.Equal("Task", hit.GetProperty("kind").GetString());
            Assert.Contains("公告", hit.GetProperty("excerpt").GetString());
        }
    }

    [Fact]
    public void GetMeetingNotes_ReturnsFullStructuredNotesWithoutPrivateFields()
    {
        var store = OpenStore();
        var t0 = new DateTime(2026, 12, 12, 8, 0, 0, DateTimeKind.Utc);
        var session = new Session
        {
            StartedAt = t0,
            EndedAt = t0.AddMinutes(40),
            Title = "版本发布评审",
            Renamed = true,
            Lines =
            [
                new() { Id = "l1", T = 5, Speaker = "them", Voice = 0, Src = "我们周五发布新版本", Dst = "SECRET_TRANSLATION" },
                new() { Id = "l2", T = 15, Speaker = "them", Voice = 0, Src = "请发言人1跟进文档更新", Dst = "SECRET_TRANSLATION_2" }
            ],
            VoiceNames = new() { ["0"] = "王磊" },
            VoiceVectors = new() { ["0"] = [0.54321f, 0.87654f] },
            UserNotes = "SECRET_SCRATCHPAD_NOTE",
            Snapshots = [new() { Id = "sn1", T = 10, FileName = "secret_slide.png", Caption = "SECRET_SNAPSHOT_CAPTION" }],
            Notes = new()
            {
                Title = "版本发布评审",
                Summary = "发言人1 汇报了周五发布计划。",
                Topics =
                [
                    new()
                    {
                        Start = 5,
                        Title = "发布窗口",
                        Summary = "讨论灰度发布时间",
                        Points = ["周五 18:00 开启灰度"],
                        PointTimes = [5.0],
                        Fishbone = new()
                        {
                            Question = "延迟风险",
                            Branches = [new() { Label = "依赖", Detail = "网关接口验收", T = 8.0 }]
                        }
                    }
                ],
                Sections =
                [
                    new() { Key = "conclusions", Title = "已经定下的", Style = "check", Items = [new() { Text = "周五发布", T = 5.0 }] },
                    new() { Key = "todos", Title = "待办事项", Style = "todo", Items = [new() { Text = "更新发布手册", Owner = "发言人1", Due = "12月15日", T = 15.0, Done = false }] },
                    new() { Key = "risks", Title = "风险", Style = "dot", Items = [new() { Text = "压测环境紧张", T = 20.0 }] },
                    new() { Key = NoteRetention.History, Title = "变更记录", Style = "dot", Items = [new() { Text = "周四发布 → 周五发布 · 「改为周五」", T = 30.0 }] }
                ],
                Conclusions = [new() { Text = "周五发布", T = 5.0 }],
                Todos = [new() { Text = "更新发布手册", Owner = "发言人1", Due = "12月15日", T = 15.0, Done = false }],
                Terms = [new() { Name = "EchoNote", Note = "会议记录工具", Heard = ["EchoNo"] }]
            }
        };

        var id = store.Import(session);
        new MeetingAccess(profile).Save([id]);
        var mcp = Start(profile);

        var (isError, text) = CallTool(mcp, "get_meeting_notes", new { meetingId = id });
        Assert.False(isError);

        // Strictly no private fields or values leaked.
        Assert.DoesNotContain("SECRET_SCRATCHPAD_NOTE", text);
        Assert.DoesNotContain("SECRET_SNAPSHOT_CAPTION", text);
        Assert.DoesNotContain("SECRET_TRANSLATION", text);
        Assert.DoesNotContain("secret_slide.png", text);
        Assert.DoesNotContain("0.54321", text);
        Assert.DoesNotContain("userNotes", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("voiceVectors", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("snapshots", text, StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert.Equal(id, root.GetProperty("meetingId").GetString());
        Assert.True(root.GetProperty("hasNotes").GetBoolean());
        Assert.Contains("王磊", root.GetProperty("summary").GetString());

        var topic = Assert.Single(root.GetProperty("topics").EnumerateArray());
        Assert.Equal("发布窗口", topic.GetProperty("title").GetString());
        Assert.Equal("延迟风险", topic.GetProperty("fishbone").GetProperty("question").GetString());

        var sections = root.GetProperty("sections").EnumerateArray().ToArray();
        Assert.Equal(3, sections.Length); // $revisionHistory separated into revisions
        Assert.DoesNotContain(sections, s => s.GetProperty("key").GetString() == NoteRetention.History);

        var conclusion = Assert.Single(root.GetProperty("conclusions").EnumerateArray());
        Assert.Equal("周五发布", conclusion.GetProperty("text").GetString());

        var todo = Assert.Single(root.GetProperty("todos").EnumerateArray());
        Assert.Equal("王磊", todo.GetProperty("owner").GetString());
        Assert.Equal("12月15日", todo.GetProperty("due").GetString());

        var term = Assert.Single(root.GetProperty("terms").EnumerateArray());
        Assert.Equal("EchoNote", term.GetProperty("name").GetString());

        var rev = Assert.Single(root.GetProperty("revisions").EnumerateArray());
        Assert.Contains("周四发布 → 周五发布", rev.GetProperty("text").GetString());
    }

    [Fact]
    public void GetTranscriptWindow_SupportsAroundSecondsAndFromLinePagination()
    {
        var store = OpenStore();
        var t0 = new DateTime(2026, 12, 13, 14, 0, 0, DateTimeKind.Utc);
        var lines = Enumerable.Range(1, 15).Select(i => new TranscriptLine
        {
            Id = $"line-{i}",
            T = (i - 1) * 10.0,
            Speaker = i % 2 == 1 ? "me" : "them",
            Voice = i % 2 == 1 ? null : 0,
            Src = $"第{i}句会议原话内容说明",
            Dst = $"SECRET_DST_{i}"
        }).ToList();

        var session = new Session
        {
            StartedAt = t0,
            EndedAt = t0.AddMinutes(10),
            Title = "逐字稿窗口测试",
            Renamed = true,
            Lines = lines,
            VoiceNames = new() { ["0"] = "李敏" },
            VoiceVectors = new() { ["0"] = [0.9911f, 0.1199f] },
            UserNotes = "SECRET_PRIVATE_NOTE"
        };

        var id = store.Import(session);
        new MeetingAccess(profile).Save([id]);
        var mcp = Start(profile);

        // aroundSeconds = 72 -> nearest is line 8 (T = 70), count = 5 -> lines 6..10.
        var (aErr, aText) = CallTool(mcp, "get_transcript_window", new { meetingId = id, aroundSeconds = 72.0, count = 5 });
        Assert.False(aErr);
        Assert.DoesNotContain("SECRET_DST", aText);
        Assert.DoesNotContain("SECRET_PRIVATE_NOTE", aText);
        Assert.DoesNotContain("0.9911", aText);

        using (var doc = JsonDocument.Parse(aText))
        {
            var r = doc.RootElement;
            Assert.Equal(15, r.GetProperty("totalLines").GetInt32());
            Assert.Equal(6, r.GetProperty("startLine").GetInt32());
            Assert.Equal(10, r.GetProperty("endLine").GetInt32());
            Assert.True(r.GetProperty("hasMore").GetBoolean());
            var arr = r.GetProperty("lines").EnumerateArray().ToArray();
            Assert.Equal(5, arr.Length);
            Assert.Equal(6, arr[0].GetProperty("lineIndex").GetInt32());
            Assert.Equal(50.0, arr[0].GetProperty("seconds").GetDouble());
            Assert.Equal("李敏", arr[0].GetProperty("speaker").GetString());
            Assert.Equal("第6句会议原话内容说明", arr[0].GetProperty("text").GetString());
            Assert.Equal("你", arr[1].GetProperty("speaker").GetString());
        }

        // fromLine pagination: 1..6 (hasMore=true), 7..12 (hasMore=true), 13..15 (hasMore=false).
        var (p1Err, p1Text) = CallTool(mcp, "get_transcript_window", new { meetingId = id, fromLine = 1, count = 6 });
        Assert.False(p1Err);
        using (var d1 = JsonDocument.Parse(p1Text))
        {
            Assert.Equal(1, d1.RootElement.GetProperty("startLine").GetInt32());
            Assert.Equal(6, d1.RootElement.GetProperty("endLine").GetInt32());
            Assert.True(d1.RootElement.GetProperty("hasMore").GetBoolean());
        }

        var (p3Err, p3Text) = CallTool(mcp, "get_transcript_window", new { meetingId = id, fromLine = 13, count = 6 });
        Assert.False(p3Err);
        using (var d3 = JsonDocument.Parse(p3Text))
        {
            Assert.Equal(13, d3.RootElement.GetProperty("startLine").GetInt32());
            Assert.Equal(15, d3.RootElement.GetProperty("endLine").GetInt32());
            Assert.False(d3.RootElement.GetProperty("hasMore").GetBoolean());
            Assert.Equal(3, d3.RootElement.GetProperty("lines").GetArrayLength());
        }

        // Beyond totalLines returns empty cleanly.
        var (p4Err, p4Text) = CallTool(mcp, "get_transcript_window", new { meetingId = id, fromLine = 50, count = 5 });
        Assert.False(p4Err);
        using (var d4 = JsonDocument.Parse(p4Text))
        {
            Assert.Equal(0, d4.RootElement.GetProperty("lines").GetArrayLength());
            Assert.False(d4.RootElement.GetProperty("hasMore").GetBoolean());
        }
    }

    [Fact]
    public void GetProjectMemory_DefaultDeniedIndependentGrantStripsCustomerAndRevokesImmediately()
    {
        var store = OpenStore();
        var alpha = store.CreateGroup("Alpha项目");
        var beta = store.CreateGroup("Beta项目");

        // Approving a meeting must NOT authorize project memory!
        var m = store.Import(new Session
        {
            StartedAt = DateTime.UtcNow.AddMinutes(-10),
            EndedAt = DateTime.UtcNow,
            Title = "普通会议",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 1, Src = "会议开始" }]
        });
        new MeetingAccess(profile).Save([m]);

        var memory = new ProjectMemory(profile);
        var n1 = memory.Save(alpha.Id, MemoryKind.Constraint, "必须本地离线部署", "会议评审", customer: "SECRET_CUSTOMER_ALPHA");
        var n2 = memory.Save(alpha.Id, MemoryKind.Decision, "采用只读 MCP 方案", "周会纪要", customer: "SECRET_CUSTOMER_ALPHA_2");
        memory.Save(beta.Id, MemoryKind.Requirement, "SECRET_BETA_REQUIREMENT", "Beta会议", customer: "SECRET_CUSTOMER_BETA");

        var mcp = Start(profile);

        // 1. Default empty project-memory-access.json -> strictly rejected (isError = true).
        var (deniedErr, deniedText) = CallTool(mcp, "get_project_memory");
        Assert.True(deniedErr);
        Assert.Contains("denied", deniedText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("必须本地离线部署", deniedText);
        Assert.DoesNotContain("SECRET_CUSTOMER", deniedText);

        // 2. Grant ONLY Alpha via ProjectMemoryAccess -> returns Alpha notes, strips Customer, hides Beta.
        var memoryAccess = new ProjectMemoryAccess(profile);
        memoryAccess.Save([alpha.Id]);
        Assert.True(File.Exists(Path.Combine(profile, "project-memory-access.json")));

        var (okErr, okText) = CallTool(mcp, "get_project_memory", new { });
        Assert.False(okErr);
        Assert.DoesNotContain("SECRET_CUSTOMER", okText);
        Assert.DoesNotContain("SECRET_BETA_REQUIREMENT", okText);
        Assert.DoesNotContain("Beta项目", okText);
        Assert.DoesNotContain("customer", okText, StringComparison.OrdinalIgnoreCase);

        using (var doc = JsonDocument.Parse(okText))
        {
            var notes = doc.RootElement.GetProperty("notes").EnumerateArray().ToArray();
            Assert.Equal(2, notes.Length);
            foreach (var note in notes)
            {
                Assert.False(note.TryGetProperty("customer", out _));
                Assert.False(note.TryGetProperty("Customer", out _));
                Assert.Equal(alpha.Id, note.GetProperty("groupId").GetString());
                Assert.Equal("Alpha项目", note.GetProperty("groupName").GetString());
                Assert.True(note.TryGetProperty("id", out _));
                Assert.True(note.TryGetProperty("kind", out _));
                Assert.True(note.TryGetProperty("text", out _));
                Assert.True(note.TryGetProperty("source", out _));
                Assert.True(note.TryGetProperty("updatedUtc", out _));
            }
            Assert.Contains(notes, x => x.GetProperty("id").GetString() == n1.Id && x.GetProperty("text").GetString() == "必须本地离线部署");
            Assert.Contains(notes, x => x.GetProperty("id").GetString() == n2.Id && x.GetProperty("kind").GetString() == "Decision");
        }

        // Filter by groupName and kind.
        var (fErr, fText) = CallTool(mcp, "get_project_memory", new { groupName = "Alpha项目", kind = "Constraint" });
        Assert.False(fErr);
        using (var fDoc = JsonDocument.Parse(fText))
        {
            var single = Assert.Single(fDoc.RootElement.GetProperty("notes").EnumerateArray());
            Assert.Equal(n1.Id, single.GetProperty("id").GetString());
        }

        // Querying an unapproved groupName while another group is approved returns 0 notes without leaking.
        var (bErr, bText) = CallTool(mcp, "get_project_memory", new { groupName = "Beta项目" });
        Assert.False(bErr);
        using (var bDoc = JsonDocument.Parse(bText))
            Assert.Empty(bDoc.RootElement.GetProperty("notes").EnumerateArray());

        // 3. Revoke mid-connection -> file deleted and next call immediately denied.
        memoryAccess.Save([]);
        Assert.False(File.Exists(Path.Combine(profile, "project-memory-access.json")));
        Assert.Empty(memoryAccess.Allowed());

        var (revokedErr, revokedText) = CallTool(mcp, "get_project_memory", new { });
        Assert.True(revokedErr);
        Assert.DoesNotContain("必须本地离线部署", revokedText);

        // 4. Corrupt project-memory-access.json fails closed without exposing local profile path.
        File.WriteAllText(Path.Combine(profile, "project-memory-access.json"), """["../escape"]""");
        var (corruptErr, corruptText) = CallTool(mcp, "get_project_memory", new { });
        Assert.True(corruptErr);
        Assert.Contains("unavailable", corruptText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(profile, corruptText);
    }

    [Fact]
    public void InvalidParametersAndUnapprovedMeetingIdsAreRejected()
    {
        var store = OpenStore();
        var unapprovedId = store.Import(new Session
        {
            StartedAt = DateTime.UtcNow.AddMinutes(-5),
            EndedAt = DateTime.UtcNow,
            Title = "未授权会议",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 1, Src = "SECRET_UNAPPROVED_LINE" }],
            Notes = new() { Summary = "SECRET_UNAPPROVED_SUMMARY" }
        });

        var mcp = Start(profile);

        // Unapproved valid meetingId -> isError = true (access denied), no secret or path leaked.
        var (notesErr, notesText) = CallTool(mcp, "get_meeting_notes", new { meetingId = unapprovedId });
        Assert.True(notesErr);
        Assert.Contains("denied", notesText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRET_UNAPPROVED", notesText);
        Assert.DoesNotContain(profile, notesText);

        var (winErr, winText) = CallTool(mcp, "get_transcript_window", new { meetingId = unapprovedId, fromLine = 1, count = 10 });
        Assert.True(winErr);
        Assert.Contains("denied", winText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRET_UNAPPROVED", winText);
        Assert.DoesNotContain(profile, winText);

        // Invalid parameters -> JSON-RPC -32602 across all 5 tools.
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "unknown_tool", new { }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "list_meetings", new { limit = 0 }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "list_meetings", new { limit = 101 }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "list_meetings", new { query = "   " }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "list_meetings", new { extra = true }));

        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "search_meetings", new { query = "" }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "search_meetings", new { query = "ok", kind = "Message" }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "search_meetings", new { query = "ok", fromUtc = "not-a-date" }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "search_meetings", new { query = "ok", fromUtc = "2026-12-20T00:00:00Z", toUtc = "2026-12-10T00:00:00Z" }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "search_meetings", new { query = "ok", meetingId = "../outside" }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "search_meetings", new { query = "ok", limit = 21 }));

        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_meeting_notes", new { }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_meeting_notes", new { meetingId = "../outside" }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_meeting_notes", new { meetingId = unapprovedId, extra = 1 }));

        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_transcript_window", new { meetingId = unapprovedId, count = 0 }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_transcript_window", new { meetingId = unapprovedId, count = 81 }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_transcript_window", new { meetingId = unapprovedId, fromLine = 0 }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_transcript_window", new { meetingId = unapprovedId, aroundSeconds = -1.0 }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_transcript_window", new { meetingId = unapprovedId, aroundSeconds = 10.0, fromLine = 1 }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_transcript_window", new { meetingId = "../bad", fromLine = 1 }));

        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_project_memory", new { kind = "Secret" }));
        Assert.Equal(-32602, CallToolExpectRpcError(mcp, "get_project_memory", new { extra = "nope" }));

        Assert.Throws<ArgumentException>(() => new ProjectMemoryAccess(profile).Save(["../evil"]));
    }

    [Fact]
    public void BuildClientConfigJson_ProducesValidStandardMcpServersSnippet()
    {
        const string exePath = @"C:\Program Files\拾声\Flora.exe";
        const string dataDir = @"C:\Users\Demo\AppData\Roaming\Flora";

        var json = MeetingMcp.BuildClientConfigJson(exePath, dataDir);
        using var doc = JsonDocument.Parse(json);
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("echonote");
        Assert.Equal(exePath, server.GetProperty("command").GetString());
        var args = server.GetProperty("args").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { "--meeting-mcp", "--data", dataDir }, args);

        Assert.ThrowsAny<ArgumentException>(() => MeetingMcp.BuildClientConfigJson("", dataDir));
        Assert.ThrowsAny<ArgumentException>(() => MeetingMcp.BuildClientConfigJson(exePath, "   "));
    }

    [Fact]
    public void GlobalNumberOnlySetting_AnonymizesSpeakerNamesInNotesAndTranscriptWindow()
    {
        var store = OpenStore();
        var t0 = new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);
        var session = new Session
        {
            StartedAt = t0,
            EndedAt = t0.AddMinutes(20),
            Title = "匿名模式测试会议",
            Renamed = true,
            SpeakerDisplay = null,
            Lines =
            [
                new() { Id = "l1", T = 2, Speaker = "them", Voice = 0, Src = "我们决定本周完成性能回归验证" },
                new() { Id = "l2", T = 8, Speaker = "them", Voice = 0, Src = "后续由我整理压测报告并同步" }
            ],
            VoiceNames = new() { ["0"] = "真实姓名张敏" },
            Notes = new()
            {
                Summary = "真实姓名张敏 确认本周完成性能回归验证。",
                Conclusions = [new() { Text = "真实姓名张敏 负责推进性能回归", T = 2 }],
                Todos = [new() { Text = "整理压测报告", Owner = "真实姓名张敏", Due = "12月18日", T = 8 }]
            }
        };

        var id = store.Import(session);
        new MeetingAccess(profile).Save([id]);
        File.WriteAllText(Path.Combine(profile, "settings.json"), """{"speakerDisplay":"NumberOnly"}""");

        var mcp = Start(profile);

        var (notesErr, notesText) = CallTool(mcp, "get_meeting_notes", new { meetingId = id });
        Assert.False(notesErr);
        Assert.DoesNotContain("真实姓名张敏", notesText);
        Assert.Contains("发言人 1", notesText);

        var (winErr, winText) = CallTool(mcp, "get_transcript_window", new { meetingId = id, fromLine = 1, count = 10 });
        Assert.False(winErr);
        Assert.DoesNotContain("真实姓名张敏", winText);
        using var winDoc = JsonDocument.Parse(winText);
        var firstSpeaker = winDoc.RootElement.GetProperty("lines")[0].GetProperty("speaker").GetString();
        Assert.Equal("发言人 1", firstSpeaker);
    }

    [Fact]
    public void DuplicateIdsInGrantFiles_AreDeduplicatedAndDoNotInflateCounts()
    {
        var store = OpenStore();
        var alpha = store.CreateGroup("Alpha项目");
        var t0 = new DateTime(2026, 12, 14, 11, 0, 0, DateTimeKind.Utc);
        var id = store.Import(new Session
        {
            StartedAt = t0,
            EndedAt = t0.AddMinutes(10),
            Title = "去重校验会议",
            Renamed = true,
            Lines = [new() { Id = "l1", T = 1, Src = "网关配置已完成" }]
        });
        store.MoveToGroup(id, alpha.Id);
        new ProjectMemory(profile).Save(alpha.Id, MemoryKind.Decision, "保留单条去重记忆", "评审");

        File.WriteAllText(Path.Combine(profile, "meeting-access.json"), JsonSerializer.Serialize(new[] { id, id, id }));
        File.WriteAllText(Path.Combine(profile, "project-memory-access.json"), JsonSerializer.Serialize(new[] { alpha.Id, alpha.Id }));

        Assert.Single(new MeetingAccess(profile).Allowed());
        Assert.Single(new ProjectMemoryAccess(profile).Allowed());

        var mcp = Start(profile);
        var (listErr, listText) = CallTool(mcp, "list_meetings", new { });
        Assert.False(listErr);
        using (var listDoc = JsonDocument.Parse(listText))
        {
            Assert.Equal(1, listDoc.RootElement.GetProperty("totalApproved").GetInt32());
            Assert.Single(listDoc.RootElement.GetProperty("meetings").EnumerateArray());
        }

        var (searchErr, searchText) = CallTool(mcp, "search_meetings", new { query = "网关", limit = 10 });
        Assert.False(searchErr);
        using (var searchDoc = JsonDocument.Parse(searchText))
            Assert.Single(searchDoc.RootElement.GetProperty("hits").EnumerateArray());

        var (memErr, memText) = CallTool(mcp, "get_project_memory", new { });
        Assert.False(memErr);
        using (var memDoc = JsonDocument.Parse(memText))
        {
            Assert.Equal(1, memDoc.RootElement.GetProperty("approvedGroupCount").GetInt32());
            Assert.Single(memDoc.RootElement.GetProperty("notes").EnumerateArray());
        }
    }

    [Fact]
    public void SettingsMcpPanelUi_WiresBatchGroupControlsCopyConfigAndProjectMemoryAuthorization()
    {
        string? floraDir = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Flora");
            if (File.Exists(Path.Combine(candidate, "Flora.csproj")))
            {
                floraDir = candidate;
                break;
            }
        }
        Assert.NotNull(floraDir);

        var xaml = XDocument.Load(Path.Combine(floraDir!, "Workspaces", "Settings", "SettingsMcpPanel.xaml"));
        XNamespace wp = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        Assert.Single(xaml.Descendants(wp + "TextBox"), e => (string?)e.Attribute(x + "Name") == "Command");
        Assert.Single(xaml.Descendants(wp + "Button"), e => (string?)e.Attribute(x + "Name") == "CopyMcpConfigBtn");
        Assert.Single(xaml.Descendants(wp + "ComboBox"), e => (string?)e.Attribute(x + "Name") == "McpGroupPicker");
        Assert.Single(xaml.Descendants(wp + "Button"), e => (string?)e.Attribute(x + "Name") == "CheckGroupBtn");
        Assert.Single(xaml.Descendants(wp + "Button"), e => (string?)e.Attribute(x + "Name") == "UncheckGroupBtn");
        Assert.Single(xaml.Descendants(wp + "Button"), e => (string?)e.Attribute(x + "Name") == "SaveGrantBtn");
        Assert.Single(xaml.Descendants(wp + "ListBox"), e => (string?)e.Attribute(x + "Name") == "Meetings");
        Assert.Single(xaml.Descendants(wp + "ItemsControl"), e => (string?)e.Attribute(x + "Name") == "MemoryGroups");

        var settingsXaml = File.ReadAllText(Path.Combine(floraDir!, "SettingsWindow.xaml"));
        Assert.Contains("SettingsMcpPanel", settingsXaml);

        var cs = File.ReadAllText(Path.Combine(floraDir!, "Workspaces", "Settings", "SettingsMcpPanel.xaml.cs"));
        Assert.Contains("new(Paths.Roaming);", cs);
        Assert.Contains("private readonly ProjectMemoryAccess memoryAccess", cs);
        Assert.Contains("MeetingMcp.BuildClientConfigJson(", cs);
        Assert.Contains("internal void SavePermissions(string[] ids)", cs);
        Assert.Contains("SavePermissions([], []);", cs);
        Assert.Contains("INotifyPropertyChanged", cs);
        Assert.Contains("permissionsLoaded", cs);
        Assert.Contains("if (!permissionsLoaded) return;", cs);
        Assert.Contains("SaveGrantBtn.IsEnabled = false;", cs);
        Assert.Contains("ApplyMcpGroupFilter();", cs);
        Assert.Contains("SetCurrentGroupGranted(", cs);
        Assert.Contains("全部勾选", cs);
        Assert.Contains("全部取消", cs);

        var confirmedCs = File.ReadAllText(Path.Combine(floraDir!, "Workspaces", "Actions", "ConfirmedActionsPanel.xaml.cs"));
        Assert.Contains("model.TryAutoExportAsync(meetings[0], quiet: true);", confirmedCs);
    }
}
