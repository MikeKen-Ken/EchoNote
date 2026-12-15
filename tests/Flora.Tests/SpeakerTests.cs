using Flora;

namespace Flora.Tests;

/// Speaker clustering, labelling, and name-guessing tests.
public class SpeakerTests
{
    private static float[] Unit(int i, float noise = 0)
    {
        var v = Enumerable.Repeat(noise, 256).ToArray();
        v[i] = 1;
        var n = MathF.Sqrt(v.Sum(x => x * x));
        return v.Select(x => x / n).ToArray();
    }

    [Fact]
    public void ClustererJoinsStartsAndAbstains()
    {
        var c = new VoiceClusterer();
        Assert.Equal(0, c.Label(Unit(0), 3));
        Assert.Equal(0, c.Label(Unit(0, 0.02f), 1));   // similar: joins
        Assert.Null(c.Label(Unit(1), 1));              // new voice, too short to start one
        Assert.Equal(1, c.Label(Unit(1), 2.5));        // long enough: a new voice
        Assert.Equal(2, c.Sums.Count);
    }

    /// A voice like `main` (cosine ≈ `sim` with it), as a unit vector.
    private static float[] Near(int main, int other, float sim)
    {
        var v = new float[256];
        v[main] = sim;
        v[other] = MathF.Sqrt(1 - sim * sim);
        return v;
    }

    [Fact]
    public void StrayVoiceIsFoldedIntoTheMainVoiceItSoundsLike()
    {
        // Exact vectors can't show what averaging does to real voiceprints (a stray's centre ends up
        // nearer the host than its lines were), so fold here at 0.4.
        var c = new VoiceClusterer(mergeAt: 0.4f);
        for (var i = 0; i < 4; i++) c.Label(Unit(0), 3);                 // the host: voice 0
        Assert.Equal(1, c.Label(Near(0, 5, 0.45f), 3));                   // a line with music under it: voice 1
        Assert.Equal(1, c.Label(Near(0, 5, 0.45f), 3));
        Assert.Empty(c.FoldStrays());                                     // still fresh: could be a newcomer
        for (var i = 0; i < 4; i++) c.Label(Unit(2), 3);                  // the guest: voice 2
        for (var i = 0; i < 6; i++) c.Label(Unit(0), 3);
        // Ten lines without voice 1: folded into the host it resembles (0.45), not the guest (0).
        Assert.Equal([(1, 0)], c.FoldStrays());
        Assert.Empty(c.FoldStrays());
        Assert.Equal(2, c.Label(Unit(2), 3));                             // the guest is untouched
    }

    [Fact]
    public void MainVoicesAndUnlikeStraysAreNeverMerged()
    {
        var c = new VoiceClusterer(mergeAt: 0.4f);
        // Two people whose centres are alike (0.5, above the fold level): both talk a lot, so they stay apart.
        for (var i = 0; i < 5; i++) c.Label(Unit(0), 3);
        for (var i = 0; i < 5; i++) c.Label(Near(0, 1, 0.5f), 3);
        Assert.Equal(2, c.Sums.Count);
        // A stray voice unlike anyone (0.3, below it) stays its own.
        c.Label(Near(0, 7, 0.3f), 3);
        for (var i = 0; i < 12; i++) c.Label(Unit(0), 3);
        Assert.Empty(c.FoldStrays());
    }

    [Fact]
    public void MergedVoiceIsNeverClosestAgain()
    {
        var c = new VoiceClusterer();
        c.Label(Unit(0), 3);
        c.Label(Unit(1), 3);
        c.Merge(1, 0);
        Assert.Equal(0, c.Label(Unit(1), 1));
    }

    private static TranscriptLine Line(int id, int? voice, bool me = false, string src = "a full line") => new()
    {
        Id = $"l{id}", T = id, Speaker = me ? "me" : "them", Src = src, SrcLang = "en", DstLang = "zh-CN", Voice = voice,
    };

