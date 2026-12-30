using System.Text.Json;

namespace Flora.Tests;

public sealed class LiveCoachTests
{
    private long now;
    private readonly List<string> calls = [];
    private static TranscriptLine Other(int t, string text) => new() { T = t, Id = $"id-{t}", Src = text, Speaker = "them" };
    private static TranscriptLine Mine(int t, string text) => new() { T = t, Id = $"me-{t}", Src = text, Speaker = "me" };
    private static CoachTranscript Tail(params TranscriptLine[] lines) => CoachTranscript.Capture(lines);
    private static string Answer(int n = 1) => JsonSerializer.Serialize(new
    {
        evidence = n, focus = "首日流失", need = "可能希望提高留存", risk = "尚未确认日期",
        reply = "我想先确认流失环节。", question = "玩家在哪一步离开？", quote = "模型编造的引语", at = 9999
    });
    private LiveCoach Create(Func<CancellationToken, Task<string>>? reply = null, int timeoutMs = 5000, Func<int>? interval = null)
    {
        return new((prompt, target, ct) =>
        {
            calls.Add(prompt);
            return reply?.Invoke(ct) ?? Task.FromResult(Answer());
        }, () => "Simplified Chinese", () => now, TimeSpan.FromMilliseconds(timeoutMs))
        {
            AutomaticIntervalSeconds = interval ?? (() => 10)
        };
    }
    private static void Start(LiveCoach coach)
    {
        coach.Context("meeting", false, "approved", "provider", false);
        coach.Enable();
    }

    [Fact]
    public async Task LiveFrequencyChangesApplyToPendingSpeechAndManualRefreshStillWorks()
    {
        var seconds = 60;
        var coach = Create(interval: () => seconds);
        Start(coach);
        var one = Other(1, "第一个问题");
        var two = Other(2, "第二个问题");
        coach.Observe(Tail(one));
        now = 2000;
        await coach.TickAsync();
        Assert.Single(calls);
        coach.Observe(Tail(one, two));
        now += 4999;
        seconds = 5;
        await coach.TickAsync();
        Assert.Single(calls);
        now++;
        await coach.TickAsync();
        Assert.Equal(2, calls.Count);
        seconds = 60;
        coach.Observe(Tail(one, two, Other(3, "第三个问题")));
        now += 30000;
        await coach.TickAsync();
        Assert.Equal(2, calls.Count);
        await coach.TickAsync(true, false);
        Assert.Equal(3, calls.Count);
        now += 70000;
        await coach.TickAsync();
        Assert.Equal(3, calls.Count);
    }

    [Fact]
    public async Task RollingFocusStaysVisibleAcrossPause()
    {
        var coach = Create();
        Start(coach);
        coach.Observe(Tail(Other(1, "首次讨论")));
        await coach.TickAsync(true, false);
        Assert.Equal("首日流失", coach.View.Brief?.Focus);
        coach.Context("meeting", true, "approved", "provider", false);
        Assert.Equal(CoachState.Paused, coach.View.State);
        Assert.Equal("首日流失", coach.View.Brief?.Focus);
        coach.Context("meeting", false, "approved", "provider", false);
        Assert.Equal("首日流失", coach.View.Brief?.Focus);
        Assert.Single(calls);
    }

    [Fact]
    public async Task RollingFocusUsesPreviousResultAndOnlyNewLines()
    {
        var coach = Create(_ => Task.FromResult(Answer(calls.Count)));
        Start(coach);
        var old = Other(1, "已覆盖的原文");
        coach.Observe(Tail(old));
        await coach.TickAsync(true, false);
        coach.Observe(Tail(old, Other(2, "新增的原文")));
        await coach.TickAsync(true, false);
        Assert.Equal(2, calls.Count);
        Assert.Contains("首日流失", calls[1]);
        Assert.Contains("新增的原文", calls[1]);
        Assert.DoesNotContain("已覆盖的原文", calls[1]);
        Assert.Equal("新增的原文", coach.View.Brief?.Quote);
        now = 20000;
        await coach.TickAsync(true, false);
        Assert.Equal(2, calls.Count);
        Assert.Equal(RefreshFeedback.UpToDate, coach.View.Feedback);
    }

    [Fact]
    public async Task RollingFocusIncludesUnsummarizedLinesOnResume()
    {
        var coach = Create();
        Start(coach);
        var old = Other(1, "上次未总结的原文");
        coach.Observe(CoachTranscript.Capture([old, Other(2, "续录内容")], new HashSet<string> { old.Id }));
        await coach.TickAsync(true, false);
        Assert.Contains("上次未总结的原文", Assert.Single(calls));
    }

