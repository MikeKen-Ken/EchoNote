using System.Text.RegularExpressions;
using Xunit;

namespace Flora.Tests;

public sealed class Wave2ATodoCenterTests : IDisposable
{
    private readonly string tempDir = Directory.CreateTempSubdirectory("flora-w2a-todo-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(tempDir, true); } catch { }
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(tempDir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Flora.sln"))) return dir.FullName;
        }
        throw new DirectoryNotFoundException("Cannot locate Flora.sln in the checkout.");
    }

    [Fact]
    public void CollectUnified_AggregatesDualTrackTodos_ResolvesMetadata_AndSortsPredictably()
    {
        var sessionsDir = SubDir("unified-sessions");
        var researchDir = SubDir("unified-research");
        var store = new SessionStore(sessionsDir);
        var book = new ResearchBook(researchDir);

        var meetingStart = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.Title = "结算重构评审";
            x.StartedAt = meetingStart;
            x.Lines.Add(new TranscriptLine { Id = "line-quote-1", T = 42.0, Speaker = "them", Src = "我保证12月5日前完成压测报告" });
            x.Lines.Add(new TranscriptLine { Id = "line-quote-2", T = 95.0, Speaker = "me", Src = "审批单明天提交" });
            x.Notes = new MeetingNotes
            {
                Summary = "讨论结算压测与灰度发布",
                Todos =
                [
                    new NoteItem { Text = "准备灰度发布清单", Owner = "Alice", Due = "12月5日", T = 20.0 },
                    new NoteItem { Text = "整理监控大盘", Owner = "Bob", Due = "12月8日", T = 80.0 },
                ],
            };
        });
        store.End();

        var group = store.CreateGroup("支付核心", s.Id);
        var snap = store.Snapshot(s.Id)!;
        var quoteEv = Evidence.From(snap).Single(e => e.QuoteLineId == "line-quote-1");
        var extraWechatEv = Evidence.From(new WeChatMessage("2026-12-02 09:30", "Daniel", "压测报告周五同步")
        {
            ChatId = "wx-pay-group",
            Chat = "支付项目群",
            Key = "wx:1000",
        });
        var wechatEv = Evidence.From(new WeChatMessage("2026-12-02 10:00", "Carol", "改为12月6日前交付对账脚本")
        {
            ChatId = "wx-pay-group",
            Chat = "支付项目群",
            Key = "wx:1001",
        });
        var doneWechatEv = Evidence.From(new WeChatMessage("2026-12-02 11:00", "Dave", "已完成安全扫描")
        {
            ChatId = "wx-sec",
            Chat = "安全对齐",
            Key = "wx:1002",
        });

        book.LinkMessages([wechatEv], group.Id);

        // Same due date (12月5日) as AI note "准备灰度发布清单", backed by meeting Quote + WeChat (SourceCount == 2).
        var openCommitment = book.Confirm(
            null,
            "交付压测报告",
            "Daniel",
            "12月5日",
            ActionState.Open,
            [quoteEv.Key, extraWechatEv.Key],
            new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc));

        // Changed commitment backed purely by WeChat, mapped to group via ChatProjects.
        var changedCommitment = book.Confirm(
            null,
            "交付对账脚本",
            "Carol",
            "2026-12-06",
            ActionState.Changed,
            [wechatEv.Key],
            new DateTime(2026, 12, 2, 14, 0, 0, DateTimeKind.Utc));

        // Done commitment backed purely by WeChat without group mapping.
        var doneCommitment = book.Confirm(
            null,
            "完成安全扫描",
            "Dave",
            "2026-12-03",
            ActionState.Done,
            [doneWechatEv.Key],
            new DateTime(2026, 12, 2, 15, 0, 0, DateTimeKind.Utc));

        var items = TodoCenter.CollectUnified(store, book);
        Assert.Equal(5, items.Count);

        // Expected order:
        // 0: Open ConfirmedCommitment due 2026-12-05 (beats same-day MeetingNote)
        // 1: Open MeetingNote due 2026-12-05
        // 2: Changed ConfirmedCommitment due 2026-12-06
        // 3: Open MeetingNote due 2026-12-08
        // 4: Done ConfirmedCommitment due 2026-12-03 (done items always last)
        Assert.Equal("交付压测报告", items[0].Text);
        Assert.Equal(TodoSourceKind.ConfirmedCommitment, items[0].SourceKind);
        Assert.Equal(openCommitment.Id, items[0].LinkedActionId);
        Assert.Equal(ActionState.Open, items[0].ActionState);
        Assert.False(items[0].Done);
        Assert.Equal(s.Id, items[0].SessionId);
        Assert.Equal("结算重构评审", items[0].SessionTitle);
        Assert.Equal(group.Id, items[0].GroupId);
        Assert.Equal("支付核心", items[0].GroupName);
        Assert.Equal(new DateTime(2026, 12, 5), items[0].DueDate);
        Assert.Equal(42.0, items[0].T);
        Assert.Equal(2, items[0].SourceCount);

        Assert.Equal("准备灰度发布清单", items[1].Text);
        Assert.Equal(TodoSourceKind.MeetingNote, items[1].SourceKind);
        Assert.Null(items[1].LinkedActionId);
        Assert.Null(items[1].ActionState);
        Assert.Equal(new DateTime(2026, 12, 5), items[1].DueDate);

        Assert.Equal("交付对账脚本", items[2].Text);
        Assert.Equal(TodoSourceKind.ConfirmedCommitment, items[2].SourceKind);
        Assert.Equal(changedCommitment.Id, items[2].LinkedActionId);
        Assert.Equal(ActionState.Changed, items[2].ActionState);
        Assert.False(items[2].Done);
        Assert.Equal("", items[2].SessionId);
        Assert.Equal(TodoCenter.CrossSourceTitle, items[2].SessionTitle);
        Assert.Equal(group.Id, items[2].GroupId);
        Assert.Equal("支付核心", items[2].GroupName);
        Assert.Equal(new DateTime(2026, 12, 6), items[2].DueDate);

        Assert.Equal("整理监控大盘", items[3].Text);
        Assert.Equal(TodoSourceKind.MeetingNote, items[3].SourceKind);

        Assert.Equal("完成安全扫描", items[4].Text);
        Assert.Equal(TodoSourceKind.ConfirmedCommitment, items[4].SourceKind);
        Assert.Equal(doneCommitment.Id, items[4].LinkedActionId);
        Assert.Equal(ActionState.Done, items[4].ActionState);
        Assert.True(items[4].Done);
        Assert.Equal("", items[4].SessionId);
        Assert.Equal(TodoCenter.CrossSourceTitle, items[4].SessionTitle);
        Assert.Null(items[4].GroupId);
        Assert.Equal("", items[4].GroupName);
    }

    [Fact]
    public void CollectUnified_CorruptResearchJson_DegradesGracefullyWithoutBreakingMainList()
    {
        var sessionsDir = SubDir("corrupt-sessions");
        var researchDir = SubDir("corrupt-research");
        var store = new SessionStore(sessionsDir);

        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.Title = "日常站会";
            x.StartedAt = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { T = 10, Src = "今天需要补齐接口文档" });
            x.Notes = new MeetingNotes
            {
                Todos = [new NoteItem { Text = "补齐接口文档", Owner = "Eva", Due = "2026-12-09" }],
            };
        });
        store.End();

        File.WriteAllText(Path.Combine(researchDir, "research.json"), "{not-valid-json");
        var book = new ResearchBook(researchDir);

        var items = TodoCenter.CollectUnified(store, book);
        var only = Assert.Single(items);
        Assert.Equal("补齐接口文档", only.Text);
        Assert.Equal(TodoSourceKind.MeetingNote, only.SourceKind);

        // Null book also returns the meeting-note list cleanly.
        var fromNull = TodoCenter.CollectUnified(store, null);
        Assert.Single(fromNull);
    }

    [Fact]
    public void PromoteToCommitment_PersistsTaskAndQuoteFallback_AndBlocksDuplicateOrUntraceable()
    {
        var sessionsDir = SubDir("promote-sessions");
        var researchDir = SubDir("promote-research");
        var store = new SessionStore(sessionsDir);
        var book = new ResearchBook(researchDir);

        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.Title = "需求对齐会";
            x.StartedAt = new DateTime(2026, 12, 4, 6, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { Id = "q1", T = 120.0, Speaker = "me", Src = "下周一前把导出模板发给大家" });
            x.Notes = new MeetingNotes
            {
                Todos =
                [
                    new NoteItem { Text = "发送导出模板", Owner = "Ken", Due = "2026-12-07", T = 122.0 },
                ],
            };
        });
        store.End();

        var noteEntry = Assert.Single(TodoCenter.Collect(store));

        // 1. Successful promotion via EvidenceKind.Task match.
        var saved = TodoCenter.PromoteToCommitment(store, book, noteEntry, out var error);
        Assert.NotNull(saved);
        Assert.Null(error);
        Assert.Equal("发送导出模板", saved!.Title);
        Assert.Equal("Ken", saved.Owner);
        Assert.Equal("2026-12-07", saved.Due);
        Assert.Equal(ActionState.Open, saved.State);
        Assert.Single(saved.Sources);
        Assert.Single(book.Read().Actions);

        // 2. Duplicate promotion for the same source is blocked with a friendly error.
        var dup = TodoCenter.PromoteToCommitment(store, book, noteEntry, out var dupError);
        Assert.Null(dup);
        Assert.False(string.IsNullOrWhiteSpace(dupError));
        Assert.Single(book.Read().Actions);

        // 3. Fallback to time-proximate Quote when no matching Task exists in Notes.Parts().
        var s2 = store.Begin();
        store.Mutate(s2.Id, x =>
        {
            x.Title = "临时同步会";
            x.StartedAt = new DateTime(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { Id = "q-fallback", T = 30.0, Speaker = "them", Src = "明晚前更新回滚手册" });
            x.Notes = new MeetingNotes
            {
                Sections =
                [
                    new NoteSection
                    {
                        Key = "conclusions",
                        Title = "结论",
                        Style = "dot",
                        Items = [new NoteItem { Text = "按灰度方案推进", T = 10.0 }],
                    },
                ],
                Todos = [new NoteItem { Text = "更新回滚手册", Owner = "Leo", Due = "2026-12-05", T = 33.0 }],
            };
        });
        store.End();

        var quoteTodo = TodoCenter.Collect(store).Single(x => x.SessionId == s2.Id);
        var quoteSaved = TodoCenter.PromoteToCommitment(store, book, quoteTodo, out var quoteError);
        Assert.NotNull(quoteSaved);
        Assert.Null(quoteError);
        Assert.Equal("q-fallback", quoteSaved!.QuoteLineId);

        // 4. Untraceable entry (no matching Task and no proximate Quote) must NOT write a fabricated source.
        var countBefore = book.Read().Actions.Length;
        var ghost = new TodoEntry(s2.Id, "临时同步会", DateTime.UtcNow, null, "", "不存在的孤立任务", "Nobody", null, null, false, null);
        var ghostSaved = TodoCenter.PromoteToCommitment(store, book, ghost, out var ghostError);
        Assert.Null(ghostSaved);
        Assert.False(string.IsNullOrWhiteSpace(ghostError));
        Assert.Equal(countBefore, book.Read().Actions.Length);

        // 5. Promoting an already-confirmed entry is rejected cleanly.
        var alreadyConfirmed = new TodoEntry(
            s.Id,
            "需求对齐会",
            DateTime.UtcNow,
            null,
            "",
            "发送导出模板",
            "Ken",
            "2026-12-07",
            new DateTime(2026, 12, 7),
            false,
            122.0,
            TodoSourceKind.ConfirmedCommitment,
            saved.Id,
            ActionState.Open,
            1);
        var again = TodoCenter.PromoteToCommitment(store, book, alreadyConfirmed, out var againError);
        Assert.Null(again);
        Assert.False(string.IsNullOrWhiteSpace(againError));
    }

    [Fact]
    public void CollectUnified_FiltersArchivedMeetingCommitments_AndRestoresWhenIncluded()
    {
        var sessionsDir = SubDir("archived-sessions");
        var researchDir = SubDir("archived-research");
        var store = new SessionStore(sessionsDir);
        var book = new ResearchBook(researchDir);

        var archivedSession = store.Begin();
        store.Mutate(archivedSession.Id, x =>
        {
            x.Title = "已归档季度复盘";
            x.StartedAt = new DateTime(2026, 10, 15, 6, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { Id = "arch-q1", T = 25.0, Speaker = "them", Src = "十月底交付压测报告" });
            x.Notes = new MeetingNotes
            {
                Todos = [new NoteItem { Text = "整理历史账单", Owner = "Mia", Due = "10月30日", T = 25.0 }],
            };
        });
        store.End();

        var group = store.CreateGroup("历史项目", archivedSession.Id);
        var snap = store.Snapshot(archivedSession.Id)!;
        var taskEv = Evidence.From(snap).Single(e => e.Kind == EvidenceKind.Task);
        var quoteEv = Evidence.From(snap).Single(e => e.QuoteLineId == "arch-q1");

        var wechatEv = Evidence.From(new WeChatMessage("2026-10-16 09:00", "Noah", "微信同步下周继续跟进")
        {
            ChatId = "wx-keep",
            Chat = "客户群",
            Key = "wx:arch-keep",
        });

        book.Confirm(null, "整理历史账单", "Mia", "10月30日", ActionState.Open, [taskEv.Key], new DateTime(2026, 10, 16, 10, 0, 0, DateTimeKind.Utc));
        book.Confirm(null, "交付归档压测报告", "Mia", "10月31日", ActionState.Open, [quoteEv.Key], new DateTime(2026, 10, 16, 11, 0, 0, DateTimeKind.Utc), quoteEv.QuoteLineId);
        book.Confirm(null, "跨源仍活跃承诺", "Noah", "2026-11-01", ActionState.Open, [wechatEv.Key], new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc));

        store.SetArchived(archivedSession.Id, true);

        // When includeArchived == false, archived-only commitments are filtered out (never mislabeled as CrossSourceTitle).
        var activeOnly = TodoCenter.CollectUnified(store, book, includeArchived: false);
        var kept = Assert.Single(activeOnly);
        Assert.Equal("跨源仍活跃承诺", kept.Text);
        Assert.Equal(TodoCenter.CrossSourceTitle, kept.SessionTitle);
        Assert.Equal(1, TodoCenter.CountPendingUnified(store, book, includeArchived: false));

        // When includeArchived == true, archived meeting commitments are restored with full session & group metadata,
        // and the promoted Task note is still deduplicated.
        var withArchived = TodoCenter.CollectUnified(store, book, includeArchived: true);
        Assert.Equal(3, withArchived.Count);
        Assert.All(withArchived, x => Assert.Equal(TodoSourceKind.ConfirmedCommitment, x.SourceKind));
        var restoredTask = Assert.Single(withArchived, x => x.Text == "整理历史账单");
        Assert.Equal(archivedSession.Id, restoredTask.SessionId);
        Assert.Equal("已归档季度复盘", restoredTask.SessionTitle);
        Assert.Equal(group.Id, restoredTask.GroupId);
        Assert.Equal("历史项目", restoredTask.GroupName);
        var restoredQuote = Assert.Single(withArchived, x => x.Text == "交付归档压测报告");
        Assert.Equal(archivedSession.Id, restoredQuote.SessionId);
        Assert.Equal("已归档季度复盘", restoredQuote.SessionTitle);
        Assert.Equal(3, TodoCenter.CountPendingUnified(store, book, includeArchived: true));
    }

    [Fact]
    public void CollectUnified_CrossYearEdit_PreservesDueDateUsingMeetingStartReference()
    {
        var sessionsDir = SubDir("cross-year-sessions");
        var researchDir = SubDir("cross-year-research");
        var store = new SessionStore(sessionsDir);
        var book = new ResearchBook(researchDir);

        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.Title = "年底封版会议";
            x.StartedAt = new DateTime(2026, 12, 20, 6, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { Id = "cy-1", T = 10.0, Speaker = "me", Src = "12月28日前完成封版" });
        });
        store.End();

        var snap = store.Snapshot(s.Id)!;
        var quoteEv = Evidence.From(snap).Single(e => e.QuoteLineId == "cy-1");

        // User edits or completes the commitment in Jan 2027 (Updated is in 2027, meeting was in Dec 2026).
        book.Confirm(
            null,
            "年底封版上线",
            "Ken",
            "12月28日",
            ActionState.Changed,
            [quoteEv.Key],
            new DateTime(2027, 1, 10, 8, 0, 0, DateTimeKind.Utc),
            quoteEv.QuoteLineId);

        var item = Assert.Single(TodoCenter.CollectUnified(store, book));
        Assert.Equal(new DateTime(2026, 12, 28), item.DueDate);
    }

    [Fact]
    public void CollectUnified_AndCountPendingUnified_DeduplicatePromotedNotesAcrossStates()
    {
        var sessionsDir = SubDir("dedup-sessions");
        var researchDir = SubDir("dedup-research");
        var store = new SessionStore(sessionsDir);
        var book = new ResearchBook(researchDir);

        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.Title = "发布评审";
            x.StartedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { Id = "d1", T = 15.0, Speaker = "me", Src = "周五前完成发布校验" });
            x.Notes = new MeetingNotes
            {
                Todos =
                [
                    new NoteItem { Text = "完成发布校验", Owner = "Alice", Due = "2026-12-05", T = 15.0 },
                    new NoteItem { Text = "通知运维值班", Owner = "Bob", Due = "2026-12-06", T = 30.0 },
                ],
            };
        });
        store.End();

        // Before promotion: 2 pending MeetingNotes.
        Assert.Equal(2, TodoCenter.CollectUnified(store, book).Count);
        Assert.Equal(2, TodoCenter.CountPendingUnified(store, book));

        // Promote first note -> still 2 total (1 ConfirmedCommitment + 1 MeetingNote), no duplicate in list or .ics.
        var toPromote = TodoCenter.Collect(store).Single(t => t.Text == "完成发布校验");
        var promoted = TodoCenter.PromoteToCommitment(store, book, toPromote, out var err);
        Assert.NotNull(promoted);
        Assert.Null(err);

        var afterPromote = TodoCenter.CollectUnified(store, book);
        Assert.Equal(2, afterPromote.Count);
        Assert.Single(afterPromote, x => x.SourceKind == TodoSourceKind.ConfirmedCommitment && x.Text == "完成发布校验");
        Assert.Single(afterPromote, x => x.SourceKind == TodoSourceKind.MeetingNote && x.Text == "通知运维值班");
        Assert.Equal(2, TodoCenter.CountPendingUnified(store, book));

        // Legacy Collect() remains unchanged and still returns both MeetingNote items.
        Assert.Equal(2, TodoCenter.Collect(store).Count);

        // Even if the commitment is renamed and marked Done, the promoted MeetingNote stays deduplicated.
        book.Confirm(
            promoted!.Id,
            "完成发布校验（含灰度）",
            promoted.Owner,
            promoted.Due,
            ActionState.Done,
            promoted.Sources,
            DateTime.UtcNow,
            promoted.QuoteLineId,
            expected: promoted);

        var afterDone = TodoCenter.CollectUnified(store, book);
        Assert.Equal(2, afterDone.Count);
        Assert.Equal(1, afterDone.Count(x => !x.Done));
        Assert.Equal(1, TodoCenter.CountPendingUnified(store, book));

        // ExportIcs produces exactly 2 VEVENTs (no duplicate event for the promoted item).
        var ics = TodoCenter.ExportIcs(afterDone);
        Assert.Equal(2, Regex.Matches(ics, @"BEGIN:VEVENT\r\n").Count);
    }

    [Fact]
    public void ExportIcs_DualTrackEntries_ProduceValidRfc5545WithStableUidsAndDescriptions()
    {
        var noteEntry = new TodoEntry(
            "s-meet-1",
            "架构评审会",
            new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
            "g1",
            "核心组",
            "输出压测报告",
            "Alice",
            "2026-12-05",
            new DateTime(2026, 12, 5),
            false,
            15.0);

        var pureWechatCommitment = new TodoEntry(
            "",
            TodoCenter.CrossSourceTitle,
            new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc),
            "g1",
            "核心组",
            "确认上线窗口",
            "Bob",
            "2026-12-06",
            new DateTime(2026, 12, 6),
            false,
            null,
            TodoSourceKind.ConfirmedCommitment,
            "act-wechat-001",
            ActionState.Changed,
            2);

        var doneCommitment = new TodoEntry(
            "",
            TodoCenter.CrossSourceTitle,
            new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc),
            null,
            "",
            "提交合规清单",
            "Carol",
            "2026-12-04",
            new DateTime(2026, 12, 4),
            true,
            null,
            TodoSourceKind.ConfirmedCommitment,
            "act-wechat-002",
            ActionState.Done,
            1);

        var ics = TodoCenter.ExportIcs([noteEntry, pureWechatCommitment, doneCommitment]);
        Assert.StartsWith("BEGIN:VCALENDAR\r\n", ics);
        Assert.EndsWith("END:VCALENDAR\r\n", ics);

        var lines = ics.Split("\r\n");
        foreach (var line in lines)
        {
            Assert.DoesNotContain('\r', line);
            Assert.DoesNotContain('\n', line);
        }

        Assert.Equal(3, Regex.Matches(ics, @"BEGIN:VEVENT\r\n").Count);
        Assert.Equal(3, Regex.Matches(ics, @"END:VEVENT\r\n").Count);

        var uids = lines
            .Where(l => l.StartsWith("UID:", StringComparison.Ordinal))
            .Select(l => l["UID:".Length..])
            .ToList();
        Assert.Equal(3, uids.Count);
        Assert.Equal(3, uids.Distinct(StringComparer.Ordinal).Count());
        Assert.All(uids, uid => Assert.Matches(@"^flora-todo-[0-9a-f]{16}@flora\.local$", uid));

        // Stability across repeated exports.
        var ics2 = TodoCenter.ExportIcs([noteEntry, pureWechatCommitment, doneCommitment]);
        var uids2 = ics2.Split("\r\n")
            .Where(l => l.StartsWith("UID:", StringComparison.Ordinal))
            .Select(l => l["UID:".Length..])
            .ToList();
        Assert.Equal(uids, uids2);

        Assert.Contains("来源类型：纪要建议（AI 推断）", ics);
        Assert.Contains("来源类型：已确认承诺（跨 2 处来源）", ics);
        Assert.Contains("状态：已变更", ics);
        Assert.Contains("状态：已完成", ics);
        Assert.Contains("STATUS:COMPLETED\r\n", ics);
        Assert.Contains("STATUS:CONFIRMED\r\n", ics);
    }

    [Fact]
    public void Collect_AndTodoEntry_RemainBackwardCompatibleWithLegacyCallers()
    {
        // Legacy 11-arg positional TodoEntry constructor keeps exact default values for new optional fields.
        var legacy = new TodoEntry(
            "s1",
            "周例会",
            new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc),
            null,
            "",
            "更新接口版本",
            "Alice",
            "2026-12-03",
            new DateTime(2026, 12, 3),
            false,
            12.5);
        Assert.Equal(TodoSourceKind.MeetingNote, legacy.SourceKind);
        Assert.Null(legacy.LinkedActionId);
        Assert.Null(legacy.ActionState);
        Assert.Equal(1, legacy.SourceCount);

        // TodoCenter.Collect still reads only SessionStore meeting notes (never mixes research.json).
        var sessionsDir = SubDir("compat-sessions");
        var researchDir = SubDir("compat-research");
        var store = new SessionStore(sessionsDir);
        var book = new ResearchBook(researchDir);

        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.Title = "兼容测试会议";
            x.StartedAt = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { T = 12, Src = "会后核对兼容清单" });
            x.Notes = new MeetingNotes
            {
                Todos = [new NoteItem { Text = "核对兼容清单", Owner = "Alice", Due = "2026-12-05" }],
            };
        });
        store.End();

        book.Confirm(null, "纯本机承诺", "Bob", "2026-12-02", ActionState.Open, ["wx-only-key"], DateTime.UtcNow);

        var legacyItems = TodoCenter.Collect(store);
        var only = Assert.Single(legacyItems);
        Assert.Equal("核对兼容清单", only.Text);
        Assert.Equal(TodoSourceKind.MeetingNote, only.SourceKind);
    }

    [Fact]
    public void WindowsAndAndroidTodoCenters_PreserveSafetyThemeAndDebounceContracts()
    {
        var root = RepoRoot();
        var win = File.ReadAllText(Path.Combine(root, "src", "Flora", "Workspaces", "Actions", "TodosPanel.xaml.cs"));
        Assert.Contains("TodoCenter.CollectUnified(", win);
        Assert.Contains("await Task.Run(() =>", win);
        Assert.Contains("if (version != loadVersion) return;", win);
        Assert.Contains("cachedAll", win);
        Assert.Contains("renderedActions", win);
        Assert.Contains("expected: rendered", win);
        Assert.Contains("if (searchDebounce.IsEnabled)", win);
        Assert.Contains("TimeSpan.FromMilliseconds(150)", win);
        Assert.Contains("searchDebounce.Stop();", win);
        Assert.Contains("TodoCenter.PromoteToCommitment(", win);
        Assert.Contains("StaleActionException", win);
        Assert.Contains("public event Action? TodoToggled;", win);
        Assert.Contains("TodoToggled?.Invoke();", win);
        Assert.Contains("onOpenConfirmedEditor?.Invoke()", win);
        Assert.Contains("FollowupViewHost.SourceChanged();",
            File.ReadAllText(Path.Combine(root, "src", "Flora", "Workspaces", "ActionsTodosWorkspace.xaml.cs")));

        // RenderList must filter cachedAll strictly in memory without reloading from Store or ResearchBook.
        var renderMatch = Regex.Match(win, @"(?s)private void RenderList\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(renderMatch.Success);
        Assert.DoesNotContain("CollectUnified", renderMatch.Groups["body"].Value);
        Assert.DoesNotContain("Collect(", renderMatch.Groups["body"].Value);

        var android = File.ReadAllText(Path.Combine(root, "src", "Flora.Android", "UI", "TodoCenterActivity.cs"));
        Assert.Contains("new EditText(this)", android);
        Assert.Contains("ownerChipRow", android);
        Assert.Contains("CancelSearchDebounce();", android);
        Assert.Contains("skipNextStartRender", android);
        Assert.DoesNotContain("Color.White", android);
    }
}