    [Fact]
    public void ASingleVoiceIsNumberedAfterTwoLines()
    {
        // A video with one presenter: 发言人 1 from the second line on, its first line too.
        var lines = Enumerable.Range(0, 3).Select(i => Line(i, 0)).Concat([Line(3, null, me: true)]).ToList();
        Assert.Empty(SpeakerLabels.Numbers(lines.Take(1).ToList()));
        var n = SpeakerLabels.Numbers(lines);
        Assert.Equal(1, n["l0"]);
        Assert.Equal(1, n["l2"]);
        Assert.False(n.ContainsKey("l3"));
        Assert.Equal(1, SpeakerLabels.ShownCount(lines));
    }

    [Fact]
    public void NumbersFollowWhoReachedTwoLinesFirst()
    {
        var lines = Enumerable.Range(0, 2).Select(i => Line(i, 9))
            .Concat(Enumerable.Range(2, 2).Select(i => Line(i, 4)))
            .Concat([Line(4, 2), Line(5, null)]).ToList();
        var n = SpeakerLabels.Numbers(lines);
        Assert.Equal(1, n["l0"]);
        Assert.Equal(2, n["l2"]);
        Assert.False(n.ContainsKey("l4"));   // one line: not yet
        Assert.False(n.ContainsKey("l5"));   // no voice: 对方
        // A voice that spoke first but reached two lines later doesn't take an earlier number.
        var late = new[] { Line(0, 3) }.Concat(Enumerable.Range(1, 2).Select(i => Line(i, 9)))
            .Concat(Enumerable.Range(3, 2).Select(i => Line(i, 4))).Concat([Line(5, 3)]).ToList();
        var m = SpeakerLabels.Numbers(late);
        Assert.Equal(1, m["l1"]);
        Assert.Equal(2, m["l3"]);
        Assert.Equal(3, m["l0"]);
        // Short noises ("Yeah.") never make a voice count.
        Assert.Empty(SpeakerLabels.Numbers([Line(0, 5, src: "Yeah."), Line(1, 5, src: "Okay.")]));
    }

    [Theory]
    [InlineData("Yeah.", false)]
    [InlineData("Okay, sounds good", true)]
    [InlineData("好的好", false)]
    [InlineData("我们周四上线", true)]
    public void OnlySubstantiveLinesCount(string text, bool ok) => Assert.Equal(ok, SpeakerLabels.Substantive(text));

    private static Session Named(Dictionary<string, string>? voiceNames)
    {
        var lines = Enumerable.Range(0, 5).Select(i => Line(i, 9)).Concat(Enumerable.Range(5, 5).Select(i => Line(i, 4))).ToList();
        lines.Add(Line(10, null, me: true));
        return new Session { Id = "s", Title = "t", StartedAt = DateTime.UtcNow, Lines = lines, VoiceNames = voiceNames };
    }

    [Fact]
    public void NamesFollowVoicesNotNumbers()
    {
        var s = Named(new() { ["4"] = "George", ["7"] = "Nobody" });
        var names = SpeakerLabels.Names(s);
        Assert.Equal(new Dictionary<int, string> { [2] = "George" }, names);
        Assert.Equal("George", SpeakerLabels.Label(2, names));
        Assert.Equal("发言人 1", SpeakerLabels.Label(1, names));
        Assert.Equal("George", SpeakerLabels.Who(s.Lines[5], SpeakerLabels.Numbers(s.Lines), names));
        Assert.Equal("我", SpeakerLabels.Who(s.Lines[10], SpeakerLabels.Numbers(s.Lines), names));
        Assert.Empty(SpeakerLabels.Names(Named(null)));
        // An empty name turns down Ling's guess.
        var turned = Named(new() { ["4"] = "" });
        turned.VoiceGuesses = new() { ["4"] = new VoiceGuess("Guess", "00:05 “x”") };
        Assert.Empty(SpeakerLabels.Names(turned));
    }

    /// Voice 9 is 发言人1, voice 4 发言人2, voice 7 发言人3.
    private static Session ThreeVoices()
    {
        var lines = Enumerable.Range(0, 5).Select(i => Line(i, 9))
            .Concat(Enumerable.Range(5, 4).Select(i => Line(i, 4)))
            .Concat(Enumerable.Range(9, 3).Select(i => Line(i, 7))).ToList();
        return new Session { Id = "s", Title = "t", StartedAt = DateTime.UtcNow, Lines = lines };
    }

