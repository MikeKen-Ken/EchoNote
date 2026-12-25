using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flora.Sync;

namespace Flora.Tests;

public sealed class Wave1StoreSyncTests : IDisposable
{
    private readonly string tempDir = Directory.CreateTempSubdirectory("flora-wave1-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(tempDir, true); } catch { }
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(tempDir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    // =========================================================================
    // 1. SessionStore narrow-read APIs, O(1) index sync & TodoCenter zero-copy
    // =========================================================================

    [Fact]
    public void SessionStore_NarrowReadApis_CloneBoundedDataAndSkipLinesInNotesMetadata()
    {
        var store = new SessionStore(SubDir("narrow-read"));
        var s = store.Begin();
        var id = s.Id;

        Assert.True(store.HasSession(id));
        Assert.False(store.HasSession("missing"));
        Assert.Equal(0, store.GetLineCount(id));
        Assert.Equal(0, store.GetLineCount("missing"));
        Assert.Empty(store.GetRecentLines(id, 3));
        Assert.Null(store.TryGetLine(id, "l1"));
        Assert.False(store.HasVoiceNameOrGuess(id, 1));

        var revBeforeLines = store.GetNotesRevision(id);
        var editBeforeLines = store.GetEditVersion(id);
        store.Mutate(id, x =>
        {
            for (var i = 1; i <= 6; i++)
            {
                x.Lines.Add(new TranscriptLine
                {
                    Id = $"l{i}",
                    T = i * 2.0,
                    Speaker = "them",
                    Voice = 1,
                    Src = $"Sentence {i}",
                    Dst = $"句子 {i}",
                    Fixes = [new LineFix { From = "old", To = "new" }],
                });
            }
        });

        Assert.Equal(6, store.GetLineCount(id));
        Assert.True(store.GetEditVersion(id) > editBeforeLines);
        // Adding transcript lines alone must not bump NotesVersion.
        Assert.Equal(revBeforeLines, store.GetNotesRevision(id));

        // GetRecentLines returns independent clones of only the trailing N lines.
        var recent = store.GetRecentLines(id, 3);
        Assert.Equal(["l4", "l5", "l6"], recent.Select(l => l.Id).ToArray());
        recent[0].Src = "MUTATED_OUTSIDE";
        recent[0].Fixes!.Clear();
        var refetched = store.TryGetLine(id, "l4");
        Assert.NotNull(refetched);
        Assert.Equal("Sentence 4", refetched!.Src);
        Assert.Single(refetched.Fixes!);
        Assert.Null(store.TryGetLine(id, "no-such-line"));
        Assert.Empty(store.GetRecentLines(id, 0));

        // Voice name / guess check & NotesVersion bumps.
        Assert.False(store.HasVoiceNameOrGuess(id, 1));
        store.SetVoiceGuess(id, 1, new VoiceGuess("Alice", "00:02"));
        Assert.True(store.HasVoiceNameOrGuess(id, 1));
        Assert.False(store.HasVoiceNameOrGuess(id, 2));
        var revAfterGuess = store.GetNotesRevision(id);
        Assert.True(revAfterGuess > revBeforeLines);

        store.SetVoiceName(id, 2, "Bob");
        Assert.True(store.HasVoiceNameOrGuess(id, 2));
        var revAfterName = store.GetNotesRevision(id);
        Assert.True(revAfterName > revAfterGuess);

        // SetNotes, ToggleTodoDone, Rename, SetTemplate, SetUserNotes all bump NotesVersion.
        store.SetNotes(id, new MeetingNotes
        {
            Title = "架构同步",
            Summary = "确定方案",
            Todos = [new NoteItem { Text = "提交 PR", Owner = "Alice", Due = "2026-12-30" }],
        });
        var revAfterNotes = store.GetNotesRevision(id);
        Assert.True(revAfterNotes > revAfterName);

        Assert.True(store.ToggleTodoDone(id, "提交 PR", "Alice", "2026-12-30"));
        var revAfterTodo = store.GetNotesRevision(id);
        Assert.True(revAfterTodo > revAfterNotes);

        store.Rename(id, "自定义会议标题");
        var revAfterRename = store.GetNotesRevision(id);
        Assert.True(revAfterRename > revAfterTodo);

        store.SetTemplate(id, "retro");
        var revAfterTpl = store.GetNotesRevision(id);
        Assert.True(revAfterTpl > revAfterRename);

        store.SetUserNotes(id, "我的随手记");
        var revAfterUserNotes = store.GetNotesRevision(id);
        Assert.True(revAfterUserNotes > revAfterTpl);

        // Attach voice vectors and snapshots, then verify SnapshotNotesMetadata does NOT copy them or Lines.
        store.SetVoiceVector(id, 1, [1f, 0f, 0f]);
        store.AddSnapshot(id, 4.0, [0x89, 0x50, 0x4E, 0x47], ".png", "slide 1");
        store.End();

        var meta = store.SnapshotNotesMetadata(id);
        Assert.NotNull(meta);
        Assert.Equal(id, meta!.Id);
        Assert.Equal("自定义会议标题", meta.Title);
        Assert.Equal("自定义会议标题", meta.DisplayTitle);
        Assert.True(meta.Renamed);
        Assert.Equal("retro", meta.TemplateId);
        Assert.Equal("我的随手记", meta.UserNotes);
        Assert.NotNull(meta.Notes);
        Assert.Equal("架构同步", meta.Notes!.Title);
        Assert.Empty(meta.Lines);
        Assert.Null(meta.VoiceVectors);
        Assert.Null(meta.Snapshots);

        // TodoCenter.Collect still returns accurate todos via SnapshotNotesMetadata.
        var todos = TodoCenter.Collect(store);
        var todo = Assert.Single(todos);
        Assert.Equal("提交 PR", todo.Text);
        Assert.True(todo.Done);
        Assert.Equal("自定义会议标题", todo.SessionTitle);
    }

    [Fact]
    public void SessionStore_IndexStaysInSyncAcrossImportMergeUpsertAndDelete()
    {
        var store = new SessionStore(SubDir("index-sync"));
        var t0 = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);

        var importedId = store.Import(new Session
        {
            Title = "Imported 1",
            StartedAt = t0,
            EndedAt = t0.AddMinutes(3),
            Lines = [new TranscriptLine { Id = "i1", T = 1, Src = "first part" }],
        });
        Assert.True(store.HasSession(importedId));
        Assert.Equal(1, store.GetLineCount(importedId));

        var importedId2 = store.Import(new Session
        {
            Title = "Imported 2",
            StartedAt = t0.AddMinutes(5),
            EndedAt = t0.AddMinutes(8),
            Lines = [new TranscriptLine { Id = "i2", T = 1, Src = "second part" }],
        });
        Assert.True(store.HasSession(importedId2));

        var merged = store.MergeSessions([importedId, importedId2], "Merged");
        Assert.False(store.HasSession(importedId));
        Assert.False(store.HasSession(importedId2));
        Assert.Null(store.Get(importedId));
        Assert.True(store.HasSession(merged.Id));
        Assert.Equal(2, store.GetLineCount(merged.Id));

        // UpsertSynced bumps NotesVersion and EditVersion past prior values.
        var oldEdit = store.GetEditVersion(merged.Id);
        var oldNotesRev = store.GetNotesRevision(merged.Id);
        var replacement = store.Snapshot(merged.Id)!;
        replacement.Title = "Synced Title";
        Assert.True(store.UpsertSynced(replacement));
        Assert.True(store.GetEditVersion(merged.Id) > oldEdit);
        Assert.True(store.GetNotesRevision(merged.Id) > oldNotesRev);

        Assert.True(store.DeleteSynced(merged.Id));
        Assert.False(store.HasSession(merged.Id));
        Assert.Null(store.SnapshotNotesMetadata(merged.Id));
    }

    [Fact]
    public void SessionStore_SaveSnapshot_RecoversUnreadableLineTagsOffLock()
    {
        var dir = SubDir("tags-offlock");
        var store = new SessionStore(dir);
        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.Lines.Add(new TranscriptLine { Id = "l1", T = 1.0, Speaker = "me", Src = "hello", ViaMicrophone = true, ManualSpeaker = true });
        });
        store.End();
        store.SaveNow(s.Id);

