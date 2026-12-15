namespace Flora.Tests;

public sealed class CoachHistoryTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("coach-history-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    private static string Seed(SessionStore store)
    {
        var id = store.Begin().Id;
        store.Mutate(id, s => s.Lines.Add(new TranscriptLine { Id = "a", T = 7, Src = "本周上线" }));
        store.End();
        store.SaveNow(id);
        return id;
    }

    private static CoachBrief Sample(string focus = "本周上线") => new(focus, "计划", "风险", "回应", "追问", "本周上线", 7)
    {
        Review = new("范围", "验收", "问题", new(new("n", "g", MemoryKind.Constraint, "private-notes", "private-source", DateTime.UtcNow), "工期变化"))
    };

    [Fact]
    public void LocalHistorySurvivesRestartAndResumeWithoutCopyingProjectOrChangingSession()
    {
        var store = new SessionStore(root);
        var id = Seed(store);
        var session = Path.Combine(store.Folder(id), "session.json");
        var original = File.ReadAllText(session);
        store.RecordCoach(id, Sample());
        store.RecordCoach(id, Sample());
        store.RecordCoach(id, Sample("更正"));
        Assert.Equal(original, File.ReadAllText(session));
        Assert.DoesNotContain("private-", File.ReadAllText(Path.Combine(store.Folder(id), "coach-history.jsonl")));
        var fresh = new SessionStore(root);
        var items = fresh.GetCoachHistory(id).Entries;
        Assert.Equal(2, items.Count);
        Assert.Equal("工期变化", items[0].Difference);
        Assert.Equal("更正", items[1].Focus);
        var second = Seed(fresh);
        Assert.Empty(fresh.GetCoachHistory(second).Entries);
        fresh.Resume(id);
        fresh.RecordCoach(id, Sample("续录"));
        fresh.End();
        Assert.Equal(3, fresh.GetCoachHistory(id).Entries.Count);
        fresh.Delete(id);
        Assert.Empty(fresh.GetCoachHistory(id).Entries);
        fresh.RecordCoach(id, Sample());
        Assert.False(Directory.Exists(fresh.Folder(id)));
    }

    [Fact]
    public async Task RollingFocusReopensAtTheProcessedBoundaryNotTheCitedLine()
    {
        var store = new SessionStore(root);
        var id = Seed(store);
        store.Mutate(id, s => s.Lines.Add(new TranscriptLine { Id = "b", T = 8, Src = "第二句也已覆盖" }));
        store.RecordCoach(id, Sample("旧版没有进度"));
        var prompts = new List<string>();
        LiveCoach Open(SessionStore source)
        {
            var coach = new LiveCoach((prompt, _, _) =>
            {
                prompts.Add(prompt);
                return Task.FromResult("""{"evidence":1,"focus":"首轮结论","need":"","reply":"私有建议","risk":"","question":""}""");
            }, () => "Chinese", () => 0, TimeSpan.FromSeconds(5));
            coach.Context(id, false, "approved", "service", false);
            coach.Enable();
            coach.BriefReady += source.RecordCoach;
            return coach;
        }
        var first = Open(store);
        first.Observe(store.CoachTail(id, null));
        await first.TickAsync(true, false);
        Assert.Contains("本周上线", prompts[0]);
        Assert.Contains("第二句也已覆盖", prompts[0]);
        Assert.DoesNotContain("旧版没有进度", prompts[0]);
        Assert.Equal("本周上线", first.View.Brief?.Quote);
        store.Mutate(id, s => s.Lines.Add(new TranscriptLine { Id = "c", T = 9, Src = "上次结束前未总结" }));
        store.SaveNow(id);
        var fresh = new SessionStore(root);
        var prior = new HashSet<string> { "a", "b", "c" };
        var next = Open(fresh);
        next.Observe(fresh.CoachTail(id, prior));
        Assert.Equal("首轮结论", next.View.Brief?.Focus);
        Assert.True(fresh.GetCoachHistory(id).Entries.Last().SameContent(CoachEntry.From(next.View.Brief!)));
        await next.TickAsync(true, false);
        Assert.Single(prompts);
        fresh.Mutate(id, s => s.Lines.Add(new TranscriptLine { Id = "d", T = 20, Src = "续录补充" }));
        next.Observe(fresh.CoachTail(id, prior));
        await next.TickAsync(true, false);
        Assert.Contains("首轮结论", prompts[1]);
        Assert.Contains("上次结束前未总结", prompts[1]);
        Assert.Contains("续录补充", prompts[1]);
        Assert.DoesNotContain("第二句也已覆盖", prompts[1]);
        Assert.DoesNotContain("本周上线", prompts[1]);
        Assert.DoesNotContain("私有建议", prompts[1]);
        Assert.Equal("续录补充", next.View.Brief?.Quote);
        fresh.Mutate(id, s => s.Lines[1].Src = "重启后更正");
        var edited = Open(fresh);
        edited.Observe(fresh.CoachTail(id, prior));
        Assert.Null(edited.View.Brief);
        await edited.TickAsync(true, false);
        Assert.Contains("重启后更正", prompts[2]);
        Assert.DoesNotContain("首轮结论", prompts[2]);
    }

    [Fact]
    public void FailedWriteStaysAvailableAndRetryDoesNotDuplicateOrTruncateOlderEntries()
    {
        var store = new SessionStore(root);
        var id = Seed(store);
        store.RecordCoach(id, Sample());
        var path = Path.Combine(store.Folder(id), "coach-history.jsonl");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store.RecordCoach(id, Sample("第二条"));
            Assert.True(store.GetCoachHistory(id).Pending);
            Assert.Equal(2, store.GetCoachHistory(id).Entries.Count);
        }
        store.RetryCoachHistory(id);
        Assert.False(store.GetCoachHistory(id).Pending);
        File.AppendAllText(path, "{truncated");
        var fresh = new SessionStore(root);
        Assert.True(fresh.GetCoachHistory(id).Partial);
        fresh.RecordCoach(id, Sample("第三条"));
        Assert.Equal(3, new SessionStore(root).GetCoachHistory(id).Entries.Count);
    }
}
