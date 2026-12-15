using System.Text.Json;

namespace Flora.Tests;

public sealed class SpeakerFollowupTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("voice-review-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    private static Session Seed(SessionStore store)
    {
        var session = store.Begin();
        store.Mutate(session.Id, s =>
        {
            s.Lines.Add(new() { Id = "a", T = 2, End = 5, Src = "第一份报告", Voice = 7 });
            s.Lines.Add(new() { Id = "b", T = 4, End = 7, Src = "第二份报告", Voice = 7 });
        });
        return session;
    }

    [Fact]
    public void RejectingARecognitionSurvivesLateRepliesAndMergeWithSameVoiceprint()
    {
        var store = new SessionStore(root);
        var a = Seed(store);
        store.SetVoiceVector(a.Id, 7, [1, 0]);
        store.SetVoiceGuess(a.Id, 7, new("Alice", "声纹库自动识别"));
        SpeakerNameGuess.Put(a, 7, new("Bob", "AI"));
        Assert.Equal("Alice", SpeakerLabels.NameOf(a, 7));
        Assert.False(store.TryReviewVoice(a.Id, 7, "Bob", accept: false));
        Assert.True(store.TryReviewVoice(a.Id, 7, "Alice", accept: false));
        store.SetVoiceGuess(a.Id, 7, new("Bob", "声纹库自动识别"));
        SpeakerNameGuess.Put(a, 7, new("Bob", "AI"));
        Assert.Null(SpeakerLabels.NameOf(a, 7));
        store.End();
        var b = Seed(store);
        store.SetVoiceVector(b.Id, 7, [1, 0]);
        store.SetVoiceName(b.Id, 7, "Alice");
        store.End();
        var merged = store.MergeSessions([a.Id, b.Id]);
        Assert.Equal(2, SpeakerLabels.VoiceNumbers(merged).Count);
        Assert.Contains("", merged.VoiceNames!.Values);
        Assert.Empty(merged.VoiceGuesses ?? []);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MergingDoesNotPromoteAConflictingGuessToAConfirmedIdentity(bool guessFirst)
    {
        var store = new SessionStore(root);
        var a = Seed(store);
        a.StartedAt = DateTime.UtcNow.AddHours(-2);
        store.End();
        var b = Seed(store);
        b.StartedAt = DateTime.UtcNow.AddHours(-1);
        store.End();
        var guessed = guessFirst ? a : b;
        var named = guessFirst ? b : a;
        store.SetVoiceGuess(guessed.Id, 7, new("Alice", "声纹库自动识别"));
        store.SetVoiceName(named.Id, 7, "Alice");
        store.SetVoiceVector(guessed.Id, 7, [1, 0]);
        store.SetVoiceVector(named.Id, 7, [0, 1]);
        Assert.Equal(0, store.ComputeMergePreview([a.Id, b.Id]).MatchedSpeakerCount);
        var merged = store.MergeSessions([a.Id, b.Id]);
        Assert.NotEqual(merged.Lines[0].Voice, merged.Lines[2].Voice);
        var namedKey = merged.Lines[guessFirst ? 2 : 0].Voice!.Value.ToString();
        Assert.Equal("Alice", merged.VoiceNames![namedKey]);
        Assert.Single(merged.VoiceNames.Where(pair => pair.Value == "Alice"));
    }

    [Fact]
    public void AiReplyUsesTheNumbersSentEvenWhenAUserNamedASingleLine()
    {
        var s = new Session { VoiceNames = new() { ["7"] = "甲" }, Lines = [
            new() { Id = "1", Voice = 7, Src = "欢迎大家" },
            new() { Id = "2", Voice = 8, Src = "大家好呀" },
            new() { Id = "3", Voice = 8, Src = "我是小乙" },
            new() { Id = "4", Voice = 9, Src = "你准备好了么" },
            new() { Id = "5", Voice = 9, Src = "现在开始吧" }
        ]};
        Assert.Contains("发言人2] 我是小乙", SpeakerNameGuess.Content(s));
        var reply = """{"speakers":[{"speaker":2,"name":"小乙","evidence":"L3"}]}""";
        var guess = Assert.Single(SpeakerNameGuess.Read(reply, s).Found);
        Assert.Equal(8, guess.Key);
        var request = new Session { Lines = s.Lines.Select(l => l.ForNotes()).ToList() };
        s.Lines.Add(new() { Id = "6", Voice = 8, Src = "正在录入" });
        Assert.True(SpeakerNameGuess.EvidenceCurrent(request, s));
        s.Lines[2].Voice = 9;
        Assert.False(SpeakerNameGuess.EvidenceCurrent(request, s));
    }

    [Fact]
    public void ManualApprovalValidatedAtWriteAndUniqueEnrollmentDoesNotTrainTwice()
    {
        var store = new SessionStore(root);
        var session = Seed(store);
        store.SetVoiceGuess(session.Id, 7, new("Alice", "声纹库自动识别"));
        Assert.True(store.TryReviewVoice(session.Id, 7, "Alice", true));
        Assert.False(store.TryReviewVoice(session.Id, 7, "Alice", true));
        SpeakerNameGuess.Put(session, 7, new("Bob", "AI"));
        store.End();
        Assert.Equal("Alice", new SessionStore(root).Get(session.Id)!.VoiceNames!["7"]);
        var library = new VoiceLibrary(Path.Combine(root, "library.json"));
        Assert.NotNull(library.Enroll("Alice", [1, 0], updateExisting: false));
        Assert.Null(library.Enroll("ALICE", [0, 1], updateExisting: false));
        Assert.Equal(1, library.Profiles.Single().Samples);
        Assert.Equal("Alice", library.Match([1, 0])!.Name);
        Assert.Null(library.Match([0, 1]));
    }

    [Fact]
    public void RedoRejectsStaleTextAndUserReassignmentBeforeOrDuringWork()
    {
        var store = new SessionStore(root);
        var s = Seed(store);
        var original = store.Snapshot(s.Id, true)!.Lines[0];
        Assert.True(MeetingController.CanApplyRedo(s, s.Lines[0], original));
        store.UpdateLineText(s.Id, "a", "更正后");
        Assert.False(MeetingController.CanApplyRedo(s, s.Lines[0], original));
        s.Lines.Add(new() { Id = "other", Voice = 8, Src = "另一位" });
        var beforeTranslation = s.Lines[1].ForNotes();
        var revised = beforeTranslation.ForNotes();
        revised.Dst = "manual";
        Assert.False(MeetingController.CanApplyRedo(s, revised, beforeTranslation));
        Assert.False(MeetingController.CanApplyRedo(s, s.Lines[0], s.Lines[0]));
        Assert.True(store.ReassignLineSpeaker(s.Id, "b", "them", 8));
        Assert.False(MeetingController.CanApplyRedo(s, s.Lines[1], s.Lines[1]));
        Assert.Contains(8, SpeakerLabels.ProtectedVoices(s));
        Assert.True(store.ReassignLineSpeaker(s.Id, "b", "me", null));
        Assert.False(MeetingController.CanApplyRedo(s, s.Lines[1], s.Lines[1]));
        Assert.DoesNotContain("manualSpeaker", JsonSerializer.Serialize(s, Json.Options));
    }

    [Fact]
    public void MachineAndUserNeverClaimTheSameNewVoiceOrFoldProtectedIdentities()
    {
        var store = new SessionStore(root);
        var s = store.Begin();
        var c = new VoiceClusterer(mergeAt: 0.4f);
        var first = c.Label([1, 0], 3, s);
        Assert.Equal(0, first);
        s.Lines.Add(new() { Id = "a", Voice = first, Src = "主讲" });
        s.Lines.Add(new() { Id = "b", Voice = first, Src = "来宾" });
        Assert.True(store.ReassignLineSpeaker(s.Id, "b", "them", null, "Alice"));
        Assert.Equal(1, s.Lines[1].Voice);
        Assert.Equal(2, c.Label([0.45f, 0.893f], 3, s));
        Assert.Equal(2, c.Label([0.45f, 0.893f], 3, s));
        for (int i = 0; i < 10; i++) c.Label([1, 0], 3, s);
        Assert.Empty(c.FoldStrays(new HashSet<int> { 0 }));
        store.SetVoiceName(s.Id, 2, "");
        Assert.Empty(c.FoldStrays(SpeakerLabels.ProtectedVoices(s)));
        Assert.Equal([(2, 0)], c.FoldStrays());
        // The recognizer already claimed a slot, but hasn't appended the next line yet.
        Assert.True(store.ReassignLineSpeaker(s.Id, "a", "them", null, "Bob"));
        Assert.Equal(3, s.Lines[0].Voice);
    }

    [Fact]
    public void ExplicitNameDoesNotMergeWithAGuess()
    {
        var store = new SessionStore(root);
        var s = Seed(store);
        store.SetVoiceGuess(s.Id, 7, new("Alice", "声纹库自动识别"));
        Assert.Null(SpeakerLabels.ConfirmedTwin(s, -1, "Alice"));
        Assert.True(store.ReassignLineSpeaker(s.Id, "b", "them", null, "Alice"));
        Assert.Equal(8, s.Lines[1].Voice);
        Assert.Equal(7, s.Lines[0].Voice);
        Assert.Null(SpeakerLabels.NameOf(s, 7));
        Assert.Equal(8, SpeakerLabels.ConfirmedTwin(s, 7, " ALICE "));
        store.SetVoiceGuess(s.Id, 7, new("Alice", "声纹库自动识别"));
        Assert.Null(SpeakerLabels.NameOf(s, 7));
    }

    [Fact]
    public void PostMeetingCorrectionReservesFreshIdsAcrossChannelsAndReportsOnlyAppliedChanges()
    {
        var s = new Session { Lines = [ new() { Id = "pc", Voice = 0 }, new() { Id = "mic", Voice = 1, ViaMicrophone = true } ],
            VoiceNames = new() { ["1"] = "Alice" } };
        var pc = s.Lines.Take(1).ToDictionary(l => l.Id, l => l.ForNotes());
        var plan = new MeetingRedo.Plan(new() { ["pc"] = [new(0, 2, "内容", "zh", 1)] }, 1, 0);
        Assert.Equal((1, 0), MeetingController.ApplyRedo(s, pc, plan, _ => "zh", []));
        Assert.Equal(2, s.Lines[0].Voice);
        Assert.Equal((0, 0), MeetingController.ApplyRedo(s, pc, plan, _ => "zh", []));
        Assert.Equal(1, s.Lines[1].Voice);
        var mic = s.Lines.Skip(1).ToDictionary(l => l.Id, l => l.ForNotes());
        var split = new MeetingRedo.Plan(new() { ["mic"] = [new(0, 2, "内容", "zh", 1), new(2, 3, "换人", "zh", 2)] }, 0, 1);
        Assert.Equal((0, 0), MeetingController.ApplyRedo(s, mic, split, _ => "zh", []));
        s.VoiceNames.Clear();
        Assert.Equal((0, 1), MeetingController.ApplyRedo(s, mic, split, _ => "zh", []));
        Assert.Equal(3, s.Lines[2].Voice);
        Assert.True(s.Lines[2].ViaMicrophone);
    }

    [Fact]
    public void LocalSourceHintsSurviveReloadAndMergeWithoutChangingSessionJson()
    {
        var store = new SessionStore(root);
        var a = Seed(store);
        a.Lines.Add(new() { Id = "mic", T = 10, Src = "房间", ViaMicrophone = true });
        a.Lines.Add(new() { Id = "pc", T = 10, Src = "电脑" });
        store.ReassignLineSpeaker(a.Id, "b", "them", null);
        store.End();
        var b = Seed(store);
        store.End();
        var fresh = new SessionStore(root);
        Assert.True(fresh.Get(a.Id)!.Lines.Single(x => x.Id == "mic").ViaMicrophone);
        Assert.True(fresh.Get(a.Id)!.Lines.Single(x => x.Id == "b").ManualSpeaker);
        Assert.True(fresh.UpsertSynced(a));
        var merged = fresh.MergeSessions([a.Id, b.Id]);
        var reloaded = new SessionStore(root).Get(merged.Id)!;
        Assert.True(reloaded.Lines.Single(x => x.Src == "房间").ViaMicrophone);
        Assert.False(reloaded.Lines.Single(x => x.Src == "电脑").ViaMicrophone);
        Assert.DoesNotContain("viaMicrophone", File.ReadAllText(Path.Combine(fresh.Folder(merged.Id), "session.json")));
    }

    [Fact]
    public void OnlyARecognizedContinuousVoiceCanRepairAFalseStopAfterAChineseIntro()
    {
        var before = new TranscriptLine { Src = "关于客户的验收条件。", Voice = 3, SrcLang = "zh-CN" };
        const string next = "我来确认一下。";
        Assert.Equal("关于客户的验收条件，我来确认一下。", HeardText.JoinIntro(before, next, 3, .28));
        Assert.Null(HeardText.JoinIntro(before, next, 1, .28));
        Assert.Null(HeardText.JoinIntro(before, next, null, .28));
        Assert.Null(HeardText.JoinIntro(before, next, 3, .95));
        Assert.Null(HeardText.JoinIntro(before, "好的，收到。", 3, .2));
        before.Src = "我们已经讨论过了。";
        Assert.Null(HeardText.JoinIntro(before, next, 3, .2));
        before.Src = "关于测试已经谈过了。";
        Assert.Null(HeardText.JoinIntro(before, next, 3, .2));
        before.Src = "今天上午的例会上。";
        Assert.Equal("今天上午的例会上，我来确认一下。", HeardText.JoinIntro(before, next, 3, .2));
        before.Voice = null;
        Assert.Null(HeardText.JoinIntro(before, next, 3, .2, [1, 0], [0, 1]));
        Assert.Null(HeardText.JoinIntro(before, next, 3, .2, null, [1, 0]));
        Assert.NotNull(HeardText.JoinIntro(before, next, 3, .2, [1, 0], [.7f, .7f]));
        before.Voice = 3;
        before.ManualSpeaker = true;
        Assert.Null(HeardText.JoinIntro(before, next, 3, .2));
    }

    [Fact]
    public void TracksOrderByStartCountOverlappingSecondsOnlyOnceAndFlagUnknowns()
    {
        var store = new SessionStore(root);
        var s = Seed(store);
        s.Lines.Insert(0, new() { Id = "c", T = 8, Src = "时间未知", Voice = 7 });
        s.Lines.Add(new() { Id = "mine", Speaker = "me", T = 2, End = 4, Src = "知道了" });
        s.Lines.Add(new() { Id = "unknown", T = 7, End = 6, Src = "倒置" });
        var tracks = SpeakerTimeline.Build(s);
        Assert.Equal(3, tracks.Count);
        var speaker = tracks.Single(t => t.Turns[0].Id == "a");
        Assert.Equal(5, speaker.Seconds);
        Assert.True(speaker.HasMissingEnds);
        Assert.Equal(["a", "b", "c"], speaker.Turns.Select(t => t.Id).ToArray());
        Assert.Equal(0, tracks.Single(t => t.Turns[0].Id == "unknown").Seconds);
    }
}
