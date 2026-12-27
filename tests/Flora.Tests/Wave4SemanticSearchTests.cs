using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Flora.Search;
using Xunit;

namespace Flora.Tests;

public sealed class Wave4SemanticSearchTests : IDisposable
{
    private readonly string tempDir = Directory.CreateTempSubdirectory("echo-w4-search-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(tempDir, true); } catch { }
    }

    private sealed class MockEmbeddingHandler : HttpMessageHandler
    {
        private readonly Func<string, float[]> vectorFactory;
        public int RequestCount { get; private set; }
        public List<Uri?> RequestedUris { get; } = [];
        public List<string> RequestBodies { get; } = [];

        public MockEmbeddingHandler(Func<string, float[]> vectorFactory)
        {
            this.vectorFactory = vectorFactory;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            RequestedUris.Add(request.RequestUri);
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : "";
            RequestBodies.Add(body);

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var inputs = new List<string>();
            if (root.TryGetProperty("input", out var inputEl) && inputEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in inputEl.EnumerateArray())
                    inputs.Add(item.GetString() ?? "");
            }
            else if (root.TryGetProperty("texts", out var textsEl) && textsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in textsEl.EnumerateArray())
                    inputs.Add(item.GetString() ?? "");
            }

            if (request.RequestUri?.AbsolutePath.EndsWith("/embed", StringComparison.OrdinalIgnoreCase) == true)
            {
                var vectors = inputs.Select(vectorFactory).ToArray();
                var payload = JsonSerializer.Serialize(new { embeddings = vectors });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
            }

            var data = inputs.Select((text, idx) => new { index = idx, embedding = vectorFactory(text) }).ToArray();
            var json = JsonSerializer.Serialize(new { data });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private static Session MakeSession(
        string id,
        string title,
        DateTime startedAt,
        params string[] lines)
    {
        var list = new List<TranscriptLine>(lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            list.Add(new TranscriptLine
            {
                Id = $"{id}-L{i}",
                T = i * 5.0,
                Speaker = i % 2 == 0 ? "them" : "me",
                Src = lines[i],
                SrcLang = "zh-CN"
            });
        }
        return new Session
        {
            Id = id,
            Title = title,
            Renamed = true,
            StartedAt = startedAt,
            EndedAt = startedAt.AddMinutes(30),
            Lines = list
        };
    }

    [Fact]
    public void WarmBm25Search_Over1000SyntheticSessions_ExecutesUnder15Ms()
    {
        var sessions = new List<Session>(1000);
        var allowed = new HashSet<string>(1000, StringComparer.Ordinal);
        var baseTime = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

        for (var i = 0; i < 1000; i++)
        {
            var id = $"sess_{i:D4}";
            allowed.Add(id);
            var line1 = i == 777
                ? "确认下周三发布 Kubernetes v4.2 网关热更新并完成灰度回滚演练"
                : $"第 {i} 次项目例会讨论常规排期、测试用例覆盖率与接口联调进度";
            var line2 = i % 10 == 0
                ? "同步前端组件重构进度以及移动端打包签名配置"
                : "记录日常需求评审意见与发布前检查清单";
            sessions.Add(MakeSession(id, $"项目例会 {i}", baseTime.AddHours(i), line1, line2));
        }

        var engine = new HybridSearchEngine();

        // Cold build + first query
        var coldHits = engine.SearchAuthorizedSessionsBm25(
            "Kubernetes 灰度回滚",
            sessions,
            allowed,
            new HybridSearchOptions { Limit = 5 });
        Assert.NotEmpty(coldHits);
        Assert.Equal("sess_0777", coldHits[0].SessionId);
        Assert.Contains(0, coldHits[0].MatchedLineIndices);

        // Warm queries (multiple iterations, measure median/max)
        var elapsedMs = new List<double>(10);
        for (var run = 0; run < 10; run++)
        {
            var sw = Stopwatch.StartNew();
            var warmHits = engine.SearchAuthorizedSessionsBm25(
                "Kubernetes 灰度回滚",
                sessions,
                allowed,
                new HybridSearchOptions { Limit = 5 });
            sw.Stop();
            elapsedMs.Add(sw.Elapsed.TotalMilliseconds);
            Assert.NotEmpty(warmHits);
            Assert.Equal("sess_0777", warmHits[0].SessionId);
        }

        elapsedMs.Sort();
        var medianMs = elapsedMs[elapsedMs.Count / 2];
        Assert.True(medianMs < 15.0, $"Expected warm BM25 search over 1,000 sessions < 15 ms, actual median={medianMs:F3} ms");
    }

