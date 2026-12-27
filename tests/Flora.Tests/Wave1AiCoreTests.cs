using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flora.Speech;
using Xunit;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class Wave1AiCoreTests : IDisposable
{
    private readonly string tempDir = Directory.CreateTempSubdirectory("flora-w1-core-").FullName;
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    private readonly InMemoryKeyStore keyStore = new();

    public Wave1AiCoreTests()
    {
        AIKey.Backend = keyStore;
        AiClient.ClearParamFallbacksForTest();
    }

    public void Dispose()
    {
        AIKey.Backend = originalBackend;
        AiClient.ClearParamFallbacksForTest();
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    private AiProvider MakeProvider(string id, string preset = "openai", string model = "gpt-6.3-astra",
        string baseUrl = "https://w1-core-test.invalid/v1")
    {
        var p = new AiProvider
        {
            Id = id,
            Preset = preset,
            Name = preset,
            BaseUrl = baseUrl,
            Model = model,
        };
        AIKey.Save(p.Id, "sk-wave1-core-test");
        return p;
    }

    private static HttpResponseMessage JsonCompletion(string content, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content }, finish_reason = "stop" } },
            }), Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage SseCompletion(string content) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content }, finish_reason = "stop" } } })
                + "\n\ndata: [DONE]\n\n",
                Encoding.UTF8, "text/event-stream"),
        };

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class InMemoryKeyStore : IKeyStore
    {
        private readonly ConcurrentDictionary<string, string> keys = new(StringComparer.Ordinal);
        public string? Read(string providerId) => keys.TryGetValue(providerId, out var k) ? k : null;
        public bool Save(string providerId, string key) { keys[providerId] = key; return true; }
        public void Remove(string providerId) => keys.TryRemove(providerId, out _);
    }

    private sealed class StubRecognizer(bool isRemote, bool canDecodeSubsegments = true) : ISpeechRecognizer
    {
        public int RecognizeCalls { get; private set; }
        public AsrModel Model => AsrModel.SenseVoice;
        public bool IsRemote => isRemote;
        public bool CanDecodeSubsegments => canDecodeSubsegments;
        public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }

        public Recognized Recognize(float[] samples)
        {
            RecognizeCalls++;
            return new Recognized("hello world speaker turn test", "en");
        }

        public void Dispose() { }
    }

    private static MachineEngine FakeMt(string id, Func<string, string> run) =>
        new(id, id, (code, _) => code, (text, _, _, _) => Task.FromResult(run(text)));

    // =========================================================================
    // 1. [P0 Bug] ListenEngine remote ASR turn-split guard
    // =========================================================================

    [Fact]
    public void ListenEngine_RemoteAsr_NeverTriggersTurnSplitOrDuplicateRecognizeCalls()
    {
        // Even if a mock remote recognizer reports CanDecodeSubsegments=true, ListenEngine guards !IsRemote.
        var remoteRec = new StubRecognizer(isRemote: true, canDecodeSubsegments: true);
        using var remoteEngine = new ListenEngine(remoteRec, new ModelStore(Path.Combine(tempDir, "m1")));
        var turnCalls = 0;
        remoteEngine.Turns = (samples, _) =>
        {
            turnCalls++;
            return [samples.Length / 2];
        };

        // 5 seconds of audio (>= 2 * TurnFinder.MinSentence).
        var fiveSec = new float[Recognizer.SampleRate * 5];
        Assert.True(remoteEngine.FinishForTest(fiveSec));
        Assert.Equal(0, turnCalls);
        Assert.Equal(1, remoteRec.RecognizeCalls);

        // RemoteAsrRecognizer itself also reports CanDecodeSubsegments == false.
        ISpeechRecognizer realRemote = new RemoteAsrRecognizer(new RemoteAsrSettings());
        Assert.True(realRemote.IsRemote);
        Assert.False(realRemote.CanDecodeSubsegments);
        realRemote.Dispose();

        // Local SenseVoice recognizer still splits turns as expected.
        var localRec = new StubRecognizer(isRemote: false, canDecodeSubsegments: true);
        using var localEngine = new ListenEngine(localRec, new ModelStore(Path.Combine(tempDir, "m2")));
        var localTurnCalls = 0;
        localEngine.Turns = (samples, _) =>
        {
            localTurnCalls++;
            return [samples.Length / 2];
        };
        Assert.True(localEngine.FinishForTest(fiveSec));
        Assert.Equal(1, localTurnCalls);
        Assert.Equal(3, localRec.RecognizeCalls); // 1 whole + 2 subsegments
    }

    // =========================================================================
    // 2. [P0 Bug] InboxAutomation respects session.TemplateId & fallback
    // =========================================================================

    [Fact]
    public async Task InboxAutomation_RespectsSessionTemplateIdAndDefaultFallback()
    {
        var inboxDir = Path.Combine(tempDir, "inbox-tpl");
        var store = new SessionStore(Path.Combine(inboxDir, "sessions"));
        var provider = MakeProvider("inbox-tpl-p", preset: "custom", model: "test-model");
        var prompts = new List<string>();

        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
            prompts.Add(body["messages"]![0]!["content"]!.GetValue<string>());
            return JsonCompletion("""
                {"title":"Weekly Sync","summary":"Progress reviewed.","progress":[{"text":"Done","evidence":["L1"]}],
                 "next":[],"risks":[],"conclusions":[],"todos":[]}
                """);
        }));
        var ai = new AiClient(http) { Provider = () => provider };
        var automation = new InboxAutomation(inboxDir) { DefaultTemplateId = "requirements" };
        automation.Authorize(AiClient.TargetId(provider), []);

        // Session with explicit TemplateId = "weekly"
        var weeklySession = new Session
        {
            StartedAt = DateTime.UtcNow.AddMinutes(-30),
            EndedAt = DateTime.UtcNow,
            TemplateId = "weekly",
            Lines = [new() { Id = "l1", T = 1, Src = "本周完成了支付联调。" }],
        };
        var idWeekly = store.Import(weeklySession);
        automation.Enqueue(idWeekly, weeklySession);

        // Session without TemplateId -> uses DefaultTemplateId ("requirements")
        var defaultSession = new Session
        {
            StartedAt = DateTime.UtcNow.AddMinutes(-20),
            EndedAt = DateTime.UtcNow,
            TemplateId = null,
            Lines = [new() { Id = "l2", T = 1, Src = "需求评审确认首期范围。" }],
        };
        var idDefault = store.Import(defaultSession);
        automation.Enqueue(idDefault, defaultSession);

        Assert.True(await automation.RunNextAsync(store, ai, _ => true, () => "English", default));
        Assert.True(await automation.RunNextAsync(store, ai, _ => true, () => "English", default));

        Assert.Equal(2, prompts.Count);
        Assert.Contains("\"progress\": [", prompts[0]);
        Assert.Contains("\"risks\": [", prompts[0]);
        Assert.Equal("weekly", store.Snapshot(idWeekly)!.TemplateId);
        Assert.Equal("weekly", store.Snapshot(idWeekly)!.Notes!.TemplateId);

        Assert.Contains("\"confirmed\": [", prompts[1]);
        Assert.Contains("\"open\": [", prompts[1]);
        Assert.Equal("requirements", store.Snapshot(idDefault)!.TemplateId);
        Assert.Equal("requirements", store.Snapshot(idDefault)!.Notes!.TemplateId);
    }

    // =========================================================================
    // 3. [P0 Bug] MeetingQa sliding 2-gram (stride=1) + BM25 IDF weighting
    // =========================================================================

    [Fact]
    public void MeetingQa_ExtractKeywordsUsesStride1AndBm25IdfRanksRareMatchesHigher()
    {
        // Previously i += 2 split "该接口超时了" into ["该接", "口超", "时了"], missing both "接口" and "超时"!
        var kw = MeetingQa.ExtractKeywords("该接口超时了");
        Assert.Contains("接口", kw);
        Assert.Contains("超时", kw);

        // Long Chinese phrase beyond 12 chars keeps trailing bigrams.
        var longKw = MeetingQa.ExtractKeywords("请问昨天评审会里确认的数据库主从切换窗口是多少分钟");
        Assert.Contains("切换", longKw);
        Assert.Contains("窗口", longKw);

        // Single-session >42K char transcript: BM25 IDF picks the rare "熔断阈值" line over ubiquitous "项目进度" lines.
        var session = new Session
        {
            Id = "bm25-single",
            Title = "长会测试",
            StartedAt = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc),
            Lines = [],
        };
        for (var i = 0; i < 650; i++)
        {
            var text = i == 320
                ? "我们决定把网关熔断阈值设成500毫秒，避免级联故障。"
                : $"第{i}条常规汇报：项目进度正常推进，大家继续跟进项目进度和常规排期安排，暂无异常阻塞事项说明。";
            session.Lines.Add(new TranscriptLine { Id = $"l-{i}", T = i * 5, Src = text });
        }

        var ctx = MeetingQa.BuildSingleContext(session, "项目进度里的熔断阈值是多少？", null, SpeakerDisplayMode.Name);
        Assert.Contains("熔断阈值设成500毫秒", ctx);

        // Group Q&A: meeting mentioning rare "熔断阈值" beats 10 meetings repeating common "项目进度".
        var sessions = new List<Session>();
        for (var i = 0; i < 10; i++)
        {
            sessions.Add(new Session
            {
                Id = $"g-{i}",
                Title = $"项目进度例会 {i}",
                StartedAt = new DateTime(2026, 12, 1 + i, 9, 0, 0, DateTimeKind.Utc),
                Lines = [new() { Id = "a", T = 1, Src = "项目进度一切正常，项目进度按计划推进。" }],
            });
        }
        sessions.Add(new Session
        {
            Id = "g-target",
            Title = "稳定性专题",
            StartedAt = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc), // oldest date!
            Lines = [new() { Id = "t", T = 1, Src = "确认网关熔断阈值为500ms。" }],
        });

        var groupCtx = MeetingQa.BuildGroupContext(sessions, "核心组", "项目进度中的熔断阈值怎么定？", null, SpeakerDisplayMode.Name);
        Assert.Contains("稳定性专题", groupCtx);
        Assert.Contains("500ms", groupCtx);
    }

    // =========================================================================
    // 4. [P0 Stability] Resilient JSON parsing across all 6 consumers
    // =========================================================================

    [Fact]
    public async Task ResilientJsonParsing_HandlesFencesRepairNewlinesAndSkipsMalformedItems()
    {
        // CoachBrief: fenced JSON + newline in focus + missing optional risk/question + null need.
        var tail = CoachTranscript.Capture([new TranscriptLine { Id = "c1", T = 10, Speaker = "them", Src = "预算压缩到十万。" }]);
        var brief = tail.Parse("""
            ```json
            {"evidence": 1, "focus": "预算压缩\n到十万", "need": null, "reply": "我们可以先做\n核心模块。",}
            ```
            """);
        Assert.NotNull(brief);
        Assert.Equal("预算压缩 到十万", brief!.Focus);
        Assert.Equal("我们可以先做 核心模块。", brief.Reply);
        Assert.Equal("", brief.Need);
        Assert.Equal("", brief.Risk);
        Assert.Equal("", brief.Question);

        // CoachProgress: structured [L#] ledger + skips malformed item + folds newlines.
        var ledger = CoachTranscript.ReadCompact("""
            ```json
            {"ledger":[
                {"type":"decision","line":"L12","text":"超时改为\n3000ms"},
                {"type":"commitment","line":"15","text":"周五前交付压测报告"},
                {"type":"fact","line":"L9","text":""},
                "malformed"
            ]}
            ```
            """);
        Assert.Equal("[决定][L12] 超时改为 3000ms；[承诺][L15] 周五前交付压测报告", ledger);
        Assert.DoesNotContain('\n', ledger);

        // CoachProgress legacy {"focus": "...\n..."} still works and folds newlines.
        Assert.Equal("第一行 第二行", CoachTranscript.ReadCompact("```json\n{\"focus\":\"第一行\\n第二行\"}\n```"));

        // DeveloperBrief: fenced JSON + newline in text + 1 malformed item skipped while valid item kept.
        var session = new Session
        {
            Id = "dev-resilient",
            Title = "需求会",
            StartedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            EndedAt = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc),
            Lines = [new() { Id = "1", T = 10, Speaker = "them", Src = "上线灰度开关。" }],
        };
        var devBrief = new DeveloperBrief(session);
        var doc = await devBrief.GenerateAsync((_, _) => Task.FromResult("""
            ```json
            {"items":[
                {"kind":"invalid_kind","text":"bad","lines":[1]},
                {"kind":"task","text":"实现灰度开关\n支持按比例放量","lines":[1],}
            ]}
            ```
            """), "Chinese", () => true, default);
        Assert.Contains("实现灰度开关 支持按比例放量", doc);
        Assert.DoesNotContain("invalid_kind", doc);

        // ConversationTimeline: fenced JSON + newline in text + >5 refs clamped + 1 bad item skipped.
        var points = ConversationTimeline.Parse("""
            ```json
            {"points":[
                {"text":"bad ref","lines":[99]},
                {"text":"第一点\n补充说明","lines":[1,2,3,4,5,6],}
            ]}
            ```
            """, count: 6);
        var pt = Assert.Single(points);
        Assert.Equal("第一点 补充说明", pt.Text);
        Assert.Equal([1, 2, 3, 4, 5], pt.Lines);

        // SpeakerNameGuess: fenced JSON + trailing comma + skips malformed entry.
        var spkSession = new Session
        {
            Id = "spk-res",
            Lines =
            [
                new() { Id = "1", T = 1, Speaker = "them", Voice = 1, Src = "我是张明，大家好。" },
                new() { Id = "2", T = 3, Speaker = "them", Voice = 1, Src = "今天主要讨论架构升级。" },
            ],
        };
        var guesses = SpeakerNameGuess.Parse("""
            ```json
            {"speakers":[{"speaker":"bad","name":"X","evidence":"L1"},{"speaker":1,"name":"张明\n","evidence":"L1",}]}
            ```
            """, spkSession);
        Assert.Equal("张明", Assert.Single(guesses).Value.Name);

        // GlossaryAiCheck: fenced JSON + trailing comma + malformed entry skipped.
        var fixes = GlossaryAiCheck.Corrections("""
            ```json
            {"words":[{"n":"oops","misheard":true},{"n":1,"misheard":true,},{"n":2,"misheard":false}]}
            ```
            """, [("犯成", "帆船"), ("反弹", "访谈")]);
        Assert.Equal([("犯成", "帆船")], fixes!.Select(f => (f.From, f.To)));
    }

    // =========================================================================
    // 5. [P0 Stability] response_format 400 auto-downgrade cache & json_schema whitelist
    // =========================================================================

    [Fact]
    public async Task AiClient_JsonSchemaWhitelistAndResponseFormat400DowngradeCache()
    {
        // A. Whitelist: OpenAI sends json_schema for ChatStructured; DeepSeek/custom keep json_object; Notes keeps json_object.
        var sentTypes = new List<(string Preset, string? RfType)>();
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            var rfType = body["response_format"]?["type"]?.GetValue<string>();
            sentTypes.Add((req.RequestUri!.Host, rfType));
            return JsonCompletion("""{"words":[]}""");
        })))
        {
            var openai = MakeProvider("rf-oa", "openai", "gpt-6.3-astra", "https://oa.invalid/v1");
            var aiOpenAi = new AiClient(http) { Provider = () => openai };
            await aiOpenAi.ChatStructured("sys", "usr", AiClient.Priority.Notes, AiJsonSchemas.GlossaryAiCheck);
            await aiOpenAi.Chat("sys", "usr", AiClient.Priority.Notes, json: true); // dynamic Notes -> json_object

            var deepseek = MakeProvider("rf-ds", "deepseek", "deepseek-chat", "https://ds.invalid/v1");
            var aiDs = new AiClient(http) { Provider = () => deepseek };
            await aiDs.ChatStructured("sys", "usr", AiClient.Priority.Notes, AiJsonSchemas.GlossaryAiCheck);

            Assert.Equal("json_schema", sentTypes[0].RfType);
            Assert.Equal("json_object", sentTypes[1].RfType);
            Assert.Equal("json_object", sentTypes[2].RfType);
        }

        // B. Full 2-step downgrade cascade: json_schema (400) -> json_object (400) -> strip (200), then cached!
        AiClient.ClearParamFallbacksForTest();
        var cascadeBodies = new List<JsonObject>();
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            cascadeBodies.Add(body);
            if (body["response_format"] is JsonObject rf)
            {
                var t = rf["type"]?.GetValue<string>();
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        error = new { message = $"Unsupported response_format type: {t}", param = "response_format" },
                    }), Encoding.UTF8, "application/json"),
                };
            }
            return JsonCompletion("""{"points":[]}""");
        })))
        {
            var p = MakeProvider("rf-cascade", "openai", "gpt-6.3-astra", "https://relay-strip.invalid/v1");
            var ai = new AiClient(http) { Provider = () => p };

            Assert.Equal("""{"points":[]}""", await ai.ChatStructured("s", "u", AiClient.Priority.Interactive, AiJsonSchemas.ConversationTimeline));
            Assert.Equal(3, cascadeBodies.Count);
            Assert.Equal("json_schema", cascadeBodies[0]["response_format"]?["type"]?.GetValue<string>());
            Assert.Equal("json_object", cascadeBodies[1]["response_format"]?["type"]?.GetValue<string>());
            Assert.False(cascadeBodies[2].ContainsKey("response_format"));

            // Next call uses cached Strip level directly in 1 request!
            Assert.Equal("""{"points":[]}""", await ai.ChatStructured("s", "u", AiClient.Priority.Interactive, AiJsonSchemas.ConversationTimeline));
            Assert.Equal(4, cascadeBodies.Count);
            Assert.False(cascadeBodies[3].ContainsKey("response_format"));
        }

        // C. 1-step downgrade: json_schema (400) -> json_object (200), cached as JsonObjectOnly!
        AiClient.ClearParamFallbacksForTest();
        var oneStepBodies = new List<JsonObject>();
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            oneStepBodies.Add(body);
            if (body["response_format"]?["type"]?.GetValue<string>() == "json_schema")
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"json_schema is not supported on this gateway"}}""",
                        Encoding.UTF8, "application/json"),
                };
            }
            return JsonCompletion("""{"words":[]}""");
        })))
        {
            var p = MakeProvider("rf-onestep", "openai", "gpt-6.3-astra", "https://relay-obj.invalid/v1");
            var ai = new AiClient(http) { Provider = () => p };

            await ai.ChatStructured("s", "u", AiClient.Priority.Notes, AiJsonSchemas.GlossaryAiCheck);
            Assert.Equal(2, oneStepBodies.Count);
            Assert.Equal("json_schema", oneStepBodies[0]["response_format"]?["type"]?.GetValue<string>());
            Assert.Equal("json_object", oneStepBodies[1]["response_format"]?["type"]?.GetValue<string>());

            // Cached: goes straight to json_object in 1 request.
            await ai.ChatStructured("s", "u", AiClient.Priority.Notes, AiJsonSchemas.GlossaryAiCheck);
            Assert.Equal(3, oneStepBodies.Count);
            Assert.Equal("json_object", oneStepBodies[2]["response_format"]?["type"]?.GetValue<string>());
        }
    }

    // =========================================================================
    // 6. [P0 Cost] Prompt Caching prefix layout across CoachBrief, Notes, Timeline
    // =========================================================================

    [Fact]
    public void PromptCaching_StablePrefixesPrecedingDynamicStateAcrossCoachNotesAndTimeline()
    {
        // A. CoachBrief: previousFocus moved AFTER static rules, schema, and ProjectContext.
        var note = new ProjectNote("n1", "g1", MemoryKind.Decision, "首期支持安卓与桌面双端", "src", DateTime.UtcNow);
        var l1 = new TranscriptLine { Id = "1", T = 10, Speaker = "them", Src = "第一段需求" };
        var l2 = new TranscriptLine { Id = "2", T = 20, Speaker = "them", Src = "第二段补充" };
        var t1 = CoachTranscript.Capture([l1]);
        var t2 = CoachTranscript.Capture([l1, l2]);
        var cp1 = t1.Prompt("Simplified Chinese", manual: false, [note], delta: t1.All, previousFocus: "旧重点A");
        var cp2 = t2.Prompt("Simplified Chinese", manual: false, [note], delta: t2.All, previousFocus: "全新更新后的累计重点B");

        var ctxIdx = cp1.IndexOf("首期支持安卓与桌面双端", StringComparison.Ordinal);
        var prevIdx = cp1.IndexOf("上次重点 JSON", StringComparison.Ordinal);
        Assert.True(ctxIdx > 0 && prevIdx > ctxIdx, "ProjectContext must come BEFORE dynamic previousFocus");
        Assert.Equal(cp1[..prevIdx], cp2[..prevIdx]);

        // B. NotesPrompt: from=0/live, from=1/live, and from=2/final all share identical static prefix through Rules.
        var start = new DateTime(2026, 12, 1, 14, 0, 0, DateTimeKind.Local);
        var lines = new List<TranscriptLine>
        {
            new() { Id = "1", T = 5, Src = "第一句" },
            new() { Id = "2", T = 15, Src = "第二句" },
            new() { Id = "3", T = 25, Src = "第三句" },
        };
        var n0 = NotesPrompt.Build(new MeetingNotes(), lines, 0, "Simplified Chinese", final: false, meetingStart: start);
        var n1 = NotesPrompt.Build(new MeetingNotes { Summary = "S1", Covered = 1 }, lines, 1, "Simplified Chinese", final: false, meetingStart: start);
        var n2 = NotesPrompt.Build(new MeetingNotes { Summary = "S2", Covered = 2 }, lines, 2, "Simplified Chinese", final: true, meetingStart: start);
        var nFullFinal = NotesPrompt.Build(new MeetingNotes(), lines, 0, "Simplified Chinese", final: true, meetingStart: start);

        var endOfRules = n0.IndexOf("No markdown, no text outside the JSON.", StringComparison.Ordinal);
        Assert.True(endOfRules > 500);
        Assert.Equal(n0[..endOfRules], n1[..endOfRules]);
        Assert.Equal(n0[..endOfRules], n2[..endOfRules]);
        Assert.Equal(n0[..endOfRules], nFullFinal[..endOfRules]);

        // C. ConversationTimeline: stable rows serialized BEFORE dynamic question.
        ConversationLine[] rows =
        [
            new(new Evidence("k1", EvidenceKind.Quote, new DateTime(2026, 12, 1, 10, 0, 0), "评审会", "确认周五上线"), "张三"),
            new(new Evidence("k2", EvidenceKind.Message, new DateTime(2026, 12, 2, 11, 0, 0), "群聊", "推迟到下周一"), "李四"),
        ];
        var tp1 = ConversationTimeline.Prompt(rows, "什么时候上线？", "Simplified Chinese");
        var tp2 = ConversationTimeline.Prompt(rows, "谁提议推迟的？", "Simplified Chinese");
        var rowsIdx = tp1.IndexOf("\"rows\":", StringComparison.Ordinal);
        var qIdx = tp1.IndexOf("\"question\":", StringComparison.Ordinal);
        Assert.True(rowsIdx > 0 && qIdx > rowsIdx, "rows must precede question for prefix caching");
        Assert.Equal(tp1[..qIdx], tp2[..qIdx]);
    }

    // =========================================================================
    // 7. [P0 Cost] SpeakerNamer skip FromLibrary + keep refuted + focused window + zero-alloc Substantive
    // =========================================================================

    [Fact]
    public async Task SpeakerNamer_SkipsLibraryMatchedKeepsRefutedChannelAndUsesFocusedWindow()
    {
        var storeDir = Path.Combine(tempDir, "spk-namer");
        var store = new SessionStore(storeDir);

        // Case 1: All voices resolved via VoiceNames or FromLibrary -> 0 AI calls!
        var sResolved = store.Begin();
        store.Mutate(sResolved.Id, s =>
        {
            s.Lines.Add(new() { Id = "1", T = 1, Speaker = "them", Voice = 0, Src = "大家好我是王总，欢迎各位参加会议。" });
            s.Lines.Add(new() { Id = "2", T = 3, Speaker = "them", Voice = 0, Src = "我们直接进入今天的主题讨论。" });
            s.Lines.Add(new() { Id = "3", T = 5, Speaker = "them", Voice = 1, Src = "好的王总，我来汇报后端进度。" });
            s.Lines.Add(new() { Id = "4", T = 7, Speaker = "them", Voice = 1, Src = "目前核心接口已经联调完毕。" });
            s.VoiceNames = new() { ["0"] = "王总" };
            s.VoiceGuesses = new() { ["1"] = new VoiceGuess("李工", "声纹库自动识别") };
        });

        var apiCalls = 0;
        var sentBodies = new List<JsonObject>();
        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            Interlocked.Increment(ref apiCalls);
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            lock (sentBodies) sentBodies.Add(body);
            // Return an ungrounded/refuted guess for speaker 1 (evidence L1 has voice 0, far from voice 1).
            return JsonCompletion("""{"speakers":[{"speaker":2,"name":"旧错名","evidence":"L1"}]}""");
        }));
        var provider = MakeProvider("spk-p", "openai", "gpt-6.3-astra");
        var ai = new AiClient(http) { Provider = () => provider };
        var namer = new SpeakerNamer(ai, store);

        namer.Guess(sResolved.Id, force: true);
        await Task.Delay(150);
        Assert.Equal(0, apiCalls);

        // Case 2: Ordinary AI guess (FromLibrary == false) is NOT skipped, and refuted channel removes it!
        var sRefute = store.Begin();
        store.Mutate(sRefute.Id, s =>
        {
            s.Lines.Add(new() { Id = "r1", T = 1, Speaker = "them", Voice = 0, Src = "大家好，今天开产品复盘会。" });
            s.Lines.Add(new() { Id = "r2", T = 2, Speaker = "them", Voice = 0, Src = "先回顾一下第一季度的核心指标。" });
            s.Lines.Add(new() { Id = "r3", T = 3, Speaker = "them", Voice = 0, Src = "日活稳步增长，留存率有所提升。" });
            s.Lines.Add(new() { Id = "r4", T = 4, Speaker = "them", Voice = 0, Src = "接下来看技术债和稳定性情况。" });
            s.Lines.Add(new() { Id = "r5", T = 5, Speaker = "them", Voice = 1, Src = "后端监控大盘目前一切正常。" });
            s.Lines.Add(new() { Id = "r6", T = 6, Speaker = "them", Voice = 1, Src = "延迟比上个月下降了百分之三十。" });
            s.VoiceNames = new() { ["0"] = "主持人" };
            s.VoiceGuesses = new() { ["1"] = new VoiceGuess("旧错名", "00:01 “误判”") };
        });

        var doneTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        namer.Guessed += sid => doneTcs.TrySetResult(sid);
        namer.Guess(sRefute.Id, force: true);
        await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, apiCalls);
        Assert.Equal("low", sentBodies[0]["reasoning_effort"]?.GetValue<string>());
        Assert.Equal("json_schema", sentBodies[0]["response_format"]?["type"]?.GetValue<string>());
        Assert.False(store.Snapshot(sRefute.Id)!.VoiceGuesses!.ContainsKey("1"));

        // Case 3: Focused compact window on 400-line meeting shrinks prompt dramatically while keeping canonical L#.
        var longSession = new Session { Id = "long-400", Lines = [] };
        for (var i = 0; i < 400; i++)
        {
            var voice = i % 2;
            var text = i == 200
                ? "下面有请陈总来介绍一下这个新方案。"
                : $"第{i + 1}句常规讨论内容，不涉及自我介绍。";
            longSession.Lines.Add(new TranscriptLine { Id = $"ln-{i}", T = i * 3, Speaker = "them", Voice = voice, Src = text });
        }
        longSession.VoiceNames = new() { ["0"] = "主持人" }; // voice 1 is unnamed

        var compact = SpeakerNameGuess.Content(longSession)!;
        var emittedLines = compact.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(l => l.StartsWith("[L", StringComparison.Ordinal));
        // 5 first lines of voice 1 + 13 lines around L201 (L195..L207) = <= 18 lines instead of 400!
        Assert.InRange(emittedLines, 10, 30);
        Assert.Contains("[L201 ", compact);
        Assert.Contains("[L195 ", compact);
        Assert.Contains("[L207 ", compact);
        Assert.DoesNotContain("[L350 ", compact);

        // Read resolves L201 accurately back to longSession.Lines[200]!
        var parsed = SpeakerNameGuess.Parse("""{"speakers":[{"speaker":2,"name":"陈总","evidence":"L201"}]}""", longSession, SpeakerNameGuess.DefaultKeywords);
        Assert.Equal("陈总", parsed[1].Name);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   \t\n ", false)]
    [InlineData("123 456 789", false)]
    [InlineData("Yeah.", false)]
    [InlineData("Okay, sounds good", true)]
    [InlineData("好的好", false)]
    [InlineData("我们周四上线", true)]
    [InlineData("ありがとう", true)]
    [InlineData("안녕하세요", true)]
    public void SpeakerLabels_Substantive_ZeroAllocMatchesExactRules(string text, bool expected)
    {
        Assert.Equal(expected, SpeakerLabels.Substantive(text));
    }

    // =========================================================================
    // 8. [P0 TTFT & Quality] Explicit reasoning routing, DescribeImageAsync retry,
    //    DeveloperBrief speaker/concurrency/dedup, Translator draft reuse
    // =========================================================================

    [Fact]
    public async Task ExplicitReasoningRouting_OverridesTimeoutHeuristicAcrossTasks()
    {
        var efforts = new List<(string Label, string? Effort)>();
        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            var isStream = body["stream"]?.GetValue<bool>() == true;
            var effort = body["reasoning_effort"]?.GetValue<string>();
            efforts.Add((body["messages"]![1]!["content"]!.GetValue<string>(), effort));
            if (isStream) return SseCompletion("流式回答");
            if (body["response_format"] != null) return JsonCompletion("""{"words":[],"items":[{"kind":"goal","text":"目标","lines":[1]}]}""");
            return JsonCompletion("回答");
        }));

        var provider = MakeProvider("tier-route", "openai", "gpt-6.3-astra");
        var ai = new AiClient(http) { Provider = () => provider };

        var session = new Session
        {
            Id = "route-s",
            Title = "路由测试",
            StartedAt = DateTime.UtcNow.AddMinutes(-10),
            EndedAt = DateTime.UtcNow,
            Lines = [new() { Id = "1", T = 1, Src = "测试接口性能。" }],
        };

        // MeetingQa (timeout=90s) -> explicit Low!
        await MeetingQa.AskSessionAsync(ai, session, "性能怎么样？");
        await MeetingQa.AskSessionStreamAsync(ai, session, "再说一遍");

        // GlossaryAiCheck.CheckAsync -> explicit Low!
        await GlossaryAiCheck.CheckAsync(ai, "测试犯成", [("犯成", "帆船")], [new GlossaryTerm { Text = "帆船" }]);

        // DeveloperBrief -> explicit Medium!
        var dev = new DeveloperBrief(session);
        await dev.GenerateAsync(ai, AiClient.TargetId(provider)!, "Chinese", () => true, default);

        // Explicit Medium even on a short 5s timeout overrides timeout<=15s heuristic!
        await ai.Chat("sys", "explicit-medium", AiClient.Priority.Interactive, timeout: TimeSpan.FromSeconds(5), reasoning: AiClient.ReasoningHint.Medium);

        Assert.Equal(["low", "low", "low", "medium", "medium"], efforts.Select(x => x.Effort).ToArray());
    }

    [Fact]
    public async Task DescribeImageAsync_Retries429And503AndFailsSoftlyOn400()
    {
        var provider = MakeProvider("vision-retry", "custom", "vision-model");

        // 429 (Retry-After: 0 -> 0.5s) then 503 then 200 -> succeeds on 3rd attempt.
        var attempts = 0;
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            var n = Interlocked.Increment(ref attempts);
            if (n == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(r);
            }
            if (n == 2) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(JsonCompletion("架构图核心要点：双活网关"));
        })))
        {
            var ai = new AiClient(http) { Provider = () => provider };
            var caption = await ai.DescribeImageAsync([1, 2, 3, 4]);
            Assert.Equal("架构图核心要点：双活网关", caption);
            Assert.Equal(3, attempts);
            Assert.Equal(0, ai.InFlight);
        }

        // 400 (text-only model rejects image_url) -> fails immediately without retrying.
        var badCalls = 0;
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            Interlocked.Increment(ref badCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"message":"image_url not supported"}}""", Encoding.UTF8, "application/json"),
            });
        })))
        {
            var ai = new AiClient(http) { Provider = () => provider };
            Assert.Null(await ai.DescribeImageAsync([1, 2, 3]));
            Assert.Equal(1, badCalls);
            Assert.Equal(0, ai.InFlight);
        }
    }

    [Fact]
    public async Task DeveloperBrief_IncludesSpeakerRunsWith2WayConcurrencyAndDeduplicatesAcrossBatches()
    {
        var session = new Session
        {
            Id = "dev-upg",
            Title = "跨批评审",
            StartedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
            EndedAt = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
            VoiceNames = new() { ["1"] = "客户王经理" },
            Lines =
            [
                new() { Id = "1", T = 10, Speaker = "them", Voice = 1, Src = "要求支持导出 PDF。" + new string('甲', 23980) },
                new() { Id = "2", T = 20, Speaker = "them", Voice = 1, Src = "再次确认需要支持导出 PDF。" + new string('乙', 23980) },
                new() { Id = "3", T = 30, Speaker = "me", Src = "我们承诺周五前完成 PDF 导出。" },
            ],
        };
        var brief = new DeveloperBrief(session);
        Assert.Equal(3, brief.BatchCount);

        var prompts = new ConcurrentBag<string>();
        var active = 0;
        var peak = 0;
        var markdown = await brief.GenerateAsync(async (prompt, ct) =>
        {
            prompts.Add(prompt);
            var cur = Interlocked.Increment(ref active);
            while (true)
            {
                var p = Volatile.Read(ref peak);
                if (cur <= p || Interlocked.CompareExchange(ref peak, cur, p) == p) break;
            }
            await Task.Delay(40, ct);
            Interlocked.Decrement(ref active);

            if (prompt.Contains("要求支持导出 PDF"))
                return """{"items":[{"kind":"confirmed","text":"支持导出 PDF。","lines":[1]}]}""";
            if (prompt.Contains("再次确认需要支持导出 PDF"))
                return """{"items":[{"kind":"confirmed","text":"支持导出 PDF","lines":[2]}]}""";
            return """{"items":[{"kind":"commitment","text":"周五前完成 PDF 导出","lines":[3]}]}""";
        }, "Chinese", () => true, default);

        Assert.Equal(2, peak);
        var allPrompts = string.Join("\n", prompts);
        Assert.Contains("\"speaker\":\"客户王经理\"", allPrompts);
        Assert.Contains("\"speaker\":\"我方\"", allPrompts);

        // Cross-batch dedup collapsed the two identical "支持导出 PDF" claims into 1 bullet merging L1, L2!
        var bulletMatches = markdown.Split('\n')
            .Count(l => l.TrimStart().StartsWith("- 支持导出 PDF", StringComparison.Ordinal));
        Assert.Equal(1, bulletMatches);
        Assert.Contains("L1, L2", markdown);
        Assert.Contains("周五前完成 PDF 导出", markdown);
    }

    [Fact]
    public async Task Translator_ReusesHighCoverageDraftAndRefinesWhenGlossaryNeedsUpdate()
    {
        var aiCalls = 0;
        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            var n = Interlocked.Increment(ref aiCalls);
            return Task.FromResult(JsonCompletion($"AI翻译结果{n}"));
        }));
        var provider = MakeProvider("tr-reuse", "custom", "fast-model");
        var ai = new AiClient(http) { Provider = () => provider };
        var svc = new TranslationService(ai)
        {
            Machine = () => "fake-mt",
            Catalog = [FakeMt("fake-mt", text => text.Contains("tomorrow") ? "明天" : "我们今天讨论发布计划")],
        };

        // 1. Draft translates prefix (covers >85% of final sentence) -> Sentence with `shown` reuses it with 0 AI calls!
        var draft = await svc.Translate("We discuss the release plan today", "en", "zh-CN", TranslationService.Kind.Draft);
        Assert.Equal("我们今天讨论发布计划", draft);
        var final = await svc.Translate("We discuss the release plan today.", "en", "zh-CN", TranslationService.Kind.Sentence, shown: draft);
        Assert.Equal("我们今天讨论发布计划", final);
        Assert.Equal(0, aiCalls);

        // 2. Prefix draft + AddMissing tail combined into `shown` also reuses without AI call.
        var tailDraft = await svc.Translate("tomorrow", "en", "zh-CN", TranslationService.Kind.Draft);
        var combinedShown = draft + tailDraft;
        var finalWithTail = await svc.Translate("We discuss the release plan today tomorrow.", "en", "zh-CN", TranslationService.Kind.Sentence, shown: combinedShown);
        Assert.Equal(combinedShown, finalWithTail);
        Assert.Equal(0, aiCalls);

        // 3. Low draft coverage (<85%) still triggers AI refinement.
        var lowCov = await svc.Translate("We discuss the release plan today and also review all security audits in detail.",
            "en", "zh-CN", TranslationService.Kind.Sentence, shown: draft);
        Assert.Equal("AI翻译结果1", lowCov);
        Assert.Equal(1, aiCalls);

        // 4. Unmet fixed user glossary translation forces AI refinement even at 100% coverage!
        var glossary = new Glossary(Path.Combine(tempDir, "tr-glossary.json"));
        glossary.Save(new GlossaryTerm { Text = "release plan", Translations = new() { ["zh-cn"] = "上线总案" } });
        svc.Terms = glossary;
        var withGlossary = await svc.Translate("We discuss the release plan today.", "en", "zh-CN", TranslationService.Kind.Sentence, shown: draft);
        Assert.Equal("AI翻译结果2", withGlossary);
        Assert.Equal(2, aiCalls);
    }

    // =========================================================================
    // 9. [P1 Long Meeting Fidelity] NotesBatch token chunking + overlap + merge cap, NoteRetention IDs & fuzzy dedup
    // =========================================================================

    [Fact]
    public async Task NotesBatch_TokenBudgetOverlapContextAndMergeBudgetCapWorkTogether()
    {
        // A. Token estimator differentiates CJK (~0.75 tok/char) vs ASCII (~0.25 tok/char).
        var cjkTokens = NotesBatch.EstimateTokens(new string('中', 12000));
        var asciiTokens = NotesBatch.EstimateTokens(new string('a', 12000));
        Assert.True(cjkTokens >= 8500 && cjkTokens <= 9500);
        Assert.True(asciiTokens >= 2800 && asciiTokens <= 3200);
        Assert.True(cjkTokens > asciiTokens * 2);

        // B. Multi-sentence CJK transcript splits by token budget and carries up to 5 context_only overlap lines!
        var lines = Enumerable.Range(0, 320).Select(i => new TranscriptLine
        {
            Id = $"l-{i}",
            T = i * 5,
            Src = $"第{i + 1}条会议发言讨论系统架构优化和性能压测指标确认细节内容。{new string('稳', 40)}",
        }).ToList();

        var leafPrompts = new List<string>();
        var mergePrompts = new List<string>();
        await NotesBatch.Generate(lines, "Simplified Chinese", null, NoteTemplates.BuiltIn[0], DateTime.UtcNow, prompt =>
        {
            Assert.True(prompt.Length <= NotesBatch.MaxPromptChars);
            if (prompt.Contains("Ordered partial notes (JSON)"))
            {
                lock (mergePrompts) mergePrompts.Add(prompt);
            }
            else
            {
                lock (leafPrompts) leafPrompts.Add(prompt);
            }
            return Task.FromResult("""{"summary":"会议总结正常。","todos":[{"text":"完成压测","evidence":["L1"]}]}""");
        });

        Assert.True(leafPrompts.Count >= 2, $"Expected CJK token budget to split into >=2 chunks, got {leafPrompts.Count}");
        Assert.Contains(leafPrompts, p => p.Contains("[context_only"));
        Assert.NotEmpty(mergePrompts);

        // C. Oversized merge inputs (>48K chars) get compacted cleanly instead of blowing context window!
        var hugeMergeInputs = new List<string>();
        var hugeLines = new List<TranscriptLine>
        {
            new() { Id = "h1", T = 1, Src = new string('a', 18000) },
            new() { Id = "h2", T = 2, Src = new string('b', 18000) },
        };
        await NotesBatch.Generate(hugeLines, "English", null, NoteTemplates.BuiltIn[0], DateTime.UtcNow, prompt =>
        {
            if (prompt.Contains("Ordered partial notes (JSON)"))
            {
                lock (hugeMergeInputs) hugeMergeInputs.Add(prompt);
                return Task.FromResult("""{"summary":"Merged summary"}""");
            }
            // Return 30,000-char raw JSON per leaf (2 * 30K = 60K > MaxMergeInputChars 48K) with compact content + padding whitespace.
            var padded = "{\"summary\":\"Leaf summary\",\"todos\":[{\"text\":\"Ship v4\",\"evidence\":[\"L1\"]}]" + new string(' ', 29900) + "}";
            return Task.FromResult(padded);
        });
        var mergePrompt = Assert.Single(hugeMergeInputs);
        Assert.True(mergePrompt.Length <= NotesBatch.MaxMergeInputChars + 6000);
        Assert.Contains("Ship v4", mergePrompt);
    }

    [Fact]
    public void NoteRetention_ResolvesShortIdsNormalizesDriftAndDeduplicatesParaphrasesSafely()
    {
        var lines = new List<TranscriptLine>
        {
            new() { Id = "1", T = 10, Src = "支付超时先定为5000ms。" },
            new() { Id = "2", T = 20, Src = "取消下午茶安排，支付超时改为3000ms。" },
            new() { Id = "3", T = 30, Src = "周一提交报告。" },
        };
        var prior = new MeetingNotes
        {
            Summary = "初版",
            Conclusions = [new NoteItem { Text = "支付超时定为 5000ms。", Sources = [1] }],
            Todos =
            [
                new NoteItem { Text = "安排下午茶", Owner = "张三", Sources = [1] },
                new NoteItem { Text = "周一提交报告", Owner = "李四", Sources = [3] },
                new NoteItem { Text = "任务 1", Sources = [1] },
            ],
            Topics =
            [
                new NoteTopic
                {
                    Title = "网关", Start = 10,
                    Points = ["超时默认 5000ms"],
                    PointSources = [[1]],
                }
            ],
        };

        // Compact includes deterministic short IDs D1, T1, P1.1.
        var compact = NotesPrompt.Compact(prior, NoteTemplates.BuiltIn[0]);
        Assert.Contains("\"id\":\"D1\"", compact);
        Assert.Contains("\"id\":\"T1\"", compact);
        Assert.Contains("\"id\":\"P1.1\"", compact);

        // Next update:
        // - Replaces D1 by short ID, cancels T1 by short ID, replaces P1.1 by short ID
        // - Echoes "周一提交报告。" with trailing period (normalized dedup!)
        // - Adds same-evidence paraphrase of "支付超时定为 3000ms"
        // - Adds "任务 2" (different digit -> MUST NOT dedup with "任务 1"!)
        var next = new MeetingNotes
        {
            Summary = "终版",
            Conclusions =
            [
                new NoteItem { Text = "支付超时改为 3000ms", Sources = [2] },
                new NoteItem { Text = "支付超时改为3000ms。", Sources = [2] },
            ],
            Todos =
            [
                new NoteItem { Text = "周一提交报告。", Owner = "李四", Sources = [3] },
                new NoteItem { Text = "任务 2", Sources = [3] },
            ],
            Topics =
            [
                new NoteTopic
                {
                    Title = "网关", Start = 10,
                    Points = ["超时调整为 3000ms"],
                    PointSources = [[2]],
                }
            ],
        };
        next.Revisions.Add(new NoteRevision("conclusions", "replace", "D1", "支付超时改为 3000ms", 1, "支付超时改为3000ms"));
        next.Revisions.Add(new NoteRevision("todos", "cancel", "T1", "", 1, "取消下午茶安排"));
        next.Revisions.Add(new NoteRevision("topics", "replace", "P1.1", "超时调整为 3000ms", 1, "支付超时改为3000ms"));

        var changed = NoteRetention.Apply(prior, next, lines, [1, 2]);
        Assert.True(changed);
        Assert.Single(next.Conclusions);
        Assert.Equal("支付超时改为 3000ms", next.Conclusions[0].Text);
        Assert.Equal(["周一提交报告", "任务 1", "任务 2"], next.Todos.Select(t => t.Text).ToArray());
        Assert.Equal(["超时调整为 3000ms"], next.Topics.Single().Points);
    }

    // =========================================================================
    // 10. [P1 Speech & Glossary] RemoteAsr prompt, Glossary mixed/translit, VoiceClusterer margin + weighting
    // =========================================================================

    [Fact]
    public async Task RemoteAsr_InjectsActiveGlossaryPromptForOpenAiOnlyAndOmitsWhenEmpty()
    {
        using var server = TestHttpListener.Start(out var prefix);
        var root = prefix.TrimEnd('/');
        var seenBodies = new List<string>();

        var serveTask = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                var ctx = await server.GetContextAsync();
                using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                    seenBodies.Add(await sr.ReadToEndAsync());
                var reply = Encoding.UTF8.GetBytes("""{"text":"ok","language":"zh"}""");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = reply.Length;
                await ctx.Response.OutputStream.WriteAsync(reply);
                ctx.Response.Close();
            }
        });

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var speech = new float[Recognizer.SampleRate / 2];
        for (var i = 0; i < speech.Length; i++) speech[i] = 0.1f * MathF.Sin(i * 0.1f);

        var openAiCfg = new RemoteAsrSettings
        {
            Provider = RemoteAsrPresets.OpenAi,
            Protocol = RemoteAsrProtocols.OpenAi,
            BaseUrl = root + "/v1",
            Model = "whisper-1",
            FallbackToLocal = false,
        };
        var glossary = new Glossary(Path.Combine(tempDir, "asr-glossary.json"));
        for (var i = 1; i <= 50; i++)
            glossary.Save(new GlossaryTerm { Text = $"Term{i:D2}" });

        // 1. OpenAI with active glossary -> sends prompt capped at 40 terms!
        using (var recWithTerms = new RemoteAsrRecognizer(openAiCfg, keyReader: () => "sk-oa", httpClient: http)
        {
            PromptTerms = () => glossary.ActivePromptTerms(),
        })
        {
            Assert.Equal("ok", recWithTerms.Recognize(speech).Text);
        }

        // 2. OpenAI without glossary terms -> omits prompt field completely!
        using (var recNoTerms = new RemoteAsrRecognizer(openAiCfg, keyReader: () => "sk-oa", httpClient: http)
        {
            PromptTerms = () => [],
        })
        {
            Assert.Equal("ok", recNoTerms.Recognize(speech).Text);
        }

        // 3. DeepSeek protocol -> never sends OpenAI prompt field even if PromptTerms is set!
        var dsCfg = new RemoteAsrSettings
        {
            Provider = RemoteAsrPresets.DeepSeek,
            Protocol = RemoteAsrProtocols.DeepSeek,
            BaseUrl = root,
            FallbackToLocal = false,
        };
        using (var recDs = new RemoteAsrRecognizer(dsCfg, keyReader: () => "sk-ds", httpClient: http)
        {
            PromptTerms = () => ["Kubernetes", "Redis"],
        })
        {
            Assert.Equal("ok", recDs.Recognize(speech).Text);
        }

        await serveTask;

        Assert.Matches("name=\"?prompt\"?", seenBodies[0]);
        Assert.Contains("Term01", seenBodies[0]);
        Assert.Contains("Term40", seenBodies[0]);
        Assert.DoesNotContain("Term41", seenBodies[0]);

        Assert.DoesNotMatch("name=\"?prompt\"?", seenBodies[1]);
        Assert.DoesNotMatch("name=\"?prompt\"?", seenBodies[2]);
    }

    [Fact]
    public void Glossary_SupportsMixedCjkEnglishSpaceCaseToleranceAndTransliterations()
    {
        var g = new Glossary(Path.Combine(tempDir, "mixed-glossary.json"));
        g.Save(new GlossaryTerm { Text = "AI参谋" });
        g.Save(new GlossaryTerm { Text = "K8s集群" });
        g.Save(new GlossaryTerm { Text = "MCP协议" });
        g.Save(new GlossaryTerm { Text = "GitHub" });
        g.Save(new GlossaryTerm { Text = "Kubernetes" });
        g.Save(new GlossaryTerm { Text = "Redis" });
        g.Save(new GlossaryTerm { Text = "API" });
        g.Save(new GlossaryTerm { Text = "Docker", ExactOnly = true }); // ExactOnly must NOT transliterate!

        // Mixed CJK+English case + optional space tolerance
        Assert.Equal("打开AI参谋查看建议", g.Fix("打开ai 参谋查看建议"));
        Assert.Equal("部署到K8s集群上", g.Fix("部署到k8s 集群上"));
        Assert.Equal("接入MCP协议", g.Fix("接入mcp 协议"));

        // Mixed CJK+English pinyin correction on the Han suffix
        Assert.Equal("升级K8s集群配置", g.Fix("升级k8s集裙配置"));
        Assert.Equal("支持MCP协议", g.Fix("支持mcp协义"));

        // English split-space normalization & whole-word boundary preservation
        Assert.Equal("推送到GitHub仓库", g.Fix("推送到git hub仓库"));
        Assert.Equal("a rapid fix for APIs and API", g.Fix("a rapid fix for APIs and api"));

        // Built-in transliterations for active English terms (!ExactOnly)
        Assert.Equal("集群跑在Kubernetes和Redis上", g.Fix("集群跑在库伯内蒂斯和瑞迪斯上"));
        // ExactOnly term does not auto-transliterate
        Assert.Equal("使用道克尔容器", g.Fix("使用道克尔容器"));

        // Suspects include mixed-term near-sound & English edit-distance-1 words
        Assert.Contains(("k8s集权", "K8s集群"), g.Suspects("重启k8s集权节点", null));
        Assert.Contains(("GitHab", "GitHub"), g.Suspects("Push to GitHab repo", null));
    }

    [Fact]
    public void VoiceClusterer_AppliesMarginGateAndDurationWeightedCentroids()
    {
        static float[] Vec(float x, float y)
        {
            var n = MathF.Sqrt(x * x + y * y);
            return [x / n, y / n];
        }

        // A. Margin gate: ambiguous utterance nearly equidistant between voice 0 and voice 1 returns null
        //    and must not pollute either centroid!
        var c = new VoiceClusterer();
        Assert.Equal(0, c.Label(Vec(1f, 0f), 4.0));
        Assert.Equal(1, c.Label(Vec(0f, 1f), 4.0));
        var before0 = (float[])c.Sums[0].Clone();
        var before1 = (float[])c.Sums[1].Clone();

        // cos with voice 0 ≈ 0.721, cos with voice 1 ≈ 0.693 => both >= 0.55, margin = 0.028 < 0.06 -> ABSTAIN!
        var ambiguous = Vec(0.721f, 0.693f);
        Assert.Null(c.Label(ambiguous, 2.5));
        Assert.Equal(before0, c.Sums[0]);
        Assert.Equal(before1, c.Sums[1]);

        // Clearly closer utterance (cos with voice 0 ≈ 0.80, cos with voice 1 ≈ 0.60, margin = 0.20 >= 0.06) -> joins 0!
        Assert.Equal(0, c.Label(Vec(0.80f, 0.60f), 3.0));

        // B. Duration-weighted centroid: an 8s monologue dominates over a 0.6s noisy short clip!
        var weighted = new VoiceClusterer();
        Assert.Equal(0, weighted.Label(Vec(1f, 0f), 8.0)); // weight 4.0
        Assert.Equal(0, weighted.Label(Vec(0.7f, 0.714f), 0.6)); // short noisy clip joining -> tiny weight 0.15
        // Centroid stays heavily anchored near (1, 0): cosine with (1, 0) > 0.995!
        var sum = weighted.Sums[0];
        var cosWithAnchor = sum[0] / MathF.Sqrt(sum[0] * sum[0] + sum[1] * sum[1]);
        Assert.True(cosWithAnchor > 0.995f, $"Expected duration-weighted centroid to resist 0.6s drift, got cos={cosWithAnchor:F4}");
    }
}
