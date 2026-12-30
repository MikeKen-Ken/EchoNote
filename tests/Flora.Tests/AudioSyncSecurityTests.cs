using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flora.Audio;
using Flora.Speak;
using Flora.Speech;
using Flora.Sync;
#if WINDOWS
using System.Diagnostics;
using NAudio.Wave;
#endif

namespace Flora.Tests;

public sealed class AudioSyncSecurityTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            : this((req, _) => Task.FromResult(responder(req))) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return responder(request, cancellationToken);
        }
    }

    private sealed class ConditionalSyncTransport : ISyncTransport
    {
        private readonly object gate = new();
        private readonly Dictionary<string, (byte[] Data, string ETag)> files = new(StringComparer.Ordinal);
        public int DeleteCount { get; private set; }
        public int PreconditionFailAllManifestPuts { get; set; }
        public Func<string, CancellationToken, Task>? OnBeforeGet { get; set; }
        public Action<string>? OnBeforePutIfAbsent { get; set; }

        public byte[]? RawFile(string path)
        {
            lock (gate) return files.TryGetValue(path, out var v) ? v.Data.ToArray() : null;
        }

        public void SeedFile(string path, byte[] data)
        {
            lock (gate) files[path] = (data.ToArray(), Guid.NewGuid().ToString("N")[..16]);
        }

        public Task<SyncTestResult> TestConnectionAsync(CancellationToken ct = default) =>
            Task.FromResult(new SyncTestResult(true));

        public Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default) =>
            Task.CompletedTask;

        public async Task<SyncBlobResult> GetAsync(string relativePath, string? ifNoneMatch = null, CancellationToken ct = default)
        {
            if (OnBeforeGet != null) await OnBeforeGet(relativePath, ct);
            lock (gate)
            {
                if (!files.TryGetValue(relativePath, out var entry))
                    return new SyncBlobResult(SyncBlobStatus.NotFound);
                if (!string.IsNullOrEmpty(ifNoneMatch) && string.Equals(ifNoneMatch, entry.ETag, StringComparison.Ordinal))
                    return new SyncBlobResult(SyncBlobStatus.NotModified, ETag: entry.ETag);
                return new SyncBlobResult(SyncBlobStatus.Ok, entry.Data.ToArray(), entry.ETag);
            }
        }

        public Task<SyncPutResult> PutAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", string? ifMatch = null, CancellationToken ct = default)
        {
            lock (gate)
            {
                if (relativePath == "manifest.dat" && PreconditionFailAllManifestPuts > 0)
                {
                    PreconditionFailAllManifestPuts--;
                    return Task.FromResult(new SyncPutResult(SyncPutStatus.PreconditionFailed));
                }
                if (!string.IsNullOrEmpty(ifMatch) && files.TryGetValue(relativePath, out var existing)
                    && !string.Equals(ifMatch, existing.ETag, StringComparison.Ordinal))
                {
                    return Task.FromResult(new SyncPutResult(SyncPutStatus.PreconditionFailed));
                }
                var etag = Guid.NewGuid().ToString("N")[..16];
                files[relativePath] = (data.ToArray(), etag);
                return Task.FromResult(new SyncPutResult(SyncPutStatus.Ok, etag));
            }
        }

        public Task<SyncPutResult> PutIfAbsentAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", CancellationToken ct = default)
        {
            OnBeforePutIfAbsent?.Invoke(relativePath);
            lock (gate)
            {
                if (files.ContainsKey(relativePath))
                    return Task.FromResult(new SyncPutResult(SyncPutStatus.PreconditionFailed));
                var etag = Guid.NewGuid().ToString("N")[..16];
                files[relativePath] = (data.ToArray(), etag);
                return Task.FromResult(new SyncPutResult(SyncPutStatus.Ok, etag));
            }
        }

        public Task DeleteAsync(string relativePath, CancellationToken ct = default)
        {
            lock (gate)
            {
                DeleteCount++;
                files.Remove(relativePath);
                return Task.CompletedTask;
            }
        }

        public void Dispose() { }
    }

    private sealed class SyncFixture : IDisposable
    {
        public string Root { get; }
        public SessionStore Store { get; }
        public Glossary Glossary { get; }
        public List<NoteTemplate> Templates { get; set; } = [];
        public SyncSettings Settings { get; }
        public SyncEngine Engine { get; }

        public SyncFixture(ISyncTransport transport, bool encrypt = false, string? passphrase = null)
        {
            Root = Path.Combine(Path.GetTempPath(), "flora-sec-sync-" + Guid.NewGuid().ToString("N")[..10]);
            Directory.CreateDirectory(Root);
            Store = new SessionStore(Path.Combine(Root, "Sessions"));
            Glossary = new Glossary(Path.Combine(Root, "glossary.json"));
            Settings = new SyncSettings
            {
                Enabled = true,
                ServerUrl = "https://dav.jianguoyun.com/dav/",
                RemoteFolder = "FloraSync",
                Username = "user@example.com",
                EncryptEnabled = encrypt,
            };
            Engine = new SyncEngine(
                () => Settings,
                Store,
                Glossary,
                () => Templates,
                next => Templates = next.ToList(),
                _ => transport,
                () => "app-pass",
                () => passphrase,
                Path.Combine(Root, "sync-state.json"));
        }

        public Session AddCompleted(string title, string text)
        {
            var s = Store.Begin();
            Store.Mutate(s.Id, x =>
            {
                x.Title = title;
                x.Renamed = true;
                x.Lines.Add(new TranscriptLine { Id = "l1", T = 1.0, Speaker = "them", Src = text });
            });
            Store.End(s.StartedAt.AddMinutes(2));
            return Store.Snapshot(s.Id)!;
        }

        public void Dispose()
        {
            Engine.Dispose();
            try { Directory.Delete(Root, true); } catch { }
        }
    }

    // ── #3 [P0]: Concurrent E2EE initialization converges on first salt via If-None-Match: * ──

    [Fact]
    public async Task SyncEngine_ConcurrentE2eeInit_SecondDeviceAdoptsWinningSaltOn412()
    {
        var remote = new ConditionalSyncTransport();
        var passphrase = "shared-secret-passphrase";

        using var devA = new SyncFixture(remote, encrypt: true, passphrase: passphrase);
        using var devB = new SyncFixture(remote, encrypt: true, passphrase: passphrase);

        var mA = devA.AddCompleted("会议 A", "来自设备 A 的加密内容");
        var mB = devB.AddCompleted("会议 B", "来自设备 B 的加密内容");

        // Simulate device B reading missing meta/e2ee.json, then device A wins creation right before B's PutIfAbsentAsync.
        var raced = false;
        remote.OnBeforePutIfAbsent = path =>
        {
            if (path == "meta/e2ee.json" && !raced)
            {
                raced = true;
                var winnerSalt = SyncCodec.GenerateSalt();
                var winnerKey = SyncCodec.DeriveKey(passphrase, winnerSalt);
                var winnerHeader = new SyncE2eeHeader
                {
                    Version = 1,
                    Salt = Convert.ToBase64String(winnerSalt),
                    Check = SyncCodec.CreateKeyCheck(winnerKey),
                };
                var bytes = JsonSerializer.SerializeToUtf8Bytes(winnerHeader, Json.Options);
                remote.SeedFile("meta/e2ee.json", bytes);
            }
        };

        var rB = await devB.Engine.SyncNowAsync();
        Assert.True(rB.Ok, rB.Detail);
        Assert.True(raced);

        var rA = await devA.Engine.SyncNowAsync();
        Assert.True(rA.Ok, rA.Detail);

        // Both devices converged on the winning salt and can decrypt each other's meetings.
        Assert.NotNull(devA.Store.Get(mB.Id));
        Assert.Equal("来自设备 B 的加密内容", devA.Store.Get(mB.Id)!.Lines[0].Src);

        var rB2 = await devB.Engine.SyncNowAsync();
        Assert.True(rB2.Ok, rB2.Detail);
        Assert.NotNull(devB.Store.Get(mA.Id));
        Assert.Equal("来自设备 A 的加密内容", devB.Store.Get(mA.Id)!.Lines[0].Src);
    }

    [Fact]
    public async Task Transports_PutIfAbsentAsync_SendsIfNoneMatchWildcardAndHandles412()
    {
        var sawDavHeader = false;
        var davHandler = new StubHttpHandler(req =>
        {
            if (req.Method.Method == "MKCOL") return new HttpResponseMessage(HttpStatusCode.Created);
            if (req.Method == HttpMethod.Put)
            {
                sawDavHeader = req.Headers.TryGetValues("If-None-Match", out var vals) && vals.Contains("*");
                return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var dav = new WebDavTransport("https://dav.example.com/dav/", "FloraSync", "u", "p", davHandler);
        var davRes = await dav.PutIfAbsentAsync("meta/e2ee.json", "{}"u8.ToArray(), "application/json");
        Assert.True(sawDavHeader);
        Assert.Equal(SyncPutStatus.PreconditionFailed, davRes.Status);

        var sawS3Header = false;
        var s3Handler = new StubHttpHandler(req =>
        {
            sawS3Header = req.Headers.TryGetValues("If-None-Match", out var vals) && vals.Contains("*");
            return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
        });
        using var s3 = new S3Transport("https://s3.us-east-1.amazonaws.com", "bucket", "us-east-1", "FloraSync", "AK", "SK", pathStyle: true, handler: s3Handler);
        var s3Res = await s3.PutIfAbsentAsync("meta/e2ee.json", "{}"u8.ToArray(), "application/json");
        Assert.True(sawS3Header);
        Assert.Equal(SyncPutStatus.PreconditionFailed, s3Res.Status);
    }

    // ── #4 [P1]: SteadySource bounded chunks, suspend jump cap, and Failed unsubscribe ──

    private sealed class FakeAudioSource : IAudioSource
    {
        public event Action<float[]>? Samples;
        public event Action<string>? Failed;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void EmitSamples(float[] data) => Samples?.Invoke(data);
        public void EmitFailed(string msg) => Failed?.Invoke(msg);
    }

    [Fact]
    public void SteadySource_HugeClockJump_UsesBoundedChunksCapsSilenceAndUnsubscribesFailedOnDispose()
    {
        var now = 0.0;
        var inner = new FakeAudioSource();
        var steady = new SteadySource(inner, () => now);
        var chunks = new List<float[]>();
        var failures = new List<string>();
        steady.Samples += c => chunks.Add(c);
        steady.Failed += f => failures.Add(f);

        steady.Start();
        now = 3600.0; // Simulate 1-hour system sleep/suspend gap
        steady.Tick();

        Assert.NotEmpty(chunks);
        Assert.All(chunks, c => Assert.InRange(c.Length, 1, SteadySource.SilenceChunkSize));
        Assert.True(chunks.Sum(c => (long)c.Length) <= SteadySource.MaxCatchUpSamples);

        // After resyncing, normal audio resumes cleanly without extra catch-up burst.
        chunks.Clear();
        now = 3600.1;
        inner.EmitSamples(new float[1600]);
        Assert.Single(chunks);
        Assert.Equal(1600, chunks[0].Length);

        // Dispose must stop Tick() and unsubscribe inner.Failed.
        steady.Dispose();
        chunks.Clear();
        now = 3610.0;
        steady.Tick();
        Assert.Empty(chunks);

        inner.EmitFailed("late failure after dispose");
        Assert.Empty(failures);
    }

    // ── #7 [P1]: SyncCodec gzip bomb rejection, v1 compatibility, and v2 AAD ──

    [Fact]
    public void SyncCodec_RejectsGzipBomb_KeepsV1Compat_AndEnforcesV2Aad()
    {
        // Build a highly compressible payload (2 MB of zeroes) that compresses to a few KB.
        var bigZeroes = new byte[2 * 1024 * 1024];
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            gz.Write(bigZeroes, 0, bigZeroes.Length);
        var bomb = ms.ToArray();
        Assert.True(bomb.Length < 10_000);

        var ex = Assert.Throws<SyncTransportException>(() => SyncCodec.DecodeWithAad(bomb, null, null, maxDecompressedBytes: 64 * 1024));
        Assert.Equal(SyncFailure.CorruptData, ex.Failure);

        // V1 backward compatibility round-trip
        var key = SyncCodec.DeriveKey("pass-123", SyncCodec.GenerateSalt());
        var plain = Encoding.UTF8.GetBytes("{\"hello\":\"v1\"}");
        var v1 = SyncCodec.Encode(plain, key);
        Assert.Equal("HYE1", Encoding.ASCII.GetString(v1, 0, 4));
        Assert.Equal(plain, SyncCodec.Decode(v1, key));

        // Additive V2 AAD binds object path
        var v2 = SyncCodec.EncodeWithAad(plain, key, "sessions/2026-12/m1.dat");
        Assert.True(SyncCodec.IsEncrypted(v2));
        Assert.Equal("HYE2", Encoding.ASCII.GetString(v2, 0, 4));
        Assert.Equal(plain, SyncCodec.DecodeWithAad(v2, key, "sessions/2026-12/m1.dat"));

        var aadEx = Assert.Throws<SyncTransportException>(() => SyncCodec.DecodeWithAad(v2, key, "sessions/2026-12/other.dat"));
        Assert.Equal(SyncFailure.WrongPassphrase, aadEx.Failure);
    }

    // ── #8 [P1]: Strict relative-path validation on WebDavTransport, S3Transport, and SyncPathValidator ──

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../secret")]
    [InlineData("a/../b")]
    [InlineData("a\\b")]
    [InlineData("/leading/slash")]
    [InlineData("a/./b")]
    [InlineData("a//b")]
    [InlineData("C:evil.dat")]
    public async Task SyncTransports_RejectTraversalAndMalformedPaths(string badPath)
    {
        var ex = Assert.Throws<SyncTransportException>(() => SyncPathValidator.ValidateRelativePath(badPath));
        Assert.Equal(SyncFailure.CorruptData, ex.Failure);

        var okHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var dav = new WebDavTransport("https://dav.example.com/dav/", "FloraSync", "u", "p", okHandler);
        using var s3 = new S3Transport("https://s3.us-east-1.amazonaws.com", "bucket", "us-east-1", "FloraSync", "AK", "SK", pathStyle: true, handler: okHandler);

        var davEx = await Assert.ThrowsAsync<SyncTransportException>(() => dav.GetAsync(badPath));
        Assert.Equal(SyncFailure.CorruptData, davEx.Failure);

        var s3Ex = await Assert.ThrowsAsync<SyncTransportException>(() => s3.GetAsync(badPath));
        Assert.Equal(SyncFailure.CorruptData, s3Ex.Failure);

        Assert.Empty(okHandler.Requests);
    }

    [Fact]
    public async Task SyncEngine_RejectsCraftedDotDotSessionIdInRemoteBlob()
    {
        var remote = new ConditionalSyncTransport();
        var evilSession = new Session
        {
            Id = "..",
            Title = "evil",
            StartedAt = DateTime.UtcNow.AddMinutes(-5),
            EndedAt = DateTime.UtcNow,
            Lines = [new TranscriptLine { Id = "l1", T = 1.0, Speaker = "them", Src = "crafted" }],
        };
        var evilBytes = JsonSerializer.SerializeToUtf8Bytes(evilSession, Json.Options);
        remote.SeedFile("sessions/2026-12/crafted.dat", SyncCodec.Encode(evilBytes, null));
        var manifest = new SyncManifest
        {
            Version = 1,
            UpdatedAt = DateTime.UtcNow,
            Sessions = new(StringComparer.Ordinal)
            {
                [".."] = new SyncSessionEntry
                {
                    Id = "..",
                    Path = "sessions/2026-12/crafted.dat",
                    UpdatedAt = DateTime.UtcNow,
                    Sha256 = SyncCodec.Sha256Hex(evilBytes),
                    Deleted = false,
                },
            },
        };
        remote.SeedFile("manifest.dat", SyncCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(manifest, Json.Options), null));

        using var fixture = new SyncFixture(remote);
        var res = await fixture.Engine.SyncNowAsync();
        Assert.True(res.Ok);
        Assert.Equal(0, res.Summary!.DownloadedSessions);
        Assert.Empty(fixture.Store.All);
    }

    // ── #9 [P1]: Defer remote deletes and local mutations until manifest PUT succeeds ──

    [Fact]
    public async Task SyncEngine_On412Exhaustion_PerformsNoRemoteDeletesAndNoLocalMutations()
    {
        var remote = new ConditionalSyncTransport();
        using var devA = new SyncFixture(remote);
        using var devB = new SyncFixture(remote);

        var m1 = devA.AddCompleted("保留会议", "本地和远端都有的会议");
        Assert.True((await devA.Engine.SyncNowAsync()).Ok);
        Assert.True((await devB.Engine.SyncNowAsync()).Ok);

        // Device B adds a second meeting and glossary term on remote.
        var m2 = devB.AddCompleted("远端新会议", "不应在412失败时落盘");
        devB.Glossary.Save(new GlossaryTerm { Id = "g-remote", Text = "远端术语" });
        Assert.True((await devB.Engine.SyncNowAsync()).Ok);

        // Device A deletes m1 locally; force all manifest PUT retries to fail with 412.
        devA.Store.Delete(m1.Id);
        remote.PreconditionFailAllManifestPuts = 10;
        var deletesBefore = remote.DeleteCount;

        var res = await devA.Engine.SyncNowAsync();
        Assert.False(res.Ok);
        Assert.Equal(SyncFailure.ConflictRetryExhausted, res.Failure);
        Assert.Equal(deletesBefore, remote.DeleteCount);
        Assert.Null(devA.Store.Get(m2.Id));
        Assert.DoesNotContain(devA.Glossary.Terms, t => t.Id == "g-remote");
    }

    // ── #10 [P1] & #20 [P2]: RemoteAsr Dispose cancellation, response cap, and HTTPS-for-key check ──

    [Fact]
    public async Task RemoteAsrRecognizer_DisposeCancelsInFlightRequestQuickly()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpHandler(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var http = new HttpClient(handler);
        var cfg = new RemoteAsrSettings
        {
            Provider = RemoteAsrPresets.Custom,
            Protocol = RemoteAsrProtocols.OpenAi,
            BaseUrl = "http://127.0.0.1:18080/v1",
            TimeoutSeconds = 30,
            FallbackToLocal = false,
        };
        var rec = new RemoteAsrRecognizer(cfg, keyReader: () => "sk-test", httpClient: http);
        var audio = Enumerable.Repeat(0.2f, Recognizer.SampleRate / 2).ToArray();

        var recognizeTask = Task.Run(() => rec.Recognize(audio));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        rec.Dispose();
        var result = await recognizeTask.WaitAsync(TimeSpan.FromSeconds(2));
        sw.Stop();

        Assert.Equal("", result.Text);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RemoteAsr_RejectsPlaintextHttpKeyForNonLoopbackAndCapsOversizedResponse()
    {
        var cloudHttp = new RemoteAsrSettings
        {
            Provider = RemoteAsrPresets.OpenAi,
            Protocol = RemoteAsrProtocols.OpenAi,
            BaseUrl = "http://api.openai.com/v1",
        };
        Assert.False(cloudHttp.HasValidEndpoint());

        var cloudHttps = new RemoteAsrSettings
        {
            Provider = RemoteAsrPresets.OpenAi,
            Protocol = RemoteAsrProtocols.OpenAi,
            BaseUrl = "https://api.openai.com/v1",
        };
        Assert.True(cloudHttps.HasValidEndpoint());

        foreach (var loopback in new[] { "http://127.0.0.1:8000/v1", "http://localhost:8000/v1", "http://[::1]:8000/v1" })
        {
            var localCfg = new RemoteAsrSettings
            {
                Provider = RemoteAsrPresets.OpenAi,
                Protocol = RemoteAsrProtocols.OpenAi,
                BaseUrl = loopback,
            };
            Assert.True(localCfg.HasValidEndpoint());
        }

        // Oversized response (>1 MB) is rejected cleanly.
        var oversized = new string('x', RemoteAsrRecognizer.MaxResponseBytes + 1024);
        using var content = new StringContent(oversized, Encoding.UTF8, "application/json");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            RemoteAsrRecognizer.ReadBoundedStringAsync(content, RemoteAsrRecognizer.MaxResponseBytes, CancellationToken.None));
    }

    // ── #12 [P1]: SpeakEngine concurrent Press/SpeakText only allows one active transition ──

    private sealed class CountingSpeakPlatform : ISpeakPlatform
    {
        public int OpenMicCalls;
        public bool VirtualMicInstalled => true;
        public string MissingVirtualMic => "missing";
        public IAudioSource OpenMic(string? id)
        {
            Interlocked.Increment(ref OpenMicCalls);
            return new FakeAudioSource();
        }
        public Task PlayStream(IAsyncEnumerable<byte[]> pcm, bool intoRoom, bool monitor, CancellationToken ct) => Task.CompletedTask;
        public Task PlayWav(byte[] wav, bool intoRoom, bool monitor) => Task.CompletedTask;
        public bool HasVoice(string language, string? preferredVoice) => true;
        public Task<byte[]?> Synthesize(string text, string language, string? preferredVoice) => Task.FromResult<byte[]?>(null);
        public string MissingVoice(string language) => "missing";
    }

    private sealed class DummyRecognizer : ISpeechRecognizer
    {
        public AsrModel Model => AsrModel.SenseVoice;
        public bool IsRemote => false;
        public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }
        public Recognized Recognize(float[] samples) => new("", "");
        public void Dispose() { }
    }

    [Fact]
    public async Task SpeakEngine_ConcurrentPressCalls_OnlyOpensMicOnce()
    {
        var platform = new CountingSpeakPlatform();
        using var rec = new DummyRecognizer();
        var engine = new SpeakEngine(
            new AppSettings { SpeakTarget = "en" },
            rec,
            new TranslationService(new AiClient()),
            () => "en",
            () => ["zh-Hans-CN"],
            platform: platform);

        var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
        {
            gate.Wait();
            engine.Press();
        })).ToArray();
        gate.Set();
        await Task.WhenAll(tasks);

        Assert.Equal(SpeakEngine.State.Recording, engine.Status);
        Assert.Equal(1, platform.OpenMicCalls);
        engine.Release();
        Assert.Equal(SpeakEngine.State.Idle, engine.Status);
    }

    // ── #10 [P1]: ListenEngine stops cleanly and emits no events after Stop() ──

    [Fact]
    public void ListenEngine_AfterStop_EmitsNoEventsAndCleansUpSubscriptions()
    {
        var tempModels = Path.Combine(Path.GetTempPath(), "flora-listen-stop-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempModels);
        try
        {
            using var rec = new DummyRecognizer();
            using var engine = new ListenEngine(rec, new ModelStore(tempModels));
            var src = new FakeAudioSource();
            engine.Start(src);
            Assert.True(engine.IsRunning);

            engine.Stop();
            Assert.False(engine.IsRunning);

            var eventsAfterStop = 0;
            engine.Final += _ => Interlocked.Increment(ref eventsAfterStop);
            engine.Partial += (_, _) => Interlocked.Increment(ref eventsAfterStop);
            engine.Audio += (_, _) => Interlocked.Increment(ref eventsAfterStop);
            engine.Failed += _ => Interlocked.Increment(ref eventsAfterStop);

            src.EmitSamples(new float[1600]);
            src.EmitFailed("late error");
            Assert.Equal(0, eventsAfterStop);
        }
        finally
        {
            try { Directory.Delete(tempModels, true); } catch { }
        }
    }

    // ── #14 [P1]: ModelStore read idle timeout fallback & .part cleanup ──

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ModelStore_StallingPrimaryMirror_TimesOutFallsBackAndCleansUpPartOnFailure()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "flora-model-stall-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var payload = Encoding.UTF8.GetBytes("verified-model-content-12345");
            var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            var modelFile = new ModelStore.ModelFile(
                "test/model.bin",
                ["https://hf-mirror.com/test/model.bin", "https://huggingface.co/test/model.bin"],
                payload.Length,
                sha);

            var requestedHosts = new List<string>();
            var fallbackHandler = new StubHttpHandler((req, _) =>
            {
                requestedHosts.Add(req.RequestUri!.Host);
                if (req.RequestUri.Host == "hf-mirror.com")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new StallingStream()),
                    });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload),
                });
            });

            var store = new ModelStore(tempDir)
            {
                HttpClientFactory = () => new HttpClient(fallbackHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan },
                ReadIdleTimeout = TimeSpan.FromMilliseconds(150),
                HeaderTimeout = TimeSpan.FromSeconds(2),
            };

            await store.DownloadFilesAsync([modelFile], null, CancellationToken.None, mirror: true);
            Assert.Equal(["hf-mirror.com", "huggingface.co"], requestedHosts);
            Assert.Equal(payload, await File.ReadAllBytesAsync(store.PathOf("test/model.bin")));
            Assert.False(File.Exists(store.PathOf("test/model.bin") + ".part"));

            // Now verify .part is deleted when all mirrors stall/fail.
            var failFile = new ModelStore.ModelFile(
                "test/fail.bin",
                ["https://hf-mirror.com/test/fail.bin"],
                payload.Length,
                sha);
            var alwaysStallHandler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream()),
            }));
            var failStore = new ModelStore(tempDir)
            {
                HttpClientFactory = () => new HttpClient(alwaysStallHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan },
                ReadIdleTimeout = TimeSpan.FromMilliseconds(120),
                HeaderTimeout = TimeSpan.FromSeconds(2),
            };

            await Assert.ThrowsAsync<IOException>(() => failStore.DownloadFilesAsync([failFile], null, CancellationToken.None, mirror: true));
            Assert.False(File.Exists(failStore.PathOf("test/fail.bin") + ".part"));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    // ── #16 [P2]: BilibiliAudio missing `data` and CDN 302 redirect ──

    [Fact]
    public async Task BilibiliAudio_MissingDataThrowsBilibiliAudioException_AndFollowsCdn302Redirect()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "flora-bili-sec-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            // 1. API code == 0 without `data` property throws BilibiliAudioException (not KeyNotFoundException)
            var missingDataHandler = new StubHttpHandler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                var json = path switch
                {
                    "/x/frontend/finger/spi" => """{"code":0,"data":{"b_3":"BUVID-TEST"}}""",
                    "/x/web-interface/nav" => """{"code":0,"data":{"wbi_img":{"img_url":"https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png","sub_url":"https://i0.hdslb.com/bfs/wbi/4932caff0ff746eab6f01bf08b70ac45.png"}}}""",
                    "/x/web-interface/view" => """{"code":0}""",
                    _ => """{"code":-404}""",
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            });
            using var missingClient = new HttpClient(missingDataHandler);
            await Assert.ThrowsAsync<BilibiliAudioException>(() => BilibiliAudio.DownloadAudioInternalAsync(
                "https://www.bilibili.com/video/BV1GJ411x7h7",
                tempDir,
                "https://mock.bilibili.test",
                missingClient,
                null,
                CancellationToken.None));

            // 2. CDN 302 redirect is followed safely even with AllowAutoRedirect = false
            var audioBytes = Encoding.ASCII.GetBytes("REDIRECTED_AUDIO_PAYLOAD_12345");
            var redirectHandler = new StubHttpHandler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path == "/x/frontend/finger/spi")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"code":0,"data":{"b_3":"BUVID-TEST"}}""", Encoding.UTF8, "application/json") };
                if (path == "/x/web-interface/nav")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"code":0,"data":{"wbi_img":{"img_url":"https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png","sub_url":"https://i0.hdslb.com/bfs/wbi/4932caff0ff746eab6f01bf08b70ac45.png"}}}""", Encoding.UTF8, "application/json") };
                if (path == "/x/web-interface/view")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"code":0,"data":{"bvid":"BV1GJ411x7h7","title":"重定向测试","cid":42,"duration":10}}""", Encoding.UTF8, "application/json") };
                if (path == "/x/player/wbi/playurl")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"code":0,"data":{"dash":{"audio":[{"id":30232,"bandwidth":132000,"codecs":"mp4a.40.2","baseUrl":"https://cdn1.bilibili.test/audio.m4s"}]}}}""", Encoding.UTF8, "application/json") };
                if (req.RequestUri.Host == "cdn1.bilibili.test")
                {
                    var redir = new HttpResponseMessage(HttpStatusCode.Found);
                    redir.Headers.Location = new Uri("https://cdn2.bilibili.test/final.m4s");
                    return redir;
                }
                if (req.RequestUri.Host == "cdn2.bilibili.test")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(audioBytes) };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var redirClient = new HttpClient(redirectHandler);
            var downloaded = await BilibiliAudio.DownloadAudioInternalAsync(
                "https://www.bilibili.com/video/BV1GJ411x7h7",
                tempDir,
                "https://mock.bilibili.test",
                redirClient,
                null,
                CancellationToken.None);

            Assert.Equal("重定向测试", downloaded.Title);
            Assert.Equal(audioBytes, await File.ReadAllBytesAsync(downloaded.FilePath));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    // ── #17 [P2]: SyncEngine.Dispose during in-flight sync does not throw ObjectDisposedException ──

    [Fact]
    public async Task SyncEngine_DisposeDuringInFlightSync_CancelsCleanlyWithoutObjectDisposedException()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remote = new ConditionalSyncTransport
        {
            OnBeforeGet = async (_, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            },
        };
        using var fixture = new SyncFixture(remote);
        fixture.AddCompleted("进行中同步", "测试 Dispose 竞态");

        var syncTask = fixture.Engine.SyncNowAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        fixture.Engine.Dispose();
        var result = await syncTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(result.Ok);
    }

    // ── #19 [P2]: Pcm16WavSource rejects non-WAVE RIFF header ──

    [Fact]
    public async Task Pcm16WavSource_RejectsNonWaveRiffHeader()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"flora-nonwave-{Guid.NewGuid():N}.avi");
        try
        {
            var fakeAvi = new byte[64];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(fakeAvi, 0);
            Encoding.ASCII.GetBytes("AVI ").CopyTo(fakeAvi, 8);
            Encoding.ASCII.GetBytes("data").CopyTo(fakeAvi, 36);
            await File.WriteAllBytesAsync(tempFile, fakeAvi);

            using (var ms = new MemoryStream(fakeAvi))
                Assert.Throws<InvalidDataException>(() => Pcm16WavSource.FindDataChunkOffset(ms));

            using var src = new Pcm16WavSource(tempFile);
            var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = false;
            src.Failed += m => failed.TrySetResult(m);
            src.Finished += () => finished = true;
            src.Start();

            var err = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("WAVE", err, StringComparison.OrdinalIgnoreCase);
            Assert.False(finished);
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

#if WINDOWS
    // ── #1 [P0]: Voices.Locale & Voices.Install allowlist rejects PowerShell injection ──

    [Theory]
    [InlineData("en';calc;#")]
    [InlineData("en\" -c \"whoami")]
    [InlineData("")]
    [InlineData("unknown-XX")]
    [InlineData("en-US; Start-Process calc")]
    public async Task Voices_RejectsInjectionAndUnknownLanguageCodes(string maliciousCode)
    {
        Assert.False(Voices.TryResolveLocale(maliciousCode, out _));
        Assert.Throws<ArgumentException>(() => Voices.Locale(maliciousCode));
        var result = await Voices.Install(maliciousCode);
        Assert.Equal(Voices.InstallResult.Failed, result);
    }

    [Theory]
    [InlineData("en", "en-US")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("yue", "zh-HK")]
    [InlineData("ja", "ja-JP")]
    [InlineData("de-DE", "de-DE")]
    public void Voices_AcceptsAllowlistedLanguageCodes(string code, string expectedLocale)
    {
        Assert.True(Voices.TryResolveLocale(code, out var locale));
        Assert.Equal(expectedLocale, locale);
        Assert.Equal(expectedLocale, Voices.Locale(code));
    }

    // ── #5 [P1]: LoopbackSource & MicSource reopen cancellation, rapid Start/Stop/Dispose, and StartRecording throw disposal ──

    private sealed class FakeCaptureBackend(bool throwOnStart = false) : ICaptureBackend
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(16000, 1);
        public string DeviceName => "FakeDevice";
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;
        public int DisposedCount;
        public int StopCount;

        public void StartRecording()
        {
            if (throwOnStart) throw new InvalidOperationException("simulated start failure");
        }

        public void StopRecording() => Interlocked.Increment(ref StopCount);

        public void TriggerStopped(Exception? ex = null)
        {
            _ = DataAvailable;
            RecordingStopped?.Invoke(this, new StoppedEventArgs(ex));
        }

        public void Dispose() => Interlocked.Increment(ref DisposedCount);
    }

    [Fact]
    public async Task LoopbackAndMicSources_SerializeLifecycleCancelPendingReopenAndDisposeOnStartThrow()
    {
        // 1. LoopbackSource: RecordingStopped schedules reopen, Stop() cancels it before delay elapses.
        var created = new List<FakeCaptureBackend>();
        using (var loopback = new LoopbackSource(() =>
        {
            var b = new FakeCaptureBackend();
            created.Add(b);
            return b;
        }, TimeSpan.FromMilliseconds(80)))
        {
            loopback.Start();
            Assert.Single(created);
            created[0].TriggerStopped(new IOException("device unplugged"));
            loopback.Stop();
            await Task.Delay(200);
            Assert.Single(created); // Must NOT reopen after Stop()
            Assert.Equal(1, created[0].DisposedCount);
        }

        // 2. MicSource: StartRecording throws -> backend is disposed immediately and Failed fires.
        FakeCaptureBackend? throwingBackend = null;
        string? failedMsg = null;
        using (var mic = new MicSource(() =>
        {
            throwingBackend = new FakeCaptureBackend(throwOnStart: true);
            return throwingBackend;
        }, TimeSpan.FromMilliseconds(50)))
        {
            mic.Failed += m => failedMsg = m;
            mic.Start();
            Assert.NotNull(throwingBackend);
            Assert.Equal(1, throwingBackend!.DisposedCount);
            Assert.NotNull(failedMsg);
        }
    }

    // ── #6 [P1]: VoiceSampleRecorder.SelectRealDevice disposes VB-CABLE and non-selected devices ──

    private sealed class FakeMicDevice(string id, string name) : IDisposable
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void VoiceSampleRecorder_SelectRealDevice_DisposesVirtualCableAndUnselectedDevices()
    {
        var cable = new FakeMicDevice("id-cable", "CABLE Output (VB-Audio Virtual Cable)");
        var real1 = new FakeMicDevice("id-real-1", "Realtek Mic");
        var real2 = new FakeMicDevice("id-real-2", "USB Podcast Mic");

        using var chosen = VoiceSampleRecorder.SelectRealDevice(
            [cable, real1, real2],
            d => d.Id,
            d => d.Name,
            preferredId: "id-real-2",
            defaultCommId: "id-real-1");

        Assert.Same(real2, chosen);
        Assert.False(real2.Disposed);
        Assert.True(cable.Disposed);
        Assert.True(real1.Disposed);

        // Only virtual cable present -> returns null and disposes cable
        var cableOnly = new FakeMicDevice("id-cable-2", "CABLE Output (VB-Audio Virtual Cable)");
        var none = VoiceSampleRecorder.SelectRealDevice(
            [cableOnly],
            d => d.Id,
            d => d.Name,
            preferredId: null,
            defaultCommId: null);
        Assert.Null(none);
        Assert.True(cableOnly.Disposed);
    }

    // ── #13 [P1]: VideoDownload PATH filtering & SHA-256 sum validation ──

    [Fact]
    public void VideoDownload_FindInPath_SkipsEmptyAndRelativeEntries_AndValidatesSha256Sums()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "flora-vd-test-" + Guid.NewGuid().ToString("N")[..8]);
        var absDir = Path.Combine(tempDir, "abs");
        Directory.CreateDirectory(absDir);
        var binPath = Path.Combine(absDir, "test-tool.exe");
        File.WriteAllText(binPath, "exe");

        try
        {
            // Empty/relative entries must be ignored (no CWD hijacking).
            var relativeOnly = ";;.;relative\\dir;\"\"";
            Assert.Null(VideoDownload.FindInPath("test-tool.exe", relativeOnly, toolsDir: null));

            // Absolute PATH entry is found.
            Assert.Equal(binPath, VideoDownload.FindInPath("test-tool.exe", $";.;{absDir}", toolsDir: null));

            // Tools directory fallback is found.
            Assert.Equal(binPath, VideoDownload.FindInPath("test-tool.exe", "", toolsDir: absDir));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }

        var validHash = new string('a', 64);
        Assert.Equal(validHash, VideoDownload.ParseSha256Sum($"{validHash}  *yt-dlp.exe\n", "yt-dlp.exe"));
        Assert.Null(VideoDownload.ParseSha256Sum("not-a-hash  yt-dlp.exe\n", "yt-dlp.exe"));
        Assert.Null(VideoDownload.ParseSha256Sum($"{new string('z', 64)}  yt-dlp.exe\n", "yt-dlp.exe"));
        Assert.Null(VideoDownload.ParseSha256Sum($"{validHash}  other.exe\n", "yt-dlp.exe"));
    }

    // ── #18 [P2]: QwenWorker.Dispose when stdin already closed / process exited ──

    [Fact]
    public void QwenWorker_Dispose_HandlesAlreadyClosedStdinAndExitedProcess()
    {
        var psi = new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var process = Process.Start(psi)!;
        process.StandardInput.Close();
        process.WaitForExit(5000);

        var worker = new QwenWorker(process, CancellationToken.None);
        var ex = Record.Exception(() => worker.Dispose());
        Assert.Null(ex);
    }

    // ── #19 [P2]: FileSource cancelled before finish does not fire Finished ──

    [Fact]
    public async Task FileSource_StoppedBeforeFinish_DoesNotFireFinished()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "flora-fs-cancel-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var wavPath = Path.Combine(tempDir, "long.wav");
            using (var writer = new Pcm16WavWriter(wavPath, Recognizer.SampleRate))
            {
                // 3 seconds of audio at realTime: true ensures Stop() interrupts before EOF.
                writer.Write(new float[Recognizer.SampleRate * 3]);
            }

            using var src = new FileSource(wavPath, realTime: true);
            var gotSample = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishedFired = false;
            src.Samples += _ => gotSample.TrySetResult();
            src.Finished += () => finishedFired = true;

            src.Start();
            await gotSample.Task.WaitAsync(TimeSpan.FromSeconds(15));
            src.Stop();
            await Task.Delay(300);

            Assert.False(finishedFired);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
