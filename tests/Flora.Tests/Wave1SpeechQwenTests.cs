using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Flora;
using Flora.Audio;
using Flora.Speech;
using Xunit;

namespace Flora.Tests;

public sealed class Wave1SpeechQwenTests : IDisposable
{
    private readonly string tempDir = Directory.CreateTempSubdirectory("flora-w1-speech-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    private sealed class PushAudioSource : IAudioSource
    {
        public event Action<float[]>? Samples;
        public event Action<string>? Failed;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void Push(float[] chunk) => Samples?.Invoke(chunk);
        public void Fail(string msg) => Failed?.Invoke(msg);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private static MachineEngine FakeEngine(string id, Func<string, CancellationToken, Task<string>> run) =>
        new(id, id, (code, _) => code, (text, _, _, ct) => run(text, ct));

    // =========================================================================
    // 1. TurnFinder known-voice short-circuit & SpeakerTagger wiring
    // =========================================================================

    [Fact]
    public void TurnFinder_HasKnownVoicesFalse_SkipsByVoicesEmbedCalls()
    {
        const int rate = Recognizer.SampleRate;
        // 3.5 s clip (>= TurnFinder.MinPart 2.5 s, < TurnSplitter.MinLine 4.0 s), no sentence ends:
        // without short-circuit, ByVoices runs 5 sliding-window embeds; with hasKnownVoices=false, 0 embeds.
        var shortClip = new float[(int)(3.5 * rate)];
        var callsNoGuard = 0;
        var finderNoGuard = new TurnFinder(_ => { callsNoGuard++; return [1f, 0f]; }, (_, _, _) => null);
        Assert.Empty(finderNoGuard.Points(shortClip, []));
        Assert.Equal(5, callsNoGuard);

        var callsGuarded = 0;
        var finderGuarded = new TurnFinder(_ => { callsGuarded++; return [1f, 0f]; }, (_, _, _) => null, hasKnownVoices: () => false);
        Assert.Empty(finderGuarded.Points(shortClip, []));
        Assert.Equal(0, callsGuarded);

        // 10 s clip with speaker change at 6 s (>= TurnSplitter.MinLine):
        // hasKnownVoices=false skips all 18 ByVoices embeds and falls straight through to TurnSplitter,
        // finding the exact same turn point with drastically fewer embed calls.
        const int change = 6 * rate;
        var longClip = Enumerable.Range(0, 10 * rate).Select(i => (float)i).ToArray();
        float[] EmbedLong(float[] w, ref int counter)
        {
            counter++;
            var start = (int)w[0];
            var b = Enumerable.Range(start, w.Length).Count(i => i >= change) / (float)w.Length;
            return [1 - b, b];
        }

        var longUnguardedCalls = 0;
        var longUnguarded = new TurnFinder(w => EmbedLong(w, ref longUnguardedCalls), (_, _, _) => null)
            .Points(longClip, []);
        var longGuardedCalls = 0;
        var longGuarded = new TurnFinder(w => EmbedLong(w, ref longGuardedCalls), (_, _, _) => null, hasKnownVoices: () => false)
            .Points(longClip, []);

        Assert.Equal(longUnguarded, longGuarded);
        Assert.Single(longGuarded);
        Assert.True(longGuardedCalls <= longUnguardedCalls - 15,
            $"Expected ByVoices short-circuit to save >=15 embed calls (unguarded={longUnguardedCalls}, guarded={longGuardedCalls})");
    }

    [Fact]
    public void TurnFinder_WiredToSpeakerTagger_AutoShortCircuitsWhenFewerThanTwoKnownVoices()
    {
        const int rate = Recognizer.SampleRate;
        var clip = new float[(int)(3.5 * rate)];
        var tagger = new SpeakerTagger(() => null);
        Assert.False(tagger.HasKnownVoices);

        var embedCalls = 0;
        // Even old 2-arg construction pointing at tagger.Nearest auto-detects SpeakerTagger.HasKnownVoices.
        var finder = new TurnFinder(_ => { embedCalls++; return [1f, 0f]; }, tagger.Nearest);
        Assert.Empty(finder.Points(clip, []));
        Assert.Equal(0, embedCalls);

        var explicitFinder = tagger.CreateTurnFinder(_ => { embedCalls++; return [1f, 0f]; });
        Assert.Empty(explicitFinder.Points(clip, []));
        Assert.Equal(0, embedCalls);
    }

    // =========================================================================
    // 2. HeardText.Clean (GeneratedRegex parity) & Recognizer / ListenEngine
    // =========================================================================

    private static readonly Regex LegacyWhisperTags = new(
        @"(?:\s*[\[\(]\s*(?:laughter|laughing|laughs|music(?:\s+playing)?|(?:upbeat|soft|background)\s+music|applause|applauding|cheering|cough|coughing|sigh|sighs|sighing|silence|blank[_ ]audio|inaudible|indistinct|unintelligible|noise|static(?:\s+(?:buzzing|noise))?|buzz|buzzing|hum|humming|click|clicking|popping|crackle|crackling|hiss|hissing|whirring|beep|beeping|chime|groan|groaning|gasp|gasping|snicker|snickering|chuckle|chuckling|giggling|snort|bell|ringing|panting|breathing|inhales?|exhales?|sniffling|snoring|yawning|clearing\s+throat|throat\s+clearing|screaming|crying|sobbing|clapping|chewing|footsteps|door|typing|background\s+noise|mic\s+noise|feedback|distortion|sound\s+effect|video\s+play(?:ing)?|audio\s+cuts?\s+out|mumbling|whispering|foreign|speaking\s+[a-z]+)\s*[\]\)]\s*)|(?:\s*\[\s*(?:video\s+play(?:ing)?|blank[_ ]audio|music(?:\s+playing)?|static(?:\s+buzzing)?|noise)\s*(?:\]|(?=\s|$))\s*)|♪[^♪]*♪|🎵",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<char> LegacyLead =
        ['.', ',', ';', ':', '!', '?', '…', '、', '，', '。', '；', '：', '！', '？', '-', '–', '—'];

    private static string LegacyClean(string text)
    {
        var s = LegacyWhisperTags.Replace(text, " ");
        s = Regex.Replace(s, @"\s*[.。]{2,}|\s*…+", "…");
        s = Regex.Replace(s, @"…(?:[\s,，]*…)+", "…");
        s = Regex.Replace(s, @"([,，])(?:\s*[,，])+", "$1");
        s = Regex.Replace(s, @"[,，]\s*…|…\s*[,，]", "…");
        s = Regex.Replace(s, @"\s+([,，.。…?？!！;；:：])", "$1");
        s = Regex.Replace(s, @"\s{2,}", " ");
        var i = 0;
        while (i < s.Length && (LegacyLead.Contains(s[i]) || char.IsWhiteSpace(s[i]))) i++;
        return s[i..].Trim();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \t\r\n  ")]
    [InlineData("— - , , 。。。 ... …")]
    [InlineData("<|zh|><|NEUTRAL|><|Speech|> 我们今天开会， , 讨论上线计划。。。")]
    [InlineData("<|en|>  Hello   world  ,  ,  how   are  you ? ")]
    [InlineData("<|ja|> こんにちは 。。。  、  よろしくお願いします ！")]
    [InlineData("<|ko|> 안녕하세요 ...  ,  반갑습니다 !")]
    [InlineData("[laughter]  (background music)  , , We shipped v2.1 ... , ... yesterday !")]
    [InlineData("♪ intro ♪  --  API (v2) [important] :  ready   now .")]
    [InlineData("in..........   ,   …   ,  out  ;  done")]
    public void HeardText_Clean_MatchesLegacyRegexBehaviorAcrossEdgeCasesAndMultilingualTags(string input)
    {
        Assert.Equal(LegacyClean(input), HeardText.Clean(input));
    }

    [Fact]
    public void ListenEngine_TryReuseForEnergyCut_ReusesWhenAccurateAndFallsBackSafely()
    {
        const int rate = Recognizer.SampleRate;
        var fullLen = 12 * rate;

        // 1. Cut covers full clip -> exact reuse of whole.
        var whole = new Recognized("Hello world", "en", ["Hello", " world"], [0.5f, 1.2f]);
        Assert.Same(whole, ListenEngine.TryReuseForEnergyCut(whole, fullLen, fullLen, rate));

        // 2. Cut at 10 s when all tokens ended by 9.0 s -> exact reuse of whole.
        var earlyTokens = new Recognized("我们今天讨论发布计划", "zh-CN",
            ["我们", "今天", "讨论", "发布", "计划"], [1.0f, 3.0f, 5.0f, 7.0f, 9.0f]);
        Assert.Same(earlyTokens, ListenEngine.TryReuseForEnergyCut(earlyTokens, 10 * rate, fullLen, rate));

        // 3. Cut at 6.0 s slices exact token prefix when Tokens reconstruct Text and Fixes is null.
        var sliced = ListenEngine.TryReuseForEnergyCut(earlyTokens, 6 * rate, fullLen, rate);
        Assert.NotNull(sliced);
        Assert.Equal("我们今天讨论", sliced!.Text);
        Assert.Equal(3, sliced.Tokens!.Length);
        Assert.Equal(3, sliced.Times!.Length);

        // 4. Non-null Fixes with partial cut -> returns null so Finish safely re-decodes head.
        var withFixes = earlyTokens with { Fixes = [new TermFix("计划", "方案", 8)] };
        Assert.Null(ListenEngine.TryReuseForEnergyCut(withFixes, 6 * rate, fullLen, rate));
    }

    private sealed class StubResultWithLang(string? lang)
    {
        public string? Lang { get; } = lang;
    }

    private sealed class StubResultNoLang
    {
        public string Text => "hi";
    }

    [Fact]
    public void Recognizer_ReadLangTag_CachesGetterPerType()
    {
        Assert.Equal("<|zh|>", Recognizer.ReadLangTag(new StubResultWithLang("<|zh|>")));
        Assert.Equal("<|en|>", Recognizer.ReadLangTag(new StubResultWithLang("<|en|>")));
        Assert.Null(Recognizer.ReadLangTag(new StubResultWithLang(null)));
        Assert.Null(Recognizer.ReadLangTag(new StubResultNoLang()));
    }

    // =========================================================================
    // 3. TranslationService LRU cache (hit, isolation, >240 skip, 256 eviction)
    // =========================================================================

    [Fact]
    public async Task TranslationService_CacheHitsIsolatesModesAndEvictsLruPast256()
    {
        var calls = 0;
        var machine = "a";
        var svc = new TranslationService(new AiClient())
        {
            Machine = () => machine,
            Catalog =
            [
                FakeEngine("a", (text, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult("A:" + text);
                }),
                FakeEngine("b", (text, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult("B:" + text);
                }),
            ],
        };

        // Hit on identical (from, to, mode, text) calls underlying engine once.
        Assert.Equal("A:hello", await svc.Translate("hello", "en", "zh-CN", TranslationService.Kind.Draft));
        Assert.Equal("A:hello", await svc.Translate("hello", "en", "zh-CN", TranslationService.Kind.Draft));
        Assert.Equal(1, calls);

        // Switching target language, kind, or machine engine isolates cache keys.
        Assert.Equal("A:hello", await svc.Translate("hello", "en", "ja", TranslationService.Kind.Draft));
        Assert.Equal(2, calls);
        Assert.Equal("A:hello", await svc.Translate("hello", "en", "zh-CN", TranslationService.Kind.Sentence));
        Assert.Equal(3, calls);
        machine = "b";
        Assert.Equal("B:hello", await svc.Translate("hello", "en", "zh-CN", TranslationService.Kind.Draft));
        Assert.Equal(4, calls);

        // Overly long text (>240 chars) is NOT cached.
        var longText = new string('x', TranslationService.MaxCacheTextLength + 1);
        Assert.Equal("B:" + longText, await svc.Translate(longText, "en", "zh-CN", TranslationService.Kind.Draft));
        Assert.Equal("B:" + longText, await svc.Translate(longText, "en", "zh-CN", TranslationService.Kind.Draft));
        Assert.Equal(6, calls);

        // Bounded 256-entry LRU eviction check.
        svc.ClearCache();
        calls = 0;
        for (var i = 0; i < TranslationService.MaxCacheEntries; i++)
            Assert.Equal($"B:item-{i}", await svc.Translate($"item-{i}", "en", "zh-CN", TranslationService.Kind.Draft));
        Assert.Equal(TranslationService.MaxCacheEntries, svc.CacheCount);
        Assert.Equal(TranslationService.MaxCacheEntries, calls);

        // Touch item-0 so it moves to MRU; item-1 becomes LRU.
        Assert.Equal("B:item-0", await svc.Translate("item-0", "en", "zh-CN", TranslationService.Kind.Draft));
        Assert.Equal(TranslationService.MaxCacheEntries, calls);

        // Insert 257th item -> evicts item-1 (LRU), retains item-0 (MRU).
        Assert.Equal("B:item-256", await svc.Translate("item-256", "en", "zh-CN", TranslationService.Kind.Draft));
        Assert.Equal(TranslationService.MaxCacheEntries, svc.CacheCount);
        Assert.Equal(TranslationService.MaxCacheEntries + 1, calls);

        // item-0 is still cached (no new call).
        Assert.Equal("B:item-0", await svc.Translate("item-0", "en", "zh-CN", TranslationService.Kind.Draft));
        Assert.Equal(TranslationService.MaxCacheEntries + 1, calls);

        // item-1 was evicted (triggers new call).
        Assert.Equal("B:item-1", await svc.Translate("item-1", "en", "zh-CN", TranslationService.Kind.Draft));
        Assert.Equal(TranslationService.MaxCacheEntries + 2, calls);
    }

    [Fact]
    public async Task TranslationService_CacheIsolatesAiProviderTargetAndNeverCachesFailures()
    {
        var aiCalls = 0;
        var providerModel = "model-a";
        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            var n = Interlocked.Increment(ref aiCalls);
            var payload = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = $"{providerModel}-reply-{n}" }, finish_reason = "stop" } },
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            });
        }));
        var ai = new AiClient(http)
        {
            Provider = () => new AiProvider
            {
                Id = "ollama-local",
                Preset = "ollama",
                Name = "Ollama",
                BaseUrl = "https://cache-test.invalid/v1",
                Model = providerModel,
            },
        };
        var svc = new TranslationService(ai);

        Assert.Equal("model-a-reply-1", await svc.Translate("Good morning", "en", "zh-CN", TranslationService.Kind.Sentence));
        Assert.Equal("model-a-reply-1", await svc.Translate("Good morning", "en", "zh-CN", TranslationService.Kind.Sentence));
        Assert.Equal(1, aiCalls);

        // Switching AI model must isolate cache key.
        providerModel = "model-b";
        Assert.Equal("model-b-reply-2", await svc.Translate("Good morning", "en", "zh-CN", TranslationService.Kind.Sentence));
        Assert.Equal(2, aiCalls);

        // Failures are never cached.
        var failCalls = 0;
        var failSvc = new TranslationService(new AiClient())
        {
            Catalog =
            [
                FakeEngine("flaky", (_, _) =>
                {
                    if (Interlocked.Increment(ref failCalls) == 1) throw new HttpRequestException("503");
                    return Task.FromResult("ok");
                }),
            ],
        };
        Assert.Null(await failSvc.Translate("retry", "en", "zh-CN", TranslationService.Kind.Draft));
        Assert.Equal(0, failSvc.CacheCount);
    }

    [Fact]
    public async Task TranslationService_AiCacheDistinguishesSameCountDifferentGlossaryAndAvoidsDoubleSnapshot()
    {
        var aiCalls = 0;
        var prompts = new ConcurrentQueue<string>();
        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            prompts.Enqueue(body);
            var n = Interlocked.Increment(ref aiCalls);
            var payload = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = $"ai-reply-{n}" }, finish_reason = "stop" } },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
        }));
        var ai = new AiClient(http)
        {
            Provider = () => new AiProvider
            {
                Id = "ollama-glossary-hash",
                Preset = "ollama",
                Name = "Ollama",
                BaseUrl = "https://glossary-hash.invalid/v1",
                Model = "qwen",
            },
        };

        var glossaryReads = 0;
        IReadOnlyList<string> currentGlossary = ["Alice", "EchoNote"];
        var svc = new TranslationService(ai)
        {
            Glossary = () =>
            {
                Interlocked.Increment(ref glossaryReads);
                return currentGlossary;
            },
        };

        // Meeting A: 2 glossary entries ["Alice", "EchoNote"] -> calls AI once and reads Glossary once (no TOCTOU).
        Assert.Equal("ai-reply-1", await svc.Translate("Let us review the milestone.", "en", "zh-CN", TranslationService.Kind.Sentence));
        Assert.Equal(1, aiCalls);
        Assert.Equal(1, glossaryReads);

        // Same meeting & glossary content -> cache hit (no extra AI call).
        Assert.Equal("ai-reply-1", await svc.Translate("Let us review the milestone.", "en", "zh-CN", TranslationService.Kind.Sentence));
        Assert.Equal(1, aiCalls);

        // Meeting B: SAME Count (2) but DIFFERENT terms ["Bob", "QwenASR"] -> MUST NOT hit Meeting A's cached reply.
        currentGlossary = ["Bob", "QwenASR"];
        Assert.Equal("ai-reply-2", await svc.Translate("Let us review the milestone.", "en", "zh-CN", TranslationService.Kind.Sentence));
        Assert.Equal(2, aiCalls);
        Assert.Equal(3, glossaryReads);

        var captured = prompts.ToArray();
        Assert.Equal(2, captured.Length);
        Assert.Contains("Alice; EchoNote", captured[0]);
        Assert.Contains("Bob; QwenASR", captured[1]);
    }

    [Fact]
    public void Speakers_SetNameMergeVoiceAndPutIncrementNotesVersionEvenOnInPlaceDictWrites()
    {
        var s = new Session
        {
            Id = "notes-ver-test",
            StartedAt = DateTime.UtcNow,
            Lines =
            [
                new TranscriptLine { Id = "l1", T = 1, Speaker = "them", Voice = 0, Src = "First speaker says hello world." },
                new TranscriptLine { Id = "l2", T = 2, Speaker = "them", Voice = 0, Src = "First speaker continues talking." },
                new TranscriptLine { Id = "l3", T = 3, Speaker = "them", Voice = 1, Src = "Second speaker responds now." },
                new TranscriptLine { Id = "l4", T = 4, Speaker = "them", Voice = 1, Src = "Second speaker wraps up." },
                new TranscriptLine { Id = "l5", T = 5, Speaker = "them", Voice = 2, Src = "Third speaker joins meeting." },
                new TranscriptLine { Id = "l6", T = 6, Speaker = "them", Voice = 2, Src = "Third speaker asks question." },
            ],
            VoiceNames = new Dictionary<string, string>(),
            VoiceGuesses = new Dictionary<string, VoiceGuess>(),
        };

        var v0 = s.NotesVersion;
        SpeakerLabels.SetName(s, 0, "Alice");
        Assert.True(s.NotesVersion > v0);

        // Second in-place overwrite in existing VoiceNames dictionary must still increment NotesVersion.
        var v1 = s.NotesVersion;
        SpeakerLabels.SetName(s, 0, "Alice Chen");
        Assert.True(s.NotesVersion > v1);

        // In-place guess write in existing VoiceGuesses dictionary must increment NotesVersion.
        var v2 = s.NotesVersion;
        SpeakerNameGuess.Put(s, 2, new VoiceGuess("Carol", "00:05 “Third speaker”"));
        Assert.True(s.NotesVersion > v2);

        // MergeVoice must increment NotesVersion even when Notes is null.
        var v3 = s.NotesVersion;
        SpeakerLabels.MergeVoice(s, 1, 0);
        Assert.True(s.NotesVersion > v3);
    }

    // =========================================================================
    // 4. MeetingController.TranslateDraft concurrency & 2.5 s timeout
    // =========================================================================

    [Fact]
    public async Task MeetingController_TranslateDraft_RunsEndedAndGoingConcurrentlyAndHonorsTimeout()
    {
        var store = new SessionStore(Path.Combine(tempDir, "draft-conc"));
        var settings = new AppSettings { TranslationOn = true, Target = "zh-CN", SpeakerVoices = false };
        var ai = new AiClient();

        // Barrier that only releases once BOTH ended and going enter Translate concurrently.
        var entered = 0;
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = new TranslationService(ai)
        {
            Catalog =
            [
                FakeEngine("barrier", async (text, ct) =>
                {
                    if (Interlocked.Increment(ref entered) >= 2) bothEntered.TrySetResult();
                    await bothEntered.Task.WaitAsync(ct);
                    return "译[" + text.Trim() + "]";
                }),
            ],
        };

        using var listen = new ListenEngine(null!, new ModelStore(Path.Combine(tempDir, "models-draft")));
        var controller = new MeetingController(settings, store, translator, new NotesEngine(ai, store), listen, () => ["zh-CN"])
        {
            DraftMinInterval = TimeSpan.Zero,
        };
        var translated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.SubtitleChanged += sub =>
        {
            if (sub.PartialTranslation.Contains("译[One more. Two more.]", StringComparison.Ordinal)
                && sub.PartialTranslation.Contains("译[Three]", StringComparison.Ordinal))
                translated.TrySetResult(sub.PartialTranslation);
        };

        controller.Start(new PushAudioSource(), automaticNotes: false);
        // StableDraft.EndedUpTo("One more. Two more. Three") splits into ended="One more. Two more." and going=" Three".
        controller.OnPartial("One more. Two more. Three", "en");

        var combined = await translated.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("译[One more. Two more.]", combined);
        Assert.Contains("译[Three]", combined);
        controller.Stop();

        // Timeout check: stalling engine cancels within DraftTimeout without resting the engine or sticking DraftInFlight.
        var stallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stallTranslator = new TranslationService(ai)
        {
            Catalog =
            [
                FakeEngine("stall", async (_, ct) =>
                {
                    stallStarted.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    return "too-late";
                }),
            ],
        };
        using var listen2 = new ListenEngine(null!, new ModelStore(Path.Combine(tempDir, "models-draft2")));
        var controller2 = new MeetingController(settings, store, stallTranslator, new NotesEngine(ai, store), listen2, () => ["zh-CN"])
        {
            DraftMinInterval = TimeSpan.Zero,
            DraftTimeout = TimeSpan.FromMilliseconds(150),
        };
        controller2.Start(new PushAudioSource(), automaticNotes: false);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        controller2.OnPartial("Stalling partial sentence", "en");
        await stallStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (controller2.DraftInFlight && DateTime.UtcNow < deadline)
            await Task.Delay(15);
        sw.Stop();

        Assert.False(controller2.DraftInFlight);
        Assert.False(stallTranslator.MachineResting);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected fast draft timeout, took {sw.ElapsedMilliseconds} ms");
        controller2.Stop();
    }