    [Fact]
    public async Task RollingFocusAutomaticUpdateIncludesOldSpeechAndHandlesJoinedSuffix()
    {
        var coach = Create();
        Start(coach);
        var old = Other(1, "超出最近一百秒");
        var line = Other(205, "报价待定。");
        line.End = 210;
        var prior = new HashSet<string> { old.Id };
        coach.Observe(CoachTranscript.Capture([old, line], prior));
        now = 2000;
        await coach.TickAsync();
        Assert.Contains(old.Src, Assert.Single(calls));
        Assert.Equal(line.Src, coach.View.Brief?.Quote);
        line.Src = "报价待定，周三再谈。";
        line.End = 216;
        coach.Observe(CoachTranscript.Capture([old, line], prior));
        now += 12000;
        await coach.TickAsync();
        Assert.Contains("周三再谈", calls[1]);
        Assert.Contains("首日流失", calls[1]);
        Assert.DoesNotContain("报价待定", calls[1]);
        Assert.DoesNotContain(old.Src, calls[1]);
        Assert.Equal(CoachState.Ready, coach.View.State);
    }

    [Fact]
    public async Task RollingFocusBackfillIsBoundedAndOnlyCommitsTheFinalValidatedResult()
    {
        var coach = Create(_ => Task.FromResult(calls.Count switch
        {
            1 or 3 => """{"focus":"首段结论"}""",
            2 => "invalid", _ => Answer()
        }));
        Start(coach);
        var old = Other(1, "最早的需求" + new string('甲', 8050) + "末尾的决定");
        var extra = Other(201, "新议题");
        coach.Observe(CoachTranscript.Capture([old, extra], new HashSet<string> { old.Id }));
        int saved = 0;
        coach.BriefReady += (_, _) => saved++;
        await coach.TickAsync(true, false);
        Assert.Equal(CoachState.Failed, coach.View.State);
        Assert.Null(coach.View.Brief);
        Assert.Equal(0, saved);
        now = 2000;
        await coach.TickAsync(true, false);
        Assert.Equal(4, calls.Count);
        Assert.Equal(calls[0], calls[2]);
        Assert.Contains("最早的需求", calls[2]);
        Assert.DoesNotContain(extra.Src, calls[2]);
        Assert.Contains("首段结论", calls[3]);
        Assert.Contains("末尾的决定", calls[3]);
        Assert.Contains(extra.Src, calls[3]);
        Assert.Equal(8050, calls.Skip(2).Sum(c => c.Count(ch => ch == '甲')));
        Assert.Equal(1, saved);
        Assert.Equal(extra.Src, coach.View.Brief?.Quote);
    }

    [Fact]
    public async Task RollingFocusPauseRejectsLateAnswerAndRetriesEveryUncoveredLine()
    {
        var gate = new TaskCompletionSource<string>();
        var coach = Create(_ => calls.Count == 2 ? gate.Task : Task.FromResult(Answer(calls.Count)));
        Start(coach);
        var a = Other(1, "初次原文");
        var b = Other(2, "取消中的原文");
        coach.Observe(Tail(a));
        await coach.TickAsync(true, false);
        coach.Observe(Tail(a, b));
        var pending = coach.TickAsync(true, false);
        coach.Context("meeting", true, "approved", "provider", false);
        gate.SetResult(Answer(2));
        await pending;
        Assert.Equal(a.Src, coach.View.Brief?.Quote);
        coach.Context("meeting", false, "approved", "provider", false);
        coach.Observe(Tail(a, b, Other(3, "继续后的原文")));
        await coach.TickAsync(true, false);
        Assert.DoesNotContain(a.Src, calls[2]);
        Assert.Contains(b.Src, calls[2]);
        Assert.Contains("继续后的原文", calls[2]);
        Assert.Equal("继续后的原文", coach.View.Brief?.Quote);
    }

    [Fact]
    public async Task RollingFocusPausePreservesPendingAutomaticWork()
    {
        var coach = Create(_ => Task.FromResult(Answer(calls.Count)));
        Start(coach);
        var first = Other(1, "第一段");
        coach.Observe(Tail(first));
        await coach.TickAsync(true, false);
        coach.Observe(Tail(first, Other(2, "暂停前最后一句")));
        coach.Context("meeting", true, "approved", "provider", false);
        now = 12000;
        await coach.TickAsync();
        Assert.Single(calls);
        coach.Context("meeting", false, "approved", "provider", false);
        await coach.TickAsync();
        Assert.Equal("暂停前最后一句", coach.View.Brief?.Quote);
        Assert.Contains("首日流失", calls[1]);
        Assert.DoesNotContain(first.Src, calls[1]);
    }

