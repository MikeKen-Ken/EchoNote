using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Flora.Audio;
using Flora.Speech;
using Xunit;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class CoreConcurrencyAndAiTests : IDisposable
{
    private readonly string tempDir = Directory.CreateTempSubdirectory("flora-conc-").FullName;
    private readonly IKeyStore? originalKeyBackend = AIKey.Backend;
    private readonly InMemoryKeyStore keyStore = new();

    public CoreConcurrencyAndAiTests()
    {
        AIKey.Backend = keyStore;
    }

    public void Dispose()
    {
        AIKey.Backend = originalKeyBackend;
        MachineTranslators.ResetBingSessionForTest();
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    private sealed class InMemoryKeyStore : IKeyStore
    {
        private readonly ConcurrentDictionary<string, string> keys = new(StringComparer.Ordinal);
        public string? Read(string providerId) => keys.TryGetValue(providerId, out var k) ? k : null;
        public bool Save(string providerId, string key) { keys[providerId] = key; return true; }
        public void Remove(string providerId) => keys.TryRemove(providerId, out _);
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

    private static HttpResponseMessage ChatReply(string content, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content }, finish_reason = "stop" } },
            }), Encoding.UTF8, "application/json"),
        };

    private AiProvider MakeProvider(string id, string preset = "custom")
    {
        var p = new AiProvider
        {
            Id = id,
            Preset = preset,
            Name = "Test",
            BaseUrl = "https://conc-test.invalid/v1",
            Model = "test-model",
        };
        AIKey.Save(p.Id, "sk-test-conc");
        return p;
    }

    private static MachineEngine FakeEngine(string id, Func<string, CancellationToken, Task<string>> run) =>
        new(id, id, (code, _) => code, (text, _, _, ct) => run(text, ct));

    private static bool RunOnSeparateThreadAndJoin(Action action, TimeSpan timeout)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        }) { IsBackground = true };
        thread.Start();
        if (!thread.Join(timeout)) return false;
        if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        return true;
    }

    // =========================================================================
    // Finding #4: Unsynchronized live Session.Lines access & TranslateLine race
    // =========================================================================

    [Fact]
    public async Task MeetingController_ConcurrentMutationsRenderAndNotesTick_NeverThrows()
    {
        var store = new SessionStore(Path.Combine(tempDir, "s4-conc"));
        var settings = new AppSettings { TranslationOn = true, Target = "zh-CN", SpeakerVoices = false };
        var ai = new AiClient();
        var translator = new TranslationService(ai)
        {
            Catalog = [FakeEngine("fast", (text, _) => Task.FromResult("译:" + text))],
        };
        var notes = new NotesEngine(ai, store) { Live = () => true };
        using var listen = new ListenEngine(null!, new ModelStore(Path.Combine(tempDir, "models-s4")));
        var controller = new MeetingController(settings, store, translator, notes, listen, () => ["zh-CN"]);
        var source = new PushAudioSource();
        controller.Start(source, automaticNotes: false);
        var sessionId = controller.SessionId!;

        var exceptions = new ConcurrentQueue<Exception>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var writers = Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < 120; i++)
                {
                    controller.OnFinal(new HeardSegment($"Sentence number {i}.", "en", i * 2.0, i * 2.0 + 1.2, false, null));
                    if (i % 3 == 0) controller.AddMine($"My line {i}", "zh-CN", null, "en");
                }
            }
            catch (Exception ex) { exceptions.Enqueue(ex); }
        }, cts.Token);

        var deleters = Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < 120; i++)
                {
                    var lines = store.LinesOf(sessionId);
                    if (lines.Count > 5)
                    {
                        var victim = lines[0];
                        if (i % 2 == 0) store.DeleteLine(sessionId, victim.Id);
                        else store.UpdateLineText(sessionId, victim.Id, $"Edited {i}");
                    }
                    Thread.SpinWait(50);
                }
            }
            catch (Exception ex) { exceptions.Enqueue(ex); }
        }, cts.Token);

        var readers = Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < 200; i++)
                {
                    controller.Render();
                    notes.Tick();
                }
            }
            catch (Exception ex) { exceptions.Enqueue(ex); }
        }, cts.Token);

        await Task.WhenAll(writers, deleters, readers);
        controller.Stop();

        Assert.Empty(exceptions);
    }

    [Fact]
    public async Task MeetingController_TranslateLine_DoesNotMutateDeletedOrManuallyEditedLines()
    {
        var store = new SessionStore(Path.Combine(tempDir, "s4-translate"));
        var settings = new AppSettings { TranslationOn = true, Target = "zh-CN", SpeakerVoices = false };
        var ai = new AiClient();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = new TranslationService(ai)
        {
            Catalog =
            [
                FakeEngine("gated", async (text, ct) =>
                {
                    if (Interlocked.Increment(ref inFlight) >= 3) allStarted.TrySetResult();
                    await gate.Task.WaitAsync(ct);
                    return "STALE:" + text;
                }),
            ],
        };
        var notes = new NotesEngine(ai, store);
        using var listen = new ListenEngine(null!, new ModelStore(Path.Combine(tempDir, "models-s4t")));
        var controller = new MeetingController(settings, store, translator, notes, listen, () => ["zh-CN"]);
        controller.Start(new PushAudioSource(), automaticNotes: false);
        var sessionId = controller.SessionId!;

        controller.OnFinal(new HeardSegment("Alpha line to delete.", "en", 0, 1, false, null));
        controller.OnFinal(new HeardSegment("Beta line to edit.", "en", 5, 6, false, null));
        controller.OnFinal(new HeardSegment("Gamma line untouched.", "en", 10, 11, false, null));

        await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var snapshotBefore = store.LinesOf(sessionId);
        Assert.Equal(3, snapshotBefore.Count);
        var deletedRef = snapshotBefore.Single(l => l.Src.StartsWith("Alpha"));
        var editedRef = snapshotBefore.Single(l => l.Src.StartsWith("Beta"));
        var keptRef = snapshotBefore.Single(l => l.Src.StartsWith("Gamma"));

        Assert.True(store.DeleteLine(sessionId, deletedRef.Id));
        Assert.True(store.UpdateLineText(sessionId, editedRef.Id, "Beta edited manually."));

        var keptUpdated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.LineChanged += changedId =>
        {
            if (changedId == keptRef.Id) keptUpdated.TrySetResult();
        };

        gate.TrySetResult();
        await keptUpdated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        var finalSnap = store.Snapshot(sessionId, freezeLines: true)!;
        Assert.DoesNotContain(finalSnap.Lines, l => l.Id == deletedRef.Id);
        Assert.Null(deletedRef.Dst);

        var editedAfter = finalSnap.Lines.Single(l => l.Id == editedRef.Id);
        Assert.Equal("Beta edited manually.", editedAfter.Src);
        Assert.Null(editedAfter.Dst);

        var keptAfter = finalSnap.Lines.Single(l => l.Id == keptRef.Id);
        Assert.Equal("STALE:Gamma line untouched.", keptAfter.Dst);

        controller.Stop();
    }

    // =========================================================================
    // Finding #5: External events invoked outside internal locks (no deadlock)
    // =========================================================================

    [Fact]
    public async Task MeetingController_CaptureStoppingEndPendingAndError_DoNotDeadlockOnReentry()
    {
        var store = new SessionStore(Path.Combine(tempDir, "s5-mc"));
        var settings = new AppSettings { TranslationOn = false, SpeakerVoices = false };
        var ai = new AiClient();
        var notes = new NotesEngine(ai, store);
        using var listen = new ListenEngine(null!, new ModelStore(Path.Combine(tempDir, "models-s5")));
        var controller = new MeetingController(settings, store, new TranslationService(ai), notes, listen, () => ["zh-CN"]);

        var endPendingChecked = false;
        var captureStoppingChecked = false;

        controller.EndPending += _ =>
        {
            if (endPendingChecked) return;
            endPendingChecked = true;
            // Re-enter lifecycleGate from another thread while EndPending subscriber blocks.
            var done = RunOnSeparateThreadAndJoin(() => controller.TogglePaused(), TimeSpan.FromSeconds(3));
            Assert.True(done, "EndPending subscriber deadlocked on lifecycleGate");
        };

        controller.CaptureStopping += () =>
        {
            captureStoppingChecked = true;
            // Re-enter SetPaused & Stop from another thread while CaptureStopping blocks.
            var done = RunOnSeparateThreadAndJoin(() =>
            {
                controller.SetPaused(true);
                controller.Stop();
            }, TimeSpan.FromSeconds(3));
            Assert.True(done, "CaptureStopping subscriber deadlocked on lifecycleGate");
        };

        controller.Start(new PushAudioSource(), automaticNotes: false);
        controller.SetPaused(true);
        Assert.True(endPendingChecked);

        await Task.Run(() => controller.Stop()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(captureStoppingChecked);
        Assert.False(controller.IsListening);

        // Verify Error event on Start(KeepLocalWav) failure also runs outside lifecycleGate.
        var session = store.Begin(automaticNotes: false);
        store.Mutate(session.Id, s => s.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "hi" }));
        store.End();
        // Make audio.wav path a directory so Pcm16WavWriter throws when resuming with KeepLocalWav.
        Directory.CreateDirectory(Path.Combine(store.SessionFolder(session.Id), "audio.wav"));

        using var listen2 = new ListenEngine(null!, new ModelStore(Path.Combine(tempDir, "models-s5b")));
        var controller2 = new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store),
            listen2, () => ["zh-CN"]) { KeepLocalWav = true };
        var errorChecked = false;
        controller2.Error += _ =>
        {
            errorChecked = true;
            var done = RunOnSeparateThreadAndJoin(() => controller2.Stop(), TimeSpan.FromSeconds(3));
            Assert.True(done, "Error subscriber deadlocked on lifecycleGate");
        };

        Assert.ThrowsAny<Exception>(() => controller2.Start(new PushAudioSource(), session.Id, automaticNotes: false));
        Assert.True(errorChecked);
    }

    [Fact]
    public async Task InboxAutomation_SessionStoreChangedDuringInstall_DoesNotDeadlockOnStatusReentry()
    {
        var folder = Path.Combine(tempDir, "s5-inbox");
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var provider = MakeProvider("inbox-deadlock");
        const string notesJson = """
            {"title":"Sync","summary":"Summary.","conclusions":[{"text":"Done","evidence":["L1"]}],"todos":[]}
            """;
        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) => Task.FromResult(ChatReply(notesJson))));
        var ai = new AiClient(http) { Provider = () => provider };
        var input = new Session
        {
            StartedAt = DateTime.UtcNow.AddMinutes(-5),
            EndedAt = DateTime.UtcNow,
            Lines = [new() { Id = "l1", T = 0, Src = "Done" }],
        };
        var id = store.Import(input);
        var automation = new InboxAutomation(folder);
        automation.Authorize(AiClient.TargetId(provider), []);
        automation.Enqueue(id, input);

        var reentrySucceeded = false;
        store.Changed += () =>
        {
            // Calling Status(id) on another thread acquires InboxAutomation.gate; if gate were held
            // during InstallInboxNotes -> Changed, this synchronous wait would AB-BA deadlock.
            var done = RunOnSeparateThreadAndJoin(() => _ = automation.Status(id), TimeSpan.FromSeconds(3));
            Assert.True(done, "SessionStore.Changed deadlocked on InboxAutomation.gate");
            reentrySucceeded = true;
        };

        var ran = await automation.RunNextAsync(store, ai, _ => true, () => "English", default)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(ran);
        Assert.True(reentrySucceeded);
        Assert.True(store.Snapshot(id)?.Notes?.Final);
    }

    // =========================================================================
    // Finding #6: TranslateDraft resets draftInFlight even on subscriber throw
    // =========================================================================

    [Fact]
    public async Task MeetingController_TranslateDraft_SubsequentPartialTranslatesAfterThrow()
    {
        var store = new SessionStore(Path.Combine(tempDir, "s6-subsequent"));
        var settings = new AppSettings { TranslationOn = true, Target = "zh-CN", SpeakerVoices = false };
        var ai = new AiClient();
        var useEngine = "fail";
        var translator = new TranslationService(ai)
        {
            Machine = () => useEngine,
            Catalog =
            [
                FakeEngine("fail", (_, _) => throw new HttpRequestException("429")),
                FakeEngine("good", (text, _) => Task.FromResult("成功:" + text)),
            ],
        };
        translator.MachineLimited += _ => throw new InvalidOperationException("boom");

        using var listen = new ListenEngine(null!, new ModelStore(Path.Combine(tempDir, "models-s6c")));
        var controller = new MeetingController(settings, store, translator, new NotesEngine(ai, store), listen, () => ["zh-CN"])
        {
            DraftMinInterval = TimeSpan.Zero,
        };
        var gotTranslation = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.SubtitleChanged += sub =>
        {
            if (sub.PartialTranslation.StartsWith("成功:", StringComparison.Ordinal))
                gotTranslation.TrySetResult(sub.PartialTranslation);
        };

        controller.Start(new PushAudioSource(), automaticNotes: false);
        controller.OnPartial("First attempt", "en");

        // Wait for the throwing draft task to finish and clear draftInFlight.
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (controller.DraftInFlight && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.False(controller.DraftInFlight);

        // Switch to healthy engine: subsequent partial MUST translate instead of being stuck forever.
        useEngine = "good";
        controller.OnPartial("Second attempt", "en");

        var result = await gotTranslation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("成功:", result);
        controller.Stop();
    }

    // =========================================================================
    // Finding #7: MeetingEndWatch synchronization & TickEnd non-reentrancy
    // =========================================================================

    [Fact]
    public async Task MeetingEndWatch_ConcurrentTickHeardKeepGoingAndReads_NeverThrows()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var watch = new MeetingEndWatch(new MeetingEndWatch.Config
        {
            FollowApps = true,
            Silence = MeetingEndWatch.Silence.Prompt,
            SilenceAfter = TimeSpan.FromMinutes(10),
        }, start);
        var zoom = new Dictionary<string, string> { ["zoom.exe"] = "Zoom" };
        var teams = new Dictionary<string, string> { ["teams.exe"] = "Teams" };
        var none = new Dictionary<string, string>();
        var exceptions = new ConcurrentQueue<Exception>();

        var tasks = Enumerable.Range(0, 6).Select(worker => Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < 400; i++)
                {
                    var t = start.AddSeconds(i);
                    switch ((worker + i) % 5)
                    {
                        case 0:
                            watch.Tick(t, i % 3 == 0 ? zoom : i % 3 == 1 ? teams : none, said: i % 2 == 0);
                            break;
                        case 1:
                            watch.Heard(t);
                            break;
                        case 2:
                            watch.KeepGoing(t);
                            break;
                        case 3:
                            foreach (var kv in watch.InCall) _ = kv.Key + kv.Value;
                            _ = watch.Waiting;
                            _ = watch.LastSpeech;
                            break;
                        case 4:
                            watch.Settings = new MeetingEndWatch.Config
                            {
                                FollowApps = i % 2 == 0,
                                Silence = MeetingEndWatch.Silence.Prompt,
                                SilenceAfter = TimeSpan.FromMinutes(5 + (i % 5)),
                            };
                            break;
                    }
                }
            }
            catch (Exception ex) { exceptions.Enqueue(ex); }
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Empty(exceptions);
    }

    [Fact]
    public async Task MeetingController_TickEnd_PreventsOverlappingReentrancy()
    {
        var store = new SessionStore(Path.Combine(tempDir, "s7-tick"));
        var settings = new AppSettings { FollowMeetingApps = true, SilenceEnd = MeetingEndWatch.Silence.Off };
        var ai = new AiClient();
        using var listen = new ListenEngine(null!, new ModelStore(Path.Combine(tempDir, "models-s7")));
        var controller = new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store),
            listen, () => ["zh-CN"]);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var concurrent = 0;
        var maxConcurrent = 0;
        var totalCalls = 0;

        controller.ActiveMeetingApps = () =>
        {
            var cur = Interlocked.Increment(ref concurrent);
            Interlocked.Increment(ref totalCalls);
            while (true)
            {
                var prev = Volatile.Read(ref maxConcurrent);
                if (cur <= prev || Interlocked.CompareExchange(ref maxConcurrent, cur, prev) == prev) break;
            }
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            Interlocked.Decrement(ref concurrent);
            return new Dictionary<string, string>();
        };

        controller.Start(new PushAudioSource(), automaticNotes: false);

        var firstTick = Task.Run(() => controller.TickEnd());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Fire 3 overlapping ticks while the first is blocked; all 3 must return immediately without re-entering.
        var overlapping = Task.WhenAll(
            Task.Run(() => controller.TickEnd()),
            Task.Run(() => controller.TickEnd()),
            Task.Run(() => controller.TickEnd()));
        await overlapping.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, Volatile.Read(ref maxConcurrent));
        Assert.Equal(1, Volatile.Read(ref totalCalls));

        release.Set();
        await firstTick.WaitAsync(TimeSpan.FromSeconds(3));
        controller.Stop();
    }

    // =========================================================================
    // Finding #8: AiClient start gate (monotonic clock, 429 slot release, ct)
    // =========================================================================

    [Fact]
    public async Task AiClient_Chat_429BackoffOnNotesReleasesInFlightSlotForTranslate()
    {
        var provider = MakeProvider("ai-429-slot");
        var notesAttempts = new ConcurrentDictionary<int, int>();
        var notesSeenFirst429 = 0;
        var allNotesHit429 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            if (body.Contains("TRANSLATE_URGENT", StringComparison.Ordinal))
                return ChatReply("translated ok");

            // Notes requests return 429 on first attempt, then 200 on retry.
            var key = body.GetHashCode();
            var attempt = notesAttempts.AddOrUpdate(key, 1, (_, prev) => prev + 1);
            if (attempt == 1)
            {
                if (Interlocked.Increment(ref notesSeenFirst429) >= AiClient.MaxInFlight)
                    allNotesHit429.TrySetResult();
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":"rate limited"}""", Encoding.UTF8, "application/json"),
                };
            }
            return ChatReply("notes ok");
        }));

        var client = new AiClient(http) { Provider = () => provider };

        // Launch MaxInFlight (3) concurrent Notes calls that all get 429 and enter 1.0–1.5s backoff.
        var notesTasks = Enumerable.Range(0, AiClient.MaxInFlight)
            .Select(i => client.Chat($"notes-body-{i}", "Summarize", AiClient.Priority.Notes))
            .ToArray();

        await allNotesHit429.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Give the finally { Release(); } a tiny moment to run before entering Task.Delay.
        await Task.Delay(50);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var translated = await client.Chat("TRANSLATE_URGENT", "Translate.", AiClient.Priority.Translate)
            .WaitAsync(TimeSpan.FromSeconds(2));
        sw.Stop();

        Assert.Equal("translated ok", translated);
        // Must complete well under the >=1000ms 429 backoff delay of the 3 Notes requests.
        Assert.True(sw.ElapsedMilliseconds < 900, $"Translate was starved during Notes 429 backoff ({sw.ElapsedMilliseconds} ms)");

        var notesResults = await Task.WhenAll(notesTasks).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(notesResults, r => Assert.Equal("notes ok", r));
        Assert.Equal(0, client.InFlight);
    }

    [Fact]
    public async Task AiClient_Acquire_PreCanceledAndQueuedCancellationDoNotLeakSlots()
    {
        var client = new AiClient();

        // Pre-canceled token on fast path throws without incrementing InFlight.
        using (var pre = new CancellationTokenSource())
        {
            pre.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.AcquireForTest(AiClient.Priority.Translate, 0, pre.Token));
        }
        Assert.Equal(0, client.InFlight);
        Assert.Equal(0, client.Queued);

        // Fill all MaxInFlight slots, queue a waiter, cancel it, verify clean removal & zero leak.
        for (var i = 0; i < AiClient.MaxInFlight; i++)
            await client.AcquireForTest(AiClient.Priority.Translate, 0, default);
        Assert.Equal(AiClient.MaxInFlight, client.InFlight);

        using var waiterCts = new CancellationTokenSource();
        var queuedTask = client.AcquireForTest(AiClient.Priority.Translate, 0, waiterCts.Token);
        Assert.Equal(1, client.Queued);

        waiterCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, client.Queued);
        Assert.Equal(AiClient.MaxInFlight, client.InFlight);

        for (var i = 0; i < AiClient.MaxInFlight; i++)
            client.ReleaseForTest();
        Assert.Equal(0, client.InFlight);
    }

    [Fact]
    public async Task AiClient_StartGate_ClockRollbackNeverFreezesWait()
    {
        long fakeMs = 10_000_000;
        var client = new AiClient { NowMs = () => Interlocked.Read(ref fakeMs) };

        await client.AcquireForTest(AiClient.Priority.Translate, 0.05, default);
        client.ReleaseForTest();

        // Even if a clock jumps backward by 1 hour, waitMs is clamped to spacingMs (50 ms) — never 1 hour.
        Interlocked.Add(ref fakeMs, -3_600_000);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await client.AcquireForTest(AiClient.Priority.Translate, 0.05, default).WaitAsync(TimeSpan.FromSeconds(2));
        sw.Stop();
        client.ReleaseForTest();

        Assert.True(sw.ElapsedMilliseconds < 1000, $"Expected clamped spacing delay, took {sw.ElapsedMilliseconds} ms");
        Assert.Equal(0, client.InFlight);
    }

    // =========================================================================
    // Finding #9: MachineTranslators immutable BingAuth & CAS invalidation
    // =========================================================================

    [Fact]
    public async Task MachineTranslators_BingAuth_CasInvalidationDoesNotClobberNewerSessionAndNeverTears()
    {
        MachineTranslators.ResetBingSessionForTest();
        long now = 1_000;

        var auth1 = await MachineTranslators.GetOrRefreshBingSessionAsync(
            _ => Task.FromResult(new MachineTranslators.BingAuth("ig-1", "key-1", "tok-1", now + 1000)),
            () => Interlocked.Read(ref now), default);
        Assert.Equal("ig-1", auth1.Ig);

        // Advance time past auth1 expiry so a refresh produces auth2.
        Interlocked.Exchange(ref now, 5_000);
        var auth2 = await MachineTranslators.GetOrRefreshBingSessionAsync(
            _ => Task.FromResult(new MachineTranslators.BingAuth("ig-2", "key-2", "tok-2", now + 10_000)),
            () => Interlocked.Read(ref now), default);
        Assert.Equal("ig-2", auth2.Ig);

        // Stale invalidation of auth1 must NOT clobber auth2.
        Assert.False(MachineTranslators.InvalidateBingSession(auth1));
        Assert.Same(auth2, MachineTranslators.CurrentBingSession);

        // Valid invalidation of auth2 succeeds.
        Assert.True(MachineTranslators.InvalidateBingSession(auth2));
        Assert.Null(MachineTranslators.CurrentBingSession);

        // Concurrent refresh & invalidation stress: every read must be internally consistent (no struct tearing).
        var gen = 0;
        var exceptions = new ConcurrentQueue<Exception>();
        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < 60; i++)
                {
                    var current = await MachineTranslators.GetOrRefreshBingSessionAsync(_ =>
                    {
                        var g = Interlocked.Increment(ref gen);
                        return Task.FromResult(new MachineTranslators.BingAuth($"ig-{g}", $"key-{g}", $"tok-{g}", 100_000));
                    }, () => 5_000, default);

                    Assert.NotNull(current.Ig);
                    Assert.NotNull(current.Key);
                    Assert.NotNull(current.Token);
                    var suffix = current.Ig["ig-".Length..];
                    Assert.Equal("key-" + suffix, current.Key);
                    Assert.Equal("tok-" + suffix, current.Token);

                    if (i % 3 == 0) MachineTranslators.InvalidateBingSession(current);
                }
            }
            catch (Exception ex) { exceptions.Enqueue(ex); }
        })).ToArray();

        await Task.WhenAll(workers);
        Assert.Empty(exceptions);
    }

    // =========================================================================
    // Finding #16: NotesEngine FIFO queue preserving manual regen & OnFinalNotes
    // =========================================================================

    [Fact]
    public async Task NotesEngine_QueuedFinals_PreserveManualRegenInFifoOrderAndAwaitCompletion()
    {
        var store = new SessionStore(Path.Combine(tempDir, "s16-fifo"));
        var provider = MakeProvider("notes-fifo");

        var sA = store.Begin();
        store.Mutate(sA.Id, s => s.Lines.Add(new TranscriptLine { Id = "a1", T = 1, Src = "Session A topic" }));
        store.End();

        var sB = store.Begin();
        store.Mutate(sB.Id, s =>
        {
            s.Lines.Add(new TranscriptLine { Id = "b1", T = 1, Src = "Session B topic" });
            // Pre-existing final notes on B so an automatic pass would skip it, whereas manual MUST regenerate!
            s.Notes = new MeetingNotes { Title = "Old B", Summary = "Old summary", Covered = 1, Final = true };
        });
        store.End();

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callOrder = new ConcurrentQueue<string>();
        var callCount = 0;

        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            var n = Interlocked.Increment(ref callCount);
            if (n == 1)
            {
                callOrder.Enqueue("A-live");
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
                return ChatReply("""{"title":"A live","summary":"Live A summary","conclusions":[],"todos":[]}""");
            }
            if (body.Contains("Session B topic", StringComparison.Ordinal))
            {
                callOrder.Enqueue("B-manual");
                return ChatReply("""{"title":"B fresh","summary":"Regenerated B summary","conclusions":[],"todos":[]}""");
            }
            callOrder.Enqueue("A-final");
            return ChatReply("""{"title":"A final","summary":"Final A summary","conclusions":[],"todos":[]}""");
        }));

        var ai = new AiClient(http) { Provider = () => provider };
        var engine = new NotesEngine(ai, store) { Language = () => "English" };

        // 1. Start live update on session A so engine is in-flight.
        var firstTask = engine.Update(sA.Id, final: false);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 2. While A is in flight, queue manual regeneration for B, then automatic completion for A (which
        //    previously overwrote single-slot pendingFinal and dropped B!).
        var taskB = engine.Update(sB.Id, final: true);
        var taskBDup = engine.Update(sB.Id, final: true);
        engine.CompleteAutomatically(sA.Id);

        // Queued manual Update must return a real completion Task (not Task.CompletedTask) and deduplicate.
        Assert.False(taskB.IsCompleted);
        Assert.Same(taskB, taskBDup);

        // Also add a new line to A so A's queued automatic final actually runs an AI call.
        store.Mutate(sA.Id, s => s.Lines.Add(new TranscriptLine { Id = "a2", T = 2, Src = "Session A ending" }));

        releaseFirst.TrySetResult();

        await taskB.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Regenerated B summary", store.Snapshot(sB.Id)!.Notes!.Summary);

        await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
        await engine.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["A-live", "B-manual", "A-final"], callOrder.ToArray());
        Assert.True(store.Snapshot(sA.Id)!.Notes!.Final);
        Assert.Equal("Final A summary", store.Snapshot(sA.Id)!.Notes!.Summary);
    }

    [Fact]
    public async Task NotesEngine_OnFinalNotesThrow_DoesNotMarkNotesFailed()
    {
        var store = new SessionStore(Path.Combine(tempDir, "s16-hook"));
        var provider = MakeProvider("notes-hook");
        var s = store.Begin();
        store.Mutate(s.Id, cur => cur.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "Ship release Friday." }));
        store.End();

        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(ChatReply("""{"title":"Release","summary":"Ship Friday.","conclusions":[],"todos":[]}"""))));
        var ai = new AiClient(http) { Provider = () => provider };
        var engine = new NotesEngine(ai, store)
        {
            Language = () => "English",
            OnFinalNotes = _ => throw new IOException("export target unavailable"),
        };

        await engine.Update(s.Id, final: true);

        Assert.Equal(NotesEngine.State.Idle, engine.Status);
        Assert.Null(engine.LastFailedId);
        Assert.Null(engine.LastError);
        var saved = store.Snapshot(s.Id)!.Notes;
        Assert.NotNull(saved);
        Assert.True(saved!.Final);
        Assert.Equal("Ship Friday.", saved.Summary);
    }

    // =========================================================================
    // Finding #19b-c: Translator CancellationToken/limitedSaid & bounded standIns
    // =========================================================================

    [Fact]
    public async Task TranslationService_Translate_RespectsCancellationWithoutRestingEngine()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var svc = new TranslationService(new AiClient())
        {
            Catalog =
            [
                FakeEngine("slow", async (_, ct) =>
                {
                    started.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    return "never";
                }),
            ],
        };
        var limitedCount = 0;
        svc.MachineLimited += _ => Interlocked.Increment(ref limitedCount);

        using var cts = new CancellationTokenSource();
        var task = svc.Translate("hello", "en", "zh-CN", TranslationService.Kind.Sentence, ct: cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(svc.MachineResting);
        Assert.Equal(0, Volatile.Read(ref limitedCount));
    }

    [Fact]
    public async Task TranslationService_MachineLimited_FiresOnlyOnceUnderConcurrentFailures()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var svc = new TranslationService(new AiClient())
        {
            Catalog =
            [
                FakeEngine("fail", async (_, ct) =>
                {
                    await gate.Task.WaitAsync(ct);
                    throw new HttpRequestException("429");
                }),
            ],
        };
        var limitedCount = 0;
        svc.MachineLimited += _ => Interlocked.Increment(ref limitedCount);

        var tasks = Enumerable.Range(0, 16)
            .Select(_ => svc.Translate("hello", "en", "zh-CN", TranslationService.Kind.Draft))
            .ToArray();
        gate.TrySetResult();
        await Task.WhenAll(tasks);

        Assert.Equal(1, Volatile.Read(ref limitedCount));
    }

    [Fact]
    public async Task MeetingController_StandInsAndSettled_AreBoundedAcrossLongMeeting()
    {
        var store = new SessionStore(Path.Combine(tempDir, "s19-bound"));
        var settings = new AppSettings { TranslationOn = true, Target = "zh-CN", SpeakerVoices = false };
        var ai = new AiClient();
        var translator = new TranslationService(ai)
        {
            Catalog = [FakeEngine("instant", (text, _) => Task.FromResult("译:" + text))],
        };
        using var listen = new ListenEngine(null!, new ModelStore(Path.Combine(tempDir, "models-s19")));
        var controller = new MeetingController(settings, store, translator, new NotesEngine(ai, store), listen, () => ["zh-CN"])
        {
            DraftMinInterval = TimeSpan.Zero,
        };

        TaskCompletionSource? draftReady = null;
        controller.SubtitleChanged += sub =>
        {
            if (sub.Live && sub.PartialTranslation.Length > 0)
                draftReady?.TrySetResult();
        };

        controller.Start(new PushAudioSource(), automaticNotes: false);
        var sessionId = controller.SessionId!;

        // Emit 90 distinct utterances (exceeding MaxStandIns = 64) where every line settles its draft on screen.
        const int total = MeetingController.MaxStandIns + 26;
        for (var i = 0; i < total; i++)
        {
            var sentence = $"Utterance number {i} is complete.";
            draftReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.OnPartial(sentence, "en");
            await draftReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
            controller.OnFinal(new HeardSegment(sentence, "en", i * 15.0, i * 15.0 + 2.0, false, null));
        }

        var lines = store.LinesOf(sessionId);
        Assert.Equal(total, lines.Count);
        Assert.Equal(MeetingController.MaxStandIns, controller.StandInCount);
        Assert.Equal(MeetingController.MaxStandIns, controller.SettledCount);
        // Oldest settled line was pruned, newest settled line is still retained.
        Assert.Null(controller.Shown(lines[0].Id));
        Assert.NotNull(controller.Shown(lines[^1].Id));
        controller.Stop();
    }
}