#if WINDOWS
    // =========================================================================
    // 5. QwenInstallation.VerifyAsync cache & tamper detection + QwenWorkerPool
    // =========================================================================

    [Fact]
    public async Task QwenInstallation_VerifyAsync_CachesUnchangedFilesAndDetectsLengthOrMtimeTampering()
    {
        QwenInstallation.ClearVerifyCache();
        var root = Directory.CreateDirectory(Path.Combine(tempDir, "qwen-verify")).FullName;
        var scripts = Directory.CreateDirectory(Path.Combine(root, ".venv", "Scripts")).FullName;
        var weights = Directory.CreateDirectory(Path.Combine(root, "models", "Qwen3-ASR-1.7B")).FullName;
        var pyPath = Path.Combine(scripts, "python.exe");
        var cfgPath = Path.Combine(weights, "config.json");

        var pyBytes = Encoding.UTF8.GetBytes("fake-python-binary-v1");
        var cfgBytes = Encoding.UTF8.GetBytes("""{"model":"qwen3-asr"}""");
        await File.WriteAllBytesAsync(pyPath, pyBytes);
        await File.WriteAllBytesAsync(cfgPath, cfgBytes);

        var manifest = new Dictionary<string, string>
        {
            ["python.exe"] = Convert.ToHexString(SHA256.HashData(pyBytes)),
            ["config.json"] = Convert.ToHexString(SHA256.HashData(cfgBytes)),
        };

        var install = new QwenInstallation(pyPath, weights);
        var hashed = new ConcurrentBag<string>();

        // 1. First verification hashes every file.
        await install.VerifyAsync(manifest, hashed.Add, CancellationToken.None);
        Assert.Equal(2, hashed.Count);

        // 2. Second verification on identical files skips SHA-256 recomputation completely.
        await install.VerifyAsync(manifest, hashed.Add, CancellationToken.None);
        Assert.Equal(2, hashed.Count);

        // 3. Modifying file length immediately forces re-hash and rejects tampered content.
        await File.WriteAllBytesAsync(cfgPath, Encoding.UTF8.GetBytes("""{"model":"qwen3-asr","tampered":true}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => install.VerifyAsync(manifest, hashed.Add, CancellationToken.None));
        Assert.True(hashed.Count >= 3);

        // 4. Restore valid file, populate cache, then tamper with SAME length + bumped mtime.
        await File.WriteAllBytesAsync(cfgPath, cfgBytes);
        var originalMtime = File.GetLastWriteTimeUtc(cfgPath);
        await install.VerifyAsync(manifest, hashed.Add, CancellationToken.None);
        var countBeforeSameLenTamper = hashed.Count;

        var sameLenTampered = Encoding.UTF8.GetBytes("""{"model":"EVIL3-asr"}""");
        Assert.Equal(cfgBytes.Length, sameLenTampered.Length);
        await File.WriteAllBytesAsync(cfgPath, sameLenTampered);
        File.SetLastWriteTimeUtc(cfgPath, originalMtime.AddSeconds(5));

        await Assert.ThrowsAsync<InvalidOperationException>(() => install.VerifyAsync(manifest, hashed.Add, CancellationToken.None));
        Assert.True(hashed.Count > countBeforeSameLenTamper);

        // 5. Restore valid file, verify cached, then ClearVerifyCache forces full re-hash.
        await File.WriteAllBytesAsync(cfgPath, cfgBytes);
        await install.VerifyAsync(manifest, hashed.Add, CancellationToken.None);
        var countBeforeClear = hashed.Count;
        QwenInstallation.ClearVerifyCache();
        await install.VerifyAsync(manifest, hashed.Add, CancellationToken.None);
        Assert.Equal(countBeforeClear + 2, hashed.Count);
    }

    private sealed class FakeQwenWorker(Func<float[], CancellationToken, Recognized>? onRecognize = null) : IQwenWorker
    {
        public AsrModel Model => AsrModel.Qwen3Import;
        public bool IsRemote => false;
        public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }
        public bool IsAlive => !Disposed && !IsFaulted && !ExternalExit;
        public bool IsFaulted { get; private set; }
        public bool Disposed { get; private set; }
        public bool ExternalExit { get; set; }
        public int RecognizeCalls { get; private set; }

        public void MarkFaulted() => IsFaulted = true;
        public Recognized Recognize(float[] samples) => Recognize(samples, CancellationToken.None);

        public Recognized Recognize(float[] samples, CancellationToken callToken)
        {
            RecognizeCalls++;
            callToken.ThrowIfCancellationRequested();
            return onRecognize != null ? onRecognize(samples, callToken) : new Recognized("ok", "en");
        }

        public void Dispose() => Disposed = true;
        public void Dispose(int gracefulWaitMs) => Disposed = true;
    }

    [Fact]
    public async Task QwenWorkerPool_ReusesWarmWorkerReleasesAfterIdleAndCleansUpOnSwitchFaultOrCancel()
    {
        var installA = new QwenInstallation(Path.Combine(tempDir, "a", "python.exe"), Path.Combine(tempDir, "a", "weights"));
        var installB = new QwenInstallation(Path.Combine(tempDir, "b", "python.exe"), Path.Combine(tempDir, "b", "weights"));
        var created = new List<FakeQwenWorker>();
        Func<float[], CancellationToken, Recognized>? nextBehavior = null;

        var pool = new QwenWorkerPool(
            TimeSpan.FromMilliseconds(140),
            (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var w = new FakeQwenWorker(nextBehavior);
                created.Add(w);
                return Task.FromResult<IQwenWorker>(w);
            });

        // 1. First import starts worker 0 and returns it warm to the pool.
        using (var lease1 = await pool.AcquireAsync(installA, CancellationToken.None))
        {
            Assert.Equal("ok", lease1.Recognize(new float[1600]).Text);
            lease1.MarkReusable();
        }
        Assert.Single(created);
        Assert.False(created[0].Disposed);
        Assert.True(pool.HasIdleWorker);

        // 2. Second import on same installation reuses worker 0 (no cold start).
        using (var lease2 = await pool.AcquireAsync(installA, CancellationToken.None))
        {
            Assert.Equal("ok", lease2.Recognize(new float[1600]).Text);
            lease2.MarkReusable();
        }
        Assert.Single(created);
        Assert.Equal(2, created[0].RecognizeCalls);

        // 3. Idle timeout automatically disposes worker 0 and releases VRAM.
        var waitUntil = DateTime.UtcNow.AddSeconds(2);
        while (!created[0].Disposed && DateTime.UtcNow < waitUntil)
            await Task.Delay(20);
        Assert.True(created[0].Disposed);
        Assert.False(pool.HasIdleWorker);

        // 4. Switching installation directory immediately disposes idle worker for installA before starting installB.
        using (var lease3 = await pool.AcquireAsync(installA, CancellationToken.None))
            lease3.MarkReusable();
        Assert.Equal(2, created.Count);
        Assert.False(created[1].Disposed);

        using (var lease4 = await pool.AcquireAsync(installB, CancellationToken.None))
        {
            Assert.True(created[1].Disposed);
            lease4.MarkReusable();
        }
        Assert.Equal(3, created.Count);

        // 5. GpuBusyException during Recognize immediately invalidates and disposes the worker (never pooled).
        pool.EvictIdle();
        Assert.True(created[2].Disposed);
        nextBehavior = (_, _) => throw new GpuBusyException("OOM");
        using (var lease5 = await pool.AcquireAsync(installA, CancellationToken.None))
        {
            Assert.Throws<GpuBusyException>(() => lease5.Recognize(new float[1600]));
        }
        Assert.True(created[3].Disposed);
        Assert.True(created[3].IsFaulted);
        Assert.False(pool.HasIdleWorker);

        // 6. Cancellation during Recognize immediately invalidates and disposes the worker (never pooled).
        nextBehavior = null;
        using var cts = new CancellationTokenSource();
        using (var lease6 = await pool.AcquireAsync(installA, cts.Token))
        {
            cts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => lease6.Recognize(new float[1600]));
        }
        Assert.True(created[4].Disposed);
        Assert.False(pool.HasIdleWorker);

        // 7. Shutdown disposes any idle worker cleanly.
        using (var lease7 = await pool.AcquireAsync(installA, CancellationToken.None))
            lease7.MarkReusable();
        Assert.True(pool.HasIdleWorker);
        pool.Shutdown();
        Assert.True(created[5].Disposed);
        Assert.False(pool.HasIdleWorker);
    }

    private static async Task<IQwenWorker> DelayedCancelableFactoryAsync(
        TaskCompletionSource entered, TaskCompletionSource cancelled, CancellationToken ct)
    {
        entered.TrySetResult();
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled.TrySetResult();
            throw;
        }
        return new FakeQwenWorker();
    }

    [Fact]
    public async Task QwenWorkerPool_ShutdownImmediatelyCancelsColdStartingFactory()
    {
        var install = new QwenInstallation(Path.Combine(tempDir, "cold", "python.exe"), Path.Combine(tempDir, "cold", "weights"));
        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var pool = new QwenWorkerPool(
            TimeSpan.FromMinutes(3),
            (_, ct) => DelayedCancelableFactoryAsync(factoryEntered, factoryCancelled, ct));

        var acquireTask = pool.AcquireAsync(install, CancellationToken.None);
        await factoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));

        pool.Shutdown();

        await factoryCancelled.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquireTask.WaitAsync(TimeSpan.FromSeconds(15)));
    }
#endif
}