    [Fact]
    public void NamingASecondVoiceAlikeFindsTheFirst()
    {
        // Issue #5: one person heard as two voices, both called Roland, in two colours.
        var s = ThreeVoices();
        s.VoiceNames = new() { ["9"] = "Roland" };
        Assert.Equal(9, SpeakerLabels.NamedAlike(s, 4, " roland "));
        Assert.Null(SpeakerLabels.NamedAlike(s, 9, "Roland"));
        Assert.Null(SpeakerLabels.NamedAlike(s, 4, "George"));
        Assert.Null(SpeakerLabels.NamedAlike(s, 4, ""));
        // The AI's guess counts as the name a voice goes by.
        s.VoiceGuesses = new() { ["7"] = new VoiceGuess("George", "00:09 “x”") };
        Assert.Equal(7, SpeakerLabels.NamedAlike(s, 4, "George"));
    }

    [Fact]
    public void MergedVoicesShowAsOnePersonAndTheNotesKeepTheirPeople()
    {
        var s = ThreeVoices();
        s.VoiceNames = new() { ["9"] = "Roland", ["4"] = "Roland" };
        s.Notes = new MeetingNotes { Summary = "发言人3 负责上线，发言人2 提问，发言人1 主持" };
        SpeakerLabels.MergeVoice(s, 4, 9);
        Assert.All(s.Lines.Take(9), l => Assert.Equal(9, l.Voice));
        Assert.Equal(new Dictionary<int, int> { [9] = 1, [7] = 2 }, SpeakerLabels.VoiceNumbers(s.Lines));
        Assert.Equal(new Dictionary<int, string> { [1] = "Roland" }, SpeakerLabels.Names(s));
        // 发言人3 (voice 7) is 发言人2 now; 发言人2 (voice 4) is Roland's, 发言人1.
        Assert.Equal("发言人2 负责上线，发言人1 提问，发言人1 主持", s.Notes.Summary);
    }

    [Fact]
    public void TheAiNeverNamesTwoVoicesAlike()
    {
        var s = ThreeVoices();
        SpeakerNameGuess.Put(s, 4, new VoiceGuess("Roland", "a"));
        // A later guess gives the name to a voice with more lines: it moves there.
        SpeakerNameGuess.Put(s, 9, new VoiceGuess("Roland", "b"));
        Assert.Equal(["9"], s.VoiceGuesses!.Keys);
        // To one with fewer lines: the name stays put.
        SpeakerNameGuess.Put(s, 7, new VoiceGuess("Roland", "c"));
        Assert.Equal(["9"], s.VoiceGuesses.Keys);
        // A name the user gave is never taken, even by a voice with more lines.
        s.VoiceNames = new() { ["7"] = "George" };
        SpeakerNameGuess.Put(s, 9, new VoiceGuess("George", "d"));
        Assert.Equal("Roland", s.VoiceGuesses["9"].Name);
    }

    [Fact]
    public void AMeetingSavedWithTwinGuessesShowsTheNameOnce()
    {
        var s = ThreeVoices();
        s.VoiceGuesses = new() { ["4"] = new VoiceGuess("Roland", "a"), ["9"] = new VoiceGuess("Roland", "b") };
        Assert.Equal(new Dictionary<int, string> { [1] = "Roland" }, SpeakerLabels.Names(s));
        s.VoiceNames = new() { ["7"] = "Roland" };
        Assert.Equal(new Dictionary<int, string> { [3] = "Roland" }, SpeakerLabels.Names(s));
    }

