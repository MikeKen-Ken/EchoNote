using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class Wave1AiStreamTests : IDisposable
{
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    private readonly InMemoryKeyStore keyStore = new();

    public Wave1AiStreamTests()
    {
        AIKey.Backend = keyStore;
    }

    public void Dispose()
    {
        AIKey.Backend = originalBackend;
    }

    private AiProvider MakeProvider(string id = "w1-stream", string preset = "custom")
    {
        var p = new AiProvider
        {
            Id = id,
            Preset = preset,
            Name = "Wave1Test",
            BaseUrl = "https://wave1-stream.invalid/v1",
            Model = "test-model",
        };
        AIKey.Save(p.Id, "sk-wave1-test");
        return p;
    }

    [Fact]
    public async Task ChatStreamAsync_ParsesMultiChunkSseIgnoresHeartbeatsAndStopsAtDone()
    {
        var provider = MakeProvider("sse-basic");
        JsonNode? sentBody = null;
        var ssePayload = string.Join("\n",
            ": keep-alive",
            "",
            "event: message",
            """data: {"choices":[{"delta":{"role":"assistant"}}]}""",
            "",
            """data: {"choices":[{"delta":{"content":"你好"}}]}""",
            ": ping",
            """data: {"choices":[{"delta":{"content":"，"}}]}""",
            """data: {"choices":[{"delta":{"content":"世界！"},"finish_reason":"stop"}]}""",
            """data: {"choices":[]}""",
            "data: [DONE]",
            """data: {"choices":[{"delta":{"content":"SHOULD_NOT_APPEAR"}}]}""",
            "");

        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            sentBody = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct));
            return SseResponse(ssePayload);
        }));

        var client = new AiClient(http) { Provider = () => provider };
        var deltas = new List<string>();

        var result = await client.ChatStreamAsync(
            "system context",
            "question",
            AiClient.Priority.Interactive,
            onDelta: d => deltas.Add(d));

        Assert.True(sentBody?["stream"]?.GetValue<bool>());
        Assert.Equal(["你好", "，", "世界！"], deltas);
        Assert.Equal("你好，世界！", result);
        Assert.Equal(0, client.InFlight);
    }

    [Fact]
    public async Task ChatStreamAsync_FiltersSplitThinkTagsWithoutLeakingToOnDelta()
    {
        var provider = MakeProvider("sse-think");
        string[] chunks =
        [
            "  ", "<", "thi", "nk>", "内部推理过程", "，不应泄露",
            "</thi", "nk>", "\n", "\n", "真正", "的回答", "。"
        ];
        var ssePayload = string.Join("\n\n",
            chunks.Select(c => "data: " + JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = c } } },
            })))
            + "\n\ndata: [DONE]\n\n";

        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(SseResponse(ssePayload))));

        var client = new AiClient(http) { Provider = () => provider };
        var deltas = new List<string>();

        var result = await client.ChatStreamAsync(
            "ctx", "ask", AiClient.Priority.Interactive, onDelta: d => deltas.Add(d));

        Assert.Equal("真正的回答。", result);
        Assert.Equal(["真正", "的回答", "。"], deltas);
        var joined = string.Concat(deltas);
        Assert.DoesNotContain("<think>", joined);
        Assert.DoesNotContain("</think>", joined);
        Assert.DoesNotContain("内部推理", joined);
    }

    [Fact]
    public void StreamingThinkFilter_EmitsFirstNormalTokenImmediatelyAndPreservesNonThinkAngleBrackets()
    {
        var normalDeltas = new List<string>();
        var normal = new AiClient.StreamingThinkFilter(d => normalDeltas.Add(d));
        normal.Push("首");
        // Must not wait for 7 chars when first token cannot match "<think>".
        Assert.Equal(["首"], normalDeltas);
        normal.Push("字实时");
        normal.Complete();
        Assert.Equal(["首", "字实时"], normalDeltas);
        Assert.Equal("首字实时", normal.Result);

        var angleDeltas = new List<string>();
        var angle = new AiClient.StreamingThinkFilter(d => angleDeltas.Add(d));
        angle.Push("<");
        Assert.Empty(angleDeltas);
        angle.Push("3");
        Assert.Equal(["<3"], angleDeltas);
        angle.Complete();
        Assert.Equal("<3", angle.Result);

        var partialEndDeltas = new List<string>();
        var partialEnd = new AiClient.StreamingThinkFilter(d => partialEndDeltas.Add(d));
        partialEnd.Push("<th");
        Assert.Empty(partialEndDeltas);
        partialEnd.Complete();
        Assert.Equal(["<th"], partialEndDeltas);
        Assert.Equal("<th", partialEnd.Result);
    }

    [Fact]
    public async Task ChatStreamAsync_FallsBackGracefullyWhenProxyReturnsNonStreamingJson()
    {
        var provider = MakeProvider("json-fallback");
        var jsonReply = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new { content = "<think>hidden</think>\n\n来自非流式代理的完整回答" },
                    finish_reason = "stop",
                },
            },
        });

        // Case 1: explicit application/json Content-Type
        using var httpJson = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonReply, Encoding.UTF8, "application/json"),
            })));
        var clientJson = new AiClient(httpJson) { Provider = () => provider };
        var deltasJson = new List<string>();
        var resultJson = await clientJson.ChatStreamAsync(
            "ctx", "ask", AiClient.Priority.Interactive, onDelta: d => deltasJson.Add(d));

        Assert.Equal("来自非流式代理的完整回答", resultJson);
        Assert.Equal(["来自非流式代理的完整回答"], deltasJson);

        // Case 2: misconfigured text/plain Content-Type returning raw JSON
        using var httpPlain = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonReply, Encoding.UTF8, "text/plain"),
            })));
        var clientPlain = new AiClient(httpPlain) { Provider = () => provider };
        var deltasPlain = new List<string>();
        var resultPlain = await clientPlain.ChatStreamAsync(
            "ctx", "ask", AiClient.Priority.Interactive, onDelta: d => deltasPlain.Add(d));

        Assert.Equal("来自非流式代理的完整回答", resultPlain);
        Assert.Equal(["来自非流式代理的完整回答"], deltasPlain);
    }

    [Fact]
    public async Task HangingResponseBody_TriggersTimeoutAndReleasesInFlightSlot_ForBothChatAndStream()
    {
        var provider = MakeProvider("hang-body");
        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new HangingStream()),
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return Task.FromResult(resp);
        }));
        var client = new AiClient(http) { Provider = () => provider };

        var chatEx = await Assert.ThrowsAsync<AiException>(() =>
            client.Chat("ctx", "ask", AiClient.Priority.Translate, timeout: TimeSpan.FromMilliseconds(200)));
        Assert.Equal(AiFailure.Timeout, chatEx.Failure);
        Assert.Equal(0, client.InFlight);

        using var streamHttp = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            var initial = Encoding.UTF8.GetBytes("""data: {"choices":[{"delta":{"content":"首段"}}]}""" + "\n\n");
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new HangingStream(initial)),
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(resp);
        }));
        var streamClient = new AiClient(streamHttp) { Provider = () => provider };
        var seen = new List<string>();

        var streamEx = await Assert.ThrowsAsync<AiException>(() =>
            streamClient.ChatStreamAsync("ctx", "ask", AiClient.Priority.Interactive,
                onDelta: d => seen.Add(d), timeout: TimeSpan.FromMilliseconds(200)));
        Assert.Equal(AiFailure.Timeout, streamEx.Failure);
        Assert.Equal(["首段"], seen);
        Assert.Equal(0, streamClient.InFlight);
    }

    [Fact]
    public async Task Priority_InteractiveDequeuesBeforeNotesAndDoesNotStarveBehindFullNotes()
    {
        var client = new AiClient();

        // Part 1: When Translate fills MaxInFlight, Interactive beats already-queued Notes.
        for (var i = 0; i < AiClient.MaxInFlight; i++)
            await client.AcquireForTest(AiClient.Priority.Translate, 0, default);

        var notesWait = client.AcquireForTest(AiClient.Priority.Notes, 0, default);
        var interactiveWait = client.AcquireForTest(AiClient.Priority.Interactive, 0, default);
        Assert.Equal(2, client.Queued);
        Assert.False(notesWait.IsCompleted);
        Assert.False(interactiveWait.IsCompleted);

        client.ReleaseForTest(AiClient.Priority.Translate);
        await interactiveWait.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(40);
        Assert.False(notesWait.IsCompleted);

        client.ReleaseForTest(AiClient.Priority.Interactive);
        await notesWait.WaitAsync(TimeSpan.FromSeconds(2));

        client.ReleaseForTest(AiClient.Priority.Notes);
        for (var i = 0; i < AiClient.MaxInFlight - 1; i++)
            client.ReleaseForTest(AiClient.Priority.Translate);
        Assert.Equal(0, client.InFlight);
        Assert.Equal(0, client.Queued);

        // Part 2: When slow Notes fill all MaxInFlight slots, one Interactive and one Speak can still proceed immediately.
        for (var i = 0; i < AiClient.MaxInFlight; i++)
            await client.AcquireForTest(AiClient.Priority.Notes, 0, default);
        Assert.Equal(AiClient.MaxInFlight, client.InFlight);

        await client.AcquireForTest(AiClient.Priority.Interactive, 0, default).WaitAsync(TimeSpan.FromSeconds(2));
        await client.AcquireForTest(AiClient.Priority.Speak, 0, default).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(AiClient.MaxInFlight + 2, client.InFlight);

        client.ReleaseForTest(AiClient.Priority.Speak);
        client.ReleaseForTest(AiClient.Priority.Interactive);
        for (var i = 0; i < AiClient.MaxInFlight; i++)
            client.ReleaseForTest(AiClient.Priority.Notes);
        Assert.Equal(0, client.InFlight);
        Assert.Equal(0, client.Queued);
    }

    [Fact]
    public void ParseRetryAfter_ParsesDeltaAndHttpDateAndClampsToRange()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

        using var zeroResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        zeroResp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromSeconds(0.5), AiClient.ParseRetryAfter(zeroResp, now));

        using var midResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        midResp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
        Assert.Equal(TimeSpan.FromSeconds(3), AiClient.ParseRetryAfter(midResp, now));

        using var hugeResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        hugeResp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
        Assert.Equal(TimeSpan.FromSeconds(15), AiClient.ParseRetryAfter(hugeResp, now));

        using var dateResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        dateResp.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(6));
        Assert.Equal(TimeSpan.FromSeconds(6), AiClient.ParseRetryAfter(dateResp, now));

        using var pastDateResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        pastDateResp.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(-30));
        Assert.Equal(TimeSpan.FromSeconds(0.5), AiClient.ParseRetryAfter(pastDateResp, now));

        using var noneResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Assert.Null(AiClient.ParseRetryAfter(noneResp, now));
    }

    [Fact]
    public async Task Chat_Retries429WithRetryAfterAndRetries503UpToTwoTimes()
    {
        var provider = MakeProvider("retry-429-503");

        // 429 with Retry-After: 0 (clamped to 0.5s) on Interactive succeeds on second attempt.
        var calls429 = 0;
        using var http429 = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            if (Interlocked.Increment(ref calls429) == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(r);
            }
            return Task.FromResult(JsonCompletion("recovered-429"));
        }));
        var client429 = new AiClient(http429) { Provider = () => provider };
        var sw = Stopwatch.StartNew();
        var reply429 = await client429.Chat("sys", "usr", AiClient.Priority.Interactive);
        sw.Stop();
        Assert.Equal("recovered-429", reply429);
        Assert.Equal(2, calls429);
        Assert.True(sw.ElapsedMilliseconds >= 400, $"Expected clamped >=0.5s Retry-After delay, took {sw.ElapsedMilliseconds} ms");
        Assert.Null(client429.RateLimitedAt);

        // 503 fails twice, succeeds on 3rd attempt (2 retries).
        var calls503Ok = 0;
        using var http503Ok = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            if (Interlocked.Increment(ref calls503Ok) <= 2)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(JsonCompletion("recovered-503"));
        }));
        var client503Ok = new AiClient(http503Ok) { Provider = () => provider };
        var reply503 = await client503Ok.Chat("sys", "usr", AiClient.Priority.Notes);
        Assert.Equal("recovered-503", reply503);
        Assert.Equal(3, calls503Ok);

        // Persistent 503 stops after 2 retries (3 total attempts) and throws AiFailure.Http 503.
        var calls503Fail = 0;
        using var http503Fail = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            Interlocked.Increment(ref calls503Fail);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }));
        var client503Fail = new AiClient(http503Fail) { Provider = () => provider };
        var ex = await Assert.ThrowsAsync<AiException>(() =>
            client503Fail.Chat("sys", "usr", AiClient.Priority.Interactive));
        Assert.Equal(AiFailure.Http, ex.Failure);
        Assert.Equal(503, ex.StatusCode);
        Assert.Equal(3, calls503Fail);
        Assert.Equal(0, client503Fail.InFlight);
    }

    [Fact]
    public async Task MeetingQa_AskSessionStreamAndAskGroupStream_EmitIncrementalDeltas()
    {
        var provider = MakeProvider("qa-stream");
        var ssePayload = string.Join("\n\n",
            """data: {"choices":[{"delta":{"content":"支付超时"}}]}""",
            """data: {"choices":[{"delta":{"content":"已定为 3000ms。"},"finish_reason":"stop"}]}""",
            "data: [DONE]",
            "");

        var streamFlags = new List<bool>();
        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct));
            streamFlags.Add(body?["stream"]?.GetValue<bool>() == true);
            return SseResponse(ssePayload);
        }));
        var client = new AiClient(http) { Provider = () => provider };

        var session = new Session
        {
            Id = "s-qa-1",
            Title = "支付评审",
            StartedAt = new DateTime(2026, 12, 1, 2, 0, 0, DateTimeKind.Utc),
            Lines = [new TranscriptLine { Id = "l1", T = 12, Src = "支付超时改为 3000ms。" }],
        };

        var singleDeltas = new List<string>();
        var singleAnswer = await MeetingQa.AskSessionStreamAsync(
            client, session, "超时定成多少？",
            onDelta: d => singleDeltas.Add(d));

        Assert.Equal(["支付超时", "已定为 3000ms。"], singleDeltas);
        Assert.Equal("支付超时已定为 3000ms。", singleAnswer);

        var groupDeltas = new List<string>();
        var groupAnswer = await MeetingQa.AskGroupStreamAsync(
            client, [session], "支付组", "超时定成多少？",
            onDelta: d => groupDeltas.Add(d));

        Assert.Equal(["支付超时", "已定为 3000ms。"], groupDeltas);
        Assert.Equal("支付超时已定为 3000ms。", groupAnswer);
        Assert.Equal([true, true], streamFlags);
    }

    [Fact]
    public void NotesPrompt_PlacesStaticSchemaAndRulesBeforeDynamicNotesAndLinesForPrefixCache()
    {
        var start = new DateTime(2026, 11, 4, 14, 0, 0, DateTimeKind.Local);
        var notes1 = new MeetingNotes { Summary = "First summary", Covered = 1 };
        var notes2 = new MeetingNotes { Summary = "Second updated summary with more items", Covered = 2 };
        var lines1 = new List<TranscriptLine>
        {
            new() { Id = "1", T = 5, Src = "First sentence" },
            new() { Id = "2", T = 15, Src = "Second sentence" },
        };
        var lines2 = new List<TranscriptLine>
        {
            new() { Id = "1", T = 5, Src = "First sentence" },
            new() { Id = "2", T = 15, Src = "Second sentence" },
            new() { Id = "3", T = 25, Src = "Third sentence" },
        };

        var p1 = NotesPrompt.Build(notes1, lines1, 1, "English", final: false, template: NoteTemplates.BuiltIn[0], meetingStart: start);
        var p2 = NotesPrompt.Build(notes2, lines2, 2, "English", final: false, template: NoteTemplates.BuiltIn[0], meetingStart: start);

        var rulesIdx = p1.IndexOf("Rules:", StringComparison.Ordinal);
        var schemaIdx = p1.IndexOf("\"summary\":", StringComparison.Ordinal);
        var currentIdx = p1.IndexOf("Current notes (JSON):", StringComparison.Ordinal);
        var linesIdx = p1.IndexOf("New lines (", StringComparison.Ordinal);

        Assert.True(schemaIdx > 0 && rulesIdx > schemaIdx, "Schema and Rules must appear in prefix");
        Assert.True(currentIdx > rulesIdx, "Dynamic Current notes must come after static Rules");
        Assert.True(linesIdx > currentIdx, "Dynamic New lines must come after Current notes");

        // Both incremental updates share an identical static prefix right up to "Current notes (JSON):".
        Assert.Equal(p1[..currentIdx], p2[..currentIdx]);
    }

    [Fact]
    public async Task ChatStreamAsync_ErrorOnlyAndEmptySseStreamsThrowWithoutClearingRateLimitedAt()
    {
        var provider = MakeProvider("sse-errors");
        var step = 0;
        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            var current = Interlocked.Increment(ref step);
            return current switch
            {
                // 1. Seed RateLimitedAt via a real 429 on fail-fast Translate priority.
                1 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)),
                // 2. [DONE]-only SSE stream.
                2 => Task.FromResult(SseResponse("data: [DONE]\n\n")),
                // 3. Role-only / empty-content SSE stream.
                3 => Task.FromResult(SseResponse(
                    """data: {"choices":[{"delta":{"role":"assistant"}}]}""" + "\n\ndata: [DONE]\n\n")),
                // 4. Inline SSE 429 error frame.
                4 => Task.FromResult(SseResponse(
                    """data: {"error":{"message":"Quota exceeded","type":"rate_limit_error","code":429}}""" + "\n\ndata: [DONE]\n\n")),
                // 5. Inline SSE generic error frame.
                5 => Task.FromResult(SseResponse(
                    """data: {"error":{"message":"Upstream overloaded"}}""" + "\n\ndata: [DONE]\n\n")),
                // 6. Inline SSE 401 error frame.
                _ => Task.FromResult(SseResponse(
                    """data: {"error":{"message":"Bad API key","type":"authentication_error","code":401}}""" + "\n\ndata: [DONE]\n\n")),
            };
        }));

        var client = new AiClient(http) { Provider = () => provider };

        await Assert.ThrowsAsync<AiException>(() =>
            client.Chat("ctx", "ask", AiClient.Priority.Translate));
        Assert.NotNull(client.RateLimitedAt);

        var doneOnlyEx = await Assert.ThrowsAsync<AiException>(() =>
            client.ChatStreamAsync("ctx", "ask", AiClient.Priority.Translate));
        Assert.Equal(AiFailure.Parse, doneOnlyEx.Failure);
        Assert.NotNull(client.RateLimitedAt);

        var emptyContentEx = await Assert.ThrowsAsync<AiException>(() =>
            client.ChatStreamAsync("ctx", "ask", AiClient.Priority.Translate));
        Assert.Equal(AiFailure.Parse, emptyContentEx.Failure);
        Assert.NotNull(client.RateLimitedAt);

        var inline429Ex = await Assert.ThrowsAsync<AiException>(() =>
            client.ChatStreamAsync("ctx", "ask", AiClient.Priority.Translate));
        Assert.Equal(AiFailure.RateLimited, inline429Ex.Failure);
        Assert.Equal(429, inline429Ex.StatusCode);

        var inlineGenericEx = await Assert.ThrowsAsync<AiException>(() =>
            client.ChatStreamAsync("ctx", "ask", AiClient.Priority.Translate));
        Assert.Equal(AiFailure.Http, inlineGenericEx.Failure);
        Assert.NotNull(inlineGenericEx.Detail);
        Assert.Contains("Upstream overloaded", inlineGenericEx.Detail);

        var inline401Ex = await Assert.ThrowsAsync<AiException>(() =>
            client.ChatStreamAsync("ctx", "ask", AiClient.Priority.Translate));
        Assert.Equal(AiFailure.InvalidKey, inline401Ex.Failure);
        Assert.Equal(AiClient.KeyState.Invalid, client.State);
        Assert.Equal(0, client.InFlight);
    }

    [Fact]
    public async Task ChatStreamAsync_ChecksHijackBlocksHijackedPrefixWithoutLeakingToOnDelta()
    {
        var provider = MakeProvider("ling-hijack", preset: "ling");

        // Case 1: split hijacked prefix in SSE -> throws Hijacked and never leaks to onDelta.
        string[] hijackedChunks = ["根", "据", "现", "有", "检", "索", "证", "据", "，无法回答。"];
        var hijackedSse = string.Join("\n\n",
            hijackedChunks.Select(c => "data: " + JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = c }, finish_reason = c == "，无法回答。" ? "stop" : null } },
            }))) + "\n\ndata: [DONE]\n\n";

        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(SseResponse(hijackedSse)))))
        {
            var client = new AiClient(http) { Provider = () => provider };
            var deltas = new List<string>();
            var ex = await Assert.ThrowsAsync<AiException>(() =>
                client.ChatStreamAsync("ctx", "ask", AiClient.Priority.Interactive, onDelta: d => deltas.Add(d)));
            Assert.Equal(AiFailure.Hijacked, ex.Failure);
            Assert.Empty(deltas);
            Assert.Equal(0, client.InFlight);
        }

        // Case 2: <think> followed by hijacked prefix -> throws Hijacked with zero leakage.
        var thinkHijackSse = string.Join("\n\n",
            """data: {"choices":[{"delta":{"content":"<think>思考中</think>\n\n"}}]}""",
            """data: {"choices":[{"delta":{"content":"暂未找到"}}]}""",
            """data: {"choices":[{"delta":{"content":"足够可靠的信息。"},"finish_reason":"stop"}]}""",
            "data: [DONE]",
            "");
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(SseResponse(thinkHijackSse)))))
        {
            var client = new AiClient(http) { Provider = () => provider };
            var deltas = new List<string>();
            var ex = await Assert.ThrowsAsync<AiException>(() =>
                client.ChatStreamAsync("ctx", "ask", AiClient.Priority.Interactive, onDelta: d => deltas.Add(d)));
            Assert.Equal(AiFailure.Hijacked, ex.Failure);
            Assert.Empty(deltas);
        }

        // Case 3: safe reply starting with "根据" releases buffered prefix once confirmed safe.
        var safeSse = string.Join("\n\n",
            """data: {"choices":[{"delta":{"content":"根据"}}]}""",
            """data: {"choices":[{"delta":{"content":"会议记录"}}]}""",
            """data: {"choices":[{"delta":{"content":"，周五上线。"},"finish_reason":"stop"}]}""",
            "data: [DONE]",
            "");
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(SseResponse(safeSse)))))
        {
            var client = new AiClient(http) { Provider = () => provider };
            var deltas = new List<string>();
            var answer = await client.ChatStreamAsync(
                "ctx", "ask", AiClient.Priority.Interactive, onDelta: d => deltas.Add(d));
            Assert.Equal("根据会议记录，周五上线。", answer);
            Assert.Equal("根据会议记录，周五上线。", string.Concat(deltas));
        }

        // Case 4: JSON fallback with hijacked prefix also suppresses onDelta.
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(JsonCompletion("根据检索，未找到内容。")))))
        {
            var client = new AiClient(http) { Provider = () => provider };
            var deltas = new List<string>();
            var ex = await Assert.ThrowsAsync<AiException>(() =>
                client.ChatStreamAsync("ctx", "ask", AiClient.Priority.Interactive, onDelta: d => deltas.Add(d)));
            Assert.Equal(AiFailure.Hijacked, ex.Failure);
            Assert.Empty(deltas);
        }
    }

    [Fact]
    public async Task ChatStreamAsync_MidStreamApprovedTargetChangeImmediatelyThrowsNoKey()
    {
        var provider = MakeProvider("midstream-switch");
        provider.Model = "model-a";
        var approved = AiClient.TargetId(provider)!;

        var sse = string.Join("\n\n",
            """data: {"choices":[{"delta":{"content":"第一段"}}]}""",
            """data: {"choices":[{"delta":{"content":"第二段"}}]}""",
            """data: {"choices":[{"delta":{"content":"第三段"},"finish_reason":"stop"}]}""",
            "data: [DONE]",
            "");

        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(SseResponse(sse))));
        var client = new AiClient(http) { Provider = () => provider };
        var deltas = new List<string>();

        var ex = await Assert.ThrowsAsync<AiException>(() =>
            client.ChatStreamAsync(
                "ctx", "ask", AiClient.Priority.Interactive,
                onDelta: d =>
                {
                    deltas.Add(d);
                    if (deltas.Count == 1) provider.Model = "model-b";
                },
                approvedTarget: approved));

        Assert.Equal(AiFailure.NoKey, ex.Failure);
        Assert.Equal(["第一段"], deltas);
        Assert.Equal(0, client.InFlight);
    }

    [Fact]
    public async Task NotesEngine_Tick_WakesOnLateLineEditWithSameLineCountAndFinalizesWithoutMutatingSnapshot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flora-w1-notes-" + Guid.NewGuid().ToString("N"));
        var store = new SessionStore(dir);
        var provider = MakeProvider("notes-tick-edit");
        var prompts = new List<string>();

        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
            var prompt = body["messages"]![0]!["content"]!.GetValue<string>();
            lock (prompts) prompts.Add(prompt);
            return JsonCompletion("""{"title":"Sync","summary":"Meeting summary","conclusions":[],"todos":[]}""");
        }));

        var ai = new AiClient(http) { Provider = () => provider };
        var fakeNow = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Local);
        var engine = new NotesEngine(ai, store)
        {
            Language = () => "English",
            Live = () => true,
            LiveIntervalSeconds = () => 15,
            Now = () => fakeNow,
        };

        try
        {
            var session = store.Begin();
            store.Mutate(session.Id, s =>
            {
                s.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "Original first line" });
                s.Lines.Add(new TranscriptLine { Id = "l2", T = 2, Src = "Second line" });
                s.Lines.Add(new TranscriptLine { Id = "l3", T = 3, Src = "Third line" });
            });

            engine.Begin(session.Id);
            await engine.Update(session.Id, final: false);
            Assert.Single(prompts);
            Assert.Equal(3, engine.Notes.Covered);

            // Advance past live interval with no edits: Tick caches idle state and makes no new AI call.
            fakeNow = fakeNow.AddSeconds(20);
            engine.Tick();
            engine.Tick();
            await engine.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(prompts);

            // Revise an existing line in place: line count stays 3 (== Covered), but EditVersion increments.
            Assert.True(store.UpdateLineText(session.Id, "l1", "Revised first line after late correction"));
            Assert.Equal(3, store.GetLineCount(session.Id));

            engine.Tick();
            await engine.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, prompts.Count);
            Assert.Contains("Revised first line after late correction", prompts[1]);

            // Finalizing with no further changes must clone notes instead of mutating the previous snapshot in place.
            var beforeFinalize = engine.Notes;
            Assert.False(beforeFinalize.Final);

            engine.Finish();
            await engine.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, prompts.Count);
            Assert.False(beforeFinalize.Final);
            Assert.True(engine.Notes.Final);
            Assert.True(store.Snapshot(session.Id)!.Notes!.Final);
        }
        finally
        {
            engine.Finish();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static HttpResponseMessage SseResponse(string sseBody) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream"),
        };

    private static HttpResponseMessage JsonCompletion(string content) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content }, finish_reason = "stop" } },
            }), Encoding.UTF8, "application/json"),
        };

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class HangingStream(byte[]? initialBytes = null) : Stream
    {
        private int initialOffset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (initialBytes != null && initialOffset < initialBytes.Length)
            {
                var copy = Math.Min(buffer.Length, initialBytes.Length - initialOffset);
                initialBytes.AsMemory(initialOffset, copy).CopyTo(buffer);
                initialOffset += copy;
                return copy;
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class InMemoryKeyStore : IKeyStore
    {
        private readonly Dictionary<string, string> keys = new(StringComparer.Ordinal);
        public string? Read(string providerId) => keys.TryGetValue(providerId, out var k) ? k : null;
        public bool Save(string providerId, string key) { keys[providerId] = key; return true; }
        public void Remove(string providerId) => keys.Remove(providerId);
    }
}
