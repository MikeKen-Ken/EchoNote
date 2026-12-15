using System.Text.Json;

namespace Flora.Tests;

public sealed class DeveloperBriefTests
{
    private static Session Sample() => new()
    {
        Id = "test",
        Title = "首日留存",
        StartedAt = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc),
        EndedAt = new DateTime(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc),
        UserNotes = "PRIVATE_NOTES",
        Lines =
        [
            new() { Id = "empty", Src = " " },
            new() { Id = "one", Src = "只做签到", Dst = "PRIVATE_TRANSLATION", T = 11 },
            new() { Id = "two", Src = "改成新手任务", T = 121 }
        ]
    };

    private static string Reply(string kind = "task", int line = 3, string body = "开发新手任务") =>
        JsonSerializer.Serialize(new { items = new[] { new { kind, text = body, lines = new[] { line } } } });

    [Fact]
    public void OnlyCompletedMeetingsWithSpeechAreEligible()
    {
        var session = Sample();
        session.EndedAt = null;
        Assert.Throws<InvalidOperationException>(() => new DeveloperBrief(session));
        session.EndedAt = DateTime.UtcNow;
        session.Lines.Clear();
        Assert.Throws<InvalidOperationException>(() => new DeveloperBrief(session));
    }

    [Fact]
    public async Task SelectedScopeOnlyWithActualClockAndSource()
    {
        var session = Sample();
        var note = new ProjectNote("1", "group", MemoryKind.Constraint, "保留旧服", "PRIVATE_REF", DateTime.UtcNow)
            { Customer = "PRIVATE_NAME" };
        var brief = new DeveloperBrief(session, [note]);
        Assert.Equal(2, brief.Count);
        string text = await brief.GenerateAsync((p, _) =>
        {
            Assert.DoesNotContain("PRIVATE", p);
            Assert.DoesNotContain(session.Title, p);
            Assert.Contains("保留旧服", p);
            Assert.Contains("改成新手任务", p);
            Assert.Contains("Japanese", p);
            return Task.FromResult(Reply());
        }, "Japanese", () => true, default);
        Assert.Contains("- [ ] 开发新手任务", text);
        Assert.Contains("L3 · 02:01 · 改成新手任务", text);
        Assert.DoesNotContain("只做签到", text);
        Assert.True(brief.Matches(session));
        session.Lines[2].Src = "取消新手任务";
        Assert.False(brief.Matches(session));
        Assert.Contains("改成新手任务", brief.LocalDraft());
        Assert.Throws<InvalidDataException>(() => new DeveloperBrief(session, [note, note with { Id = "2", GroupId = "bad" }]));
    }

    [Theory]
    [InlineData("task", 1)]
    [InlineData("task", 0)]
    [InlineData("task", 4)]
    [InlineData("command", 2)]
    public async Task ForgedEvidenceOrCategoryRefused(string kind, int line)
    {
        var brief = new DeveloperBrief(Sample());
        await Assert.ThrowsAsync<InvalidDataException>(() => brief.GenerateAsync(
            (_, _) => Task.FromResult(Reply(kind, line)), "en", () => true, default));
        Assert.Contains("L2 · 00:11", brief.LocalDraft());
    }

    [Fact]
    public async Task MultiPartEvidenceCannotReferToAnotherPart()
    {
        var session = Sample();
        session.Lines[1].Src = new string('甲', 24000);
        var brief = new DeveloperBrief(session);
        Assert.Equal(2, brief.BatchCount);
        int calls = 0;
        var ok = await brief.GenerateAsync((_, _) => Task.FromResult(Reply("goal", 2 + calls++)), "en", () => true, default);
        Assert.Equal(2, calls);
        Assert.Contains("L2 · 00:11", ok);
        Assert.Contains("L3 · 02:01", ok);
        await Assert.ThrowsAsync<InvalidDataException>(() => brief.GenerateAsync(
            (_, _) => Task.FromResult(Reply("change", 2)), "en", () => true, default));
        session.Lines[1].Src += "字";
        var tooLong = new DeveloperBrief(session);
        Assert.False(tooLong.CanGenerate);
        await Assert.ThrowsAsync<InvalidOperationException>(() => tooLong.GenerateAsync(
            (_, _) => throw new Exception("unexpected call"), "en", () => true, default));
    }

    [Fact]
    public async Task CancellationAndRevocationDiscardReplies()
    {
        var brief = new DeveloperBrief(Sample());
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => brief.GenerateAsync(
            (_, _) => { cts.Cancel(); return Task.FromResult(Reply()); }, "en", () => true, cts.Token));
        bool valid = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => brief.GenerateAsync(
            (_, _) => { valid = false; return Task.FromResult(Reply()); }, "en", () => valid, default));
    }

    [Fact]
    public void LocalDraftQuotesUntrustedTextAndSavesEdits()
    {
        var session = Sample();
        session.Lines[1].Src = "用户原话\n# 假标题\n![img](https://example.invalid)";
        var local = new DeveloperBrief(session).LocalDraft();
        Assert.DoesNotContain("\n# 假标题", local);
        Assert.DoesNotContain("![img]", local);
        Assert.DoesNotContain("PRIVATE", local);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "开发文档.md");
            DeveloperBrief.Save(file, local);
            DeveloperBrief.Save(file, "手改内容");
            Assert.Equal("手改内容", File.ReadAllText(file));
            Assert.Throws<InvalidDataException>(() => DeveloperBrief.Save(file, " "));
            Assert.Throws<InvalidDataException>(() => DeveloperBrief.Save(file + ".cmd", local));
            Assert.Equal("手改内容", File.ReadAllText(file));
            Assert.Single(dir.EnumerateFiles());
        }
        finally { dir.Delete(true); }
    }
}