    [Fact]
    public void NameGuessPromptAndParse()
    {
        var s = Named(null);
        var content = SpeakerNameGuess.Content(s) ?? "";
        Assert.Contains("[L1 00:00 发言人1] a full line", content);
        Assert.Contains("[L6 00:05 发言人2] a full line", content);
        Assert.Contains("[L11 00:10 你] a full line", content);
        const string reply = """{"speakers": [{"speaker": 2, "name": " George ", "evidence": "L6"}, {"speaker": 7, "name": "X"}, {"speaker": 1, "name": ""}]}""";
        var g = SpeakerNameGuess.Parse(reply, s);
        Assert.Single(g);
        Assert.Equal(new VoiceGuess("George", "00:05 “a full line”"), g[4]);
        // One name for two voices: the one with more lines keeps it.
        var more = Named(null);
        more.Lines.AddRange(Enumerable.Range(11, 3).Select(i => Line(i, 4)));
        Assert.Equal([4], SpeakerNameGuess.Parse("""{"speakers": [{"speaker": 1, "name": "Ann", "evidence": "L1"}, {"speaker": 2, "name": "Ann", "evidence": "L6"}]}""", more).Keys.Order().ToArray());
        Assert.Empty(SpeakerNameGuess.Parse("not json", s));
        // One voice on show is worth naming too ("我是小凡…" in a video); no voice on show is not.
        Assert.Contains("发言人1", SpeakerNameGuess.Content(new Session { Lines = Enumerable.Range(0, 6).Select(i => Line(i, 1)).ToList() }));
        Assert.Null(SpeakerNameGuess.Content(new Session { Lines = [Line(0, 1), Line(1, null)] }));
    }

    /// The end of a recorded Bloomberg interview: voice 0 is the guest, voice 1 the anchor, then an
    /// advert break with other voices.
    private static Session Bloomberg()
    {
        (int? V, string T)[] rows =
        [
            (0, "We have to invest in alternative routes to the Strait of Hormuz."), (0, "That is something that financial markets are not used to doing."),
            (1, "Let's talk about financing a little bit."), (1, "I was watching you speak yesterday as well in an interview."),
            (1, "It is still important, and you see the need to still come here."), (1, "lucrative investment opportunities, whether it's in the UAE."),
            (0, "Yes, I think that what we're going to see is a big investment in infrastructure."), (0, "We need to invest in these infrastructure routes to harden them."),
            (0, "And I think the question will be, how do we invest in them?"), (0, "We saw that in the '70s."), (0, "I think we're going to see it again."),
            (1, "Okay, Amos, thank you so much for your time this morning, Amos Hockstein, managing partner."),
            (null, ".."), (1, "And now, coming up, we will be discussing the outlook for oil markets."), (1, "That is next live from Adipec here in Abu Dhabi."),
            (null, "This is Bloomberg."), (2, "It's a multi trillion dollar industry."), (3, "Welcome to Bloomer this weekend."),
            (null, "I'm David Brewer."), (null, "I'm Lisa Mattay."), (null, "I'm Christina Raffini."),
            (4, "We're tracking breaking news today from Wall Street to Washington."),
        ];
        return new Session { Id = "s", Lines = rows.Select((r, i) => Line(i, r.V, src: r.T)).ToList() };
    }

    [Fact]
    public void ANameNeedsItsSpeakerNearTheEvidence()
    {
        var s = Bloomberg();
        Assert.Equal(new Dictionary<int, int> { [0] = 1, [1] = 2 }, SpeakerLabels.VoiceNumbers(s.Lines));
        const string reply = """{"speakers": [{"speaker": 1, "name": "Amos Hochstein", "evidence": "L12"}, {"speaker": 2, "name": "Christina Raffini", "evidence": "L21"}]}""";
        var (found, refuted) = SpeakerNameGuess.Read(reply, s);
        Assert.Equal([0], found.Keys.ToArray());
        Assert.Equal("Amos Hochstein", found[0].Name);
        Assert.StartsWith("00:11 “Okay, Amos", found[0].Evidence);
        Assert.Equal(new Dictionary<int, string> { [1] = "Christina Raffini" }, refuted);
        Assert.Equal("Anchor", SpeakerNameGuess.Parse("""{"speakers": [{"speaker": 2, "name": "Anchor", "evidence": "L12, L14"}]}""", s)[1].Name);
        Assert.Empty(SpeakerNameGuess.Parse("""{"speakers": [{"speaker": 2, "name": "Anchor"}]}""", s));
        Assert.Empty(SpeakerNameGuess.Parse("""{"speakers": [{"speaker": 2, "name": "Anchor", "evidence": "L99"}]}""", s));
        Assert.True(SpeakerNameGuess.Parse("""{"speakers": [{"speaker": 1, "name": "Amos", "evidence": "L13"}]}""", s).ContainsKey(0));
        Assert.Empty(SpeakerNameGuess.Parse("""{"speakers": [{"speaker": 1, "name": "Amos", "evidence": "L14"}]}""", s));
    }

