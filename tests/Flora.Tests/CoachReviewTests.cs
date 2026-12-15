using System.Text.Json;

namespace Flora.Tests;

public sealed class CoachReviewTests
{
    private static ProjectNote Prior => new("hidden-id", "hidden-project", MemoryKind.Decision,
        "do it next month", "hidden-source", DateTime.UtcNow) { Customer = "hidden-customer" };
    private static readonly TranscriptLine Other = new() { T = 1, Id = "a", Speaker = "them", Src = "本周就上线。" };
    private static TranscriptLine Mic(string text) => new() { T = 2, Id = "b", Speaker = "them", ViaMicrophone = true, Src = text };
    private static string Answer(int index = 1) => JsonSerializer.Serialize(new
    {
        evidence = 1, focus = "上线", need = "", risk = "", reply = "请确认范围", question = "",
        scope = "本周上线", acceptance = "本周", missing = "具体范围", history = index, difference = "可能提前",
        quote = "forged", prior = "forged"
    });

    [Theory]
    [InlineData("我保证周五交付", true)]
    [InlineData("我们会修复这个问题", true)]
    [InlineData("I will fix this", true)]
    [InlineData("我不保证周五交付", false)]
    [InlineData("我可以周五交付吗", false)]
    [InlineData("我会尽量周五交付", false)]
    [InlineData("如果可以我们会周一交付", false)]
    [InlineData("I will not fix this", false)]
    [InlineData("我们会再看看", false)]
    [InlineData("我今天吃了饭", false)]
    public async Task LocalCueIsAttributedAndNeverTriggersARequest(string phrase, bool match)
    {
        int calls = 0;
        var coach = new LiveCoach((_, _, _) => { calls++; return Task.FromResult(Answer()); },
            () => "Chinese", () => 0, TimeSpan.FromSeconds(5));
        coach.Context("id", false, "approved", "service", false);
        coach.Enable();
        coach.Observe(CoachTranscript.Capture([Mic(phrase)]));
        await coach.TickAsync(true);
        Assert.Equal(0, calls);
        Assert.Equal(match ? new CommitmentCue(phrase, 2) : null, coach.View.Commitment);
        coach.Observe(CoachTranscript.Capture([Mic(phrase)], room: true));
        Assert.Null(coach.View.Commitment);
        coach.Observe(CoachTranscript.Capture([Mic("我保证周五交付"), new TranscriptLine { T = 3, Id = "c", Speaker = "me", Src = "我收回" }]));
        Assert.Null(coach.View.Commitment);
    }

    [Fact]
    public void OptionalDetailsAreBoundToTheLocalOriginals()
    {
        var transcript = CoachTranscript.Capture([Other]);
        var prior = Prior;
        var answer = transcript.Parse(Answer(), [prior])!;
        Assert.Equal(Other.Src, answer.Quote);
        Assert.Equal(new RequirementReview("本周上线", "本周", "具体范围", new(prior, "可能提前")), answer.Review);
        Assert.Null(transcript.Parse(Answer())!.Review!.Comparison);
        foreach (int index in new[] { -1, 0, 2 })
            Assert.Null(transcript.Parse(Answer(index), [prior])!.Review!.Comparison);
        Assert.Null(transcript.Parse(JsonSerializer.Serialize(new { evidence = 1, focus = "valid", reply = "valid", need = "", risk = "", question = "",
            acceptance = 9, scope = new string('x', 241), missing = "bad\nfield", history = "1", difference = "forged" }), [prior])!.Review);
    }

    [Fact]
    public async Task ConsentIsBoundToSelectedTextAndService()
    {
        var prior = Prior;
        var prompts = new List<string>();
        var coach = new LiveCoach((p, _, _) => { prompts.Add(p); return Task.FromResult(Answer()); },
            () => "Chinese", () => 0, TimeSpan.FromSeconds(5));
        coach.Context("id", false, "approved", "service", false);
        coach.Enable([prior, prior]);
        coach.Enable([prior, prior with { Id = "other", GroupId = "another" }]);
        coach.Enable(Enumerable.Range(1, 7).Select(i => prior with { Id = i.ToString() }).ToArray());
        Assert.False(coach.View.Enabled);
        coach.Enable([prior]);
        coach.Observe(CoachTranscript.Capture([Other]));
        await coach.TickAsync(true);
        Assert.Contains(prior.Text, Assert.Single(prompts));
        Assert.DoesNotContain("hidden-", prompts[0]);
        Assert.Equal(1, coach.View.ContextCount);
        Assert.Equal(prior, coach.View.Brief!.Review!.Comparison!.Prior);
        coach.Context("id", false, "different", "provider", false);
        Assert.False(coach.View.Enabled);
        Assert.Equal(0, coach.View.ContextCount);
        Assert.Null(coach.View.Brief);
        coach.Enable();
        coach.Observe(CoachTranscript.Capture([Other]));
        await coach.TickAsync(true);
        Assert.DoesNotContain(prior.Text, prompts[1]);
        Assert.Null(coach.View.Brief!.Review!.Comparison);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevocationBlocksSendOrLateResult(bool beforeRequest)
    {
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool allowed = true;
        int calls = 0;
        var coach = new LiveCoach((_, _, _) => { calls++; return reply.Task; }, () => "Chinese", () => 0,
            TimeSpan.FromSeconds(5)) { CheckContext = _ => allowed };
        coach.Context("id", false, "approved", "service", false);
        coach.Enable([Prior]);
        coach.Observe(CoachTranscript.Capture([Other]));
        allowed = !beforeRequest;
        var pending = coach.TickAsync(true);
        allowed = false;
        reply.SetResult(Answer());
        await pending;
        Assert.Equal(beforeRequest ? 0 : 1, calls);
        Assert.False(coach.View.Enabled);
        Assert.Null(coach.View.Brief);
        Assert.Equal(0, coach.View.ContextCount);
    }
}