        var tagFile = Path.Combine(store.Folder(s.Id), "line-tags.json");
        Assert.True(File.Exists(tagFile));
        var validTagBytes = File.ReadAllBytes(tagFile);

        // Corrupt line-tags.json so initial load marks TagsUnreadable = true (cross-platform deterministic).
        File.WriteAllText(tagFile, "{broken");
        var reopened = new SessionStore(dir);
        Assert.True(reopened.Get(s.Id)!.TagsUnreadable);

        // Restore valid line-tags.json: SaveNow must recover line-tags off-lock and clear TagsUnreadable.
        File.WriteAllBytes(tagFile, validTagBytes);
        reopened.Mutate(s.Id, x => x.UserNotes = "updated");
        reopened.SaveNow(s.Id);

        var live = reopened.Get(s.Id)!;
        Assert.False(live.TagsUnreadable);
        Assert.True(live.Lines[0].ViaMicrophone);
        Assert.True(live.Lines[0].ManualSpeaker);
    }

    // =========================================================================
    // 2. Evidence.Hash byte-for-byte equivalence with JsonSerializer
    // =========================================================================

    [Fact]
    public async Task Evidence_Hash_MatchesJsonSerializerByteForByteAcrossAllTypesAndThreads()
    {
        static string LegacyHash(params object?[] fields) =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));

        object?[][] vectors =
        [
            [],
            [null],
            ["simple-id", EvidenceKind.Quote, 7.5, "ship design"],
            ["m1", EvidenceKind.Decision, 11.0, "同意周五发布！"],
            ["m2", EvidenceKind.Task, null, "跟进 <script>&\"'+\r\n\t\\ 特殊字符"],
            ["m3", EvidenceKind.Message, 0.0, "emoji 🚀🎉 and 中文日本語한국어"],
            ["m4", EvidenceKind.Revision, -0.0, "lone surrogate \uD800 tail"],
            ["id:room_1", "s:1234567890123456789"],
            ["", "设计群", "张三", "2026-12-13 18:10:00", "改为下周一交付"],
            [0, 1, -42, int.MaxValue, int.MinValue, 123456789012345L, true, false],
            [3.141592653589793, 1e20, 1e-10, 1.5f, 99.95m, (short)-7, (byte)255],
            [new string('测', 80_000), EvidenceKind.Quote, 123.45, "after oversized buffer release"],
            ["post-release", EvidenceKind.Task, 1.0, "small again"],
        ];

        foreach (var fields in vectors)
        {
            Assert.Equal(LegacyHash(fields), Evidence.Hash(fields));
        }

        // Verify Evidence.Quote / Evidence.From(Session) / Evidence.From(WeChatMessage) match legacy formula too.
        var session = new Session
        {
            Id = "sess-hash-1",
            Title = "测试",
            StartedAt = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            EndedAt = new DateTime(2026, 12, 13, 10, 10, 0, DateTimeKind.Utc),
            Lines = [new TranscriptLine { Id = "l1", T = 7.5, Src = "包含 <tag> & \"引号\" 和 中文" }],
            Notes = new MeetingNotes
            {
                Conclusions = [new NoteItem { Text = "结论 A & B", T = 10.0 }],
                Todos = [new NoteItem { Text = "任务 <1>", T = null }],
            },
        };
        var items = Evidence.From(session).ToArray();
        Assert.Equal(LegacyHash("sess-hash-1", EvidenceKind.Decision, 10.0, "结论 A & B"), items.Single(x => x.Kind == EvidenceKind.Decision).Key);
        Assert.Equal(LegacyHash("sess-hash-1", EvidenceKind.Task, null, "任务 <1>"), items.Single(x => x.Kind == EvidenceKind.Task).Key);
        Assert.Equal(LegacyHash("sess-hash-1", EvidenceKind.Quote, 7.5, "包含 <tag> & \"引号\" 和 中文"), items.Single(x => x.Kind == EvidenceKind.Quote).Key);

        var chat = new WeChatMessage("2026-12-13 18:10", "李四", "改为周三 <确认>")
        {
            Chat = "研发群",
            ChatId = "dev_room",
            Key = "s:777",
            ConversationId = "w:ABC",
        };
        var chatEv = Evidence.From(chat);
        var expectedLegacy = LegacyHash("id:dev_room", "s:777");
        Assert.Equal(expectedLegacy, chatEv.LegacyKey);
        Assert.Equal(LegacyHash("w:ABC", expectedLegacy), chatEv.Key);

        // Multi-threaded stress verifies [ThreadStatic] buffers never cross-contaminate.
        var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                object?[] payload = [$"w{worker}-i{i}", (EvidenceKind)(i % 5), i * 0.5, $"内容_{worker}_{i}_<&>"];
                Assert.Equal(LegacyHash(payload), Evidence.Hash(payload));
            }
        })).ToArray();
        await Task.WhenAll(tasks);
    }

    // =========================================================================
    // 3. WeChatFolder.Scan targeted conversationIds filtering
    // =========================================================================

    [Fact]
    public void WeChatFolder_TargetedScan_FiltersUnrelatedChatsAndStillDetectsSameMtimeEdits()
    {
        var root = SubDir("wechat-targeted");
        var alphaDir = Path.Combine(root, "Alpha");
        var betaDir = Path.Combine(root, "Beta");
        Directory.CreateDirectory(alphaDir);
        Directory.CreateDirectory(betaDir);

        var alphaFile = Path.Combine(alphaDir, "chat_full_parsed.json");
        var betaFile = Path.Combine(betaDir, "chat_full_parsed.json");

        // Write UTF-8 BOM and put chat_id AFTER messages to prove streaming peek handles both.
        var alphaJson = """{"messages":[{"server_id":1,"time":"2026-12-13 10:00","sender":"A","content":"first"}],"chat_name":"Alpha","chat_id":"room_alpha"}""";
        File.WriteAllBytes(alphaFile, [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(alphaJson)]);
        File.WriteAllText(betaFile, """{"chat_name":"Beta","chat_id":"room_beta","messages":[{"server_id":2,"time":"2026-12-13 10:05","sender":"B","content":"beta-secret"}]}""");

        var full = WeChatFolder.Scan(root);
        Assert.Equal(2, full.Messages.Count);
        var alphaConvId = full.Messages.Single(m => m.ChatId == "room_alpha").ConversationId;

        var targeted = WeChatFolder.Scan(root, previous: full, conversationIds: new HashSet<string> { alphaConvId });
        var only = Assert.Single(targeted.Messages);
        Assert.Equal("first", only.Text);
        Assert.Equal(alphaConvId, only.ConversationId);
        Assert.Equal(1, targeted.FileCount);

        // Same-size, same-mtime edit MUST be detected even when passing `previous` (never trust stale cache).
        var stamp = File.GetLastWriteTimeUtc(alphaFile);
        var editedJson = """{"messages":[{"server_id":1,"time":"2026-12-13 10:00","sender":"A","content":"other"}],"chat_name":"Alpha","chat_id":"room_alpha"}""";
        File.WriteAllBytes(alphaFile, [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(editedJson)]);
        File.SetLastWriteTimeUtc(alphaFile, stamp);

        var rechecked = WeChatFolder.Scan(root, previous: targeted, conversationIds: new HashSet<string> { alphaConvId });
        Assert.Equal("other", Assert.Single(rechecked.Messages).Text);

        // Empty filter set returns empty without reading files.
        var empty = WeChatFolder.Scan(root, conversationIds: new HashSet<string>());
        Assert.Empty(empty.Messages);
    }

    // =========================================================================
    // 4. SyncCodec.DeriveKey bounded cache & copy-on-return ZeroMemory safety
    // =========================================================================

    [Fact]
    public void SyncCodec_DeriveKey_ReturnsIndependentCopyIsolatesKeysAndBoundsCache()
    {
        var saltA = new byte[16];
        var saltB = new byte[16];
        for (byte i = 0; i < 16; i++)
        {
            saltA[i] = (byte)(i + 1);
            saltB[i] = (byte)(i + 101);
        }

        var key1 = SyncCodec.DeriveKey("pass-alpha", saltA);
        var expected = (byte[])key1.Clone();

        // Caller zeroing key1 must NEVER corrupt the cached copy.
        CryptographicOperations.ZeroMemory(key1);
        Assert.All(key1, b => Assert.Equal(0, b));

        var key2 = SyncCodec.DeriveKey("pass-alpha", saltA);
        Assert.NotSame(key1, key2);
        Assert.Equal(expected, key2);

        // Different passphrase or different salt must produce distinct keys.
        var keyDiffPass = SyncCodec.DeriveKey("pass-beta", saltA);
        var keyDiffSalt = SyncCodec.DeriveKey("pass-alpha", saltB);
        Assert.NotEqual(expected, keyDiffPass);
        Assert.NotEqual(expected, keyDiffSalt);

        // Deriving > 16 distinct keys keeps cache bounded at <= 16 entries.
        for (var i = 0; i < 18; i++)
        {
            var salt = new byte[16];
            BitConverter.GetBytes(i + 1000).CopyTo(salt, 0);
            var k = SyncCodec.DeriveKey($"bounded-pass-{i}", salt);
            Assert.Equal(32, k.Length);
        }
        Assert.InRange(SyncCodec.KeyCacheCount, 1, 16);
    }

    // =========================================================================
    // 5. SyncEngine 304 manifest reuse, E2EE 304, serialize cache & concurrency
    // =========================================================================

    private sealed class CountingSyncTransport : ISyncTransport
    {
        private readonly object gate = new();
        private readonly Dictionary<string, (byte[] Data, string ETag)> files = new(StringComparer.Ordinal);
        private int inFlightSessionPuts;
        public int MaxConcurrentSessionPuts { get; private set; }
        public int PutDelayMs { get; set; }

        public List<(string Path, string? IfNoneMatch, SyncBlobStatus Status)> GetLog { get; } = [];

        public int ManifestGetCount
        {
            get { lock (gate) return GetLog.Count(x => x.Path == "manifest.dat"); }
        }

        public int E2eeNotModifiedCount
        {
            get { lock (gate) return GetLog.Count(x => x.Path == "meta/e2ee.json" && x.Status == SyncBlobStatus.NotModified); }
        }

        public void ResetLog()
        {
            lock (gate) GetLog.Clear();
        }

        public Task<SyncTestResult> TestConnectionAsync(CancellationToken ct = default) =>
            Task.FromResult(new SyncTestResult(true));

        public Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<SyncBlobResult> GetAsync(string relativePath, string? ifNoneMatch = null, CancellationToken ct = default)
        {
            lock (gate)
            {
                if (!files.TryGetValue(relativePath, out var entry))
                {
                    GetLog.Add((relativePath, ifNoneMatch, SyncBlobStatus.NotFound));
                    return Task.FromResult(new SyncBlobResult(SyncBlobStatus.NotFound));
                }
                if (!string.IsNullOrEmpty(ifNoneMatch) && string.Equals(ifNoneMatch, entry.ETag, StringComparison.Ordinal))
                {
                    GetLog.Add((relativePath, ifNoneMatch, SyncBlobStatus.NotModified));
                    return Task.FromResult(new SyncBlobResult(SyncBlobStatus.NotModified, ETag: entry.ETag));
                }
                GetLog.Add((relativePath, ifNoneMatch, SyncBlobStatus.Ok));
                return Task.FromResult(new SyncBlobResult(SyncBlobStatus.Ok, entry.Data.ToArray(), entry.ETag));
            }
        }

        public async Task<SyncPutResult> PutAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", string? ifMatch = null, CancellationToken ct = default)
        {
            var isSession = relativePath.StartsWith("sessions/", StringComparison.Ordinal);
            if (isSession)
            {
                var cur = Interlocked.Increment(ref inFlightSessionPuts);
                lock (gate)
                {
                    if (cur > MaxConcurrentSessionPuts) MaxConcurrentSessionPuts = cur;
                }
            }
            try
            {
                if (isSession && PutDelayMs > 0)
                    await Task.Delay(PutDelayMs, ct);

                lock (gate)
                {
                    if (!string.IsNullOrEmpty(ifMatch) && files.TryGetValue(relativePath, out var existing)
                        && !string.Equals(ifMatch, existing.ETag, StringComparison.Ordinal))
                    {
                        return new SyncPutResult(SyncPutStatus.PreconditionFailed);
                    }
                    var etag = Guid.NewGuid().ToString("N")[..20];
                    files[relativePath] = (data.ToArray(), etag);
                    return new SyncPutResult(SyncPutStatus.Ok, etag);
                }
            }
            finally
            {
                if (isSession) Interlocked.Decrement(ref inFlightSessionPuts);
            }
        }

        public Task<SyncPutResult> PutIfAbsentAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", CancellationToken ct = default)
        {
            lock (gate)
            {
                if (files.ContainsKey(relativePath))
                    return Task.FromResult(new SyncPutResult(SyncPutStatus.PreconditionFailed));
                var etag = Guid.NewGuid().ToString("N")[..20];
                files[relativePath] = (data.ToArray(), etag);
                return Task.FromResult(new SyncPutResult(SyncPutStatus.Ok, etag));
            }
        }

        public Task DeleteAsync(string relativePath, CancellationToken ct = default)
        {
            lock (gate)
            {
                files.Remove(relativePath);
                return Task.CompletedTask;
            }
        }

        public void Dispose() { }
    }

    private (SessionStore Store, Glossary Glossary, SyncEngine Engine, SyncSettings Settings, Action<string?> SetPassphrase) CreateSyncDevice(
        string name,
        CountingSyncTransport remote,
        bool encrypt = false,
        string? passphrase = null)
    {
        var dir = SubDir(name);
        var store = new SessionStore(Path.Combine(dir, "Sessions"));
        var glossary = new Glossary(Path.Combine(dir, "glossary.json"));
        var templates = new List<NoteTemplate>();
        var currentPass = passphrase;
        var settings = new SyncSettings
        {
            Enabled = true,
            ServerUrl = "https://dav.jianguoyun.com/dav/",
            RemoteFolder = "FloraSync",
            Username = "user@example.com",
            EncryptEnabled = encrypt,
        };
        var engine = new SyncEngine(
            () => settings,
            store,
            glossary,
            () => templates,
            next => templates = next.ToList(),
            _ => remote,
            () => "app-pass",
            () => currentPass,
            Path.Combine(dir, "sync-state.json"));
        return (store, glossary, engine, settings, p => currentPass = p);
    }

    private static string AddMeeting(SessionStore store, string title, string text)
    {
        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.Title = title;
            x.Renamed = true;
            x.Lines.Add(new TranscriptLine { Id = "l1", T = 1.0, Speaker = "them", Src = text });
        });
        store.End(s.StartedAt.AddMinutes(3));
        return s.Id;
    }

    [Fact]
    public async Task SyncEngine_ReusesCachedManifestOn304_AvoidsReserializingUnchangedMeetings_AndCachesE2ee()
    {
        var remote = new CountingSyncTransport();
        var (store, _, engine, _, setPass) = CreateSyncDevice("sync-cache", remote, encrypt: true, passphrase: "secret-wave1");
        using var _ = engine;

        var ids = new List<string>();
        for (var i = 0; i < 5; i++)
            ids.Add(AddMeeting(store, $"会议 {i}", $"内容 {i}"));

        // First sync: serializes each of the 5 meetings once (not twice!).
        var r1 = await engine.SyncNowAsync();
        Assert.True(r1.Ok, r1.Detail);
        Assert.Equal(5, r1.Summary!.UploadedSessions);
        Assert.Equal(5, engine.SessionSerializeCountForTest);

        // Second sync with zero edits: 0 re-serializations, 304 manifest & 304 e2ee.json.
        remote.ResetLog();
        var r2 = await engine.SyncNowAsync();
        Assert.True(r2.Ok, r2.Detail);
        Assert.True(r2.Summary!.SkippedNotModified);
        Assert.Equal(5, engine.SessionSerializeCountForTest);
        Assert.Equal(1, remote.ManifestGetCount);
        Assert.Equal(1, remote.E2eeNotModifiedCount);

        // Edit ONLY 1 of the 5 meetings:
        // - Only 1 meeting is serialized (total goes 5 -> 6).
        // - manifest.dat gets 304 and is reused from cache (ManifestGetCount == 1, NO second GET!).
        // - meta/e2ee.json hits 304 conditional GET.
        store.SetUserNotes(ids[2], "增量修改备注");
        remote.ResetLog();
        var r3 = await engine.SyncNowAsync();
        Assert.True(r3.Ok, r3.Detail);
        Assert.Equal(1, r3.Summary!.UploadedSessions);
        Assert.Equal(6, engine.SessionSerializeCountForTest);
        Assert.Equal(1, remote.ManifestGetCount);
        Assert.Equal(1, remote.E2eeNotModifiedCount);

        // Switching passphrase invalidates E2EE cache and rejects wrong passphrase immediately.
        setPass("wrong-passphrase");
        var rWrong = await engine.SyncNowAsync();
        Assert.False(rWrong.Ok);
        Assert.Equal(SyncFailure.WrongPassphrase, rWrong.Failure);
    }

    [Fact]
    public async Task SyncEngine_SessionTransfers_UseBoundedConcurrencyUpToFour()
    {
        var remote = new CountingSyncTransport { PutDelayMs = 60 };
        var (storeA, _, engineA, _, _) = CreateSyncDevice("conc-a", remote);
        var (storeB, _, engineB, _, _) = CreateSyncDevice("conc-b", remote);
        using var _a = engineA;
        using var _b = engineB;

        var ids = new List<string>();
        for (var i = 0; i < 8; i++)
            ids.Add(AddMeeting(storeA, $"并发会议 {i}", $"正文 {i}"));

        var push = await engineA.SyncNowAsync();
        Assert.True(push.Ok, push.Detail);
        Assert.Equal(8, push.Summary!.UploadedSessions);
        Assert.InRange(remote.MaxConcurrentSessionPuts, 2, 4);

        var pull = await engineB.SyncNowAsync();
        Assert.True(pull.Ok, pull.Detail);
        Assert.Equal(8, pull.Summary!.DownloadedSessions);
        foreach (var id in ids)
            Assert.True(storeB.HasSession(id));
    }

    // =========================================================================
    // 6. Adversarial review hardening: CoachHistory/Merge/Upsert, Notes deep copy,
    //    SyncEngine no-LOH-payload + invalidation + fail-fast, WebDav 409/404 self-heal
    // =========================================================================

    [Fact]
    public async Task MergeSessions_AndUpsertSynced_ConcurrentCoachWritesNeverResurrectOrSplitJournal()
    {
        var dir = SubDir("coach-merge-upsert");
        var store = new SessionStore(dir);
        var t0 = new DateTime(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);

        // 1. UpsertSynced shares one CoachJournal by sessionId (no split journal or stale retryPartial).
        var s = store.Begin();
        store.Mutate(s.Id, x => { x.StartedAt = t0; x.Lines.Add(new TranscriptLine { Id = "l1", T = 2, Src = "确认方案" }); });
        store.End(t0.AddMinutes(2));

        store.RecordCoach(s.Id, new CoachBrief("首条重点", "需求", "风险", "回应", "追问", "确认方案", 2));
        var beforeUpsert = store.GetCoachHistory(s.Id);
        var entry1 = Assert.Single(beforeUpsert.Entries);

        var updated = store.Snapshot(s.Id, freezeLines: true)!;
        updated.Title = "云同步更新后";
        Assert.True(store.UpsertSynced(updated));

        // Recording a second coach entry & starring the first on the replaced Session must see the unified journal.
        store.RecordCoach(s.Id, new CoachBrief("第二条重点", "需求", "风险", "回应", "追问", "确认方案", 2));
        Assert.True(store.SetCoachFavorite(s.Id, entry1.Id, true));
        var afterUpsert = store.GetCoachHistory(s.Id, retryPartial: true);
        Assert.Equal(2, afterUpsert.Entries.Count);
        Assert.Contains(entry1.Id, afterUpsert.Favorites);

        // 2. InsertLines with a new speaker name bumps NotesVersion.
        var revBeforeInsert = store.GetNotesRevision(s.Id);
        Assert.Equal(1, store.InsertLines(s.Id, [new TranscriptInsertEntry(5.0, "补充发言", "them", null, "王经理")]));
        Assert.True(store.GetNotesRevision(s.Id) > revBeforeInsert);

        // 3. MergeSessions + concurrent RecordCoach on source meetings never resurrects absorbed folders.
        var s1 = store.Begin();
        store.Mutate(s1.Id, x => { x.StartedAt = t0.AddMinutes(10); x.Lines.Add(new TranscriptLine { Id = "a1", T = 1, Src = "part one" }); });
        store.End(t0.AddMinutes(12));

        var s2 = store.Begin();
        store.Mutate(s2.Id, x => { x.StartedAt = t0.AddMinutes(15); x.Lines.Add(new TranscriptLine { Id = "b1", T = 1, Src = "part two" }); });
        store.End(t0.AddMinutes(17));

        using var cts = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            var i = 0;
            while (!cts.IsCancellationRequested)
            {
                i++;
                store.RecordCoach(s1.Id, new CoachBrief($"focus-{i}", "", "", "reply", "", "part one", 1));
                store.RecordCoach(s2.Id, new CoachBrief($"focus-{i}", "", "", "reply", "", "part two", 1));
            }
        });

        await Task.Delay(15);
        var merged = store.MergeSessions([s1.Id, s2.Id], "Merged Clean");
        await Task.Delay(25);
        cts.Cancel();
        await writer;

        Assert.False(Directory.Exists(Path.Combine(dir, s1.Id)));
        Assert.False(Directory.Exists(Path.Combine(dir, s2.Id)));
        Assert.True(Directory.Exists(store.Folder(merged.Id)));
        Assert.Empty(store.GetCoachHistory(s1.Id).Entries);
    }

    [Fact]
    public void SessionStore_SnapshotFreezesNotesAndToggleTodoUsesCopyOnWrite()
    {
        var store = new SessionStore(SubDir("notes-cow"));
        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "review" });
            x.Notes = new MeetingNotes
            {
                Title = "周会",
                Summary = "摘要",
                Topics = [new NoteTopic { Start = 1, Title = "T1", Points = ["p1"] }],
                Todos = [new NoteItem { Text = "整理文档", Owner = "Alex", Due = "2026-12-30" }],
            };
        });
        store.End();

        // Snapshot(freezeLines: true) deep-copies Notes so mutating the snapshot never mutates store state.
        var frozen = store.Snapshot(s.Id, freezeLines: true)!;
        frozen.Notes!.Todos[0].Done = true;
        frozen.Notes.Topics[0].Points.Add("mutated");
        var liveNotesBefore = store.SnapshotNotesMetadata(s.Id)!.Notes!;
        Assert.Null(liveNotesBefore.Todos[0].Done);
        Assert.Single(liveNotesBefore.Topics[0].Points);

        // ToggleTodoDone clones Notes (copy-on-write) so previously captured metadata readers never see torn updates.
        Assert.True(store.ToggleTodoDone(s.Id, "整理文档", "Alex", "2026-12-30"));
        Assert.Null(liveNotesBefore.Todos[0].Done);
        var liveNotesAfter = store.SnapshotNotesMetadata(s.Id)!.Notes!;
        Assert.NotSame(liveNotesBefore, liveNotesAfter);
        Assert.True(liveNotesAfter.Todos[0].Done);
    }

    [Fact]
    public async Task SyncEngine_DoesNotRetainBytePayloadsAcrossSyncs_InvalidatesOnAllEdits_AndCancelsBatchOnFirstError()
    {
        var remote = new CountingSyncTransport();
        var (store, _, engine, _, _) = CreateSyncDevice("sync-no-loh", remote);
        using var _ = engine;

        var id = AddMeeting(store, "原始标题", "初始发言内容");
        store.SetNotes(id, new MeetingNotes
        {
            Title = "纪要",
            Summary = "摘要",
            Todos = [new NoteItem { Text = "发送邮件", Owner = "Bob", Due = "2026-12-31" }],
        });

        Assert.True((await engine.SyncNowAsync()).Ok);
        Assert.Equal(1, engine.CachedHashCountForTest);
        var serCount = engine.SessionSerializeCountForTest;
        Assert.Equal(1, serCount);

        // Verify SyncEngine's persistent hash cache type retains NO byte[] payload fields.
        var cacheField = typeof(SyncEngine).GetField("sessionHashCache", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(cacheField);
        var cacheValueType = cacheField!.FieldType.GetGenericArguments()[1];
        Assert.DoesNotContain(cacheValueType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
            f => f.FieldType == typeof(byte[]));

        // Each mutation type must invalidate the cached hash and re-upload exactly once:
        // 1. Rename
        store.Rename(id, "重命名标题");
        var rRename = await engine.SyncNowAsync();
        Assert.True(rRename.Ok);
        Assert.Equal(1, rRename.Summary!.UploadedSessions);
        Assert.Equal(++serCount, engine.SessionSerializeCountForTest);

        // 2. ToggleLineStar
        store.ToggleLineStar(id, "l1");
        var rStar = await engine.SyncNowAsync();
        Assert.True(rStar.Ok);
        Assert.Equal(1, rStar.Summary!.UploadedSessions);
        Assert.Equal(++serCount, engine.SessionSerializeCountForTest);

        // 3. UpdateLineText
        Assert.True(store.UpdateLineText(id, "l1", "修订后的发言内容"));
        var rEdit = await engine.SyncNowAsync();
        Assert.True(rEdit.Ok);
        Assert.Equal(1, rEdit.Summary!.UploadedSessions);
        Assert.Equal(++serCount, engine.SessionSerializeCountForTest);

        // 4. ToggleTodoDone
        Assert.True(store.ToggleTodoDone(id, "发送邮件", "Bob", "2026-12-31"));
        var rTodo = await engine.SyncNowAsync();
        Assert.True(rTodo.Ok);
        Assert.Equal(1, rTodo.Summary!.UploadedSessions);
        Assert.Equal(++serCount, engine.SessionSerializeCountForTest);

        // 5. No further changes -> 0 serializations.
        var rIdle = await engine.SyncNowAsync();
        Assert.True(rIdle.Ok);
        Assert.True(rIdle.Summary!.SkippedNotModified);
        Assert.Equal(serCount, engine.SessionSerializeCountForTest);
    }

    private sealed class FailFastSyncTransport : ISyncTransport
    {
        private int sessionPutAttempts;
        public int SessionPutAttempts => Volatile.Read(ref sessionPutAttempts);

        public Task<SyncTestResult> TestConnectionAsync(CancellationToken ct = default) => Task.FromResult(new SyncTestResult(true));
        public Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default) => Task.CompletedTask;
        public Task<SyncBlobResult> GetAsync(string relativePath, string? ifNoneMatch = null, CancellationToken ct = default) =>
            Task.FromResult(new SyncBlobResult(SyncBlobStatus.NotFound));

        public async Task<SyncPutResult> PutAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", string? ifMatch = null, CancellationToken ct = default)
        {
            var n = Interlocked.Increment(ref sessionPutAttempts);
            if (n == 1)
                throw new SyncTransportException(SyncFailure.AuthFailed, "Simulated auth failure", 401);
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new SyncPutResult(SyncPutStatus.Ok, "etag");
        }

        public Task DeleteAsync(string relativePath, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task SyncEngine_ConcurrentSessionIo_CancelsRemainingTasksAndPreservesRootFailure()
    {
        var transport = new FailFastSyncTransport();
        var dir = SubDir("sync-failfast");
        var store = new SessionStore(Path.Combine(dir, "Sessions"));
        var glossary = new Glossary(Path.Combine(dir, "glossary.json"));
        var settings = new SyncSettings
        {
            Enabled = true,
            ServerUrl = "https://dav.jianguoyun.com/dav/",
            RemoteFolder = "FloraSync",
            Username = "u@example.com",
        };
        using var engine = new SyncEngine(
            () => settings, store, glossary, () => [], _ => { },
            _ => transport, () => "pw", () => null, Path.Combine(dir, "sync-state.json"));

        for (var i = 0; i < 8; i++)
            AddMeeting(store, $"M{i}", $"line {i}");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = await engine.SyncNowAsync();
        sw.Stop();

        Assert.False(res.Ok);
        Assert.Equal(SyncFailure.AuthFailed, res.Failure);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected fast cancellation, took {sw.Elapsed.TotalSeconds:F2}s");
        Assert.True(transport.SessionPutAttempts < 8, $"Queued puts should have been cancelled early (saw {transport.SessionPutAttempts})");
    }

    private sealed class StatefulWebDavHandler : HttpMessageHandler
    {
        private readonly object gate = new();
        private readonly HashSet<string> dirs = new(StringComparer.Ordinal);
        public int Mkcol409Count { get; private set; }
        public int Put404Count { get; private set; }

        public void WipeServerDirectories()
        {
            lock (gate) dirs.Clear();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.Trim('/');
            lock (gate)
            {
                if (request.Method.Method == "MKCOL")
                {
                    if (dirs.Contains(path))
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
                    var slash = path.LastIndexOf('/');
                    if (slash > 0)
                    {
                        var parent = path[..slash];
                        // Require parent under /dav/ to exist (just like real WebDAV servers returning 409).
                        if (!string.Equals(parent, "dav", StringComparison.Ordinal) && !dirs.Contains(parent))
                        {
                            Mkcol409Count++;
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict));
                        }
                    }
                    dirs.Add(path);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
                }
                if (request.Method == HttpMethod.Put)
                {
                    var slash = path.LastIndexOf('/');
                    var parent = slash > 0 ? path[..slash] : "";
                    if (!dirs.Contains(parent))
                    {
                        Put404Count++;
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                    }
                    var resp = new HttpResponseMessage(HttpStatusCode.Created);
                    resp.Headers.TryAddWithoutValidation("ETag", Guid.NewGuid().ToString("N")[..12]);
                    return Task.FromResult(resp);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
        }
    }

    [Fact]
    public async Task WebDavTransport_ReusedInstance_SelfHealsAfterExternalDirectoryDeletionOnMkcol409AndPut404()
    {
        var handler = new StatefulWebDavHandler();
        using var dav = new WebDavTransport("https://dav.jianguoyun.com/dav/", "FloraSync", "u@test.com", "pw", handler);

        // 1. Initial upload warms knownDirs: "", "sessions", "sessions/2026-12".
        var p1 = await dav.PutAsync("sessions/2026-12/m1.dat", "v1"u8.ToArray());
        Assert.Equal(SyncPutStatus.Ok, p1.Status);
        Assert.Equal(0, handler.Mkcol409Count);

        // 2. Externally wipe all remote directories, then upload into a NEW month -> triggers MKCOL 409 -> self-heals!
        handler.WipeServerDirectories();
        var p2 = await dav.PutAsync("sessions/2027-01/m2.dat", "v2"u8.ToArray());
        Assert.Equal(SyncPutStatus.Ok, p2.Status);
        Assert.Equal(1, handler.Mkcol409Count);

        // 3. Externally wipe all remote directories again, then upload into ALREADY-CACHED month -> PUT 404 -> self-heals!
        handler.WipeServerDirectories();
        var p3 = await dav.PutAsync("sessions/2027-01/m3.dat", "v3"u8.ToArray());
        Assert.Equal(SyncPutStatus.Ok, p3.Status);
        Assert.Equal(1, handler.Put404Count);
    }
}