    [Fact]
    public void NotesPromptUsesSpeakerLabels()
    {
        var s = Named(new() { ["4"] = "George" });
        var p = NotesPrompt.Build(new MeetingNotes(), s.Lines, 0, "Simplified Chinese", final: true, SpeakerLabels.Names(s));
        Assert.Contains("[L1 00:00 发言人1] a full line", p);
        Assert.Contains("[L6 00:05 George] a full line", p);
        Assert.Contains("[L11 00:10 你]", p);
        Assert.Contains("a name like \\\"George\\\"".Replace("\\\"", "\""), p);
        Assert.DoesNotContain("__", p);
    }

    [Fact]
    public void SpeakerDisplayModesFormatLabelsAndNotesIdempotently()
    {
        var names = new Dictionary<int, string> { [1] = "何同学", [2] = "Al" };

        Assert.Equal("何同学", SpeakerLabels.Format(1, "何同学", SpeakerDisplayMode.Name));
        Assert.Equal("何同学（发言人 1）", SpeakerLabels.Format(1, "何同学", SpeakerDisplayMode.NameWithNumber));
        Assert.Equal("发言人 1", SpeakerLabels.Format(1, "何同学", SpeakerDisplayMode.NumberOnly));
        Assert.Equal("发言人 3", SpeakerLabels.Format(3, null, SpeakerDisplayMode.NameWithNumber));

        // Forward and reverse formatting across notes without double-wrapping or mangling English substrings ("Also").
        var raw = "何同学和发言人2讨论了方案，Al 负责跟进；Also check 发言人1 的演示。";
        var withNum = SpeakerLabels.FormatText(raw, names, SpeakerDisplayMode.NameWithNumber);
        Assert.Equal("何同学（发言人 1）和Al（发言人 2）讨论了方案，Al（发言人 2） 负责跟进；Also check 何同学（发言人 1） 的演示。", withNum);
        // Idempotent when applied again.
        Assert.Equal(withNum, SpeakerLabels.FormatText(withNum, names, SpeakerDisplayMode.NameWithNumber));

        // Anonymous mode strips known names back to 发言人 N without touching "Also".
        var anon = SpeakerLabels.FormatText(withNum, names, SpeakerDisplayMode.NumberOnly);
        Assert.Equal("发言人 1和发言人 2讨论了方案，发言人 2 负责跟进；Also check 发言人 1 的演示。", anon);

        // Name-only mode restores names from anonymous or combined forms.
        var nameOnly = SpeakerLabels.FormatText(anon, names, SpeakerDisplayMode.Name);
        Assert.Equal("何同学和Al讨论了方案，Al 负责跟进；Also check 何同学 的演示。", nameOnly);
    }

    [Fact]
    public void PerMeetingDisplayOverrideAffectsNotesAndExports()
    {
        var s = Named(new() { ["9"] = "何同学", ["4"] = "George" });
        s.Notes = new MeetingNotes
        {
            Summary = "何同学和发言人2确认了下周发布计划。",
            Todos = [new NoteItem { Text = "何同学整理演示稿", Owner = "何同学" }, new NoteItem { Text = "压测", Owner = "George" }],
        };

        // Global default NameWithNumber, no session override.
        var mdWithNum = TranscriptExport.Markdown(s, SpeakerDisplayMode.NameWithNumber);
        Assert.Contains("何同学（发言人 1）", mdWithNum);
        Assert.Contains("George（发言人 2）", mdWithNum);

        // Per-meeting override to NumberOnly anonymizes both notes and transcript even if global default is Name.
        s.SpeakerDisplay = SpeakerDisplayMode.NumberOnly;
        var mdAnon = TranscriptExport.Markdown(s, SpeakerDisplayMode.Name);
        Assert.DoesNotContain("何同学", mdAnon);
        Assert.DoesNotContain("George", mdAnon);
        Assert.Contains("发言人 1", mdAnon);
        Assert.Contains("发言人 2", mdAnon);

        var docx = WordExport.Create(s, SpeakerDisplayMode.Name);
        Assert.True(docx.Length > 0);
    }