    [Fact]
    public async Task RollingFocusAutomaticPauseCancelsInFlightWorkAndResumesWithoutMoreSpeech()
    {
        var gate = new TaskCompletionSource<string>();
        var coach = Create(_ => calls.Count == 1 ? gate.Task : Task.FromResult(Answer()));
        Start(coach);
        coach.Observe(Tail(Other(1, "尚未处理")));
        now = 2000;
        var active = coach.TickAsync();
        coach.Context("meeting", true, "approved", "provider", false);
        gate.SetResult(Answer());
        await active;
        Assert.Null(coach.View.Brief);
        now = 15000;
        await coach.TickAsync();
        Assert.Single(calls);
        coach.Context("meeting", false, "approved", "provider", false);
        await coach.TickAsync();
        Assert.Equal(2, calls.Count);
        Assert.Equal("尚未处理", coach.View.Brief?.Quote);
    }

    [Fact]
    public async Task RollingFocusReplyCannotConsumePendingBackfill()
    {
        var coach = Create();
        Start(coach);
        coach.Observe(CoachTranscript.Capture([Other(1, "续录前未总结"), Other(2, "现在怎么回答")],
            new HashSet<string> { "id-1" }));
        await coach.TickAsync(true);
        Assert.DoesNotContain("续录前未总结", Assert.Single(calls));
        now = 12000;
        await coach.TickAsync();
        Assert.Equal(2, calls.Count);
        Assert.Contains("续录前未总结", calls[1]);
        Assert.Contains("现在怎么回答", calls[1]);
    }

    [Fact]
    public async Task RollingFocusLateMicrophoneLinePreservesCoveredSpeech()
    {
        var coach = Create();
        Start(coach);
        var first = Other(10, "先返回的电脑声音");
        coach.Observe(Tail(first));
        await coach.TickAsync(true, false);
        var later = Mine(9, "晚返回的麦克风");
        coach.Observe(Tail(later, first));
        Assert.Equal(first.Src, coach.View.Brief?.Quote);
        await coach.TickAsync(true, false);
        Assert.Contains("首日流失", calls[1]);
        Assert.DoesNotContain(first.Src, calls[1]);
        Assert.Equal(later.Src, coach.View.Brief?.Quote);
    }

    [Fact]
    public async Task RollingFocusEditOutsideReplyWindowInvalidatesOldSummary()
    {
        var coach = Create();
        Start(coach);
        var line = Other(1, "已经删除的事实");
        var recent = Other(150, "上次发言");
        coach.Observe(Tail(line, recent));
        await coach.TickAsync(true, false);
        line.Src = "更正后的事实";
        coach.Observe(Tail(line, recent));
        Assert.Null(coach.View.Brief);
        await coach.TickAsync(true, false);
        Assert.Contains(line.Src, calls[1]);
        Assert.DoesNotContain("首日流失", calls[1]);
        Assert.DoesNotContain("已经删除的事实", calls[1]);
    }

