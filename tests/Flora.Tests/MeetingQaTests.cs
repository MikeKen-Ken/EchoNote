using Xunit;

namespace Flora.Tests;

public sealed class MeetingQaTests
{
    [Fact]
    public void BuildSingleContext_RespectsAnonymousModeAndIncludesStarredAndUserNotes()
    {
        var s = new Session
        {
            Id = "qa1",
            Title = "Q4 评审",
            StartedAt = new DateTime(2026, 12, 1, 2, 0, 0, DateTimeKind.Utc),
            SpeakerDisplay = SpeakerDisplayMode.NumberOnly,
            VoiceNames = new() { ["1"] = "张三" },
            UserNotes = "确认支付网关超时阈值",
            Lines =
            [
                new TranscriptLine { Id = "1", T = 10, Voice = 1, Src = "支付网关超时改为 3000ms。", Starred = true },
                new TranscriptLine { Id = "2", T = 25, Voice = 1, Src = "周五前完成压测。" },
            ],
        };

        var ctx = MeetingQa.BuildSingleContext(s, "超时定成多少？", null, SpeakerDisplayMode.Name);

        Assert.Contains("★ [", ctx);
        Assert.Contains("确认支付网关超时阈值", ctx);
        Assert.Contains("3000ms", ctx);
        // Anonymous mode must not leak real speaker name into AI context.
        Assert.DoesNotContain("张三", ctx);
    }

    [Fact]
    public void BuildGroupContext_RanksRelevantMeetingAndIncludesBracketCitation()
    {
        var s1 = new Session
        {
            Id = "g1",
            Title = "设计评审",
            StartedAt = new DateTime(2026, 11, 20, 2, 0, 0, DateTimeKind.Utc),
            Lines = [new TranscriptLine { Id = "1", T = 5, Src = "配色使用靛蓝。" }],
        };
        var s2 = new Session
        {
            Id = "g2",
            Title = "支付模块周会",
            StartedAt = new DateTime(2026, 11, 28, 2, 0, 0, DateTimeKind.Utc),
            Notes = new MeetingNotes { Summary = "支付回调重试策略已定为指数退避。" },
            Lines = [new TranscriptLine { Id = "1", T = 5, Src = "支付回调最多重试 5 次。" }],
        };

        var ctx = MeetingQa.BuildGroupContext([s1, s2], "核心项目", "支付回调重试几次？", null, SpeakerDisplayMode.Name);

        Assert.Contains("支付模块周会", ctx);
        Assert.Contains("指数退避", ctx);
        Assert.Contains("最多重试 5 次", ctx);
    }
}
