using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flora.Audio;
using Flora.Speech;
using Xunit;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class Wave41ModuleBTests : IDisposable
{
    private readonly string origRoaming = Paths.Roaming;
    private readonly string origLocal = Paths.Local;
    private readonly IKeyStore? origKeyStore = AIKey.Backend;
    private readonly string tempRoot;
    private readonly string roamingDir;
    private readonly string localDir;

    public Wave41ModuleBTests()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), $"flora-w41-b-{Guid.NewGuid():N}");
        roamingDir = Path.Combine(tempRoot, "roaming");
        localDir = Path.Combine(tempRoot, "local");
        Directory.CreateDirectory(roamingDir);
        Directory.CreateDirectory(localDir);
        Paths.Roaming = roamingDir;
        Paths.Local = localDir;
        AiClient.ClearParamFallbacksForTest();
    }

    public void Dispose()
    {
        AiClient.ClearParamFallbacksForTest();
        AIKey.Backend = origKeyStore;
        Paths.Roaming = origRoaming;
        Paths.Local = origLocal;
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(tempRoot, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class TestBAppModel(AppModelOptions options) : AppModelBase(options)
    {
        public override void Ui(Action action) => action();
        public void TriggerScheduleAudioPrune(int delaySeconds = 10) => ScheduleAudioPrune(delaySeconds);

        public ISpeechRecognizer CallCreateSpeechRecognizer(AsrModel model, string lang, int threads, bool useRemote) =>
            CreateSpeechRecognizer(model, lang, threads, useRemote);

        public Task<Recognized?> CallRefineLineAsync(float[] samples, CancellationToken ct) =>
            RefineLineAsync(samples, ct);

        public Task<List<LineFix>?> CallCheckLine(string text) => CheckLine(text);
    }

    private sealed class MemoryKeyStore : IKeyStore
    {
        private readonly Dictionary<string, string> map = new(StringComparer.Ordinal);
        public string? Read(string id) => map.GetValueOrDefault(id);
        public bool Save(string id, string key) { map[id] = key; return true; }
        public void Remove(string id) => map.Remove(id);
    }

    private sealed class CapturingHttpHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = null;
            if (request.Content != null)
                body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add((request.Method, request.RequestUri!, body));
            return respond(request, body);
        }
    }

    private TestBAppModel CreateModel(
        string name,
        AppSettings? settings = null,
        AiClient? ai = null,
        TimeSpan? audioPruneDelay = null)
    {
        var baseDir = SubDir(name);
        var store = new SessionStore(Path.Combine(baseDir, "Sessions"));
        var models = new ModelStore(Path.Combine(baseDir, "models"));
        var glossary = new Glossary(Path.Combine(baseDir, "glossary.json"));
        var voices = new VoiceLibrary(Path.Combine(baseDir, "voice-library.json"));
        return new TestBAppModel(new AppModelOptions
        {
            Settings = settings ?? new AppSettings(),
            Store = store,
            Models = models,
            Ai = ai ?? new AiClient(),
            Glossary = glossary,
            Voices = voices,
            MyTemplates = [],
            ProfileDir = baseDir,
            AudioPruneDelay = audioPruneDelay,
        });
    }

    private static void WriteToneWav(string path, double seconds = 0.6, int sampleRate = 16000)
    {
        var frames = (int)Math.Round(seconds * sampleRate);
        var samples = new float[frames];
        for (var i = 0; i < frames; i++)
            samples[i] = 0.25f * MathF.Sin(2f * MathF.PI * 330f * i / sampleRate);
        using var writer = new Pcm16WavWriter(path, sampleRate);
        writer.Write(samples);
    }

    private static float[] MakeSpeechSamples(double seconds = 0.5, int sampleRate = 16000)
    {
        var samples = new float[(int)Math.Round(seconds * sampleRate)];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = 0.15f * MathF.Sin(2f * MathF.PI * 220f * i / sampleRate);
        return samples;
    }

    private static Dictionary<string, string> ParseMultipartFields(string rawBody)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var firstBreak = rawBody.IndexOf('\n');
        if (firstBreak <= 0) return result;
        var boundary = rawBody[..firstBreak].TrimEnd('\r');
        if (!boundary.StartsWith("--", StringComparison.Ordinal)) return result;

        var parts = rawBody.Split(boundary, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part.StartsWith("--", StringComparison.Ordinal)) continue;
            var sep = part.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var sepLen = 4;
            if (sep < 0)
            {
                sep = part.IndexOf("\n\n", StringComparison.Ordinal);
                sepLen = 2;
            }
            if (sep < 0) continue;

            var headers = part[..sep];
            if (headers.Contains("filename=", StringComparison.OrdinalIgnoreCase)) continue;
            var m = System.Text.RegularExpressions.Regex.Match(
                headers,
                @"\bname=""?([^"";\r\n]+)""?",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            var fieldName = m.Groups[1].Value.Trim();
            var value = part[(sep + sepLen)..].TrimEnd('\r', '\n');
            result[fieldName] = value;
        }
        return result;
    }

    // =========================================================================
    // B1. SessionStore index.json lifecycle, cold warm-up, & corrupt healing
    // =========================================================================

    [Fact]
    public void SessionStore_IndexJson_LifecycleColdStartAndCorruptFallbackHealing()
    {
        var storeDir = SubDir("b1-index-store");
        var indexPath = Path.Combine(storeDir, "index.json");
        var t0 = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);

        string mergedId;
        var store1 = new SessionStore(storeDir);

        // 1. Begin -> Mutate -> End automatically generates/updates index.json without calling SaveIndex().
        var s1 = store1.Begin();
        store1.Mutate(s1.Id, x =>
        {
            x.StartedAt = t0;
            x.Title = "第一场评审";
            x.Renamed = true;
            x.Lines.Add(new TranscriptLine { Id = "l1", T = 5, Speaker = "them", Src = "核心议题一" });
        });
        store1.End(t0.AddMinutes(5));
        Assert.True(File.Exists(indexPath));
        var afterEnd1 = SessionStore.TryReadIndex(storeDir);
        Assert.NotNull(afterEnd1);
        Assert.Contains(afterEnd1!, e => e.Id == s1.Id && e.Title == "第一场评审" && e.LineCount == 1);

        // 2. MergeSessions automatically updates index.json (replaces sources with merged session).
        var s2 = store1.Begin();
        store1.Mutate(s2.Id, x =>
        {
            x.StartedAt = t0.AddMinutes(10);
            x.Title = "第二场补充";
            x.Renamed = true;
            x.Lines.Add(new TranscriptLine { Id = "l2", T = 5, Speaker = "me", Src = "核心议题二" });
        });
        store1.End(t0.AddMinutes(15));

        var merged = store1.MergeSessions([s1.Id, s2.Id], "合并后纪要");
        mergedId = merged.Id;
        var afterMerge = SessionStore.TryReadIndex(storeDir);
        Assert.NotNull(afterMerge);
        var mergedIdx = Assert.Single(afterMerge!, e => e.Id == mergedId);
        Assert.Equal("合并后纪要", mergedIdx.DisplayTitle);
        Assert.Equal(2, mergedIdx.LineCount);
        Assert.DoesNotContain(afterMerge!, e => e.Id == s1.Id || e.Id == s2.Id);

        // 3. Delete automatically removes deleted meeting from index.json.
        var s3 = store1.Begin();
        store1.Mutate(s3.Id, x =>
        {
            x.StartedAt = t0.AddMinutes(20);
            x.Title = "待删除会议";
            x.Renamed = true;
            x.Lines.Add(new TranscriptLine { Id = "l3", T = 2, Src = "临时内容" });
        });
        store1.End(t0.AddMinutes(22));
        Assert.Contains(SessionStore.TryReadIndex(storeDir)!, e => e.Id == s3.Id);

        store1.Delete(s3.Id);
        var afterDelete = SessionStore.TryReadIndex(storeDir)!;
        Assert.DoesNotContain(afterDelete, e => e.Id == s3.Id);
        Assert.Single(afterDelete);

        // 4. Cold restart reads index.json into InitialIndexSummaries while preserving full Lines.
        var store2 = new SessionStore(storeDir);
        Assert.NotNull(store2.InitialIndexSummaries);
        var warmSummary = Assert.Single(store2.InitialIndexSummaries!);
        Assert.Equal(mergedId, warmSummary.Id);
        Assert.Equal("合并后纪要", warmSummary.DisplayTitle);
        Assert.Equal(2, warmSummary.LineCount);

        var loadedSession = store2.Get(mergedId);
        Assert.NotNull(loadedSession);
        Assert.Equal(["核心议题一", "核心议题二"], loadedSession!.Lines.Select(l => l.Src).ToArray());

        // 5. Corrupt index.json (0-byte, truncated JSON, wrong version) falls back cleanly and self-heals!
        foreach (var corruptContent in new[] { "", "{broken-json", "{\"version\":99,\"entries\":[]}" })
        {
            File.WriteAllText(indexPath, corruptContent);
            var healedStore = new SessionStore(storeDir);
            Assert.Null(healedStore.InitialIndexSummaries);

            var s = healedStore.Get(mergedId);
            Assert.NotNull(s);
            Assert.Equal(2, s!.Lines.Count);

            var repairedIndex = SessionStore.TryReadIndex(storeDir);
            Assert.NotNull(repairedIndex);
            var repairedEntry = Assert.Single(repairedIndex!);
            Assert.Equal(mergedId, repairedEntry.Id);
            Assert.Equal(2, repairedEntry.LineCount);
        }
    }

    // =========================================================================
    // B1. AudioArchive.PruneExpired startup delay & clean cancellation
    // =========================================================================

    [Fact]
    public async Task AppModelBase_ScheduleAudioPrune_DelaysDeletionAndCancelsCleanlyOnShutdown()
    {
        var oldTime = DateTime.UtcNow.AddDays(-40);

        // Case 1: Does not delete at T=0; deletes expired audio after delay elapses.
        var model1 = CreateModel("b1-prune-run", new AppSettings { AudioRetentionDays = 7 },
            audioPruneDelay: TimeSpan.FromMilliseconds(220));
        try
        {
            var s1 = model1.Store.Begin();
            model1.Store.Mutate(s1.Id, x => x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "旧录音" }));
            model1.Store.End(DateTime.UtcNow.AddMinutes(-1));
            var wav1 = Path.Combine(model1.Store.SessionFolder(s1.Id), "audio.wav");
            WriteToneWav(wav1, 0.3);
            File.SetLastWriteTimeUtc(wav1, oldTime);
            model1.Store.SetHasAudio(s1.Id, true);

            model1.TriggerScheduleAudioPrune();
            Assert.True(File.Exists(wav1));
            Assert.True(model1.Store.Snapshot(s1.Id)!.HasAudio);

            await model1.AudioPruneTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(File.Exists(wav1));
            Assert.False(model1.Store.Snapshot(s1.Id)!.HasAudio);
        }
        finally
        {
            model1.ShutdownBase();
        }

        // Case 2: ShutdownBase() before delay expires cancels cleanly and preserves the file.
        var model2 = CreateModel("b1-prune-cancel", new AppSettings { AudioRetentionDays = 7 },
            audioPruneDelay: TimeSpan.FromSeconds(15));
        var s2 = model2.Store.Begin();
        model2.Store.Mutate(s2.Id, x => x.Lines.Add(new TranscriptLine { Id = "l2", T = 1, Src = "取消测试" }));
        model2.Store.End(DateTime.UtcNow.AddMinutes(-1));
        var wav2 = Path.Combine(model2.Store.SessionFolder(s2.Id), "audio.wav");
        WriteToneWav(wav2, 0.3);
        File.SetLastWriteTimeUtc(wav2, oldTime);
        model2.Store.SetHasAudio(s2.Id, true);

        model2.TriggerScheduleAudioPrune();
        Assert.True(File.Exists(wav2));

        model2.ShutdownBase();
        await model2.AudioPruneTask!.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(File.Exists(wav2));
        Assert.True(model2.Store.Snapshot(s2.Id)!.HasAudio);
    }

    // =========================================================================
    // B2. RemoteAsr.PromptTerms production wiring
    // =========================================================================

    [Fact]
    public async Task AppModelBase_RemoteAsr_InjectsGlossaryPromptTermsOnRecognizeAndRefine()
    {
        var keyStore = new MemoryKeyStore();
        AIKey.Backend = keyStore;
        keyStore.Save(RemoteAsrSettings.KeyId, "sk-asr-b2-test");

        using var server = TestHttpListener.Start(out var prefix);
        var capturedBodies = new List<string>();
        var serveTask = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                var ctx = await server.GetContextAsync();
                using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                    capturedBodies.Add(await sr.ReadToEndAsync());
                var reply = Encoding.UTF8.GetBytes("""{"text":"测试远程识别","language":"zh"}""");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = reply.Length;
                await ctx.Response.OutputStream.WriteAsync(reply);
                ctx.Response.Close();
            }
        });

        var settings = new AppSettings
        {
            GlossaryOn = true,
            UseRemoteAsr = true,
            RefineWithRemoteAsr = true,
            RemoteAsr = new RemoteAsrSettings
            {
                Provider = RemoteAsrPresets.OpenAi,
                Protocol = RemoteAsrProtocols.OpenAi,
                BaseUrl = prefix.TrimEnd('/') + "/v1",
                Model = "whisper-1",
                Language = "zh",
                FallbackToLocal = false,
            },
        };

        var model = CreateModel("b2-remote-asr", settings);
        try
        {
            model.Glossary.Save(new GlossaryTerm { Text = "Kubernetes" });
            model.Glossary.Save(new GlossaryTerm { Text = "EchoNote" });
            var speech = MakeSpeechSamples();

            // 1. CreateSpeechRecognizer with GlossaryOn = true injects prompt terms.
            using (var recOn = model.CallCreateSpeechRecognizer(AsrModel.SenseVoice, "zh-CN", 2, useRemote: true))
            {
                var r1 = recOn.Recognize(speech);
                Assert.Equal("测试远程识别", r1.Text);
            }

            // 2. CreateSpeechRecognizer with GlossaryOn = false omits prompt terms.
            model.Settings.GlossaryOn = false;
            using (var recOff = model.CallCreateSpeechRecognizer(AsrModel.SenseVoice, "zh-CN", 2, useRemote: true))
            {
                var r2 = recOff.Recognize(speech);
                Assert.Equal("测试远程识别", r2.Text);
            }

            // 3. RefineLineAsync with GlossaryOn = true (and UseRemoteAsr = false) injects prompt terms.
            model.Settings.UseRemoteAsr = false;
            model.Settings.GlossaryOn = true;
            var refined = await model.CallRefineLineAsync(speech, CancellationToken.None);
            Assert.NotNull(refined);
            Assert.Equal("测试远程识别", refined!.Text);

            await serveTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(3, capturedBodies.Count);

            var fields1 = ParseMultipartFields(capturedBodies[0]);
            Assert.True(fields1.TryGetValue("prompt", out var prompt1));
            Assert.Contains("Kubernetes", prompt1);
            Assert.Contains("EchoNote", prompt1);

            var fields2 = ParseMultipartFields(capturedBodies[1]);
            Assert.False(fields2.ContainsKey("prompt"));

            var fields3 = ParseMultipartFields(capturedBodies[2]);
            Assert.True(fields3.TryGetValue("prompt", out var prompt3));
            Assert.Contains("Kubernetes", prompt3);
            Assert.Contains("EchoNote", prompt3);
        }
        finally
        {
            model.ShutdownBase();
        }
    }

    // =========================================================================
    // B3. LiveCoach ChatStructured & CheckLine ReasoningHint.Low payloads
    // =========================================================================

    [Fact]
    public async Task AppModelBase_LiveCoachAndCheckLine_SendStrictJsonSchemaAndLowReasoning()
    {
        var keyStore = new MemoryKeyStore();
        AIKey.Backend = keyStore;

        var provider = new AiProvider
        {
            Id = "openai-b3",
            Preset = "openai",
            Name = "OpenAI",
            BaseUrl = "https://api.openai.com/v1",
            Model = ProviderPreset.DefaultOpenAiModel,
        };
        keyStore.Save(provider.Id, "sk-openai-b3-test");

        var settings = new AppSettings
        {
            Providers = [provider],
            ActiveProviderId = provider.Id,
            GlossaryOn = true,
            GlossaryAiCheck = true,
        };

        var capturedJsonBodies = new List<JsonObject>();
        using var handler = new CapturingHttpHandler((_, body) =>
        {
            var node = JsonNode.Parse(body!)!.AsObject();
            capturedJsonBodies.Add(node);
            var schemaName = node["response_format"]?["json_schema"]?["name"]?.GetValue<string>();
            var replyContent = schemaName == "glossary_ai_check"
                ? """{"words":[{"n":1,"misheard":true}]}"""
                : """{"evidence":1,"focus":"确认交付日期","need":"对方希望锁定排期","risk":"待确认范围","reply":"我先确认一下验收范围。","question":"范围包含哪些模块？"}""";
            var payload = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = replyContent }, finish_reason = "stop" } },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
        });
        using var http = AiClient.CreateDefaultHttpClient(handler);
        var ai = new AiClient(http);
        var model = CreateModel("b3-ai-wire", settings, ai);
        try
        {
            // 1. LiveCoach routes through ChatStructured -> strict coach_brief json_schema.
            var targetId = AiClient.TargetId(provider)!;
            model.LiveCoach.Context("m-b3-1", false, targetId, "OpenAI · " + provider.Model, false);
            model.LiveCoach.Enable();
            model.LiveCoach.Observe(CoachTranscript.Capture([
                new TranscriptLine { Id = "l1", T = 2, Speaker = "them", Src = "请确认周五前能否交付。" },
            ]));
            await model.LiveCoach.TickAsync(manual: true, prioritizeReply: true);
            Assert.Equal(CoachState.Ready, model.LiveCoach.View.State);
            Assert.Equal("确认交付日期", model.LiveCoach.View.Brief?.Focus);

            // 2. AppModelBase.CheckLine routes through GlossaryAiCheck.CheckAsync -> strict glossary_ai_check + reasoning_effort=low.
            model.Glossary.Save(new GlossaryTerm { Text = "帆船" });
            var fixes = await model.CallCheckLine("今天去坐犯成");
            Assert.NotNull(fixes);
            var fix = Assert.Single(fixes!);
            Assert.Equal("犯成", fix.From);
            Assert.Equal("帆船", fix.To);

            Assert.Equal(2, capturedJsonBodies.Count);

            var coachReq = capturedJsonBodies[0];
            Assert.Equal("json_schema", coachReq["response_format"]?["type"]?.GetValue<string>());
            Assert.Equal("coach_brief", coachReq["response_format"]?["json_schema"]?["name"]?.GetValue<string>());
            Assert.True(coachReq["response_format"]?["json_schema"]?["strict"]?.GetValue<bool>());

            var checkReq = capturedJsonBodies[1];
            Assert.Equal("json_schema", checkReq["response_format"]?["type"]?.GetValue<string>());
            Assert.Equal("glossary_ai_check", checkReq["response_format"]?["json_schema"]?["name"]?.GetValue<string>());
            Assert.True(checkReq["response_format"]?["json_schema"]?["strict"]?.GetValue<bool>());
            Assert.Equal("low", checkReq["reasoning_effort"]?.GetValue<string>());
        }
        finally
        {
            model.ShutdownBase();
        }
    }

    [Fact]
    public async Task AppModelBase_LiveCoach_LongTranscriptUsesCoachProgressThenCoachBriefSchema()
    {
        var keyStore = new MemoryKeyStore();
        AIKey.Backend = keyStore;

        var provider = new AiProvider
        {
            Id = "openai-b3-compact",
            Preset = "openai",
            Name = "OpenAI",
            BaseUrl = "https://api.openai.com/v1",
            Model = ProviderPreset.DefaultOpenAiModel,
        };
        keyStore.Save(provider.Id, "sk-openai-b3-compact");

        var settings = new AppSettings
        {
            Providers = [provider],
            ActiveProviderId = provider.Id,
        };

        var capturedJsonBodies = new List<JsonObject>();
        using var handler = new CapturingHttpHandler((_, body) =>
        {
            var node = JsonNode.Parse(body!)!.AsObject();
            capturedJsonBodies.Add(node);
            var schemaName = node["response_format"]?["json_schema"]?["name"]?.GetValue<string>();
            var replyContent = schemaName == "coach_progress"
                ? """{"ledger":[{"type":"fact","line":"L1","text":"前期讨论了性能压测要求"}],"focus":"前期讨论了性能压测要求"}"""
                : """{"evidence":1,"focus":"最新排期已确认","need":"","risk":"","reply":"我确认一下周五交付范围。","question":"是否包含压测脚本？"}""";
            var payload = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = replyContent }, finish_reason = "stop" } },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
        });
        using var http = AiClient.CreateDefaultHttpClient(handler);
        var ai = new AiClient(http);
        var model = CreateModel("b3-coach-compact", settings, ai);
        try
        {
            var targetId = AiClient.TargetId(provider)!;
            model.LiveCoach.Context("m-b3-long", false, targetId, "OpenAI · " + provider.Model, false);
            model.LiveCoach.Enable();

            var longEarlier = new TranscriptLine { Id = "l-old", T = 1, Speaker = "them", Src = "前期需求：" + new string('甲', 8400) };
            var latest = new TranscriptLine { Id = "l-new", T = 200, Speaker = "them", Src = "请确认周五最终交付范围。" };
            model.LiveCoach.Observe(CoachTranscript.Capture([longEarlier, latest], new HashSet<string> { longEarlier.Id }));

            await model.LiveCoach.TickAsync(manual: true, prioritizeReply: false);
            Assert.Equal(CoachState.Ready, model.LiveCoach.View.State);
            Assert.Equal("最新排期已确认", model.LiveCoach.View.Brief?.Focus);

            Assert.Equal(2, capturedJsonBodies.Count);

            var compactReq = capturedJsonBodies[0];
            Assert.Equal("json_schema", compactReq["response_format"]?["type"]?.GetValue<string>());
            Assert.Equal("coach_progress", compactReq["response_format"]?["json_schema"]?["name"]?.GetValue<string>());
            Assert.True(compactReq["response_format"]?["json_schema"]?["strict"]?.GetValue<bool>());

            var briefReq = capturedJsonBodies[1];
            Assert.Equal("json_schema", briefReq["response_format"]?["type"]?.GetValue<string>());
            Assert.Equal("coach_brief", briefReq["response_format"]?["json_schema"]?["name"]?.GetValue<string>());
            Assert.True(briefReq["response_format"]?["json_schema"]?["strict"]?.GetValue<bool>());
        }
        finally
        {
            model.ShutdownBase();
        }
    }
}
