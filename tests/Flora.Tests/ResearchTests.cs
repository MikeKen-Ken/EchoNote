using System.Text.Json;
using Xunit;

namespace Flora.Tests;

public sealed class ResearchTests : IDisposable
{
    private readonly string profile = Directory.CreateTempSubdirectory("echo-research").FullName;
    public void Dispose() => Directory.Delete(profile, true);

    private static Session Example(string title) => new()
    {
        StartedAt = DateTime.UtcNow.AddMinutes(-3), EndedAt = DateTime.UtcNow, Title = title,
        Lines = [new() { Src = "ship design", T = 7.5, Dst = "SECRET" }, new() { Src = "design approved", T = 11 }],
        UserNotes = "SECRET", Snapshots = [new() { Caption = "SECRET" }],
        Notes = new() { Conclusions = [new() { Text = "design approved", T = 11 }],
            Todos = [new() { Text = "ship design", T = 7.5, Owner = "SECRET" }] }
    };

    private static string Call(MeetingMcp service, string query = "design", int limit = 10)
    {
        var json = service.Respond(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call",
            @params = new { name = "search_meetings", arguments = new { query, limit } } }));
        using var result = JsonDocument.Parse(json!);
        return result.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    private static MeetingMcp Start(string profile)
    {
        var mcp = new MeetingMcp(profile);
        Assert.Contains("Not initialized", mcp.Respond("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""));
        Assert.Contains("2025-06-18", mcp.Respond("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}"""));
        Assert.Null(mcp.Respond("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
        Assert.Contains("search_meetings", mcp.Respond("""{"jsonrpc":"2.0","id":"a","method":"tools/list"}"""));
        return mcp;
    }

    [Fact]
    public void ApprovalCanBeRevokedMidConnectionWithoutSharingPrivateFields()
    {
        var store = new SessionStore(Path.Combine(profile, "Sessions"));
        var id = store.Import(Example("Visible"));
        var other = store.Import(Example("SECRET"));
        var access = new MeetingAccess(profile);
        var mcp = Start(profile);
        Assert.DoesNotContain(id, Call(mcp));
        access.Save([id]);
        var reply = Call(mcp);
        Assert.Contains(id, reply);
        Assert.Contains("7.5", reply);
        Assert.Contains("Decision", reply);
        Assert.DoesNotContain("SECRET", reply);
        Assert.DoesNotContain(other, reply);
        Assert.Single(JsonDocument.Parse(Call(mcp, limit:1)).RootElement.GetProperty("hits").EnumerateArray());
        new MeetingAccess(profile).Save([]);
        Assert.DoesNotContain(id, Call(mcp));
        access.Save([id]);
        store.Delete(id);
        Assert.DoesNotContain(id, Call(mcp));
    }

    [Fact]
    public void CorruptGrantFailsClosedAndInvalidRequestsDoNotExposePaths()
    {
        var access = new MeetingAccess(profile);
        var mcp = Start(profile);
        Assert.Throws<ArgumentException>(() => access.Save(["../outside"]));
        File.WriteAllText(Path.Combine(profile, "meeting-access.json"), """["../outside"]""");
        Assert.Contains("unavailable", Call(mcp));
        Assert.DoesNotContain(profile, Call(mcp));
        Assert.Contains("-32700", mcp.Respond("{"));
        Assert.Contains("-32602", mcp.Respond("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"search_meetings","arguments":{"query":"ship","path":"other"}}}"""));
        Assert.Contains("-32601", mcp.Respond("""{"jsonrpc":"2.0","id":1,"method":"tools/delete"}"""));
        access.Save([]);
        Assert.Empty(access.Allowed());
    }

    [Fact]
    public void CrossSourceEvidenceIsAddressableWithoutInventingDatesOrPeople()
    {
        var session = Example("Release");
        var records = Evidence.From(session).ToArray();
        Assert.Equal(4, records.Length);
        Assert.Equal(4, records.Select(e => e.Key).Distinct().Count());
        Assert.Equal(7.5, records.Single(e => e.Kind == EvidenceKind.Task).Seconds);
        var chat = new WeChatMessage("2026-12-13 18:10", "A", "改为周五发布") { Chat = "Design", Key = "s:999" };
        var item = Evidence.From(chat);
        Assert.Equal(EvidenceKind.Revision, item.Kind);
        Assert.Contains("Design", item.Source);
        Assert.NotNull(item.LocalTime);
        Assert.NotEqual(item.Key, Evidence.From(chat with { ChatId = "other" }).Key);
        Assert.Null(Evidence.From(chat with { Time = "18:10" }).LocalTime);
        Assert.Equal(EvidenceKind.Message, Evidence.From(chat with { Text = "OK" }).Kind);
        Assert.Contains("needle", Evidence.Excerpt(new string('测', 300) + "needle", "needle", 100));
    }

    [Fact]
    public void CheckStyleIsNotAuthorizationToReadUnrelatedNoteSections()
    {
        var s = Example("Release");
        s.Notes!.Sections = [
            new() { Key = "strengths", Style = "check", Items = [new() { Text = "SECRET design" }] },
            new() { Key = "conclusions", Style = "dot", Items = [new() { Text = "design accepted", T = 20 }] }];
        var id = new SessionStore(Path.Combine(profile, "Sessions")).Import(s);
        new MeetingAccess(profile).Save([id]);
        var response = Call(Start(profile));
        Assert.DoesNotContain("SECRET", response);
        Assert.Contains("design accepted", response);
    }

    [Fact]
    public void LateTranscriptionAndRenamesKeepTheSameProjectAndTask()
    {
        var m = new WeChatMessage("2026-12-13 12:00", "A", "[语音]") { Key = "s:90", ChatId = "team", Chat = "Team" };
        var old = Evidence.From(m);
        var book = new ResearchBook(profile);
        book.LinkMessages([old], "work");
        book.Confirm(null, "manual", "", "", ActionState.Open, [old.Key], DateTime.UtcNow);
        var updated = Evidence.From(m with { Text = "[语音] 新内容", Chat = "Renamed", Sender = "B" });
        Assert.Equal(old.Key, updated.Key);
        Assert.Equal("work", book.Read().ChatProjects[updated.Key]);
        Assert.Equal(updated.Key, book.Read().Actions.Single().Sources.Single());
        Assert.NotEqual(old.Key, Evidence.From(m with { ChatId = "other" }).Key);
        Assert.NotEqual(old.Key, Evidence.From(m with { Key = "s:91" }).Key);
    }

    [Fact]
    public void NewestFirstAndOneHitPerMeetingBeforeExtraLines()
    {
        var store = new SessionStore(Path.Combine(profile, "Sessions"));
        var first = Example("old");
        var second = Example("new");
        first.StartedAt = second.StartedAt.AddDays(-2);
        var oldId = store.Import(first, Guid.Empty, null);
        var newId = store.Import(second, Guid.Parse("ffffffffffffffffffffffffffffffff"), null);
        new MeetingAccess(profile).Save([oldId, newId]);
        var reply = JsonDocument.Parse(Call(Start(profile), limit:2)).RootElement.GetProperty("hits");
        Assert.Equal(newId, reply[0].GetProperty("meetingId").GetString());
        Assert.Equal(oldId, reply[1].GetProperty("meetingId").GetString());
    }

    [Fact]
    public void PartialDatesNeverEnterReportsAndCalendarLimitsAreSafe()
    {
        Assert.Null(Evidence.From(new WeChatMessage("2026-12","A","B")).LocalTime);
        Assert.Null(Evidence.From(new WeChatMessage("18:10:20.1234","A","B")).LocalTime);
        Assert.True(ResearchBook.Period(DateTime.MaxValue, true).End > DateTime.MaxValue.Date);
    }

    [Fact]
    public void LegacyChatNamesSeparateLocalIdsAndMissingNamesPreserveStableIds()
    {
        File.WriteAllText(Path.Combine(profile, "a_parsed.json"), """{"chat_name":"A","messages":[{"local_id":1,"content":"a"}]}""");
        File.WriteAllText(Path.Combine(profile, "b_parsed.json"), """{"chat_name":"B","messages":[{"local_id":1,"content":"b"}]}""");
        File.WriteAllText(Path.Combine(profile, "c_parsed.json"), """{"chat_id":"team1","messages":[{"content":"c"}]}""");
        var rows = WeChatFolder.Scan(profile).Messages;
        Assert.Equal(3, rows.Count);
        Assert.Equal("team1", Assert.Single(rows, r => r.Text == "c").ChatId);
    }

    [Fact]
    public void ConfirmedEditsWinAndRepeatReportsDoNotDuplicateOrWrite()
    {
        var book = new ResearchBook(profile);
        var now = new DateTime(2026,12,13,13,0,0,DateTimeKind.Local);
        var a = book.Confirm(null, "First", "", "", ActionState.Open, ["meeting","chat","meeting"], now);
        var saved = book.Confirm(a.Id, "Revised", "Alex", "Friday", ActionState.Changed, ["meeting","chat"], now);
        Assert.Throws<InvalidOperationException>(() => book.Confirm(null, "duplicate", "", "", ActionState.Open, ["chat"], now));
        var repeated = book.Confirm(a.Id, "Revised", "Alex", "Friday", ActionState.Changed, ["chat","meeting"], now.AddDays(1));
        Assert.Equal(now, repeated.Updated);
        var period = ResearchBook.Period(now, true);
        Assert.Equal(new DateTime(2026,12,7), period.Start);
        Assert.Equal(new DateTime(2026,12,14), period.End);
        var reopened = new ResearchBook(profile).Read();
        for (int i=0; i<2; i++)
        {
            var report = ResearchBook.Review(reopened.Actions, period.Start, period.End, new HashSet<string>());
            Assert.Equal(saved.Id, Assert.Single(report).Id);
            Assert.Equal("Revised", report[0].Title);
            Assert.Equal("Alex", report[0].Owner);
            Assert.Equal(2, report[0].Sources.Length);
            Assert.Empty(ResearchBook.Review(report, period.End, period.End.AddDays(1), new HashSet<string>()));
            Assert.Single(ResearchBook.Review(report, period.End, period.End.AddDays(1), new HashSet<string>{"chat"}));
            Assert.Empty(ResearchBook.Review(report, period.Start, period.End, new HashSet<string>(), new HashSet<string>{"other"}));
        }
        book.Remove(saved.Id);
        Assert.Empty(book.Read().Actions);
    }

    [Fact]
    public void ProjectLinksDoNotPersistChatTextAndCanBeCleared()
    {
        var e = Evidence.From(new WeChatMessage("2026-12-02", "PRIVATE", "SECRET"));
        var book = new ResearchBook(profile);
        book.LinkMessages([e], "project");
        Assert.Equal("project", new ResearchBook(profile).Read().ChatProjects[e.Key]);
        var raw = File.ReadAllText(Path.Combine(profile, "research.json"));
        Assert.DoesNotContain("PRIVATE", raw);
        Assert.DoesNotContain("SECRET", raw);
        book.LinkMessages([e], null);
        Assert.Empty(book.Read().ChatProjects);
    }

    [Fact]
    public void FailedWriteKeepsLastGoodCopy()
    {
        var book = new ResearchBook(profile);
        var item = book.Confirm(null, "Original", "", "", ActionState.Done, ["one"], DateTime.UtcNow);
        Directory.CreateDirectory(Path.Combine(profile, "research.json.tmp"));
        Assert.ThrowsAny<Exception>(() => book.Remove(item.Id));
        Assert.Equal("Original", Assert.Single(book.Read().Actions).Title);
    }
}