#endif
}

#if WINDOWS
[Collection("AI key store")]
public sealed class DpapiKeyStoreSecurityTests : IDisposable
{
    private readonly string originalRoaming = Paths.Roaming;
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "flora-dpapi-sec-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        Paths.Roaming = originalRoaming;
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
    }

    // ── #2 [P0] & #15 [P1]: DpapiKeyStore path traversal rejection, atomic save, and corrupt file handling ──

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../escape")]
    [InlineData("..\\escape")]
    [InlineData("sub/key")]
    [InlineData("sub\\key")]
    [InlineData("C:\\Windows\\evil")]
    [InlineData("bad..id")]
    public void DpapiKeyStore_RejectsTraversalAndInvalidProviderIds(string badId)
    {
        Paths.Roaming = tempDir;
        var store = new DpapiKeyStore();

        Assert.Throws<ArgumentException>(() => DpapiKeyStore.FileOf(badId));
        Assert.Throws<ArgumentException>(() => store.Read(badId));
        Assert.Throws<ArgumentException>(() => store.Save(badId, "secret"));
        Assert.Throws<ArgumentException>(() => store.Remove(badId));
    }

    [Fact]
    public void DpapiKeyStore_ValidIdAtomicSaveAndCorruptFileReturnsNull()
    {
        Paths.Roaming = tempDir;
        var store = new DpapiKeyStore();

        Assert.True(store.Save("remote-asr_v1.0", "sk-secret-value"));
        Assert.Equal("sk-secret-value", store.Read("remote-asr_v1.0"));

        // Ensure no leftover .tmp files remain after atomic Save.
        var keyDir = Path.Combine(tempDir, "keys");
        Assert.Empty(Directory.GetFiles(keyDir, "*.tmp"));

        // Corrupted DPAPI blob returns null cleanly without throwing CryptographicException.
        var keyPath = DpapiKeyStore.FileOf("remote-asr_v1.0");
        File.WriteAllBytes(keyPath, [0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01]);
        Assert.Null(store.Read("remote-asr_v1.0"));

        store.Remove("remote-asr_v1.0");
        Assert.False(File.Exists(keyPath));
    }
}
#endif