    [Fact]
    public void SpeakerNameTriggerKeywordsParseMatchAndExtendEvidenceReach()
    {
        Assert.NotEmpty(SpeakerNameGuess.DefaultKeywords);
        Assert.Equal(SpeakerNameGuess.DefaultKeywords, SpeakerNameGuess.EffectiveKeywords(null));

        var parsed = SpeakerNameGuess.ParseKeywords("有请，何同学\n老师、My name is; 有请");
        Assert.Equal(["有请", "何同学", "老师", "My name is"], parsed);
        Assert.True(SpeakerNameGuess.MatchesKeyword("下面有请我们今天的嘉宾", parsed));
        Assert.True(SpeakerNameGuess.MatchesKeyword("Hello, my name is Sarah.", parsed));
        Assert.False(SpeakerNameGuess.MatchesKeyword("今天天气不错", parsed));

        var inst = SpeakerNameGuess.BuildInstruction(["有请", "老师"]);
        Assert.Contains("\"有请\"", inst);
        Assert.Contains("\"老师\"", inst);

        // Evidence line with a trigger keyword reaches up to 4 lines away (KeywordEvidenceReach),
        // whereas without keywords it is limited to 2 lines (EvidenceReach).
        var lines = new List<TranscriptLine>
        {
            Line(0, 1, src: "下面有请今天的特邀嘉宾何同学。"),
            Line(1, 1, src: "大家鼓掌欢迎一下。"),
            Line(2, 1, src: "先调试一下麦克风。"),
            Line(3, 1, src: "声音没问题吧？"),
            Line(4, 2, src: "大家好很高兴来到这里和大家交流。"),
            Line(5, 2, src: "今天主要分享一下我们最近做的项目。"),
        };
        var s = new Session { Id = "kw", Lines = lines };
        const string reply = """{"speakers": [{"speaker": 2, "name": "何同学", "evidence": "L1"}]}""";
        Assert.Empty(SpeakerNameGuess.Parse(reply, s));
        var found = SpeakerNameGuess.Parse(reply, s, ["有请"]);
        Assert.True(found.ContainsKey(2));
        Assert.Equal("何同学", found[2].Name);
    }

    [Fact]
    public async Task SpeakerNamerTriggersEarlyOnCustomKeywordAndUpdatesSession()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flora-namer-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionStore(dir);
            var id = store.Begin().Id;
            void Add(TranscriptLine l) => store.Mutate(id, s => s.Lines.Add(l));
            // Add 2 lines from voice 1 (host), then host introduces guest with custom keyword "连线".
            Add(new TranscriptLine { Id = "L1", T = 1, Speaker = "them", Voice = 1, Src = "欢迎来到今天的节目现场。" });
            Add(new TranscriptLine { Id = "L2", T = 3, Speaker = "them", Voice = 1, Src = "今天我们聊聊开源工具的设计。" });

            // Stub HTTP server returning a speaker guess JSON and recording the prompt sent.
            string? capturedBody = null;
            using var activeListener = TestHttpListener.Start(out var prefix);
            var serverTask = Task.Run(async () =>
            {
                var ctx = await activeListener.GetContextAsync();
                using var reader = new StreamReader(ctx.Request.InputStream);
                capturedBody = await reader.ReadToEndAsync();
                var json = """{"choices":[{"message":{"content":"{\"speakers\":[{\"speaker\":2,\"name\":\"何同学\",\"evidence\":\"L3\"}]}"}}]}""";
                var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                ctx.Response.ContentType = "application/json";
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.Close();
            });

            var ai = new AiClient
            {
                Provider = () => new AiProvider { Id = "local-test", Name = "Ollama", Preset = "ollama", BaseUrl = prefix + "v1", Model = "qwen" },
            };
            ai.Refresh();

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var namer = new SpeakerNamer(ai, store) { Keywords = () => ["连线"] };
            namer.Guessed += sid => tcs.TrySetResult(sid);

