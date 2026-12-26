using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flora.Sync;
using Xunit;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class P0HardeningTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("flora-p0-").FullName;
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    private readonly InMemoryKeyStore keyStore = new();

    public P0HardeningTests()
    {
        AIKey.Backend = keyStore;
        AiClient.ClearParamFallbacksForTest();
    }

    public void Dispose()
    {
        AIKey.Backend = originalBackend;
        AiClient.ClearParamFallbacksForTest();
        try { Directory.Delete(root, true); } catch { }
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    // =========================================================================
    // Track 1: SyncEngine immutable content-addressed blobs, SHA-256, HYE2 AAD,
    //          manual edit timestamps & deleted-line tombstones
    // =========================================================================

    private sealed class RaceSyncTransport : ISyncTransport
    {
        private readonly object gate = new();
        private readonly Dictionary<string, (byte[] Data, string ETag)> files = new(StringComparer.Ordinal);
        public Func<string, Task>? BeforePut { get; set; }
        public Func<string, Task>? BeforeGet { get; set; }

        public IReadOnlyCollection<string> Keys
        {
            get { lock (gate) return files.Keys.ToList(); }
        }

        public byte[]? GetRaw(string path)
        {
            lock (gate) return files.TryGetValue(path, out var v) ? v.Data.ToArray() : null;
        }

        public void OverwriteRaw(string path, byte[] data)
        {
            lock (gate) files[path] = (data.ToArray(), Guid.NewGuid().ToString("N")[..16]);
        }

        public void DeleteRaw(string path)
        {
            lock (gate) files.Remove(path);
        }

        public Task<SyncTestResult> TestConnectionAsync(CancellationToken ct = default) =>
            Task.FromResult(new SyncTestResult(true));

        public Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default) =>
            Task.CompletedTask;

        public async Task<SyncBlobResult> GetAsync(string relativePath, string? ifNoneMatch = null, CancellationToken ct = default)
        {
            if (BeforeGet is { } hook) await hook(relativePath);
            lock (gate)
            {
                if (!files.TryGetValue(relativePath, out var entry))
                    return new SyncBlobResult(SyncBlobStatus.NotFound);
                if (!string.IsNullOrEmpty(ifNoneMatch) && string.Equals(ifNoneMatch, entry.ETag, StringComparison.Ordinal))
                    return new SyncBlobResult(SyncBlobStatus.NotModified, ETag: entry.ETag);
                return new SyncBlobResult(SyncBlobStatus.Ok, entry.Data.ToArray(), entry.ETag);
            }
        }

        public async Task<SyncPutResult> PutAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", string? ifMatch = null, CancellationToken ct = default)
        {
            if (BeforePut is { } hook) await hook(relativePath);
            lock (gate)
            {
                if (!string.IsNullOrEmpty(ifMatch) && files.TryGetValue(relativePath, out var existing)
                    && !string.Equals(ifMatch, existing.ETag, StringComparison.Ordinal))
                    return new SyncPutResult(SyncPutStatus.PreconditionFailed);
                var etag = Guid.NewGuid().ToString("N")[..16];
                files[relativePath] = (data.ToArray(), etag);
                return new SyncPutResult(SyncPutStatus.Ok, etag);
            }
        }

        public Task<SyncPutResult> PutIfAbsentAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", CancellationToken ct = default)
        {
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
            lock (gate) files.Remove(relativePath);
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    private (SessionStore Store, SyncEngine Engine) CreateSyncDevice(
        string name, RaceSyncTransport remote, bool encrypt = false, string? passphrase = null)
    {
        var dir = SubDir(name);
        var store = new SessionStore(Path.Combine(dir, "Sessions"));
        var glossary = new Glossary(Path.Combine(dir, "glossary.json"));
        var templates = new List<NoteTemplate>();
        var settings = new SyncSettings
        {
            Enabled = true,
            ServerUrl = "https://dav.jianguoyun.com/dav/",
            RemoteFolder = "FloraSync",
            Username = "u@example.com",
            EncryptEnabled = encrypt,
        };
        var engine = new SyncEngine(
            () => settings,
            store,
            glossary,
            () => templates,
            next => templates = next.ToList(),
            _ => remote,
            () => "pw",
            () => passphrase,
            Path.Combine(dir, "sync-state.json"));
        return (store, engine);
    }

    [Fact]
    public async Task SyncEngine_Concurrent412Conflict_PreservesBothDevicesEditsAndGcsObsoleteBlobs()
    {
        var remote = new RaceSyncTransport();
        var (storeA, engA) = CreateSyncDevice("race-a", remote);
        var (storeB, engB) = CreateSyncDevice("race-b", remote);
        using var _a = engA;
        using var _b = engB;

        var s = storeA.Begin();
        storeA.Mutate(s.Id, x =>
        {
            x.Title = "并发测试";
            x.Renamed = true;
            x.Lines.Add(new TranscriptLine { Id = "l0", T = 1.0, Speaker = "them", Src = "initial" });
        });
        storeA.End(s.StartedAt.AddMinutes(5));

        Assert.True((await engA.SyncNowAsync()).Ok);
        Assert.True((await engB.SyncNowAsync()).Ok);

        // Both devices edit the same meeting concurrently based on the same remote manifest.
        storeA.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine { Id = "lA", T = 2.0, Speaker = "them", Src = "edit-from-A" }));
        storeB.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine { Id = "lB", T = 3.0, Speaker = "them", Src = "edit-from-B" }));

        // Force device B to upload & commit its manifest right before device A commits manifest.dat.
        var raced = false;
        remote.BeforePut = async path =>
        {
            if (path == "manifest.dat" && !raced)
            {
                raced = true;
                remote.BeforePut = null;
                var bRes = await engB.SyncNowAsync();
                Assert.True(bRes.Ok, bRes.Detail);
            }
        };

        var aRes = await engA.SyncNowAsync();
        Assert.True(aRes.Ok, aRes.Detail);
        Assert.True(raced);

        var bPull = await engB.SyncNowAsync();
        Assert.True(bPull.Ok, bPull.Detail);

        var linesA = storeA.Snapshot(s.Id)!.Lines.Select(l => l.Src).ToArray();
        var linesB = storeB.Snapshot(s.Id)!.Lines.Select(l => l.Src).ToArray();
        Assert.Equal(["initial", "edit-from-A", "edit-from-B"], linesA);
        Assert.Equal(linesA, linesB);

        // Only the final referenced session blob remains on the server.
        Assert.Single(remote.Keys, k => k.StartsWith("sessions/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SyncEngine_CorruptedRemoteBlobSha256_FailsWithCorruptData()
    {
        var remote = new RaceSyncTransport();
        var (storeA, engA) = CreateSyncDevice("sha-a", remote);
        var (_, engB) = CreateSyncDevice("sha-b", remote);
        using var _a = engA;
        using var _b = engB;

        var s = storeA.Begin();
        storeA.Mutate(s.Id, x =>
        {
            x.Title = "完整性测试";
            x.Renamed = true;
            x.Lines.Add(new TranscriptLine { Id = "l1", T = 1.0, Src = "authentic" });
        });
        storeA.End(s.StartedAt.AddMinutes(2));
        Assert.True((await engA.SyncNowAsync()).Ok);

        var sessionPath = remote.Keys.Single(k => k.StartsWith("sessions/", StringComparison.Ordinal));
        var tampered = new Session
        {
            Id = s.Id,
            Title = "篡改后的会议",
            StartedAt = s.StartedAt,
            EndedAt = s.StartedAt.AddMinutes(2),
            Lines = [new TranscriptLine { Id = "l1", T = 1.0, Src = "tampered" }],
        };
        remote.OverwriteRaw(sessionPath, SyncCodec.EncodeWithAad(JsonSerializer.SerializeToUtf8Bytes(tampered, Json.Options), null, sessionPath));

        var res = await engB.SyncNowAsync();
        Assert.False(res.Ok);
        Assert.Equal(SyncFailure.CorruptData, res.Failure);
    }

    [Fact]
    public async Task SyncEngine_UsesHye2Aad_RejectsSwappedCiphertext_AndReadsLegacyHye1()
    {
        const string pass = "strong-hye2-pass";
        var remote = new RaceSyncTransport();
        var (storeA, engA) = CreateSyncDevice("e2e-a", remote, encrypt: true, passphrase: pass);
        var (storeB, engB) = CreateSyncDevice("e2e-b", remote, encrypt: true, passphrase: pass);
        using var _a = engA;
        using var _b = engB;

        var s1 = storeA.Begin();
        storeA.Mutate(s1.Id, x => { x.Title = "一"; x.Renamed = true; x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "secret-one" }); });
        storeA.End(s1.StartedAt.AddMinutes(2));

        var s2 = storeA.Begin();
        storeA.Mutate(s2.Id, x => { x.Title = "二"; x.Renamed = true; x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "secret-two" }); });
        storeA.End(s2.StartedAt.AddMinutes(2));

        Assert.True((await engA.SyncNowAsync()).Ok);

        var sessionPaths = remote.Keys.Where(k => k.StartsWith("sessions/", StringComparison.Ordinal)).OrderBy(k => k).ToArray();
        Assert.Equal(2, sessionPaths.Length);
        Assert.Equal("HYE2", Encoding.ASCII.GetString(remote.GetRaw(sessionPaths[0])!, 0, 4));
        Assert.Equal("HYE2", Encoding.ASCII.GetString(remote.GetRaw(sessionPaths[1])!, 0, 4));
        Assert.Equal("HYE2", Encoding.ASCII.GetString(remote.GetRaw("manifest.dat")!, 0, 4));

        // Swapping ciphertext across paths must fail AAD authentication.
        var origFirst = remote.GetRaw(sessionPaths[0])!;
        var origSecond = remote.GetRaw(sessionPaths[1])!;
        remote.OverwriteRaw(sessionPaths[0], origSecond);
        var swapRes = await engB.SyncNowAsync();
        Assert.False(swapRes.Ok);
        Assert.Equal(SyncFailure.WrongPassphrase, swapRes.Failure);

        // Restore valid blobs and confirm device B syncs cleanly.
        remote.OverwriteRaw(sessionPaths[0], origFirst);
        var okRes = await engB.SyncNowAsync();
        Assert.True(okRes.Ok, okRes.Detail);
        Assert.Equal("secret-one", storeB.Snapshot(s1.Id)!.Lines[0].Src);
        Assert.Equal("secret-two", storeB.Snapshot(s2.Id)!.Lines[0].Src);

        // Legacy HYE1 payload remains readable via DecodeWithAad.
        var header = JsonSerializer.Deserialize<SyncE2eeHeader>(remote.GetRaw("meta/e2ee.json")!, Json.Options)!;
        var key = SyncCodec.DeriveKey(pass, Convert.FromBase64String(header.Salt));
        var legacyBytes = JsonSerializer.SerializeToUtf8Bytes(new Session
        {
            Id = "legacy-hye1-id",
            Title = "Legacy",
            StartedAt = DateTime.UtcNow.AddMinutes(-10),
            EndedAt = DateTime.UtcNow,
            Lines = [new TranscriptLine { Id = "l1", T = 1, Src = "from-v1" }],
        }, Json.Options);
        var hye1 = SyncCodec.Encode(legacyBytes, key);
        Assert.Equal("HYE1", Encoding.ASCII.GetString(hye1, 0, 4));
        var decodedLegacy = SyncCodec.DecodeWithAad(hye1, key, "sessions/2026-12/legacy.dat");
        Assert.Equal(legacyBytes, decodedLegacy);
    }

    [Fact]
    public async Task SyncEngine_ManualEditTimestampsAndDeletedLineTombstonesSurviveSyncAndReload()
    {
        var remote = new RaceSyncTransport();
        var (storeA, engA) = CreateSyncDevice("meta-a", remote);
        var (storeB, engB) = CreateSyncDevice("meta-b", remote);
        using var _a = engA;
        using var _b = engB;

        var s = storeA.Begin();
        storeA.Mutate(s.Id, x =>
        {
            x.Title = "墓碑测试";
            x.Renamed = true;
            x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Speaker = "them", Src = "orig-1" });
            x.Lines.Add(new TranscriptLine { Id = "l2", T = 2, Speaker = "them", Src = "orig-2" });
        });
        storeA.End(s.StartedAt.AddMinutes(5));

        Assert.True((await engA.SyncNowAsync()).Ok);
        Assert.True((await engB.SyncNowAsync()).Ok);

        // Device A applies an OLDER manual edit to l1 and deletes l2.
        Assert.True(storeA.UpdateLineText(s.Id, "l1", "A-older-manual-edit"));
        Assert.True(storeA.DeleteLine(s.Id, "l2"));
        // Verify session.json still excludes internal [JsonIgnore] fields.
        var sessionJson = File.ReadAllText(Path.Combine(storeA.SessionFolder(s.Id), "session.json"));
        Assert.DoesNotContain("manualSpeaker", sessionJson);
        Assert.DoesNotContain("manualText", sessionJson);
        Assert.DoesNotContain("deletedLines", sessionJson);

        await Task.Delay(25);
        // Device B applies a NEWER manual edit to l1 and pushes first.
        Assert.True(storeB.UpdateLineText(s.Id, "l1", "B-newer-manual-edit"));
        Assert.True((await engB.SyncNowAsync()).Ok);

        // Device A syncs after B: B's newer manual edit must win, and l2 must NOT resurrect.
        Assert.True((await engA.SyncNowAsync()).Ok);
        Assert.True((await engB.SyncNowAsync()).Ok);

        var finalA = storeA.Snapshot(s.Id)!;
        var finalB = storeB.Snapshot(s.Id)!;
        Assert.Single(finalA.Lines);
        Assert.Single(finalB.Lines);
        Assert.Equal("B-newer-manual-edit", finalA.Lines[0].Src);
        Assert.Equal("B-newer-manual-edit", finalB.Lines[0].Src);

        // Confirm metadata and tombstones survive full SessionStore reload from disk.
        var reloadedA = new SessionStore(Path.Combine(root, "meta-a", "Sessions"));
        var reloadedSession = reloadedA.Snapshot(s.Id)!;
        Assert.Single(reloadedSession.Lines);
        Assert.True(reloadedSession.Lines[0].ManualText);
        Assert.NotNull(reloadedSession.Lines[0].ManualTextAt);
        Assert.True(reloadedSession.DeletedLines?.ContainsKey("l2") == true);
    }

    [Fact]
    public async Task SyncEngine_GcMissingBlobTriggersManifestRefreshAndConverges()
    {
        var remote = new RaceSyncTransport();
        var (storeA, engA) = CreateSyncDevice("gc-a", remote);
        var (storeB, engB) = CreateSyncDevice("gc-b", remote);
        using var _a = engA;
        using var _b = engB;

        var s = storeA.Begin();
        storeA.Mutate(s.Id, x => { x.Title = "GC"; x.Renamed = true; x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "v1" }); });
        storeA.End(s.StartedAt.AddMinutes(2));
        Assert.True((await engA.SyncNowAsync()).Ok);

        var stalePath = remote.Keys.Single(k => k.StartsWith("sessions/", StringComparison.Ordinal));
        var refreshedOnce = false;
        remote.BeforeGet = async path =>
        {
            if (path == stalePath && !refreshedOnce)
            {
                refreshedOnce = true;
                remote.BeforeGet = null;
                // Simulate device A updating and GCing the old immutable blob mid-sync.
                storeA.UpdateLineText(s.Id, "l1", "v2");
                var pushV2 = await engA.SyncNowAsync();
                Assert.True(pushV2.Ok, pushV2.Detail);
                Assert.DoesNotContain(stalePath, remote.Keys);
            }
        };

        var pullB = await engB.SyncNowAsync();
        Assert.True(pullB.Ok, pullB.Detail);
        Assert.True(refreshedOnce);
        Assert.Equal("v2", storeB.Snapshot(s.Id)!.Lines[0].Src);
    }

    // =========================================================================
    // Track 2: Unified SessionRedactor across MCP, MeetingQa, NotesEngine,
    //          and ConversationTimeline
    // =========================================================================

    [Fact]
    public async Task NumberOnlyMode_BlocksRealNamesAcrossMcpQaNotesAndTimeline()
    {
        var profile = SubDir("anon-profile");
        var store = new SessionStore(Path.Combine(profile, "Sessions"));
        var t0 = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);
        var session = new Session
        {
            StartedAt = t0,
            EndedAt = t0.AddMinutes(20),
            Title = "张伟主持的预算评审",
            Renamed = true,
            SpeakerDisplay = SpeakerDisplayMode.NumberOnly,
            VoiceNames = new() { ["0"] = "张伟", ["9"] = "李四隐名" },
            UserNotes = "会后向张伟确认上线窗口，并抄送李四隐名。",
            Lines =
            [
                new TranscriptLine { Id = "l1", T = 2, Speaker = "them", Voice = 0, Src = "张伟确认周五上线。", Dst = "张伟 confirmed Friday." },
                new TranscriptLine { Id = "l2", T = 8, Speaker = "them", Voice = 0, Src = "请张伟同步压测数据。" },
            ],
            Notes = new MeetingNotes
            {
                Title = "张伟预算评审",
                Summary = "张伟拍板采用方案B。",
                Conclusions = [new NoteItem { Text = "张伟拍板采用方案B", T = 2 }],
                Todos = [new NoteItem { Text = "提交报告", Owner = "张伟", Due = "周五", T = 8 }],
                Terms =
                [
                    new NoteTerm { Name = "张伟", Note = "后端架构师", Heard = ["章伟"] },
                    new NoteTerm { Name = "EchoNote", Note = "张伟开发的会议工具", Heard = ["EchoNo"] },
                ],
            },
        };
        var id = store.Import(session);
        new MeetingAccess(profile).Save([id]);
        File.WriteAllText(Path.Combine(profile, "settings.json"), """{"speakerDisplay":"NumberOnly"}""");

        // 1. MeetingMcp: all 4 meeting tools must strip both 张伟 and 李四隐名 and 章伟, while keeping EchoNote.
        var mcp = new MeetingMcp(profile);
        mcp.Respond("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""");
        mcp.Respond("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        string Call(string name, object args)
        {
            var raw = mcp.Respond(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name, arguments = args } }))!;
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        }

        var listText = Call("list_meetings", new { });
        Assert.DoesNotContain("张伟", listText);
        Assert.DoesNotContain("李四隐名", listText);

        var searchByRealName = Call("search_meetings", new { query = "张伟" });
        using (var doc = JsonDocument.Parse(searchByRealName))
            Assert.Empty(doc.RootElement.GetProperty("hits").EnumerateArray());

        var searchByTech = Call("search_meetings", new { query = "方案B" });
        Assert.Contains("方案B", searchByTech);
        Assert.DoesNotContain("张伟", searchByTech);

        var notesText = Call("get_meeting_notes", new { meetingId = id });
        Assert.DoesNotContain("张伟", notesText);
        Assert.DoesNotContain("章伟", notesText);
        Assert.DoesNotContain("李四隐名", notesText);
        Assert.Contains("EchoNote", notesText);
        Assert.Contains("发言人 1", notesText);

        var winText = Call("get_transcript_window", new { meetingId = id, fromLine = 1, count = 10 });
        Assert.DoesNotContain("张伟", winText);
        Assert.DoesNotContain("李四隐名", winText);
        Assert.Contains("发言人 1", winText);

        // 2. MeetingQa single & group contexts.
        var singleCtx = MeetingQa.BuildSingleContext(session, "谁拍板方案B？", null, SpeakerDisplayMode.Name);
        Assert.DoesNotContain("张伟", singleCtx);
        Assert.DoesNotContain("章伟", singleCtx);
        Assert.DoesNotContain("李四隐名", singleCtx);
        Assert.Contains("EchoNote", singleCtx);

        var groupCtx = MeetingQa.BuildGroupContext([session], "核心组", "方案B", null, SpeakerDisplayMode.Name);
        Assert.DoesNotContain("张伟", groupCtx);
        Assert.DoesNotContain("章伟", groupCtx);
        Assert.DoesNotContain("李四隐名", groupCtx);

        // 3. ConversationLine.Meeting.
        var timelineRows = ConversationLine.Meeting(session, SpeakerDisplayMode.Name).ToArray();
        Assert.NotEmpty(timelineRows);
        Assert.All(timelineRows, r =>
        {
            Assert.DoesNotContain("张伟", r.Text);
            Assert.DoesNotContain("张伟", r.Speaker);
            Assert.DoesNotContain("李四隐名", r.Text);
            Assert.DoesNotContain("张伟", r.Source);
        });

        // 4. NotesEngine.RunUpdateAsync incremental update starting from prior notes containing real names.
        var provider = MakeProvider("notes-anon", "custom", "test-model");
        var sentPrompts = new List<string>();
        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
            sentPrompts.Add(body["messages"]![0]!["content"]!.GetValue<string>());
            return JsonCompletion("""{"title":"预算评审","summary":"发言人1确认周五上线。","conclusions":[],"todos":[]}""");
        }));
        var ai = new AiClient(http) { Provider = () => provider };
        var notesEngine = new NotesEngine(ai, store)
        {
            Language = () => "Simplified Chinese",
            SpeakerDisplay = s => s.SpeakerDisplay ?? SpeakerDisplayMode.Name,
        };
        store.Mutate(id, s =>
        {
            s.Notes!.Covered = 1;
            s.Lines.Add(new TranscriptLine { Id = "l3", T = 14, Speaker = "them", Voice = 0, Src = "张伟补充说明预算不变。" });
        });
        await notesEngine.Update(id, final: false);
        Assert.Single(sentPrompts);
        Assert.DoesNotContain("张伟", sentPrompts[0]);
        Assert.DoesNotContain("章伟", sentPrompts[0]);
        Assert.DoesNotContain("李四隐名", sentPrompts[0]);
    }

    // =========================================================================
    // Track 3: Model capability decoupling, tiered reasoning, 400 fallback cache,
    //          non-streaming inline errors, multiline SSE, consumedAny & reasoning_content
    // =========================================================================

    [Fact]
    public async Task ProviderPresets_DecoupleModelCapabilitiesAndTierReasoningByLatency()
    {
        var captured = new List<(string Preset, string Model, JsonObject Body)>();
        string curPreset = "openai";
        string curModel = "gpt-6.3-astra";
        using var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            captured.Add((curPreset, curModel, body));
            return JsonCompletion("ok");
        }));

        var provider = MakeProvider("cap-test", curPreset, curModel);
        var ai = new AiClient(http) { Provider = () => provider };

        // 1. Check / Translate / Speak / LiveCoach (12s) -> low; Notes / MeetingQa (90s) -> medium.
        await ai.Check();
        await ai.Chat("s", "u", AiClient.Priority.Translate, timeout: TimeSpan.FromSeconds(6));
        await ai.Chat("s", "u", AiClient.Priority.Speak, timeout: TimeSpan.FromSeconds(10));
        await ai.Chat("s", "u", AiClient.Priority.Interactive, timeout: TimeSpan.FromSeconds(12));
        await ai.Chat("s", "u", AiClient.Priority.Notes, json: true, timeout: TimeSpan.FromSeconds(90));
        await ai.Chat("s", "u", AiClient.Priority.Interactive, timeout: TimeSpan.FromSeconds(90));

        Assert.Equal(["low", "low", "low", "low", "medium", "medium"],
            captured.Select(x => x.Body["reasoning_effort"]?.GetValue<string>()).ToArray());
        Assert.All(captured, x => Assert.False(x.Body.ContainsKey("temperature")));

        // 2. custom / openrouter ("openai/gpt-6.3-astra") / ucloud (no conflicting thinking extra).
        captured.Clear();
        foreach (var (preset, model) in new[]
        {
            ("custom", "gpt-6.3-astra"),
            ("openrouter", "openai/gpt-6.3-astra"),
            ("ucloud", "gpt-6.3-astra"),
        })
        {
            curPreset = preset;
            curModel = model;
            provider.Preset = preset;
            provider.Model = model;
            await ai.Chat("s", "u", AiClient.Priority.Notes);
        }
        Assert.Equal(3, captured.Count);
        Assert.All(captured, x =>
        {
            Assert.Equal("medium", x.Body["reasoning_effort"]?.GetValue<string>());
            Assert.False(x.Body.ContainsKey("temperature"));
            Assert.False(x.Body.ContainsKey("thinking"));
            Assert.False(x.Body.ContainsKey("enable_thinking"));
        });
    }

    [Fact]
    public async Task AiClient_AutoFallbacksOn400AndCachesPerTarget()
    {
        // Case A: gateway rejects reasoning_effort -> strips and caches per target.
        var stripBodies = new List<JsonObject>();
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            stripBodies.Add(body);
            if (body.ContainsKey("reasoning_effort"))
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Unknown parameter: reasoning_effort"}}""", Encoding.UTF8, "application/json"),
                };
            return JsonCompletion("fallback-ok");
        })))
        {
            var p = MakeProvider("fb-strip-re", "openai", "gpt-6.3-astra");
            var ai = new AiClient(http) { Provider = () => p };
            Assert.Equal("fallback-ok", await ai.Chat("s", "u", AiClient.Priority.Notes));
            Assert.Equal(2, stripBodies.Count);
            Assert.True(stripBodies[0].ContainsKey("reasoning_effort"));
            Assert.False(stripBodies[1].ContainsKey("reasoning_effort"));

            // Second call uses cached fallback directly (1 request).
            Assert.Equal("fallback-ok", await ai.Chat("s", "u", AiClient.Priority.Notes));
            Assert.Equal(3, stripBodies.Count);
            Assert.False(stripBodies[2].ContainsKey("reasoning_effort"));
        }

        // Case B: gateway rejects temperature -> strips and caches per target.
        var tempBodies = new List<JsonObject>();
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            tempBodies.Add(body);
            if (body.ContainsKey("temperature"))
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Unsupported parameter: temperature"}}""", Encoding.UTF8, "application/json"),
                };
            return JsonCompletion("temp-ok");
        })))
        {
            var p = MakeProvider("fb-strip-temp", "custom", "mystery-model");
            var ai = new AiClient(http) { Provider = () => p };
            Assert.Equal("temp-ok", await ai.Chat("s", "u", AiClient.Priority.Notes));
            Assert.Equal(2, tempBodies.Count);
            Assert.False(tempBodies[1].ContainsKey("temperature"));
            Assert.Equal("temp-ok", await ai.Chat("s", "u", AiClient.Priority.Notes));
            Assert.Equal(3, tempBodies.Count);
        }

        // Case C: gateway rejects "low" on gpt-6.3-astra requiring "medium" -> promotes and caches.
        var promoteBodies = new List<JsonObject>();
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            promoteBodies.Add(body);
            if (body["reasoning_effort"]?.GetValue<string>() == "low")
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Invalid value for reasoning_effort; supported values: medium"}}""", Encoding.UTF8, "application/json"),
                };
            return JsonCompletion("promote-ok");
        })))
        {
            var p = MakeProvider("fb-promote-med", "openai", "gpt-6.3-astra");
            var ai = new AiClient(http) { Provider = () => p };
            Assert.Equal("promote-ok", await ai.Chat("s", "u", AiClient.Priority.Translate));
            Assert.Equal(2, promoteBodies.Count);
            Assert.Equal("low", promoteBodies[0]["reasoning_effort"]?.GetValue<string>());
            Assert.Equal("medium", promoteBodies[1]["reasoning_effort"]?.GetValue<string>());

            // Cached: next Translate goes straight out with "medium".
            Assert.Equal("promote-ok", await ai.Chat("s", "u", AiClient.Priority.Translate));
            Assert.Equal(3, promoteBodies.Count);
            Assert.Equal("medium", promoteBodies[2]["reasoning_effort"]?.GetValue<string>());
        }
    }

    [Fact]
    public async Task ChatStreamAsync_SupportsMultilineData_PreventsNullDeltaRetry_AndHandlesReasoningContent()
    {
        var p = MakeProvider("sse-hardening", "custom", "test-model");

        // 1. WHATWG multiline data: payload across multiple lines.
        var multiline = string.Join("\n",
            "event: message",
            "data: {\"choices\":[",
            "data:   {\"delta\":{\"content\":\"多行SSE成功\"}}",
            "data: ]}",
            "",
            "data: [DONE]",
            "");
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(multiline, Encoding.UTF8, "text/event-stream"),
            }))))
        {
            var ai = new AiClient(http) { Provider = () => p };
            var deltas = new List<string>();
            var reply = await ai.ChatStreamAsync("s", "u", AiClient.Priority.Interactive, d => deltas.Add(d));
            Assert.Equal("多行SSE成功", reply);
            Assert.Equal(["多行SSE成功"], deltas);
        }

        // 2. onDelta: null still sets consumedAny after partial content, preventing duplicate-billing retry on inline 503.
        var attempts = 0;
        var partialErr = string.Join("\n\n",
            """data: {"choices":[{"delta":{"content":"partial "}}]}""",
            """data: {"error":{"message":"upstream overload","status":503}}""",
            "");
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            Interlocked.Increment(ref attempts);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(partialErr, Encoding.UTF8, "text/event-stream"),
            });
        })))
        {
            var ai = new AiClient(http) { Provider = () => p };
            var ex = await Assert.ThrowsAsync<AiException>(() =>
                ai.ChatStreamAsync("s", "u", AiClient.Priority.Interactive, onDelta: null));
            Assert.Equal(503, ex.StatusCode);
            Assert.Equal(1, attempts);
        }

        // 3. delta.reasoning_content is never leaked to onDelta, marks stream consumed, and returns only content.
        var reasoningSse = string.Join("\n\n",
            """data: {"choices":[{"delta":{"reasoning_content":"secret chain of thought"}}]}""",
            """data: {"choices":[{"delta":{"content":"最终答复"},"finish_reason":"stop"}]}""",
            "data: [DONE]",
            "");
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reasoningSse, Encoding.UTF8, "text/event-stream"),
            }))))
        {
            var ai = new AiClient(http) { Provider = () => p };
            var deltas = new List<string>();
            var reply = await ai.ChatStreamAsync("s", "u", AiClient.Priority.Interactive, d => deltas.Add(d));
            Assert.Equal("最终答复", reply);
            Assert.Equal(["最终答复"], deltas);
            Assert.DoesNotContain("secret chain", reply);
        }

        // 4. Reasoning-only stream with inline 503 does not retry.
        var reasoningErrAttempts = 0;
        var reasoningOnlyErr = string.Join("\n\n",
            """data: {"choices":[{"delta":{"reasoning_content":"thinking..."}}]}""",
            """data: {"error":{"message":"overloaded","status":503}}""",
            "");
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            Interlocked.Increment(ref reasoningErrAttempts);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reasoningOnlyErr, Encoding.UTF8, "text/event-stream"),
            });
        })))
        {
            var ai = new AiClient(http) { Provider = () => p };
            var ex = await Assert.ThrowsAsync<AiException>(() =>
                ai.ChatStreamAsync("s", "u", AiClient.Priority.Interactive, d => { }));
            Assert.Equal(503, ex.StatusCode);
            Assert.Equal(1, reasoningErrAttempts);
        }

        // 5. Non-streaming Chat parses HTTP 200 inline error payloads (including 401 state transition).
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"error":{"message":"Invalid key","type":"authentication_error","code":401}}""", Encoding.UTF8, "application/json"),
            }))))
        {
            var ai = new AiClient(http) { Provider = () => p };
            var ex = await Assert.ThrowsAsync<AiException>(() => ai.Chat("s", "u", AiClient.Priority.Translate));
            Assert.Equal(AiFailure.InvalidKey, ex.Failure);
            Assert.Equal(AiClient.KeyState.Invalid, ai.State);
        }
    }

    [Fact]
    public async Task SyncEngine_PersistentMissingRemoteBlob_FailsInsteadOfOverwritingRemoteGlossary()
    {
        var remote = new RaceSyncTransport();
        var (storeA, engA) = CreateSyncDevice("miss-a", remote);
        var glossaryBDir = SubDir("miss-b");
        var storeB = new SessionStore(Path.Combine(glossaryBDir, "Sessions"));
        var glossaryB = new Glossary(Path.Combine(glossaryBDir, "glossary.json"));
        var settingsB = new SyncSettings
        {
            Enabled = true,
            ServerUrl = "https://dav.jianguoyun.com/dav/",
            RemoteFolder = "FloraSync",
            Username = "u@example.com",
        };
        using var engB = new SyncEngine(
            () => settingsB, storeB, glossaryB, () => [], _ => { },
            _ => remote, () => "pw", () => null, Path.Combine(glossaryBDir, "sync-state.json"));
        using var _a = engA;

        // Device A seeds remote glossary and a plain meeting (no manual edits / deleted lines -> stays bare Session JSON).
        var s = storeA.Begin();
        storeA.Mutate(s.Id, x => { x.Title = "普通会议"; x.Renamed = true; x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "plain" }); });
        storeA.End(s.StartedAt.AddMinutes(2));
        Assert.True((await engA.SyncNowAsync()).Ok);

        // Verify bare Session JSON compatibility (no syncVersion envelope when no lineMeta / deletedLines).
        var sessionPath = remote.Keys.Single(k => k.StartsWith("sessions/", StringComparison.Ordinal));
        var plainJson = Encoding.UTF8.GetString(SyncCodec.DecodeWithAad(remote.GetRaw(sessionPath)!, null, sessionPath));
        Assert.DoesNotContain("\"syncVersion\"", plainJson);

        // Now add a remote glossary term via A, then delete the remote glossary blob to simulate permanent NotFound across all retries.
        var gADir = Path.Combine(root, "miss-a");
        var gA = new Glossary(Path.Combine(gADir, "glossary.json"));
        gA.Save(new GlossaryTerm { Id = "remote-term", Text = "远端词条" });
        using var engA2 = new SyncEngine(
            () => settingsB, storeA, gA, () => [], _ => { },
            _ => remote, () => "pw", () => null, Path.Combine(gADir, "sync-state.json"));
        Assert.True((await engA2.SyncNowAsync()).Ok);

        var glPath = remote.Keys.Single(k => k.StartsWith("meta/glossary.", StringComparison.Ordinal));
        remote.DeleteRaw(glPath);

        glossaryB.Save(new GlossaryTerm { Id = "local-term", Text = "本地词条" });
        var resB = await engB.SyncNowAsync();
        Assert.False(resB.Ok);
        Assert.Equal(SyncFailure.ConflictRetryExhausted, resB.Failure);
        // Remote manifest must NOT have been overwritten with local-only glossary.
        var manifest = JsonSerializer.Deserialize<SyncManifest>(
            SyncCodec.DecodeWithAad(remote.GetRaw("manifest.dat")!, null, "manifest.dat"), Json.Options)!;
        Assert.Equal(glPath, manifest.Glossary?.Path);
    }

    [Fact]
    public void LocalLineTagsAndDeletedLines_TolerateCorruptTimestampFormats()
    {
        var dir = SubDir("corrupt-tags");
        var store = new SessionStore(dir);
        var s = store.Begin();
        store.Mutate(s.Id, x => { x.Title = "损坏标签测试"; x.Renamed = true; x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "keep" }); });
        store.End(s.StartedAt.AddMinutes(1));
        store.SaveNow(s.Id);

        var folder = store.SessionFolder(s.Id);
        File.WriteAllText(Path.Combine(folder, "line-tags.json"), """[{"id":"l1","at":1,"mic":false,"manual":false,"speaker":"them","voice":null,"edited":true,"editedAt":"not-a-timestamp"}]""");
        File.WriteAllText(Path.Combine(folder, "deleted-lines.json"), """{"l2":"bad-date"}""");

        var reloaded = new SessionStore(dir);
        var loaded = reloaded.Snapshot(s.Id);
        Assert.NotNull(loaded);
        Assert.Single(loaded!.Lines);
        Assert.True(reloaded.Get(s.Id)!.TagsUnreadable);
    }

    [Fact]
    public void SessionRedactor_AvoidsUnnamedSpeakerCollisionAndRedactsSnapshotCaptionAndSectionTitle()
    {
        var s = new Session
        {
            Id = "redact-edge",
            Title = "评审会",
            Renamed = true,
            SpeakerDisplay = SpeakerDisplayMode.NumberOnly,
            VoiceNames = new() { ["0"] = "张伟", ["9"] = "李四隐名" },
            Lines =
            [
                new TranscriptLine { Id = "l1", T = 1, Speaker = "them", Voice = 0, Src = "我是发言人一" },
                new TranscriptLine { Id = "l2", T = 2, Speaker = "them", Voice = 0, Src = "今天由李四隐名说明" },
                new TranscriptLine { Id = "l3", T = 3, Speaker = "them", Voice = 1, Src = "这是第二位未命名发言人" },
                new TranscriptLine { Id = "l4", T = 4, Speaker = "them", Voice = 1, Src = "需要继续核对接口" },
            ],
            Notes = new MeetingNotes
            {
                Summary = "李四隐名与发言人 2 讨论。",
                Sections =
                [
                    new NoteSection
                    {
                        Key = "custom",
                        Title = "李四隐名的待办",
                        Style = "dot",
                        Items = [new NoteItem { Text = "跟进", Due = "李四隐名确认后" }],
                    },
                ],
            },
            Snapshots =
            [
                new MeetingSnapshot { Id = "sn1", T = 1, FileName = "a.png", Caption = "李四隐名共享的屏幕" },
            ],
        };

        var projected = SessionRedactor.RedactForDisplay(s, SpeakerDisplayMode.NumberOnly);
        Assert.Contains("发言人 3", projected.Lines[1].Src);
        Assert.DoesNotContain("李四隐名", projected.Lines[1].Src);
        Assert.DoesNotContain("发言人 2", projected.Lines[1].Src);
        Assert.DoesNotContain("李四隐名", projected.Notes!.Sections![0].Title);
        Assert.DoesNotContain("李四隐名", projected.Notes.Sections[0].Items[0].Due);
        Assert.DoesNotContain("李四隐名", projected.Snapshots![0].Caption);
        // Original session remains untouched.
        Assert.Contains("李四隐名", s.Snapshots[0].Caption);
        Assert.Contains("李四隐名", s.Notes.Sections[0].Title);
    }

    [Fact]
    public async Task AiClient_FallbackPropagatesCancelAnd401_StripsAfterFailedPromote_AndRecoversMalformedSse()
    {
        // 1. 400 fallback retry returning 401 must propagate InvalidKey instead of original 400.
        var step401 = 0;
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
        {
            if (Interlocked.Increment(ref step401) == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Unsupported parameter: temperature"}}""", Encoding.UTF8, "application/json"),
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        })))
        {
            var p = MakeProvider("fb-401", "custom", "mystery");
            var ai = new AiClient(http) { Provider = () => p };
            var ex = await Assert.ThrowsAsync<AiException>(() => ai.Chat("s", "u", AiClient.Priority.Notes));
            Assert.Equal(AiFailure.InvalidKey, ex.Failure);
        }

        // 2. 400 fallback retry honoring cancellation must propagate OperationCanceledException.
        using var cts = new CancellationTokenSource();
        var stepCancel = 0;
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, ct) =>
        {
            if (Interlocked.Increment(ref stepCancel) == 1)
            {
                cts.Cancel();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Unsupported parameter: temperature"}}""", Encoding.UTF8, "application/json"),
                });
            }
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(JsonCompletion("unreachable"));
        })))
        {
            var p = MakeProvider("fb-cancel", "custom", "mystery");
            var ai = new AiClient(http) { Provider = () => p };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ai.Chat("s", "u", AiClient.Priority.Notes, ct: cts.Token));
        }

        // 3. Gateway rejects "low" with "Invalid value for reasoning_effort", then also rejects "medium" -> strips reasoning_effort and caches.
        var bodies = new List<JsonObject>();
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            bodies.Add(body);
            if (body.ContainsKey("reasoning_effort"))
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"param":"reasoning_effort","message":"Invalid value for reasoning_effort: not supported"}}""", Encoding.UTF8, "application/json"),
                };
            return JsonCompletion("stripped-ok");
        })))
        {
            var p = MakeProvider("fb-promote-then-strip", "openai", "gpt-6.3-astra");
            var ai = new AiClient(http) { Provider = () => p };
            Assert.Equal("stripped-ok", await ai.Chat("s", "u", AiClient.Priority.Translate));
            Assert.Equal(3, bodies.Count);
            Assert.Equal("low", bodies[0]["reasoning_effort"]?.GetValue<string>());
            Assert.Equal("medium", bodies[1]["reasoning_effort"]?.GetValue<string>());
            Assert.False(bodies[2].ContainsKey("reasoning_effort"));

            // Next call uses cached StripReasoningEffort directly (1 request).
            Assert.Equal("stripped-ok", await ai.Chat("s", "u", AiClient.Priority.Translate));
            Assert.Equal(4, bodies.Count);
            Assert.False(bodies[3].ContainsKey("reasoning_effort"));
        }

        // 4. Abandoned partial SSE line followed by a valid frame must recover; trailing garbage must be rejected.
        var sseMixed = string.Join("\n",
            "data: {\"choices\":[{\"delta\":{\"content\":\"broken",
            "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]} trailing-garbage",
            "data: {\"choices\":[{\"delta\":{\"content\":\"恢复成功\"},\"finish_reason\":\"stop\"}]}",
            "data: [DONE]",
            "");
        using (var http = AiClient.CreateDefaultHttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseMixed, Encoding.UTF8, "text/event-stream"),
            }))))
        {
            var p = MakeProvider("sse-recover", "custom", "test-model");
            var ai = new AiClient(http) { Provider = () => p };
            var reply = await ai.ChatStreamAsync("s", "u", AiClient.Priority.Interactive, _ => { });
            Assert.Equal("恢复成功", reply);
        }
    }

    private AiProvider MakeProvider(string id, string preset, string model)
    {
        var p = new AiProvider
        {
            Id = id,
            Preset = preset,
            Name = id,
            BaseUrl = "https://p0-test.invalid/v1",
            Model = model,
        };
        AIKey.Save(p.Id, "sk-p0-test");
        return p;
    }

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

    private sealed class InMemoryKeyStore : IKeyStore
    {
        private readonly Dictionary<string, string> keys = new(StringComparer.Ordinal);
        public string? Read(string providerId) => keys.TryGetValue(providerId, out var k) ? k : null;
        public bool Save(string providerId, string key) { keys[providerId] = key; return true; }
        public void Remove(string providerId) => keys.Remove(providerId);
    }
}