    [Fact]
    public async Task RefreshNowBypassesAutoDelayWithoutForcingReplyAndOnlyPublishesAcceptedEvidence()
    {
        var coach = Create();
        var accepted = new List<(string Id, CoachBrief Brief)>();
        coach.BriefReady += (id, brief) => accepted.Add((id, brief));
        Start(coach);
        await coach.TickAsync(true, prioritizeReply: false);
        Assert.Empty(calls);
        coach.Observe(Tail(Other(1, "第一条")));
        await coach.TickAsync(true, prioritizeReply: false);
        Assert.Single(calls);
        Assert.DoesNotContain("立刻说出口", calls[0]);
        Assert.Equal("第一条", Assert.Single(accepted).Brief.Quote);
        await coach.TickAsync(true);
        Assert.Single(accepted);
        now += 2000;
        await coach.TickAsync(true);
        Assert.Equal(2, accepted.Count);
        Assert.Contains("立刻说出口", calls[1]);
        coach.Disable();
        Assert.All(accepted, entry => Assert.Equal("meeting", entry.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitFocusCanSummarizeLocalSpeechWithoutTurningOnSelfReplies(bool mic)
    {
        var coach = Create();
        Start(coach);
        var line = mic ? Other(1, "我打算周五交付设计稿。") : Mine(1, "我打算周五交付设计稿。");
        line.ViaMicrophone = mic;
        coach.Observe(Tail(line));
        now += 15000;
        await coach.TickAsync();
        await coach.TickAsync(true);
        Assert.Empty(calls);
        Assert.False(coach.View.CanAsk);
        await coach.TickAsync(true, prioritizeReply: false);
        var request = Assert.Single(calls);
        Assert.Contains("\"side\":\"me\"", request);
        Assert.DoesNotContain("不能选 me", request);
        Assert.Equal(CoachState.Ready, coach.View.State);
        Assert.Equal(line.Src, coach.View.Brief!.Quote);
        Assert.Empty(coach.View.Brief.Need);
        Assert.False(coach.View.Brief.Room);
        Assert.False(coach.View.CanAsk);
        await coach.TickAsync(true, prioritizeReply: false);
        now += 30000;
        await coach.TickAsync();
        await coach.TickAsync(true);
        Assert.Single(calls);
        coach.Observe(Tail(line, Mine(2, "我还会再说一句")));
        await coach.TickAsync();
        Assert.Single(calls);
        Assert.Equal(line.Src, coach.View.Brief!.Quote);
    }

    [Fact]
    public async Task FreshFinalSpeechSkipsManualDebounceButRapidRepeatDoesNot()
    {
        var coach = Create(_ => Task.FromResult(Answer(calls.Count)));
        Start(coach);
        var other = Other(1, "电脑播放");
        coach.Observe(Tail(other));
        now = 1600;
        await coach.TickAsync();
        Assert.Single(calls);
        await coach.TickAsync(true, prioritizeReply: false);
        Assert.Single(calls);
        coach.Observe(Tail(other, Mine(2, "我方刚说的新内容")));
        await coach.TickAsync(true, prioritizeReply: false);
        Assert.Equal(2, calls.Count);
        Assert.Equal("我方刚说的新内容", coach.View.Brief!.Quote);
        Assert.Empty(coach.View.Brief.Need);
        await coach.TickAsync(true, prioritizeReply: false);
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task RefreshDuringAnalysisCoalescesOnceAndNeverIncludesLaterUnrequestedMicSpeech()
    {
        var gate = new TaskCompletionSource<string>();
        var coach = Create(_ => calls.Count == 1 ? gate.Task : Task.FromResult(Answer(2)));
        Start(coach);
        var first = Other(1, "甲");
        var second = Mine(2, "乙");
        coach.Observe(Tail(first));
        now = 1600;
        var active = coach.TickAsync();
        await coach.TickAsync(true, prioritizeReply: false);
        coach.Observe(Tail(first, second));
        await coach.TickAsync(true, prioritizeReply: false);
        await coach.TickAsync(true, prioritizeReply: false);
        coach.Observe(Tail(first, second, Mine(3, "后续独有词")));
        Assert.Single(calls);
        gate.SetResult(Answer());
        await active;
        Assert.Equal(2, calls.Count);
        Assert.DoesNotContain("后续独有词", calls[1]);
        Assert.Contains("首日流失", calls[1]);
        Assert.DoesNotContain(first.Src, calls[1]);
        Assert.Equal("乙", coach.View.Brief!.Quote);
        now += 20000;
        await coach.TickAsync();
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task EmptyRefreshOffersGuidanceAndDoesNotRequestOrEnrollFutureSpeech()
    {
        var coach = Create();
        Assert.False(coach.View.CanRefresh);
        Start(coach);
        Assert.True(coach.View.CanRefresh);
        await coach.TickAsync(true, false);
        Assert.Equal(RefreshFeedback.NoSpeech, coach.View.Feedback);
        coach.Observe(CoachTranscript.Capture([Other(1, "续录前")], new HashSet<string> { "id-1" }));
        await coach.TickAsync(true, false);
        Assert.Equal(RefreshFeedback.NoSpeech, coach.View.Feedback);
        coach.Observe(Tail(Mine(2, "只有麦克风")));
        now = 32000;
        await coach.TickAsync();
        Assert.Empty(calls);
        Assert.Equal(RefreshFeedback.None, coach.View.Feedback);
        Assert.True(coach.View.CanRefresh && coach.View.LocalOnly && !coach.View.CanAsk);
        coach.Context("meeting", true, "approved", "service", false);
        Assert.False(coach.View.CanRefresh);
        await coach.TickAsync(true, false);
        Assert.Empty(calls);
        coach.Disable();
        Assert.False(coach.View.CanRefresh);
    }

    [Theory]
    [InlineData("end")]
    [InlineData("pause")]
    [InlineData("disable")]
    [InlineData("switch meeting")]
    [InlineData("switch model")]
    [InlineData("invalid key")]
    [InlineData("edit")]
    [InlineData("remove")]
    [InlineData("reassign")]
    public async Task QueuedUpdatesCannotEscapeConsentOrUseChangedEvidence(string action)
    {
        var gate = new TaskCompletionSource<string>();
        var coach = Create(ct => gate.Task);
        Start(coach);
        var first = Mine(1, "第一句");
        var second = Mine(2, "第二句");
        coach.Observe(Tail(first));
        var running = coach.TickAsync(true, false);
        await coach.TickAsync(true, false);
        Assert.Equal(RefreshFeedback.InProgress, coach.View.Feedback);
        coach.Observe(Tail(first, second));
        await coach.TickAsync(true, false);
        Assert.Equal(RefreshFeedback.Queued, coach.View.Feedback);
        switch (action)
        {
            case "end": coach.Context(null, false, null, "", false); break;
            case "pause": coach.Context("meeting", true, "approved", "service", false); break;
            case "disable": coach.Disable(); break;
            case "switch meeting": coach.Context("another", false, "approved", "service", false); break;
            case "switch model": coach.Context("meeting", false, "other", "service", false); break;
            case "invalid key": coach.Context("meeting", false, "approved", "service", true); break;
            case "edit": coach.Observe(Tail(first, Mine(2, "修改"))); break;
            case "remove": coach.Observe(Tail(first)); break;
            case "reassign": second.Speaker = "them"; coach.Observe(Tail(first, second)); break;
        }
        gate.SetResult(Answer());
        await running;
        Assert.Equal(RefreshFeedback.None, coach.View.Feedback);
        Assert.Null(coach.View.Brief);
        Assert.Single(calls);
    }

    [Theory]
    [InlineData(AiFailure.InvalidKey)]
    [InlineData(AiFailure.RateLimited)]
    public async Task RejectedRequestDoesNotStartQueuedUpdateAndRetryShowsRemainingTime(AiFailure failure)
    {
        var gate = new TaskCompletionSource<string>();
        var coach = Create(ct => calls.Count == 1 ? gate.Task : Task.FromResult(Answer(2)));
        Start(coach);
        var line = Mine(1, "本地");
        coach.Observe(Tail(line));
        var running = coach.TickAsync(true, false);
        coach.Observe(Tail(line, Mine(2, "补充")));
        await coach.TickAsync(true, false);
        gate.SetException(new AiException(failure));
        await running;
        Assert.False(coach.View.CanRefresh);
        Assert.Single(calls);
        Assert.Equal(RefreshFeedback.None, coach.View.Feedback);
        if (failure == AiFailure.InvalidKey)
        {
            Assert.Equal(CoachState.InvalidKey, coach.View.State);
            Assert.False(coach.View.Enabled);
            return;
        }
        Assert.Equal(30, coach.View.RetrySeconds);
        coach.Observe(Tail(line, Mine(2, "补充"), Mine(3, "第三句")));
        now = 29999;
        await coach.TickAsync(true, false);
        Assert.Equal(1, coach.View.RetrySeconds);
        Assert.Single(calls);
        now++;
        await coach.TickAsync();
        Assert.True(coach.View.CanRefresh);
        Assert.Single(calls);
        await coach.TickAsync(true, false);
        Assert.Equal(2, calls.Count);
        Assert.True(coach.View.Brief?.FromMe);
    }

    [Fact]
    public async Task MoreRecentClickReplacesQueuedBatchAndLaterRemoteStillTriggersAutomaticUpdate()
    {
        var gate = new TaskCompletionSource<string>();
        var coach = Create(ct => calls.Count == 1 ? gate.Task : Task.FromResult(Answer(calls.Count == 2 ? 3 : 4)));
        Start(coach);
        var lines = new List<TranscriptLine> { Other(1, "问题") };
        coach.Observe(Tail([.. lines]));
        var running = coach.TickAsync(true, false);
        for (int i = 2; i <= 3; i++)
        {
            lines.Add(Mine(i, $"补充{i}"));
            coach.Observe(Tail([.. lines]));
            await coach.TickAsync(true, false);
        }
        lines.Add(Other(4, "下个话题"));
        coach.Observe(Tail([.. lines]));
        gate.SetResult(Answer());
        await running;
        Assert.Equal(2, calls.Count);
        Assert.Contains("补充3", calls[1]);
        Assert.DoesNotContain("下个话题", calls[1]);
        Assert.Equal(CoachState.Pending, coach.View.State);
        now = 12000;
        await coach.TickAsync();
        Assert.Equal(3, calls.Count);
        Assert.Equal("下个话题", coach.View.Brief!.Quote);
        Assert.False(coach.View.Brief.FromMe);
        Assert.Contains("不能选 me", calls[2]);
    }

    [Fact]
    public async Task FailedManualRefreshLeavesPreviousFocusAndCanRetry()
    {
        var coach = Create(_ => Task.FromResult(calls.Count == 2 ? "not JSON" : Answer(calls.Count == 1 ? 1 : 2)));
        Start(coach);
        var line = Mine(1, "初稿");
        coach.Observe(Tail(line));
        await coach.TickAsync(true, false);
        coach.Observe(Tail(line, Mine(2, "改稿")));
        await coach.TickAsync(true, false);
        Assert.Equal(CoachState.Failed, coach.View.State);
        Assert.Equal("初稿", coach.View.Brief!.Quote);
        await coach.TickAsync(true, false);
        Assert.Equal(RefreshFeedback.Recent, coach.View.Feedback);
        Assert.Equal(2, calls.Count);
        now += 1800;
        await coach.TickAsync(true, false);
        Assert.Equal("改稿", coach.View.Brief!.Quote);
    }

    [Fact]
    public void LocalSummaryStillRejectsOldOrFabricatedSources()
    {
        var recent = Tail(Mine(1, "旧话题"), Mine(2, "后续"), Other(3, "提问"), Mine(4, "回答"));
        Assert.Throws<JsonException>(() => recent.Parse(Answer(1), summarizeLocal: true));
        Assert.Throws<JsonException>(() => recent.Parse(Answer(5), summarizeLocal: true));
        Assert.Throws<JsonException>(() => recent.Parse(Answer(4)));
        var local = recent.Parse(Answer(4), summarizeLocal: true)!;
        Assert.True(local.FromMe);
        Assert.Equal("回答", local.Quote);
        Assert.Equal("me-4", CoachEntry.From(local).LineId);
        Assert.True(CoachEntry.From(local).FromMe);
        Assert.False(recent.Parse(Answer(3), summarizeLocal: true)!.FromMe);
    }

    [Fact]
    public async Task EndedOrSwitchedSessionNeverArchivesLateResponse()
    {
        var done = new TaskCompletionSource<string>();
        var coach = Create(_ => done.Task);
        int published = 0;
        coach.BriefReady += (_, _) => published++;
        Start(coach);
        coach.Observe(Tail(Other(1, "不会存入下一场")));
        var pending = coach.TickAsync(true);
        coach.Context("another", false, "approved", "provider", false);
        done.SetResult(Answer());
        await pending;
        Assert.Equal(0, published);
    }

    [Fact]
    public async Task NoRequestBeforeOptInOrForSelfSpeechOrRepeatedTicks()
    {
        var c = Create();
        c.Enable();
        Assert.False(c.View.Enabled);
        c.Context("id", false, null, "", false);
        c.Enable();
        Assert.Equal(CoachState.NoService, c.View.State);
        c.Context("id", false, "target", "provider", false);
        c.Observe(Tail(Other(2, "not enabled")));
        await c.TickAsync(true);
        Assert.Equal(CoachState.Off, c.View.State);
        c.Enable();
        c.Observe(Tail(Mine(3, "只听到我")));
        now = 9000;
        await c.TickAsync();
        await c.TickAsync(true);
        Assert.Empty(calls);
        Assert.False(c.View.CanAsk);
        var line = Other(4, "用户第一天就走了");
        c.Observe(Tail(line));
        now += 1499;
        await c.TickAsync();
        Assert.Empty(calls);
        now++;
        await c.TickAsync();
        Assert.Single(calls);
        Assert.Equal(CoachState.Ready, c.View.State);
        Assert.Equal(4, c.View.Brief!.At);
        Assert.Equal(line.Src, c.View.Brief.Quote);
        line.Dst = "translated";
        c.Observe(Tail(line, Mine(5, "确认")));
        now += 60000;
        await c.TickAsync();
        Assert.Single(calls);
        await c.TickAsync(true);
        Assert.Equal(2, calls.Count);
        Assert.Contains("立刻说出口", calls[^1]);
        await c.TickAsync(true);
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task ContinuousSpeechCannotStarveAndFinalizedTurnsCoalesce()
    {
        var c = Create();
        Start(c);
        var lines = new List<TranscriptLine>();
        for (int i = 0; i <= 12; i++)
        {
            now = i * 1000;
            lines.Add(Other(i, "话题" + i));
            c.Observe(CoachTranscript.Capture(lines));
            await c.TickAsync();
        }
        Assert.Single(calls);
        Assert.Contains("话题12", calls[0]);
        lines.Add(Other(13, "改为新手奖励"));
        c.Observe(CoachTranscript.Capture(lines));
        now = 21999;
        await c.TickAsync();
        Assert.Single(calls);
        now++;
        await c.TickAsync();
        Assert.Equal(2, calls.Count);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("end")]
    [InlineData("switch meeting")]
    [InlineData("switch provider")]
    [InlineData("disable")]
    [InlineData("invalid")]
    [InlineData("correction")]
    [InlineData("delete")]
    [InlineData("reassign")]
    public async Task LateResponsesCannotCrossBoundaries(string operation)
    {
        var delayed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        var c = Create(ct => { token = ct; return delayed.Task; });
        Start(c);
        c.Observe(Tail(Other(1, "旧话题")));
        var first = c.TickAsync(true);
        Assert.Equal(CoachState.Thinking, c.View.State);
        await c.TickAsync(true);
        Assert.Single(calls);
        switch (operation)
        {
            case "pause": c.Context("meeting", true, "approved", "provider", false); break;
            case "end": c.Context(null, false, null, "", false); break;
            case "switch meeting": c.Context("other", false, "approved", "provider", false); break;
            case "switch provider": c.Context("meeting", false, "changed", "provider", false); break;
            case "disable": c.Disable(); break;
            case "invalid": c.Context("meeting", false, "approved", "provider", true); break;
            case "correction": c.Observe(Tail(Other(1, "已改口"))); break;
            case "delete": c.Observe(Tail()); break;
            case "reassign": c.Observe(Tail(Mine(1, "旧话题"))); break;
        }
        Assert.True(token.IsCancellationRequested);
        delayed.SetResult(Answer());
        await first;
        Assert.Null(c.View.Brief);
        if (operation == "pause")
        {
            Assert.Equal(CoachState.Paused, c.View.State);
            c.Context("meeting", false, "approved", "provider", false);
            Assert.True(c.View.Enabled);
            Assert.Equal(CoachState.Listening, c.View.State);
        }
        else if (operation is not ("correction" or "delete" or "reassign"))
            Assert.False(c.View.Enabled);
    }

    [Fact]
    public async Task WhileBusyMoreSpeechYieldsPreviousLabelAndOneFreshUpdate()
    {
        // The gate controls reply order. A busy runner can resume the continuation after the
        // mock's five-second deadline. Bound the test wait separately from the coach clock.
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var c = Create(_ => calls.Count == 1 ? gate.Task : Task.FromResult(Answer(3)), timeoutMs: Timeout.Infinite);
        Start(c);
        var first = Other(1, "第一点");
        c.Observe(Tail(first));
        var request = c.TickAsync(true);
        c.Observe(Tail(first, Mine(2, "明白了"), Other(3, "更新目标")));
        var duplicate = c.TickAsync(true);
        Assert.True(duplicate.IsCompletedSuccessfully);
        Assert.Single(calls);
        Assert.False(request.IsCompleted);
        gate.SetResult(Answer());
        await request.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(CoachState.Pending, c.View.State);
        Assert.Equal("第一点", c.View.Brief?.Quote);
        now = 10500;
        await c.TickAsync();
        Assert.Equal("更新目标", c.View.Brief?.Quote);
        Assert.Equal(CoachState.Ready, c.View.State);
        Assert.Equal(2, calls.Count);
    }

    [Theory]
    [InlineData(0, CoachState.NoEvidence)]
    [InlineData(1, CoachState.Failed)]
    [InlineData(2, CoachState.Failed)]
    [InlineData(3, CoachState.Ready)]
    [InlineData(6, CoachState.Failed)]
    public async Task OnlyRecentOtherSideCanBeEvidence(int n, CoachState expected)
    {
        var c = Create(_ => Task.FromResult(Answer(n)));
        Start(c);
        c.Observe(Tail(Other(1, "旧"), Mine(2, "我"), Other(3, "甲"), Other(4, "乙"), Other(5, "丙")));
        await c.TickAsync(true);
        Assert.Equal(expected, c.View.State);
        if (n == 3) Assert.Equal("甲", c.View.Brief!.Quote);
        else Assert.Null(c.View.Brief);
    }

    [Fact]
    public async Task BadJsonAndTimeoutDoNotPersistOrRetryWithoutNewSpeech()
    {
        var gate = new TaskCompletionSource<string>();
        var c = Create(_ => calls.Count == 1 ? gate.Task : Task.FromResult("not JSON"), timeoutMs: 80);
        Start(c);
        c.Observe(Tail(Other(2, "客户提出首日问题")));
        await c.TickAsync(true);
        Assert.Equal(CoachState.Timeout, c.View.State);
        now = 20000;
        await c.TickAsync();
        Assert.Single(calls);
        await c.TickAsync(true);
        Assert.Equal(CoachState.Failed, c.View.State);
        Assert.Null(c.View.Brief);
        gate.SetResult(Answer());
    }

    [Fact]
    public async Task RateLimitBlocksManualAndAutomaticRetry()
    {
        var c = Create(_ => Task.FromException<string>(new AiException(AiFailure.RateLimited)));
        Start(c);
        c.Observe(Tail(Other(1, "a")));
        await c.TickAsync(true);
        Assert.Equal(CoachState.RateLimited, c.View.State);
        c.Observe(Tail(Other(1, "a"), Other(2, "b")));
        now = 29999;
        await c.TickAsync(true);
        await c.TickAsync();
        Assert.Single(calls);
        now++;
        await c.TickAsync();
        Assert.Equal(2, calls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JoinedSegmentsDoNotCancelWorkOrResendSelfSpeech(bool mine)
    {
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        var c = Create(ct => { token = ct; return gate.Task; });
        Start(c);
        var first = Other(1, "先看首日留存。");
        var second = mine ? Mine(2, "我们先看…") : Other(2, "我们先看…");
        second.End = 3;
        c.Observe(Tail(first, second));
        var task = c.TickAsync(true);
        second.Src = HeardText.Join(second.Src, "第一个关卡。", true);
        second.End = 5;
        c.Observe(Tail(first, second));
        Assert.False(token.IsCancellationRequested);
        gate.SetResult(Answer());
        await task;
        Assert.NotNull(c.View.Brief);
        Assert.Equal(mine ? CoachState.Ready : CoachState.Pending, c.View.State);
        now += 15000;
        await c.TickAsync();
        Assert.Equal(mine ? 1 : 2, calls.Count);
        second.Src += "这是手动修改。";
        c.Observe(Tail(first, second));
        Assert.Null(c.View.Brief);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletedFirstTurnCannotReturnInCurrentOrLateReply(bool ready)
    {
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var c = Create(_ => gate.Task);
        Start(c);
        var second = Other(5, "保留这一段");
        c.Observe(Tail(Other(1, "删除这一段"), second));
        var request = c.TickAsync(true);
        if (ready)
        {
            gate.SetResult(Answer());
            await request;
            Assert.NotNull(c.View.Brief);
        }
        c.Observe(Tail(second));
        gate.TrySetResult(Answer());
        await request;
        Assert.Null(c.View.Brief);
        Assert.Equal(CoachState.Pending, c.View.State);
        now = 10001;
        await c.TickAsync();
        Assert.Equal(second.Src, c.View.Brief!.Quote);
        Assert.DoesNotContain("删除这一段", calls[^1]);
    }

    [Fact]
    public async Task PhonePrimaryMicrophoneIsRoomSpeechWithoutAttribution()
    {
        var coach = Create();
        Start(coach);
        var primary = Other(1, "先讨论报价");
        var phone = CoachTranscript.Capture([primary], roomOnly: true);
        coach.Observe(phone);
        now = 2000;
        await coach.TickAsync();
        Assert.Contains("\"side\":\"room\"", Assert.Single(calls));
        Assert.True(coach.View.Brief!.Room);
        Assert.False(Tail(primary).Parse(Answer())!.Room);
    }

    [Fact]
    public async Task MicIsContextOnlineAndUnattributedInRoomOnly()
    {
        var mic = new TranscriptLine { Id = "mic", Speaker = "them", Src = "现场原话", ViaMicrophone = true };
        var c = Create();
        Start(c);
        c.Observe(Tail(mic));
        await c.TickAsync(true);
        Assert.Empty(calls);
        var remote = Tail(mic, Other(2, "对方"));
        Assert.Throws<JsonException>(() => remote.Parse(Answer(1)));
        Assert.False(remote.Parse(Answer(2))!.Room);
        c.Observe(CoachTranscript.Capture([mic], room: true));
        await c.TickAsync(true);
        Assert.Contains("\"side\":\"room\"", Assert.Single(calls));
        Assert.True(c.View.Brief!.Room);
        Assert.DoesNotContain("viaMicrophone", JsonSerializer.Serialize(mic, Json.Options));
    }

    [Fact]
    public void PromptContainsOnlyBoundedCurrentSourceAndNoPriorMeeting()
    {
        var row = Other(11, "本次问题");
        row.Dst = "禁止发送译文";
        var tail = CoachTranscript.Capture([Other(1, "上次会议"), Mine(10, "自己"), row], new HashSet<string> { "id-1" });
        var prompt = tail.Prompt("Japanese", false);
        Assert.DoesNotContain("上次会议", prompt);
        Assert.DoesNotContain("禁止发送译文", prompt);
        Assert.Contains("本次问题", prompt);
        Assert.Contains("Japanese", prompt);
        Assert.Contains("\"side\":\"me\"", prompt);
        Assert.Contains("\"side\":\"other\"", prompt);
        Assert.Single(Tail(Other(1, "太早"), Other(105, "最新")).Lines);
        var longText = Tail(Enumerable.Range(1, 30).Select(i => Other(i, new string('字', 910))).ToArray());
        Assert.InRange(longText.Lines.Sum(x => x.Text.Length), 1, 3200);
        Assert.Equal(16, Tail(Enumerable.Range(1, 30).Select(i => Other(i, "内容")).ToArray()).Lines.Length);
    }

    [Fact]
    public void PromptPrioritizesFocusSpokenReplyAndProactiveQuestion()
    {
        var tail = Tail(Other(1, "这个需求能不能这周五上线？"));
        var rolling = tail.Prompt("Simplified Chinese", manual: false, delta: tail.All, previousFocus: "先前讨论过核心功能");
        Assert.Contains("提炼本场实时重点（focus）", rolling);
        Assert.Contains("回答/发言话术（reply）", rolling);
        Assert.Contains("高价值提问（question）", rolling);
        Assert.Contains("question 非常重要", rolling);
        Assert.Contains("可直接开口说的建议回答/话术", rolling);
        Assert.Contains("可直接开口问的关键提问", rolling);
        Assert.DoesNotContain("need、risk、question 可用空字符串", rolling);

        var local = tail.Prompt("Simplified Chinese", manual: false, summarizeLocal: true, delta: tail.All);
        Assert.Contains("下一步接话/收口话术", local);
        Assert.DoesNotContain("不能选 me", local);
    }
}