            // Feed the cue line + 2 follow-up lines incrementally (total = 5 lines, well below the 20-line cadence).
            Add(new TranscriptLine { Id = "L3", T = 6, Speaker = "them", Voice = 1, Src = "下面我们连线今天的主讲嘉宾何同学。" });
            namer.OnLine(id, "下面我们连线今天的主讲嘉宾何同学。", hasVoice: true);
            Add(new TranscriptLine { Id = "L4", T = 10, Speaker = "them", Voice = 2, Src = "大家好很高兴来和大家一起交流。" });
            namer.OnLine(id, "大家好很高兴来和大家一起交流。", hasVoice: true);
            Add(new TranscriptLine { Id = "L5", T = 14, Speaker = "them", Voice = 2, Src = "今天想先分享一下桌面端和手机端的设计。" });
            namer.OnLine(id, "今天想先分享一下桌面端和手机端的设计。", hasVoice: true);

            var doneId = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(id, doneId);
            Assert.NotNull(capturedBody);
            var reqJson = System.Text.Json.Nodes.JsonNode.Parse(capturedBody!)!;
            var promptSent = string.Join("\n", reqJson["messages"]!.AsArray().Select(m => m?["content"]?.GetValue<string>() ?? ""));
            Assert.Contains("连线", promptSent);
            var snap = store.Snapshot(id)!;
            Assert.Equal("何同学", SpeakerLabels.Names(snap)[2]);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ReassignLineSpeakerMovesBetweenExistingMeAndNewNamedSpeaker()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flora-reassign-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionStore(dir);
            var s = store.Begin();
            store.Mutate(s.Id, x =>
            {
                x.Lines.Add(new TranscriptLine { Id = "L1", T = 1, Speaker = "them", Voice = 0, Src = "我们先看一下这周的发布计划。" });
                x.Lines.Add(new TranscriptLine { Id = "L2", T = 4, Speaker = "them", Voice = 0, Src = "后端接口已经联调完成了。" });
                x.Lines.Add(new TranscriptLine { Id = "L3", T = 7, Speaker = "them", Voice = 1, Src = "前端这边今天下午也能提测。" });
                x.Lines.Add(new TranscriptLine { Id = "L4", T = 10, Speaker = "them", Voice = 1, Src = "没有阻塞问题的话周四上线。" });
            });
            store.SetVoiceName(s.Id, 0, "张三");
            store.SetVoiceName(s.Id, 1, "李四");

            // 1. Reassign single line L2 from voice 0 (张三) to voice 1 (李四).
            Assert.True(store.ReassignLineSpeaker(s.Id, "L2", "them", 1));
            var snap = store.Snapshot(s.Id)!;
            Assert.Equal(1, snap.Lines.Single(l => l.Id == "L2").Voice);
            Assert.Equal(0, snap.Lines.Single(l => l.Id == "L1").Voice);

            // 2. Reassign L3 to "me".
            Assert.True(store.ReassignLineSpeaker(s.Id, "L3", "me", null));
            snap = store.Snapshot(s.Id)!;
            Assert.Equal("me", snap.Lines.Single(l => l.Id == "L3").Speaker);
            Assert.Null(snap.Lines.Single(l => l.Id == "L3").Voice);

            // 3. Reassign L4 to a brand-new named speaker ("王经理"): shows up immediately even with 1 line.
            Assert.True(store.ReassignLineSpeaker(s.Id, "L4", "them", null, "王经理"));
            snap = store.Snapshot(s.Id)!;
            var newVoice = snap.Lines.Single(l => l.Id == "L4").Voice;
            Assert.NotNull(newVoice);
            Assert.True(newVoice!.Value >= 2);
            var voices = SpeakerLabels.VoiceNumbers(snap);
            Assert.True(voices.ContainsKey(newVoice.Value));
            var names = SpeakerLabels.Names(snap);
            Assert.Equal("王经理", names[voices[newVoice.Value]]);

            // 4. Reassigning L3 to an already-existing name ("王经理") reuses that voice id instead of duplicating.
            Assert.True(store.ReassignLineSpeaker(s.Id, "L3", "them", null, "王经理"));
            snap = store.Snapshot(s.Id)!;
            Assert.Equal(newVoice.Value, snap.Lines.Single(l => l.Id == "L3").Voice);

            // 5. Persisted on disk across reload.
            var reloaded = new SessionStore(dir).Snapshot(s.Id)!;
            Assert.Equal(newVoice.Value, reloaded.Lines.Single(l => l.Id == "L4").Voice);
            Assert.Equal("王经理", reloaded.VoiceNames![newVoice.Value.ToString()]);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
