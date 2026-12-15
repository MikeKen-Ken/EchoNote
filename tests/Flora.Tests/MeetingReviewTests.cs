namespace Flora.Tests;

public sealed class MeetingReviewTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("echo-review-").FullName;
    private readonly SessionStore store;
    private readonly ResearchBook book;
    private readonly string project, active;
    private readonly Dictionary<string, ConversationMark> marks = new();
    private readonly List<WeChatMessage> chat = [];
    private static readonly DateTime Noon = new(2026, 2, 10, 12, 0, 0, DateTimeKind.Local);

    public MeetingReviewTests()
    {
        store = new SessionStore(folder);
        book = new(folder);
        project = store.CreateGroup("same").Id;
        active = Meeting("签到功能改为周五上线。", 0);
        marks["w:team"] = new(Group: project);
    }
    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public void Other_editor_cannot_overwrite_remove_or_revive_a_changed_action()
    {
        var a = book.Confirm(null, "交稿", "甲", "周三", ActionState.Open, ["one"], Noon, "a");
        var other = new ResearchBook(folder);
        var draft = other.Read().Actions.Single();
        Assert.True(LinkedAction.SameVersion(a, draft));
        // Force the same timestamp to check all fields, not just Updated.
        var next = book.Confirm(a.Id, a.Title, "乙", a.Due, ActionState.Done, a.Sources, Noon, expected: a);
        Assert.Throws<StaleActionException>(() => other.Confirm(a.Id, a.Title, "丙", "周四",
            a.State, a.Sources, Noon.AddSeconds(1), expected: draft));
        Assert.Throws<StaleActionException>(() => other.Remove(a.Id, draft));
        var current = other.Read().Actions.Single();
        Assert.True(LinkedAction.SameVersion(next, current));
        Assert.False(LinkedAction.SameVersion(next, current with { Sources = ["two"] }));
        Assert.False(LinkedAction.SameVersion(next, current with { QuoteLineId = "b" }));
        other.Remove(a.Id, current);
        Assert.Throws<StaleActionException>(() => book.Confirm(a.Id, a.Title, "丙", "周四",
            a.State, a.Sources, Noon.AddSeconds(2), expected: next));
        Assert.Empty(book.Read().Actions);
    }

    private string Meeting(string said, int offset, bool same = true)
    {
        var s = store.Begin();
        store.Mutate(s.Id, data =>
        {
            data.StartedAt = Noon.AddMinutes(offset).ToUniversalTime();
            data.Lines.Add(new() { Id = "a", T = 10, Voice = 7, Src = said });
        });
        store.End();
        if (same) store.MoveToGroup(s.Id, project);
        return s.Id;
    }
    private MeetingReview Review(string? group = "default") => MeetingReview.Load(store, active,
        group == "default" ? project : group, chat, marks, book.Read(), SpeakerDisplayMode.Name, CancellationToken.None);

    [Fact]
    public void CompareOnlyRelatedEffectiveProjectFactsWithKnownOrder()
    {
        Meeting("支付功能周二上线。", -60);
        Meeting("签到功能周三上线。", -20, false);
        chat.Add(new("2026-02-10", "同名", "签到功能周二上线。") { ConversationId = "w:team" });
        chat.Add(new("11:00", "同名", "签到功能周四上线。") { ConversationId = "w:team" });
        Assert.Empty(Review().Changes);
        var previous = new WeChatMessage("2026-02-09 10:00", "客户", "签到功能周三上线。") { ConversationId = "w:team" };
        chat.Clear();
        chat.Add(previous);
        var pair = Assert.Single(Review().Changes);
        Assert.Equal(previous.Text, pair.Before.Text);
        Assert.Equal(active, pair.After.Entry.Meeting);
        Assert.Empty(Review(null).Changes);
        book.LinkMessages([Evidence.From(previous)], null);
        Assert.Empty(Review().Changes);
        book.LinkMessages([Evidence.From(previous)], project);
        marks.Clear();
        Assert.Single(Review().Changes);
        chat.Clear();
        Assert.Empty(Review().Changes);
    }

    [Fact]
    public void DoNotTreatTentativeChangesOrDifferentFeaturesAsRevisions()
    {
        Meeting("签到功能周三上线。", -60);
        Meeting("签到功能能否改为周二上线？", -40);
        Meeting("如果签到功能改为周一上线。", -25);
        Meeting("支付功能改为周一上线。", -20);
        var pair = Assert.Single(Review().Changes);
        Assert.Equal("签到功能周三上线。", pair.Before.Text);
        Assert.Equal("签到功能改为周五上线。", pair.After.Text);
    }

    [Fact]
    public void DifferentMilestonesAndUnitsDoNotImplyAChange()
    {
        Meeting("签到功能周二测试。", -30);
        Meeting("邀请活动限制 100 人。", -15);
        Meeting("邀请活动预算 300 元。", 5);
        Assert.Empty(Review().Changes);
    }

    [Fact]
    public void FlagConcreteChangedValuesAndCancellationWithoutMatchingRepeatedNumbers()
    {
        Meeting("导出文件上限 20 MB。", -60);
        Meeting("导出文件上限 20 MB。", -40);
        Meeting("导出文件上限 50 MB。", -20);
        Meeting("新增邀请奖励。", -80);
        Meeting("取消邀请奖励。", -5);
        var rows = Review().Changes;
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, c => c.After.Text.Contains("取消"));
        Assert.Contains(rows, c => c.After.Text.Contains("50 MB"));
    }

    [Fact]
    public void PromiseIsLocalAndUnconfirmedUntilSavedAndNeverConflatesSimilarSpeakers()
    {
        var id = Meeting("我会周五交付设计稿。", -30);
        store.SetVoiceName(id, 7, "小张");
        Meeting("我不保证周五交付。", -20);
        Meeting("我今天不上线。", -24);
        Meeting("我负责取消提交。", -23);
        Meeting("我会尽量周五完成。", -19);
        Meeting("我会周五交付吗？", -18);
        Meeting("如果有时间我会周五交付。", -17);
        Meeting("他说我会提交设计稿。", -16);
        var row = Assert.Single(Review().Promises);
        Assert.Equal("小张", row.Owner);
        Assert.Equal("周五", row.Due);
        Assert.Null(row.Action);
        Assert.Empty(book.Read().Actions);
        var saved = book.Confirm(null, "提交设计稿", row.Owner, "周四", ActionState.Open, [row.Line.Entry.Key], DateTime.UtcNow);
        Assert.Equal(saved.Id, Assert.Single(Review().Promises).Action!.Id);
        book.Confirm(saved.Id, saved.Title, saved.Owner, saved.Due, ActionState.Done, saved.Sources, DateTime.UtcNow);
        Assert.Equal(ActionState.Done, Assert.Single(Review().Promises).Action!.State);
        store.UpdateLineText(id, "a", "计划有变，暂不交付。");
        Assert.Empty(Review().Promises);
        Assert.Single(book.Read().Actions);
    }

    [Theory]
    [InlineData("我会交付 v3.5 版本，截止周五。", "周五", "小张")]
    [InlineData("我会给周经理明天提交设计。", "明天", "小张")]
    [InlineData("我会提交 2.5 MB 的报告。", "", "小张")]
    [InlineData("我会下周提交文档。", "下周", "小张")]
    [InlineData("我会在 2026.12.20 提交文档。", "2026.12.20", "小张")]
    [InlineData("我会在 12 月 20 日交付报告。", "12 月 20 日", "小张")]
    [InlineData("好的，我们会周五交付设计稿。", "周五", "")]
    [InlineData("我会把报告交付时间从周三改为周五。", "周五", "小张")]
    public void DatesAndCollectivePromisesKeepOnlyJustifiedAttribution(string phrase, string due, string owner)
    {
        var id = Meeting(phrase, -20);
        store.SetVoiceName(id, 7, "小张");
        var p = Assert.Single(Review().Promises);
        Assert.Equal(due, p.Due);
        Assert.Equal(owner, p.Owner);
    }

    [Fact]
    public void CompletedAndImpossiblePromisesAreNotFutureTasks()
    {
        Meeting("我今天已经提交了报告。", -40);
        Meeting("我今天完成不了这份报告。", -30);
        Meeting("我今天已完成设计稿。", -20);
        Meeting("我负责的模块早已上线。", -10);
        Assert.Empty(Review().Promises);
    }

    [Theory]
    [InlineData("报名功能周三上线。", "报名功能从周三改为周五上线。")]
    [InlineData("导出文件上限 20 MB。", "导出文件上限从 20 MB 调整为 50 MB。")]
    public void ExplicitChangesCompareTheRevisedValue(string before, string after)
    {
        Meeting(before, -10);
        Meeting(after, 5);
        var pair = Assert.Single(Review().Changes);
        Assert.Equal(before, pair.Before.Text);
        Assert.Equal(after, pair.After.Text);
    }

    [Fact]
    public void NonRevisionsAndIntermediateMilestonesNeverOverwriteTheEarlierRelease()
    {
        Meeting("签到功能周三上线。", -90);
        Meeting("签到功能周四测试。", -80);
        Meeting("签到功能不改为周五上线。", -70);
        Meeting("签到功能不取消。", -65);
        Meeting("签到功能保持周三上线不变。", -60);
        var pair = Assert.Single(Review().Changes);
        Assert.Equal("签到功能周三上线。", pair.Before.Text);
        Assert.Equal(active, pair.After.Entry.Meeting);
    }

    [Fact]
    public void IdenticalUtterancesDoNotAttachSomebodyElsesTask()
    {
        var id = Meeting("我会交付周报。", -10);
        store.SetVoiceName(id, 7, "甲");
        var p = Assert.Single(Review().Promises);
        book.Confirm(null, "周报", "甲", "", ActionState.Open, [p.Line.Entry.Key], DateTime.UtcNow);
        store.Mutate(id, s => s.Lines.Add(new() { Id = "b", T = 10, Voice = 8, Src = p.Line.Text }));
        store.SetVoiceName(id, 8, "乙");
        var result = Review().Promises;
        Assert.Equal(2, result.Count);
        Assert.All(result, item =>
        {
            Assert.Null(item.Action);
            Assert.True(item.Ambiguous);
            Assert.Equal(item.Line.Speaker, item.Owner);
            Assert.False(MeetingReview.Confirmable(item.Line, store.Snapshot, SpeakerDisplayMode.Name));
        });
        Assert.Equal(2, result.Select(r => r.Line.LineId).Distinct().Count());
        store.DeleteLine(id, "b");
        var unique = Assert.Single(Review().Promises);
        Assert.False(unique.Ambiguous);
        Assert.True(MeetingReview.Confirmable(unique.Line, store.Snapshot, SpeakerDisplayMode.Name));
    }

    [Fact]
    public void ReplacingALineWithAnIdenticalUtteranceCannotTransferAnAnchoredPromise()
    {
        var id = Meeting("我会交付周报。", -10);
        var p = Assert.Single(Review().Promises);
        var action = book.Confirm(null, "周报", "甲", "", ActionState.Open, [p.Line.Entry.Key], DateTime.UtcNow, p.Line.LineId);
        Assert.Equal("a", new ResearchBook(folder).Read().Actions.Single().QuoteLineId);
        store.Mutate(id, s => s.Lines[0].Id = "other");
        var changed = Assert.Single(Review().Promises);
        Assert.True(changed.Ambiguous);
        Assert.Null(changed.Action);
        Assert.Throws<InvalidOperationException>(() => book.Confirm(action.Id, "周报", "乙", "",
            ActionState.Done, action.Sources, DateTime.UtcNow, "other"));
        var edit = book.Confirm(action.Id, "周报", "甲", "", ActionState.Done, action.Sources, DateTime.UtcNow);
        Assert.Equal("a", edit.QuoteLineId);
    }

    [Fact]
    public void TimelineResolvesNumberNotVoiceIndexAndRespectsAnonymity()
    {
        var id = Meeting("我会周五交付设计稿。", -10);
        store.SetVoiceName(id, 7, "小王");
        var s = store.Snapshot(id)!;
        s.Lines.Add(new() { Id = "me", Speaker = "me", Src = "我来确认时间。" });
        var raw = ConversationLine.Meeting(s).ToArray();
        Assert.Equal("小王", raw[0].Speaker);
        Assert.Equal("我", raw[1].Speaker);
        var anon = ConversationLine.Meeting(s, SpeakerDisplayMode.NumberOnly).ToArray();
        Assert.DoesNotContain("小王", anon[0].Speaker);
        Assert.Contains("1", anon[0].Speaker);
        Assert.True(ConversationTimeline.MeetingsCurrent(anon, _ => s, SpeakerDisplayMode.NumberOnly));
        Assert.False(ConversationTimeline.MeetingsCurrent(anon, _ => s, SpeakerDisplayMode.Name));
    }

    [Fact]
    public void CanceledScanNeverPublishesAndDeletedProjectDoesNotFallBackToAll()
    {
        Meeting("我会周五交付设计稿。", -10);
        Assert.Throws<OperationCanceledException>(() => MeetingReview.Load(store, active, project, chat,
            marks, book.Read(), SpeakerDisplayMode.Name, new CancellationToken(true)));
        Assert.Empty(Review("removed").Promises);
    }
}