    [Fact]
    public async Task MixedCjkEnglishRecall_And_RrfFusion_CombinesBm25AndLocalOllamaEmbeddings()
    {
        var sExact = MakeSession(
            "s-exact",
            "API 网关架构评审",
            new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc),
            "决定将 gateway 超时阈值从 30s 调整为 45s，并保留重试退避。");
        var sSemanticOnly = MakeSession(
            "s-semantic",
            "核心服务稳定性复盘",
            new DateTime(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc),
            "针对上游响应缓慢导致的雪崩风险，统一收紧熔断与连接池上限。");
        var sBoth = MakeSession(
            "s-both",
            "Gateway 熔断与限流方案",
            new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc),
            "gateway 新增令牌桶限流与超时熔断保护，覆盖 30s 长尾请求。");
        var sNoise = MakeSession(
            "s-noise",
            "年度团建活动筹备",
            new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            "讨论周五晚餐菜单与场地交通安排。");

        // Synthetic 3D embeddings: [gateway/resilience axis, noise axis, other axis]
        static float[] EmbedText(string text)
        {
            if (text.Contains("gateway", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("熔断", StringComparison.Ordinal) ||
                text.Contains("限流", StringComparison.Ordinal) ||
                text.Contains("超时", StringComparison.Ordinal))
            {
                if (text.Contains("稳定性", StringComparison.Ordinal) || text.Contains("限流", StringComparison.Ordinal))
                    return [0.98f, 0.05f, 0.0f];
                return [0.75f, 0.20f, 0.0f];
            }
            return [0.0f, 0.0f, 1.0f];
        }

        var handler = new MockEmbeddingHandler(EmbedText);
        using var client = new LocalEmbeddingClient(new LocalEmbeddingOptions
        {
            Provider = LocalEmbeddingProviderKind.Ollama,
            Endpoint = "http://127.0.0.1:11434/v1/embeddings",
            Model = "nomic-embed-text"
        }, handler);

        var engine = new HybridSearchEngine(client);
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "s-exact", "s-semantic", "s-both", "s-noise" };

        var hits = await engine.SearchAuthorizedSessionsAsync(
            "gateway 限流熔断",
            [sExact, sSemanticOnly, sBoth, sNoise],
            allowed,
            new HybridSearchOptions { Limit = 5, RrfK = 60, MinSemanticSimilarity = 0.5 });

        Assert.True(handler.RequestCount >= 1);
        Assert.All(handler.RequestedUris, u => Assert.Equal("/v1/embeddings", u?.AbsolutePath));

        // s-both matches both BM25 and highest semantic similarity -> must rank #1 via RRF
        Assert.Equal("s-both", hits[0].SessionId);
        Assert.True(hits[0].Bm25Score > 0);
        Assert.True(hits[0].SemanticScore > 0.9);
        Assert.Contains(hits, h => h.SessionId == "s-semantic" && h.SemanticScore > 0.9);
        Assert.Contains(hits, h => h.SessionId == "s-exact");
        Assert.DoesNotContain(hits, h => h.SessionId == "s-noise");

        // Traditional Chinese query should also match Simplified Chinese text via T2S normalization
        var t2sExactHits = engine.SearchAuthorizedSessionsBm25(
            "網關限流",
            [MakeSession("s-trad2", "网关限流讨论", DateTime.UtcNow, "开启网关限流保护")],
            new HashSet<string> { "s-trad2" });
        Assert.Single(t2sExactHits);
        Assert.Equal("s-trad2", t2sExactHits[0].SessionId);

        var t2sUnrelated = engine.SearchAuthorizedSessionsBm25(
            "無關詞彙",
            [MakeSession("s-trad", "网关限流讨论", DateTime.UtcNow, "开启网关限流保护")],
            new HashSet<string> { "s-trad" });
        Assert.Empty(t2sUnrelated);
    }

    [Fact]
    public async Task FailClosedLoopbackGuard_RejectsExternalAndLanEndpoints_WithZeroNetworkCalls()
    {
        Assert.False(LocalEmbeddingClient.IsAllowedLocalEndpoint(new Uri("https://api.openai.com/v1/embeddings")));
        Assert.False(LocalEmbeddingClient.IsAllowedLocalEndpoint(new Uri("http://192.168.1.50:11434/v1/embeddings")));
        Assert.False(LocalEmbeddingClient.IsAllowedLocalEndpoint(new Uri("http://10.0.0.8:11434")));
        Assert.False(LocalEmbeddingClient.IsAllowedLocalEndpoint(new Uri("file:///etc/passwd")));
        Assert.False(LocalEmbeddingClient.IsAllowedLocalEndpoint(new Uri("http://user:pass@127.0.0.1:11434")));

        Assert.True(LocalEmbeddingClient.IsAllowedLocalEndpoint(new Uri("http://127.0.0.1:11434/v1/embeddings")));
        Assert.True(LocalEmbeddingClient.IsAllowedLocalEndpoint(new Uri("http://localhost:11434/v1")));
        Assert.True(LocalEmbeddingClient.IsAllowedLocalEndpoint(new Uri("http://[::1]:18080/embed")));

        Assert.Throws<InvalidOperationException>(() =>
            LocalEmbeddingClient.ValidateLocalEndpoint("https://api.openai.com/v1/embeddings"));
        Assert.Throws<InvalidOperationException>(() =>
            LocalEmbeddingClient.ValidateLocalEndpoint("http://192.168.1.50:11434"));

        foreach (var forbiddenUrl in new[] { "https://api.openai.com/v1/embeddings", "http://192.168.1.50:11434" })
        {
            var handler = new MockEmbeddingHandler(_ => [1f, 0f]);
            using var client = new LocalEmbeddingClient(new LocalEmbeddingOptions
            {
                Provider = LocalEmbeddingProviderKind.Ollama,
                Endpoint = forbiddenUrl,
                Model = "text-embedding-3-small"
            }, handler);

            Assert.False(client.IsEnabled);
            Assert.Null(await client.EmbedQueryAsync("hello"));
            var batch = await client.EmbedBatchAsync(["hello", "world"]);
            Assert.All(batch, v => Assert.Null(v));

            // HybridSearchEngine must safely fall back to pure BM25 with 0 outbound HTTP calls
            var s1 = MakeSession("s1", "本地检索", DateTime.UtcNow, "测试本地 BM25 降级");
            var engine = new HybridSearchEngine(client);
            var hits = await engine.SearchAuthorizedSessionsAsync(
                "本地 BM25",
                [s1],
                new HashSet<string> { "s1" });

            Assert.Single(hits);
            Assert.Equal("s1", hits[0].SessionId);
            Assert.Equal(0, handler.RequestCount);
        }
    }

    [Fact]
    public async Task ScopeIsolation_NeverLeaksUnauthorizedSessions_OrUserNotes_OrProjectNoteCustomer()
    {
        var sAllowed = MakeSession(
            "s-allowed",
            "Alpha 周会",
            new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc),
            "确认交付周期为两周，接口字段保持向后兼容。");
        sAllowed.UserNotes = "SECRET_USER_NOTE_TOKEN 仅自己可见的私人备忘";

        var sForbidden = MakeSession(
            "s-forbidden",
            "Beta 机密会议",
            new DateTime(2026, 12, 11, 9, 0, 0, DateTimeKind.Utc),
            "机密预算 SECRET_FORBIDDEN_SESSION_TOKEN 报价一百万。");
        sForbidden.UserNotes = "SECRET_FORBIDDEN_USER_NOTE";

        var memories = new[]
        {
            new ProjectNote("00000000000000000000000000000001", "group-alpha", MemoryKind.Constraint,
                "交付周期必须保持两周内并遵守接口兼容约束", "Alpha 周会", DateTime.UtcNow)
            { Customer = "CONFIDENTIAL_CLIENT_ZETA_99" },
            new ProjectNote("00000000000000000000000000000002", "group-beta", MemoryKind.Decision,
                "Beta 客户要求保密交付周期两周内", "Beta 会议", DateTime.UtcNow)
            { Customer = "SECRET_CUSTOMER_BETA_CORP" }
        };

        var todos = new[]
        {
            new TodoEntry("s-allowed", "Alpha 周会", DateTime.UtcNow, "group-alpha", "Alpha",
                "整理两周交付兼容清单", "张三", "周五", null, false, 10.0),
            new TodoEntry("s-forbidden", "Beta 机密会议", DateTime.UtcNow, "group-beta", "Beta",
                "核对 Beta 两周交付保密报价", "李四", "周六", null, false, 12.0)
        };

        var engine = new HybridSearchEngine();

        // 1. Empty allowedSessionIds MUST return 0 session hits (never widen to all sessions!)
        Assert.Empty(engine.SearchAuthorizedSessionsBm25("交付", [sAllowed, sForbidden], new HashSet<string>()));
        Assert.Empty(engine.SearchAuthorizedSessionsBm25("交付", [sAllowed, sForbidden], null));

        // 2. Authorized subset never returns unauthorized session
        var authOnly = new HashSet<string>(StringComparer.Ordinal) { "s-allowed" };
        var forbiddenQueryHits = engine.SearchAuthorizedSessionsBm25("SECRET_FORBIDDEN_SESSION_TOKEN", [sAllowed, sForbidden], authOnly);
        Assert.Empty(forbiddenQueryHits);

        // 3. UserNotes MUST NOT be indexed or returned unless IncludeUserNotes = true
        Assert.Empty(engine.SearchAuthorizedSessionsBm25("SECRET_USER_NOTE_TOKEN", [sAllowed, sForbidden], authOnly));
        var withUserNotes = engine.SearchAuthorizedSessionsBm25(
            "SECRET_USER_NOTE_TOKEN",
            [sAllowed, sForbidden],
            authOnly,
            new HybridSearchOptions { IncludeUserNotes = true });
        Assert.Single(withUserNotes);

        // 4. ProjectNote.Customer MUST NOT be indexed or leaked unless IncludeCustomer = true
        var customerHits = await engine.SearchCandidatesAsync(new SearchCandidatesRequest(
            "CONFIDENTIAL_CLIENT_ZETA_99",
            [sAllowed, sForbidden],
            authOnly,
            memories,
            new HashSet<string> { "group-alpha" },
            todos));
        Assert.Empty(customerHits);

        var customerOptInHits = await engine.SearchCandidatesAsync(new SearchCandidatesRequest(
            "CONFIDENTIAL_CLIENT_ZETA_99",
            [sAllowed, sForbidden],
            authOnly,
            memories,
            new HashSet<string> { "group-alpha" },
            todos,
            new HybridSearchOptions { IncludeCustomer = true }));
        Assert.Single(customerOptInHits);
        Assert.Equal(CandidateKind.Memory, customerOptInHits[0].Kind);

        // 5. Multi-source SearchCandidatesAsync returns only authorized group/session items
        var candidates = await engine.SearchCandidatesAsync(new SearchCandidatesRequest(
            "两周 交付 兼容",
            [sAllowed, sForbidden],
            authOnly,
            memories,
            new HashSet<string> { "group-alpha" },
            todos));
        Assert.Equal(3, candidates.Count);
        Assert.DoesNotContain(candidates, c => c.SessionId == "s-forbidden");
        Assert.DoesNotContain(candidates, c => c.GroupId == "group-beta");
        Assert.Contains(candidates, c => c.Kind == CandidateKind.Session && c.SessionId == "s-allowed");
        Assert.Contains(candidates, c => c.Kind == CandidateKind.Memory && c.GroupId == "group-alpha");
        Assert.Contains(candidates, c => c.Kind == CandidateKind.Todo && c.SessionId == "s-allowed");
    }

    [Fact]
    public async Task SidecarProtocol_And_BoundedAtomicVectorCache_PersistsAndReusesVectors()
    {
        var cachePath = Path.Combine(tempDir, "vectors.json");
        var handler = new MockEmbeddingHandler(text =>
            text.Contains("cache", StringComparison.OrdinalIgnoreCase) ? [0.8f, 0.6f] : [0.1f, 0.9f]);

        using (var client1 = new LocalEmbeddingClient(new LocalEmbeddingOptions
        {
            Provider = LocalEmbeddingProviderKind.Sidecar,
            Endpoint = "http://localhost:18080",
            Model = "bge-m3",
            CacheFilePath = cachePath,
            MaxCacheEntries = 64
        }, handler))
        {
            var hash = LocalEmbeddingClient.ComputeContentHash("cache-hit-doc");
            var vec1 = await client1.GetOrComputeAsync("doc-1", hash, "cache-hit-doc");
            Assert.NotNull(vec1);
            Assert.Equal(1, handler.RequestCount);
            Assert.Equal("/embed", handler.RequestedUris[0]?.AbsolutePath);
            Assert.True(File.Exists(cachePath));
        }

        // Second client loads persisted cache from disk -> 0 HTTP requests for same (docId, contentHash, model)
        var handler2 = new MockEmbeddingHandler(_ => [0f, 1f]);
        using var client2 = new LocalEmbeddingClient(new LocalEmbeddingOptions
        {
            Provider = LocalEmbeddingProviderKind.Sidecar,
            Endpoint = "http://[::1]:18080/embed",
            Model = "bge-m3",
            CacheFilePath = cachePath,
            MaxCacheEntries = 64
        }, handler2);

        var vec2 = await client2.GetOrComputeAsync("doc-1", LocalEmbeddingClient.ComputeContentHash("cache-hit-doc"), "cache-hit-doc");
        Assert.NotNull(vec2);
        Assert.Equal(0, handler2.RequestCount);
    }

    [Fact]
    public void IncrementalIndex_TracksEditVersionAndRemovals()
    {
        var s1 = MakeSession("s1", "旧标题", DateTime.UtcNow, "讨论旧方案 Alpha");
        var s2 = MakeSession("s2", "保留会议", DateTime.UtcNow, "讨论核心架构");
        var allowed = new HashSet<string> { "s1", "s2" };
        var engine = new HybridSearchEngine();

        Assert.Single(engine.SearchAuthorizedSessionsBm25("Alpha", [s1, s2], allowed));

        // Mutate s1 -> EditVersion increments, index updates incrementally
        s1.Lines = [new TranscriptLine { Id = "L1", T = 1.0, Speaker = "me", Src = "切换为新方案 Beta" }];
        Assert.Empty(engine.SearchAuthorizedSessionsBm25("Alpha", [s1, s2], allowed));
        var betaHits = engine.SearchAuthorizedSessionsBm25("Beta", [s1, s2], allowed);
        Assert.Single(betaHits);
        Assert.Equal("s1", betaHits[0].SessionId);

        // Removing s1 from active sessions removes it from results
        Assert.Empty(engine.SearchAuthorizedSessionsBm25("Beta", [s2], allowed));
    }

    [Fact]
    public async Task TiedScores_UseCompetitionRanking_AndBreakTiesByNewestStartedAt()
    {
        var older = MakeSession("s-older", "周会纪要", new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc), "确认接口交付标准");
        var newer = MakeSession("s-newer", "周会纪要", new DateTime(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc), "确认接口交付标准");
        var third = MakeSession("s-third", "周会纪要", new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc), "接口标准");

        var handler = new MockEmbeddingHandler(_ => [0.9f, 0.1f]);
        using var client = new LocalEmbeddingClient(new LocalEmbeddingOptions
        {
            Provider = LocalEmbeddingProviderKind.Ollama,
            Endpoint = "http://127.0.0.1:11434/v1/embeddings",
            Model = "nomic-embed-text"
        }, handler);

        var engine = new HybridSearchEngine(client);
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "s-older", "s-newer", "s-third" };

        // Older placed before newer in input list -> tieBreaker must still place newer before older
        var bm25Hits = engine.SearchAuthorizedSessionsBm25("交付标准", [older, newer, third], allowed);
        Assert.Equal(3, bm25Hits.Count);
        Assert.Equal("s-newer", bm25Hits[0].SessionId);
        Assert.Equal("s-older", bm25Hits[1].SessionId);
        Assert.Equal(bm25Hits[0].Score, bm25Hits[1].Score);
        Assert.Equal("s-third", bm25Hits[2].SessionId);
        Assert.True(bm25Hits[1].Score > bm25Hits[2].Score);

        var hybridHits = await engine.SearchAuthorizedSessionsAsync("交付标准", [older, newer, third], allowed);
        Assert.Equal("s-newer", hybridHits[0].SessionId);
        Assert.Equal("s-older", hybridHits[1].SessionId);
        Assert.Equal(hybridHits[0].Score, hybridHits[1].Score, 12);
    }
}
