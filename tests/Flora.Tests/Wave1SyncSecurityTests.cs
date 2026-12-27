using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Flora.Audio;
using Flora.Sync;
using Xunit;

namespace Flora.Tests;

public sealed class Wave1SyncSecurityTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("flora-w1-sec-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private string SubDir(string name)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Flora.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("Cannot locate Flora.sln");
    }

    private sealed class MemoryRemote : ISyncTransport
    {
        private readonly object gate = new();
        private readonly Dictionary<string, (byte[] Data, string ETag)> files = new(StringComparer.Ordinal);
        public int PreconditionFailAllManifestPuts { get; set; }

        public byte[]? GetRaw(string path)
        {
            lock (gate) return files.TryGetValue(path, out var v) ? v.Data.ToArray() : null;
        }

        public void SetRaw(string path, byte[] data)
        {
            lock (gate) files[path] = (data.ToArray(), Guid.NewGuid().ToString("N")[..16]);
        }

        public void RemoveRaw(string path)
        {
            lock (gate) files.Remove(path);
        }

        public IReadOnlyList<string> Keys
        {
            get { lock (gate) return files.Keys.ToList(); }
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
                    return Task.FromResult(new SyncBlobResult(SyncBlobStatus.NotFound));
                if (!string.IsNullOrEmpty(ifNoneMatch) && string.Equals(ifNoneMatch, entry.ETag, StringComparison.Ordinal))
                    return Task.FromResult(new SyncBlobResult(SyncBlobStatus.NotModified, ETag: entry.ETag));
                return Task.FromResult(new SyncBlobResult(SyncBlobStatus.Ok, entry.Data.ToArray(), entry.ETag));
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
                files.Remove(relativePath);
                return Task.CompletedTask;
            }
        }

        public void Dispose() { }
    }

    private sealed class Device : IDisposable
    {
        public string Dir { get; }
        public string StatePath { get; }
        public SessionStore Store { get; }
        public Glossary Glossary { get; }
        public VoiceLibrary Voices { get; }
        public List<NoteTemplate> Templates { get; set; } = [];
        public SyncSettings Settings { get; }
        public string? Passphrase { get; set; }
        public SyncEngine Engine { get; }

        public Device(string dir, ISyncTransport remote, bool encrypt = false, string? passphrase = null, bool includeVoices = true)
        {
            Dir = dir;
            Directory.CreateDirectory(dir);
            StatePath = Path.Combine(dir, "sync-state.json");
            Store = new SessionStore(Path.Combine(dir, "Sessions"));
            Glossary = new Glossary(Path.Combine(dir, "glossary.json"));
            Voices = new VoiceLibrary(Path.Combine(dir, "voice-library.json"));
            Passphrase = passphrase;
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
                _ => remote,
                () => "app-pass",
                () => Passphrase,
                StatePath,
                includeVoices ? Voices : null);
        }

        public string AddMeeting(string title, string text, DateTime? startedAtUtc = null)
        {
            var s = Store.Begin();
            var start = startedAtUtc ?? s.StartedAt;
            Store.Mutate(s.Id, x =>
            {
                x.StartedAt = start;
                x.Title = title;
                x.Renamed = true;
                x.Lines.Add(new TranscriptLine { Id = "l1", T = 1.0, Speaker = "them", Src = text });
            });
            Store.End(start.AddMinutes(3));
            return s.Id;
        }

        public void Dispose() => Engine.Dispose();
    }

    // =========================================================================
    // 1. [P0 Security] E2EE plaintext downgrade rejection
    // =========================================================================

    [Fact]
    public void SyncCodec_DecodeWithAad_RejectsPlaintextWhenRequireEncryptedIsTrue()
    {
        var key = SyncCodec.DeriveKey("strong-e2ee-pass", SyncCodec.GenerateSalt());
        var plain = Encoding.UTF8.GetBytes("{\"version\":1,\"encrypted\":false}");
        var plaintextGzip = SyncCodec.Encode(plain, key: null);
        Assert.False(SyncCodec.IsEncrypted(plaintextGzip));

        // Backward compatible default allows plaintext when requireEncrypted is false.
        Assert.Equal(plain, SyncCodec.DecodeWithAad(plaintextGzip, key, "manifest.dat"));

        // Strict mode rejects plaintext when key is present with CorruptData.
        var ex = Assert.Throws<SyncTransportException>(() =>
            SyncCodec.DecodeWithAad(plaintextGzip, key, "manifest.dat", requireEncrypted: true));
        Assert.Equal(SyncFailure.CorruptData, ex.Failure);

        // Strict mode with null key rejects with PassphraseRequired.
        var noKeyEx = Assert.Throws<SyncTransportException>(() =>
            SyncCodec.DecodeWithAad(plaintextGzip, null, "manifest.dat", requireEncrypted: true));
        Assert.Equal(SyncFailure.PassphraseRequired, noKeyEx.Failure);

        // Encrypted HYE2 payload with matching AAD passes under requireEncrypted: true.
        var encrypted = SyncCodec.EncodeWithAad(plain, key, "manifest.dat");
        Assert.Equal(plain, SyncCodec.DecodeWithAad(encrypted, key, "manifest.dat", requireEncrypted: true));

        // Swapped AAD still fails authentication.
        var aadEx = Assert.Throws<SyncTransportException>(() =>
            SyncCodec.DecodeWithAad(encrypted, key, "sessions/other.dat", requireEncrypted: true));
        Assert.Equal(SyncFailure.WrongPassphrase, aadEx.Failure);
    }

    [Fact]
    public async Task SyncEngine_E2eeEstablished_BlocksPlaintextManifestBlobHeaderRemovalAndConfigDowngrade()
    {
        const string pass = "e2ee-anti-downgrade-2026";
        var remote = new MemoryRemote();
        var dirA = SubDir("e2ee-a");
        var dirB = SubDir("e2ee-b");

        string meetingId;
        using (var devA = new Device(dirA, remote, encrypt: true, passphrase: pass))
        {
            meetingId = devA.AddMeeting("机密会议", "绝密方案内容");
            var r1 = await devA.Engine.SyncNowAsync();
            Assert.True(r1.Ok, r1.Detail);

            var persisted = JsonSerializer.Deserialize<LocalSyncState>(File.ReadAllText(devA.StatePath), Json.Options)!;
            Assert.True(persisted.E2eeEstablished);

            var validManifestRaw = remote.GetRaw("manifest.dat")!;
            var validHeaderRaw = remote.GetRaw("meta/e2ee.json")!;

            // Attack 1: Compromised server replaces manifest.dat with plaintext GZip JSON containing fake Deleted tombstone.
            var fakeManifest = new SyncManifest
            {
                Version = 1,
                UpdatedAt = DateTime.UtcNow.AddMinutes(5),
                Encrypted = false,
                Sessions = new(StringComparer.Ordinal)
                {
                    [meetingId] = new SyncSessionEntry
                    {
                        Id = meetingId,
                        Path = "",
                        UpdatedAt = DateTime.UtcNow.AddMinutes(5),
                        Sha256 = "",
                        Deleted = true,
                    },
                },
            };
            remote.SetRaw("manifest.dat", SyncCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(fakeManifest, Json.Options), null));

            var attack1 = await devA.Engine.SyncNowAsync();
            Assert.False(attack1.Ok);
            Assert.Equal(SyncFailure.CorruptData, attack1.Failure);
            Assert.NotNull(devA.Store.Get(meetingId)); // Local meeting must NOT be wiped!

            // Attack 2: Fresh device B joining an existing E2EE cloud (meta/e2ee.json exists) also rejects plaintext manifest!
            using (var devB = new Device(dirB, remote, encrypt: true, passphrase: pass))
            {
                var attackB = await devB.Engine.SyncNowAsync();
                Assert.False(attackB.Ok);
                Assert.Equal(SyncFailure.CorruptData, attackB.Failure);
            }

            // Attack 3: Valid encrypted manifest points to a session blob replaced with plaintext GZip JSON.
            remote.SetRaw("manifest.dat", validManifestRaw);
            var sessionPath = remote.Keys.Single(k => k.StartsWith("sessions/", StringComparison.Ordinal));
            var validSessionRaw = remote.GetRaw(sessionPath)!;
            var header = JsonSerializer.Deserialize<SyncE2eeHeader>(validHeaderRaw, Json.Options)!;
            var key = SyncCodec.DeriveKey(pass, Convert.FromBase64String(header.Salt));
            var plainSessionBytes = SyncCodec.DecodeWithAad(validSessionRaw, key, sessionPath, requireEncrypted: true);
            // Re-encode the exact same bytes (same SHA-256!) WITHOUT encryption.
            remote.SetRaw(sessionPath, SyncCodec.Encode(plainSessionBytes, null));

            using (var devB2 = new Device(SubDir("e2ee-b2"), remote, encrypt: true, passphrase: pass))
            {
                var attackBlob = await devB2.Engine.SyncNowAsync();
                Assert.False(attackBlob.Ok);
                Assert.Equal(SyncFailure.CorruptData, attackBlob.Failure);
            }
            remote.SetRaw(sessionPath, validSessionRaw);

            // Attack 4: Server strips meta/e2ee.json while manifest.dat remains present.
            remote.RemoveRaw("meta/e2ee.json");
            var attackStripHeader = await devA.Engine.SyncNowAsync();
            Assert.False(attackStripHeader.Ok);
            Assert.Equal(SyncFailure.CorruptData, attackStripHeader.Failure);
            remote.SetRaw("meta/e2ee.json", validHeaderRaw);

            // Attack 5: Disabling EncryptEnabled on the same remote target after E2eeEstablished is rejected.
            devA.Settings.EncryptEnabled = false;
            var attackDisable = await devA.Engine.SyncNowAsync();
            Assert.False(attackDisable.Ok);
            Assert.Equal(SyncFailure.PassphraseRequired, attackDisable.Failure);
        }
    }

    [Fact]
    public async Task SyncEngine_FirstTimePlaintextToE2eeMigration_SucceedsOnceThenLocksE2ee()
    {
        var remote = new MemoryRemote();
        var dirA = SubDir("migrate-a");

        string meetingId;
        using (var plainDev = new Device(dirA, remote, encrypt: false, passphrase: null))
        {
            meetingId = plainDev.AddMeeting("明文迁移前会议", "旧版明文内容");
            Assert.True((await plainDev.Engine.SyncNowAsync()).Ok);
            Assert.False(SyncCodec.IsEncrypted(remote.GetRaw("manifest.dat")!));
        }

        // First-time upgrade from plaintext to E2EE succeeds and re-encrypts remote.
        using (var encDev = new Device(dirA, remote, encrypt: true, passphrase: "migrate-pass-2026"))
        {
            var rMig = await encDev.Engine.SyncNowAsync();
            Assert.True(rMig.Ok, rMig.Detail);
            Assert.True(SyncCodec.IsEncrypted(remote.GetRaw("manifest.dat")!));
            var sessionPath = remote.Keys.Single(k => k.StartsWith("sessions/", StringComparison.Ordinal));
            Assert.True(SyncCodec.IsEncrypted(remote.GetRaw(sessionPath)!));

            // Subsequent plaintext manifest downgrade is permanently blocked.
            var spoof = new SyncManifest { Version = 1, UpdatedAt = DateTime.UtcNow, Encrypted = false };
            remote.SetRaw("manifest.dat", SyncCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(spoof, Json.Options), null));
            var blocked = await encDev.Engine.SyncNowAsync();
            Assert.False(blocked.Ok);
            Assert.Equal(SyncFailure.CorruptData, blocked.Failure);
            Assert.NotNull(encDev.Store.Get(meetingId));
        }
    }

    // =========================================================================
    // 2. [P0 Data Loss] Real modification/deletion timestamps & Merge hardening
    // =========================================================================

    [Fact]
    public async Task SyncEngine_OfflineOlderEdit_DoesNotOverwriteNewerRemoteEdit()
    {
        var remote = new MemoryRemote();
        using var devA = new Device(SubDir("ts-edit-a"), remote);
        using var devB = new Device(SubDir("ts-edit-b"), remote);

        var id = devA.AddMeeting("初始标题", "原始会议内容");
        Assert.True((await devA.Engine.SyncNowAsync()).Ok);
        Assert.True((await devB.Engine.SyncNowAsync()).Ok);

        // Device A edits offline 3 days ago (simulated by setting real session file mtime back 3 days).
        devA.Store.Rename(id, "A三天前离线旧标题");
        devA.Store.SetNotes(id, new MeetingNotes { Title = "旧纪要", Summary = "A三天前旧总结" });
        devA.Store.Flush();
        var oldTime = DateTime.UtcNow.AddDays(-3);
        foreach (var name in new[] { "session.json", "line-tags.json", "deleted-lines.json" })
        {
            var p = Path.Combine(devA.Store.SessionFolder(id), name);
            if (File.Exists(p)) File.SetLastWriteTimeUtc(p, oldTime);
        }

        // Device B edits 1 minute ago and syncs first.
        devB.Store.Rename(id, "B一分钟前最新标题");
        devB.Store.SetNotes(id, new MeetingNotes { Title = "最新纪要", Summary = "B一分钟前最新总结" });
        devB.Store.Flush();
        var recentTime = DateTime.UtcNow.AddMinutes(-1);
        foreach (var name in new[] { "session.json", "line-tags.json", "deleted-lines.json" })
        {
            var p = Path.Combine(devB.Store.SessionFolder(id), name);
            if (File.Exists(p)) File.SetLastWriteTimeUtc(p, recentTime);
        }
        Assert.True((await devB.Engine.SyncNowAsync()).Ok);

        // Device A now reconnects and syncs at `now`: B's newer edit must win as primary!
        Assert.True((await devA.Engine.SyncNowAsync()).Ok);
        Assert.True((await devB.Engine.SyncNowAsync()).Ok);

        var finalA = devA.Store.Snapshot(id)!;
        var finalB = devB.Store.Snapshot(id)!;
        Assert.Equal("B一分钟前最新标题", finalA.Title);
        Assert.Equal("B一分钟前最新总结", finalA.Notes!.Summary);
        Assert.Equal(finalA.Title, finalB.Title);
        Assert.Equal(finalA.Notes.Summary, finalB.Notes!.Summary);
    }

    [Fact]
    public async Task SyncEngine_OfflineOlderDeletion_PersistsDeletedAtUtcAndRestoresNewerRemoteEdit()
    {
        var remote = new MemoryRemote();
        var dirA = SubDir("ts-del-a");
        var dirB = SubDir("ts-del-b");

        string id;
        using (var devA = new Device(dirA, remote))
        using (var devB = new Device(dirB, remote))
        {
            // Meeting was originally created & synced 5 days ago.
            var fiveDaysAgo = DateTime.UtcNow.AddDays(-5);
            id = devA.AddMeeting("重要项目会", "初版会议记录", startedAtUtc: fiveDaysAgo);
            foreach (var name in new[] { "session.json", "line-tags.json", "deleted-lines.json" })
            {
                var p = Path.Combine(devA.Store.SessionFolder(id), name);
                if (File.Exists(p)) File.SetLastWriteTimeUtc(p, fiveDaysAgo);
            }
            Assert.True((await devA.Engine.SyncNowAsync()).Ok);
            Assert.True((await devB.Engine.SyncNowAsync()).Ok);

            // Device A deletes locally while offline; SyncEngine immediately persists DeletedAtUtc.
            devA.Store.Delete(id);
            var afterDelState = JsonSerializer.Deserialize<LocalSyncState>(File.ReadAllText(devA.StatePath), Json.Options)!;
            Assert.NotNull(afterDelState.DeletedAtUtc);
            Assert.True(afterDelState.DeletedAtUtc!.ContainsKey(id));

            // Backdate persisted deletion timestamp to 3 days ago (after creation 5 days ago, before B's recent edit).
            var threeDaysAgo = DateTime.UtcNow.AddDays(-3);
            afterDelState.DeletedAtUtc[id] = threeDaysAgo;
            File.WriteAllText(devA.StatePath, JsonSerializer.Serialize(afterDelState, Json.Options));

            // Even if a sync fails (412 exhaustion), persisted DeletedAtUtc must NOT be refreshed to `now`.
            remote.PreconditionFailAllManifestPuts = 10;
            var failedAttempt = await devA.Engine.SyncNowAsync();
            Assert.False(failedAttempt.Ok);
            Assert.Equal(SyncFailure.ConflictRetryExhausted, failedAttempt.Failure);
            var afterFailState = JsonSerializer.Deserialize<LocalSyncState>(File.ReadAllText(devA.StatePath), Json.Options)!;
            Assert.True(Math.Abs((afterFailState.DeletedAtUtc![id] - threeDaysAgo).TotalSeconds) < 2);

            // Device B edits the meeting 1 minute ago and syncs to cloud.
            remote.PreconditionFailAllManifestPuts = 0;
            devB.Store.SetUserNotes(id, "B昨天补充的关键结论");
            devB.Store.Flush();
            Assert.True((await devB.Engine.SyncNowAsync()).Ok);
        }

        // Device A restarts and reconnects: B's newer edit (> old DeletedAtUtc + 2s) MUST win and restore the meeting!
        using (var devAReopened = new Device(dirA, remote))
        {
            var res = await devAReopened.Engine.SyncNowAsync();
            Assert.True(res.Ok, res.Detail);
            var restored = devAReopened.Store.Snapshot(id);
            Assert.NotNull(restored);
            Assert.Equal("B昨天补充的关键结论", restored!.UserNotes);
        }
    }

    [Fact]
    public void SyncEngine_MergeSessions_TwoPointerLinearMergeAndConservativeNotesAndUserNotesMerge()
    {
        var start = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);
        var localLines = new List<TranscriptLine>(3500);
        var remoteLines = new List<TranscriptLine>(2000);
        for (var i = 0; i < 3500; i++)
            localLines.Add(new TranscriptLine { Id = $"p-{i}", T = i * 2.0, Speaker = "them", Src = $"local-{i}" });
        // 500 overlapping lines + 1500 remote-only interleaved lines.
        for (var i = 0; i < 500; i++)
            remoteLines.Add(new TranscriptLine { Id = $"p-{i}", T = i * 2.0, Speaker = "them", Src = $"remote-edit-{i}", ManualText = true, ManualTextAt = start.AddMinutes(10), Starred = true });
        for (var i = 0; i < 1500; i++)
            remoteLines.Add(new TranscriptLine { Id = $"s-{i}", T = i * 2.0 + 1.0, Speaker = "me", Src = $"remote-only-{i}" });

        var local = new Session
        {
            Id = "perf-merge-1",
            Title = "并发精修会",
            Renamed = true,
            StartedAt = start,
            EndedAt = start.AddHours(2),
            UserNotes = "本地补充：周五前发版",
            Lines = localLines,
            DeletedLines = new Dictionary<string, DateTime>(StringComparer.Ordinal) { ["s-10"] = DateTime.UtcNow },
            Notes = new MeetingNotes
            {
                Summary = "主端总结",
                Topics = [new NoteTopic { Start = 10, Title = "议题一", Summary = "主端议题概要", Points = ["要点1"] }],
                Conclusions = [new NoteItem { Text = "结论A" }],
                Todos = [new NoteItem { Text = "修复E2EE", Owner = null, Due = "周五" }],
                Terms = [new NoteTerm { Name = "EchoNote", Note = "会议工具", Heard = ["一扣"] }],
            },
        };
        var remote = new Session
        {
            Id = "perf-merge-1",
            Title = "并发精修会",
            Renamed = true,
            StartedAt = start,
            EndedAt = start.AddHours(2),
            UserNotes = "远端补充：同步检查Android权限",
            Lines = remoteLines,
            Notes = new MeetingNotes
            {
                Title = "双端合并纪要标题",
                Summary = "远端总结",
                Topics = [new NoteTopic { Start = 5, Title = "议题零", Summary = "远端新增议题", Points = ["前置要点"] }],
                Conclusions = [new NoteItem { Text = "结论B" }],
                Todos =
                [
                    new NoteItem { Text = "修复E2EE", Owner = "Alice", Due = "周五", Done = true },
                    new NoteItem { Text = "补齐单测", Owner = "Bob", Due = "周六" },
                ],
                Terms =
                [
                    new NoteTerm { Name = "EchoNote", Note = "", Heard = ["回声笔记"] },
                    new NoteTerm { Name = "WebDAV", Note = "云同步协议", Heard = ["维布"] },
                ],
            },
        };

        var sw = Stopwatch.StartNew();
        var merged = SyncEngine.MergeSessions(local, remote, preferLocal: true);
        sw.Stop();

        // 3500 + 1500 - 1 deleted ("s-10") = 4999 lines, strictly sorted by timestamp T.
        Assert.Equal(4999, merged.Lines.Count);
        Assert.DoesNotContain(merged.Lines, l => l.Id == "s-10");
        for (var i = 1; i < merged.Lines.Count; i++)
            Assert.True(merged.Lines[i].T >= merged.Lines[i - 1].T, $"Out of order at {i}: {merged.Lines[i - 1].T} > {merged.Lines[i].T}");
        Assert.Equal("remote-edit-0", merged.Lines.Single(l => l.Id == "p-0").Src);
        Assert.True(merged.Lines.Single(l => l.Id == "p-0").Starred);

        // UserNotes retains BOTH sides with conflict marker and is idempotent on re-merge.
        Assert.Contains("本地补充：周五前发版", merged.UserNotes);
        Assert.Contains("远端补充：同步检查Android权限", merged.UserNotes);
        Assert.Contains(SyncEngine.UserNotesConflictSeparator.Trim(), merged.UserNotes);
        var mergedAgain = SyncEngine.MergeSessions(merged, remote, preferLocal: true);
        Assert.Equal(merged.UserNotes, mergedAgain.UserNotes);

        // Notes conservatively preserves fields and items from both sides.
        Assert.Equal("双端合并纪要标题", merged.Notes!.Title);
        Assert.Equal("主端总结", merged.Notes.Summary);
        Assert.Equal(["议题零", "议题一"], merged.Notes.Topics.Select(t => t.Title).ToArray());
        Assert.Contains(merged.Notes.Conclusions, c => c.Text == "结论A");
        Assert.Contains(merged.Notes.Conclusions, c => c.Text == "结论B");
        var e2eeTodo = merged.Notes.Todos.Single(t => t.Text == "修复E2EE");
        Assert.True(e2eeTodo.Done);
        Assert.Equal("Alice", e2eeTodo.Owner);
        Assert.Contains(merged.Notes.Todos, t => t.Text == "补齐单测" && t.Owner == "Bob");
        Assert.Contains(merged.Notes.Terms, t => t.Name == "WebDAV");
        var echoTerm = merged.Notes.Terms.Single(t => t.Name == "EchoNote");
        Assert.Contains("一扣", echoTerm.Heard);
        Assert.Contains("回声笔记", echoTerm.Heard);
    }

    [Fact]
    public async Task SyncEngine_MergeOrganization_UnarchiveNotOverwrittenByStaleRemoteArchive()
    {
        var remote = new MemoryRemote();
        using var devA = new Device(SubDir("org-a"), remote);
        using var devB = new Device(SubDir("org-b"), remote);

        var m1 = devA.AddMeeting("归档测试一", "内容1");
        var m2 = devA.AddMeeting("归档测试二", "内容2");
        var m3 = devA.AddMeeting("分组归档测试三", "内容3");
        var g1 = devA.Store.CreateGroup("核心项目", m3);
        devA.Store.SetArchived(m1, true); // ungrouped + archived
        devA.Store.SetArchived(m3, true); // grouped + archived

        Assert.True((await devA.Engine.SyncNowAsync()).Ok);
        Assert.True((await devB.Engine.SyncNowAsync()).Ok);
        Assert.True(devB.Store.IsArchived(m1));
        Assert.True(devB.Store.IsArchived(m3));

        // Concurrently:
        // - Device A unarchives BOTH m1 (ungrouped) and m3 (grouped)
        // - Device B creates a new group G2 and archives m2 (leaving m1 and m3 untouched at old Archived=true)
        await Task.Delay(25);
        devA.Store.SetArchived(m1, false);
        devA.Store.SetArchived(m3, false);

        var g2 = devB.Store.CreateGroup("新业务组", m2);
        devB.Store.SetArchived(m2, true);

        // B pushes first, then A merges and pushes, then B pulls.
        Assert.True((await devB.Engine.SyncNowAsync()).Ok);
        Assert.True((await devA.Engine.SyncNowAsync()).Ok);
        Assert.True((await devB.Engine.SyncNowAsync()).Ok);

        // Both devices converge: m1 & m3 stay UNARCHIVED, while m2 is archived in G2 and m3 remains in G1.
        Assert.False(devA.Store.IsArchived(m1));
        Assert.False(devB.Store.IsArchived(m1));
        Assert.False(devA.Store.IsArchived(m3));
        Assert.False(devB.Store.IsArchived(m3));
        Assert.Equal(g1.Id, devA.Store.GroupOf(m3));
        Assert.Equal(g1.Id, devB.Store.GroupOf(m3));
        Assert.True(devA.Store.IsArchived(m2));
        Assert.True(devB.Store.IsArchived(m2));
        Assert.Equal(g2.Id, devA.Store.GroupOf(m2));
    }

    // =========================================================================
    // 3. [P1 Perf] Persistent cross-restart disk-trio & metadata hash cache
    // =========================================================================

    [Fact]
    public async Task SyncEngine_ColdRestart304_HitsPersistedDiskTrioAndMetadataCacheWithZeroReserializations()
    {
        var remote = new MemoryRemote();
        var dir = SubDir("cold-cache");
        var ids = new List<string>();
        var templatesPath = Path.Combine(dir, "templates.json");

        // Initial process: create 12 meetings + all 4 metadata types and sync.
        using (var dev1 = new Device(dir, remote, encrypt: true, passphrase: "cache-pass-2026"))
        {
            for (var i = 0; i < 12; i++)
                ids.Add(dev1.AddMeeting($"冷重启测试会议 {i}", $"逐字稿内容 {i}"));
            dev1.Store.UpdateLineText(ids[0], "l1", "带标签文件测试");
            dev1.Store.CreateGroup("缓存组", ids[1]);
            dev1.Glossary.Save(new GlossaryTerm { Id = "g1", Text = "拾声" });
            dev1.Voices.Enroll("张三", [1f, 0f, 0f]);
            var tpl = NoteTemplates.Find("retro", []).CopyAsMine("自定义模板");
            dev1.Templates.Add(tpl);
            NoteTemplates.SaveMine(dev1.Templates, templatesPath);

            var r1 = await dev1.Engine.SyncNowAsync();
            Assert.True(r1.Ok, r1.Detail);
            Assert.Equal(12, r1.Summary!.UploadedSessions);
            Assert.Equal(12, dev1.Engine.SessionSerializeCountForTest);

            // Verify persisted sync-state.json contains disk-fingerprint cache and NO volatile EditVersion/NotesVersion keys.
            var stateJson = File.ReadAllText(dev1.StatePath);
            Assert.Contains("\"sessionHashCache\"", stateJson);
            Assert.Contains("\"metadataHashCache\"", stateJson);
            Assert.DoesNotContain("editVersion", stateJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("notesVersion", stateJson, StringComparison.OrdinalIgnoreCase);
        }

        // Cold restart #1: brand-new SessionStore, Glossary, VoiceLibrary, and SyncEngine -> 304 empty sync must do 0 serializations!
        using (var dev2 = new Device(dir, remote, encrypt: true, passphrase: "cache-pass-2026"))
        {
            dev2.Templates = JsonSerializer.Deserialize<List<NoteTemplate>>(File.ReadAllText(templatesPath), Json.Options)!;
            var r2 = await dev2.Engine.SyncNowAsync();
            Assert.True(r2.Ok, r2.Detail);
            Assert.True(r2.Summary!.SkippedNotModified);
            Assert.Equal(0, dev2.Engine.SessionSerializeCountForTest);
            Assert.Equal(0, dev2.Engine.MetadataSerializeCountForTest);
            Assert.Equal(12, dev2.Engine.CachedHashCountForTest);
        }

        // Modify 1 session on disk between restarts -> only that 1 session is re-serialized and uploaded!
        var targetFile = Path.Combine(dir, "Sessions", ids[5], "session.json");
        var modified = JsonSerializer.Deserialize<Session>(File.ReadAllText(targetFile), Json.Options)!;
        modified.UserNotes = "跨重启外部落盘修改";
        File.WriteAllText(targetFile, JsonSerializer.Serialize(modified, Json.Options));

        using (var dev3 = new Device(dir, remote, encrypt: true, passphrase: "cache-pass-2026"))
        {
            dev3.Templates = JsonSerializer.Deserialize<List<NoteTemplate>>(File.ReadAllText(templatesPath), Json.Options)!;
            var r3 = await dev3.Engine.SyncNowAsync();
            Assert.True(r3.Ok, r3.Detail);
            Assert.False(r3.Summary!.SkippedNotModified);
            Assert.Equal(1, r3.Summary.UploadedSessions);
            Assert.Equal(1, dev3.Engine.SessionSerializeCountForTest);
            Assert.Equal(0, dev3.Engine.MetadataSerializeCountForTest);
        }
    }

    // =========================================================================
    // 4. [P1 Security] ConfigPairing, LanTransfer, SyncSettings, S3, Android XML
    // =========================================================================

    private sealed class FailingKeyStore(Func<string, bool> allowSave) : IKeyStore
    {
        public Dictionary<string, string> Map { get; } = new(StringComparer.Ordinal);
        public string? Read(string id) => Map.GetValueOrDefault(id);
        public bool Save(string id, string key)
        {
            if (!allowSave(id)) return false;
            Map[id] = key;
            return true;
        }
        public void Remove(string id) => Map.Remove(id);
    }

    [Fact]
    public void ConfigPairing_StrongPinExpiryZipBombAndSaveFailureChecks()
    {
        // 1. High-entropy default strong PIN generator + legacy 6-digit compatibility.
        var strongPin = ConfigPairing.GenerateStrongPin();
        Assert.Equal(ConfigPairing.DefaultStrongPinLength, strongPin.Length);
        Assert.All(strongPin, c => Assert.True(char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)));
        Assert.Throws<ArgumentOutOfRangeException>(() => ConfigPairing.GenerateStrongPin(6));
        Assert.Equal(6, ConfigPairing.GeneratePin().Length);

        var basePayload = new PairingPayload
        {
            Sync = new PairingSyncData
            {
                Preset = SyncPresets.NutstoreId,
                ServerUrl = SyncPresets.NutstoreUrl,
                Username = "alice@example.com",
                Password = "secret-password",
                EncryptEnabled = true,
                Passphrase = "secret-passphrase",
            },
        };

        // 2. Expiry window enforcement (15 min default) + future skew rejection + legacy missing timestamp policy.
        var freshCode = ConfigPairing.Encode(basePayload, strongPin);
        var freshDecoded = ConfigPairing.Decode(freshCode, strongPin);
        Assert.NotNull(freshDecoded);
        Assert.NotNull(freshDecoded!.ExportedAtUtc);

        var expiredPayload = new PairingPayload
        {
            ExportedAtUtc = DateTime.UtcNow.AddMinutes(-20),
            Sync = basePayload.Sync,
        };
        var expiredCode = ConfigPairing.Encode(expiredPayload, strongPin);
        Assert.Null(ConfigPairing.Decode(expiredCode, strongPin));
        Assert.NotNull(ConfigPairing.Decode(expiredCode, strongPin, maxAge: TimeSpan.FromMinutes(30)));

        var futurePayload = new PairingPayload
        {
            ExportedAtUtc = DateTime.UtcNow.AddMinutes(10),
            Sync = basePayload.Sync,
        };
        var futureCode = ConfigPairing.Encode(futurePayload, strongPin);
        Assert.Null(ConfigPairing.Decode(futureCode, strongPin));

        // Legacy payload without ExportedAtUtc: allowed when allowMissingTimestamp=true, rejected when false.
        var legacyCode = ConfigPairing.EncodeInternal(basePayload, strongPin, stampTimestampIfMissing: false);
        Assert.NotNull(ConfigPairing.Decode(legacyCode, strongPin, ConfigPairing.DefaultMaxAge, allowMissingTimestamp: true));
        Assert.Null(ConfigPairing.Decode(legacyCode, strongPin, ConfigPairing.DefaultMaxAge, allowMissingTimestamp: false));

        // 3. Zip bomb (>2 MiB decompressed) is rejected cleanly.
        var zeroes = new byte[ConfigPairing.MaxDecompressedBytes + 64 * 1024];
        byte[] bombGzip;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
                gz.Write(zeroes, 0, zeroes.Length);
            bombGzip = ms.ToArray();
        }
        Assert.True(bombGzip.Length < 16 * 1024);
        Assert.Throws<InvalidDataException>(() => ConfigPairing.Decompress(bombGzip));
        var encryptedBomb = ConfigPairing.EncryptCompressed(bombGzip, strongPin);
        Assert.Null(ConfigPairing.Decode(encryptedBomb, strongPin));

        // 4. Apply checks secret storage Save return values and fails loudly instead of silently succeeding.
        var oldBackend = AIKey.Backend;
        try
        {
            AIKey.Backend = new FailingKeyStore(id => id != SyncSecrets.PasswordKeyId);
            var settings = new AppSettings();
            var ai = new AiClient { Provider = () => settings.ActiveProvider() };
            Assert.Throws<IOException>(() => ConfigPairing.Apply(basePayload, settings, ai, persist: false));
            Assert.False(settings.Sync.Enabled);

            AIKey.Backend = new FailingKeyStore(id => id != SyncSecrets.PassphraseKeyId);
            var settings2 = new AppSettings();
            Assert.Throws<IOException>(() => ConfigPairing.Apply(basePayload, settings2, ai, persist: false));
            Assert.False(settings2.Sync.Enabled);

            AIKey.Backend = new FailingKeyStore(_ => false);
            var aiPayload = new PairingPayload
            {
                Ai = new PairingAiData
                {
                    Preset = "deepseek",
                    Name = "DeepSeek",
                    BaseUrl = "https://api.deepseek.com/v1",
                    Model = "deepseek-chat",
                    ApiKey = "sk-secret",
                },
            };
            var settings3 = new AppSettings();
            Assert.Throws<IOException>(() => ConfigPairing.Apply(aiPayload, settings3, ai, persist: false));
            Assert.Null(settings3.ActiveProviderId);
        }
        finally
        {
            AIKey.Backend = oldBackend;
        }
    }

    [Fact]
    public async Task LanTransfer_ConstantTimeSecrets_Ipv4MappedIpv6_AndConcurrentUploadsIsolated()
    {
        // 1. LanPeer.Local supports IPv4-mapped IPv6 private/loopback and rejects mapped public IPs.
        Assert.True(LanPeer.Local(IPAddress.Parse("::ffff:127.0.0.1")));
        Assert.True(LanPeer.Local(IPAddress.Parse("::ffff:192.168.1.42")));
        Assert.True(LanPeer.Local(IPAddress.Parse("::ffff:10.0.0.5")));
        Assert.True(LanPeer.Local(IPAddress.Parse("::ffff:172.16.0.1")));
        Assert.True(LanPeer.Local(IPAddress.Parse("::ffff:172.31.255.254")));
        Assert.False(LanPeer.Local(IPAddress.Parse("::ffff:8.8.8.8")));
        Assert.False(LanPeer.Local(IPAddress.Parse("::ffff:172.32.0.1")));

        var parsedMapped = LanPeer.Parse($"EN1|::ffff:192.168.1.42|47777|{new string('A', 64)}|{new string('B', 64)}");
        Assert.Equal("192.168.1.42", parsedMapped.Address);

        // 2. Constant-time comparison helper + verify source uses FixedTimeEquals.
        var secret = LanPeer.Secret();
        Assert.True(LanPeer.SecretEquals(secret, new string(secret.ToCharArray())));
        Assert.False(LanPeer.SecretEquals(secret, secret[..^1] + (secret[^1] == '0' ? '1' : '0')));
        Assert.False(LanPeer.SecretEquals(secret, secret[..10]));
        Assert.False(LanPeer.SecretEquals(secret, null));
        var lanSource = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Flora.Core", "LanTransfer.cs"));
        Assert.Contains("CryptographicOperations.FixedTimeEquals", lanSource);

        // 3. Concurrent WAV uploads must NEVER delete each other's in-progress *.wav staging files.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        var lanDir = SubDir("lan-conc");
        var queue = new RecordingInbox(Path.Combine(lanDir, "queue"));
        var staging = SubDir("lan-conc-staging");
        var identity = LanReceiver.CreateIdentity();
        var token = LanPeer.Secret();

        using var receiver = new LanReceiver(IPAddress.Loopback, 0, identity, token, _ => Task.FromResult(false), _ => true, queue, staging);
        var phone = receiver.Invite() with { Token = token };

        var uploads = new List<(string Path, Guid Id, DateTime Recorded, byte[] Bytes, string Hash)>();
        for (var i = 0; i < 4; i++)
        {
            var wavPath = Path.Combine(lanDir, $"clip-{i}.wav");
            var samples = new float[16000 + i * 2000];
            for (var s = 0; s < samples.Length; s++)
                samples[s] = 0.25f * MathF.Sin((i + 1) * s * 0.01f);
            using (var w = new Pcm16WavWriter(wavPath)) w.Write(samples);
            var bytes = File.ReadAllBytes(wavPath);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            uploads.Add((wavPath, Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-(i + 1)), bytes, hash));
        }

        await Task.WhenAll(uploads.Select(u => phone.SendAsync(u.Path, u.Id, u.Recorded, null, ct)));

        Assert.Equal(4, queue.Items.Length);
        foreach (var u in uploads)
        {
            var item = Assert.Single(queue.Items, x => x.Hash == u.Hash);
            Assert.Equal(u.Bytes, File.ReadAllBytes(queue.Input(item)));
        }
        Assert.Empty(Directory.GetFiles(staging));
    }

    [Fact]
    public void SyncSettings_AndS3Transport_BlockPublicCleartextHttp_AllowLocalAndPrivateLan()
    {
        // Public http:// URLs must be rejected by SyncSettings.Validate.
        foreach (var badUrl in new[]
        {
            "http://dav.jianguoyun.com/dav/",
            "http://oss-cn-hangzhou.aliyuncs.com",
            "http://example.com/dav/",
            "http://8.8.8.8:8080/dav/",
            "http://172.32.0.1/dav/",
            "http://169.254.169.254/dav/",
        })
        {
            var cfg = new SyncSettings
            {
                Preset = SyncPresets.CustomWebDavId,
                ServerUrl = badUrl,
                Username = "u",
            };
            var res = cfg.Validate("secret", null);
            Assert.False(res.Ok, $"Expected cleartext public URL to be rejected: {badUrl}");
            Assert.Equal(SyncValidationError.InvalidServerUrl, res.Error);
        }

        // Loopback, private RFC 1918 LAN, mDNS .local, and https:// must be allowed.
        foreach (var okUrl in new[]
        {
            "https://dav.jianguoyun.com/dav/",
            "http://localhost:8080/dav/",
            "http://127.0.0.1:9000/dav/",
            "http://[::1]:9000/dav/",
            "http://10.0.0.5:5005/dav/",
            "http://172.16.0.2:5005/dav/",
            "http://172.31.255.1:5005/dav/",
            "http://192.168.1.50:5244/dav/",
            "http://nas.local:5005/dav/",
        })
        {
            var cfg = new SyncSettings
            {
                Preset = SyncPresets.CustomWebDavId,
                ServerUrl = okUrl,
                Username = "u",
            };
            var res = cfg.Validate("secret", null);
            Assert.True(res.Ok, $"Expected URL to be allowed: {okUrl} ({res.Error})");
        }

        // S3Transport also rejects public http:// and signs conditional If-Match/If-None-Match headers.
        var s3Ex = Assert.Throws<SyncTransportException>(() =>
            new S3Transport("http://oss-cn-hangzhou.aliyuncs.com", "bucket", "cn-hangzhou", "FloraSync", "AK", "SK"));
        Assert.Equal(SyncFailure.NotConfigured, s3Ex.Failure);

        using var localMinio = new S3Transport("http://192.168.1.20:9000", "bucket", "us-east-1", "FloraSync", "AK", "SK", pathStyle: true);
        using var signedPut = localMinio.CreateSignedRequest(
            HttpMethod.Put,
            "FloraSync/manifest.dat",
            "abc"u8.ToArray(),
            "application/octet-stream",
            new Dictionary<string, string> { ["If-Match"] = "\"etag-1\"" },
            new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc));
        var auth = signedPut.Headers.GetValues("Authorization").Single();
        Assert.Contains("SignedHeaders=host;if-match;x-amz-content-sha256;x-amz-date", auth);
    }

    [Fact]
    public void AndroidSecurityXmls_DenyGlobalCleartextAndRestrictFileProviderAwayFromKeys()
    {
        var nscPath = Path.Combine(RepoRoot(), "src", "Flora.Android", "Resources", "xml", "network_security_config.xml");
        var nsc = XDocument.Load(nscPath);
        var baseConfig = Assert.Single(nsc.Root!.Elements("base-config"));
        Assert.Equal("false", baseConfig.Attribute("cleartextTrafficPermitted")?.Value);

        var domainConfigs = nsc.Root.Elements("domain-config").ToList();
        Assert.NotEmpty(domainConfigs);
        Assert.All(domainConfigs, dc =>
        {
            var domains = dc.Elements("domain").Select(d => d.Value.Trim()).ToList();
            Assert.NotEmpty(domains);
            Assert.All(domains, d => Assert.True(
                d is "localhost" or "local" or "lan" or "home.arpa" or "127.0.0.1" or "10.0.2.2",
                $"Unexpected cleartext domain in network_security_config.xml: {d}"));
        });

        var fpPath = Path.Combine(RepoRoot(), "src", "Flora.Android", "Resources", "xml", "file_paths.xml");
        var fp = XDocument.Load(fpPath);
        var filesPaths = fp.Root!.Elements("files-path").Select(e => e.Attribute("path")?.Value ?? "").ToList();
        Assert.DoesNotContain(filesPaths, p => p.Trim('/') is "" or "." or "Flora");
        Assert.DoesNotContain(filesPaths, p => p.Contains("keys", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Flora/Sessions/", filesPaths);
        Assert.Contains("Flora/Exports/", filesPaths);

        var cachePaths = fp.Root.Elements("cache-path").Select(e => e.Attribute("path")?.Value ?? "").ToList();
        Assert.Contains("exports/", cachePaths);
        Assert.Contains("updates/", cachePaths);
    }
}
