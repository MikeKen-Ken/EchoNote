using System.Net;
using System.Text;
using System.Text.Json;
using Flora.Sync;
using Xunit;

namespace Flora.Tests;

public sealed class Wave41ModuleATests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("flora-w41-a34-").FullName;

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

    private sealed class WeakCasRemote(bool supportsStrictIfMatch = true, bool putReturnsETag = true)
        : ISyncTransport, ISyncTransportCapabilities
    {
        private readonly object gate = new();
        private readonly Dictionary<string, (byte[] Data, string? ETag)> files = new(StringComparer.Ordinal);

        public bool SupportsStrictIfMatch { get; set; } = supportsStrictIfMatch;
        public bool PutReturnsETag { get; set; } = putReturnsETag;
        public int ManifestGetCount { get; private set; }
        public int ManifestPutCount { get; private set; }
        public int ManifestPutIfAbsentCount { get; private set; }
        public Func<WeakCasRemote, int, Task>? OnManifestGetAsync { get; set; }
        public Func<WeakCasRemote, int, Task>? OnManifestPutAsync { get; set; }
        public Func<int, bool>? FailManifestPutIfAbsent { get; set; }

        public byte[]? GetRaw(string path)
        {
            lock (gate) return files.TryGetValue(path, out var v) ? v.Data.ToArray() : null;
        }

        public IReadOnlyList<string> Keys
        {
            get { lock (gate) return files.Keys.ToList(); }
        }

        public void SetRaw(string path, byte[] data, string? etag = null)
        {
            lock (gate) files[path] = (data.ToArray(), etag ?? Guid.NewGuid().ToString("N")[..16]);
        }

        public Task<SyncTestResult> TestConnectionAsync(CancellationToken ct = default) =>
            Task.FromResult(new SyncTestResult(true));

        public Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default) =>
            Task.CompletedTask;

        public async Task<SyncBlobResult> GetAsync(string relativePath, string? ifNoneMatch = null, CancellationToken ct = default)
        {
            if (relativePath == "manifest.dat")
            {
                int count;
                lock (gate) count = ++ManifestGetCount;
                if (OnManifestGetAsync != null)
                    await OnManifestGetAsync(this, count).ConfigureAwait(false);
            }
            lock (gate)
            {
                if (!files.TryGetValue(relativePath, out var entry))
                    return new SyncBlobResult(SyncBlobStatus.NotFound);
                if (!string.IsNullOrEmpty(ifNoneMatch) && string.Equals(ifNoneMatch, entry.ETag, StringComparison.Ordinal))
                    return new SyncBlobResult(SyncBlobStatus.NotModified, ETag: entry.ETag);
                return new SyncBlobResult(SyncBlobStatus.Ok, entry.Data.ToArray(), entry.ETag);
            }
        }

        public async Task<SyncPutResult> PutAsync(
            string relativePath,
            byte[] data,
            string contentType = "application/octet-stream",
            string? ifMatch = null,
            CancellationToken ct = default)
        {
            int putIdx = 0;
            lock (gate)
            {
                if (relativePath == "manifest.dat")
                    putIdx = ++ManifestPutCount;

                if (SupportsStrictIfMatch
                    && !string.IsNullOrEmpty(ifMatch)
                    && files.TryGetValue(relativePath, out var existing)
                    && !string.Equals(ifMatch, existing.ETag, StringComparison.Ordinal))
                {
                    return new SyncPutResult(SyncPutStatus.PreconditionFailed);
                }
                var etag = PutReturnsETag ? Guid.NewGuid().ToString("N")[..16] : null;
                files[relativePath] = (data.ToArray(), etag);
            }
            if (relativePath == "manifest.dat" && OnManifestPutAsync != null)
                await OnManifestPutAsync(this, putIdx).ConfigureAwait(false);
            return new SyncPutResult(SyncPutStatus.Ok, PutReturnsETag ? GetETagLocked(relativePath) : null);
        }

        public Task<SyncPutResult> PutIfAbsentAsync(
            string relativePath,
            byte[] data,
            string contentType = "application/octet-stream",
            CancellationToken ct = default)
        {
            lock (gate)
            {
                if (relativePath == "manifest.dat")
                {
                    ManifestPutIfAbsentCount++;
                    if (FailManifestPutIfAbsent?.Invoke(ManifestPutIfAbsentCount) == true)
                        return Task.FromResult(new SyncPutResult(SyncPutStatus.PreconditionFailed));
                }
                if (files.ContainsKey(relativePath))
                    return Task.FromResult(new SyncPutResult(SyncPutStatus.PreconditionFailed));
                var etag = PutReturnsETag ? Guid.NewGuid().ToString("N")[..16] : null;
                files[relativePath] = (data.ToArray(), etag);
                return Task.FromResult(new SyncPutResult(SyncPutStatus.Ok, etag));
            }
        }

        private string? GetETagLocked(string relativePath)
        {
            lock (gate) return files.TryGetValue(relativePath, out var entry) ? entry.ETag : null;
        }

        public Task DeleteAsync(string relativePath, CancellationToken ct = default)
        {
            lock (gate) files.Remove(relativePath);
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    private sealed class Device : IDisposable
    {
        public string Dir { get; }
        public string StatePath { get; }
        public string TemplatesPath { get; }
        public string GlossaryPath { get; }
        public string VoicesPath { get; }
        public SessionStore Store { get; }
        public Glossary Glossary { get; }
        public VoiceLibrary Voices { get; }
        public List<NoteTemplate> Templates { get; set; } = [];
        public SyncSettings Settings { get; }
        public string? Passphrase { get; set; }
        public SyncEngine Engine { get; }

        public Device(string dir, ISyncTransport remote, bool encrypt = false, string? passphrase = null, string deviceId = "")
        {
            Dir = dir;
            Directory.CreateDirectory(dir);
            StatePath = Path.Combine(dir, "sync-state.json");
            TemplatesPath = Path.Combine(dir, "templates.json");
            GlossaryPath = Path.Combine(dir, "glossary.json");
            VoicesPath = Path.Combine(dir, "voice-library.json");
            Store = new SessionStore(Path.Combine(dir, "Sessions"));
            Glossary = new Glossary(GlossaryPath);
            Voices = new VoiceLibrary(VoicesPath);
            if (File.Exists(TemplatesPath))
                Templates = JsonSerializer.Deserialize<List<NoteTemplate>>(File.ReadAllText(TemplatesPath), Json.Options) ?? [];
            Passphrase = passphrase;
            Settings = new SyncSettings
            {
                Enabled = true,
                ServerUrl = "https://dav.jianguoyun.com/dav/",
                RemoteFolder = "FloraSync",
                Username = "user@example.com",
                EncryptEnabled = encrypt,
                DeviceId = deviceId,
            };
            Engine = new SyncEngine(
                () => Settings,
                Store,
                Glossary,
                () => Templates,
                next =>
                {
                    Templates = next.ToList();
                    NoteTemplates.SaveMine(Templates, TemplatesPath);
                },
                _ => remote,
                () => "app-pass",
                () => Passphrase,
                StatePath,
                Voices);
        }

        public void SaveTemplates(params NoteTemplate[] list)
        {
            Templates = list.ToList();
            NoteTemplates.SaveMine(Templates, TemplatesPath);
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

    private sealed class CapturingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
                headers[h.Key] = string.Join(", ", h.Value);
            Requests.Add((request.Method, request.RequestUri!, headers));
            return Task.FromResult(respond(request));
        }
    }

    // =========================================================================
    // A3.1 E2EE Fresh-Device Downgrade Rejection vs. Prior Plaintext Migration
    // =========================================================================

    [Fact]
    public async Task SyncEngine_FreshE2eeDevice_RejectsMissingHeaderWithSpoofedPlaintextManifest_WithoutUploadingHeader()
    {
        var remote = new WeakCasRemote();
        var spoofManifest = new SyncManifest
        {
            Version = 1,
            UpdatedAt = DateTime.UtcNow,
            Encrypted = false,
            Sessions = new(StringComparer.Ordinal)
            {
                ["fake-deleted"] = new SyncSessionEntry
                {
                    Id = "fake-deleted",
                    Path = "",
                    UpdatedAt = DateTime.UtcNow,
                    Sha256 = "",
                    Deleted = true,
                },
            },
        };
        var spoofBytes = SyncCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(spoofManifest, Json.Options), key: null);
        remote.SetRaw("manifest.dat", spoofBytes);
        Assert.Null(remote.GetRaw("meta/e2ee.json"));

        using var freshDev = new Device(SubDir("fresh-e2ee"), remote, encrypt: true, passphrase: "fresh-e2ee-pass-2026");
        var localId = freshDev.AddMeeting("本机待同步会议", "不能被伪造明文影响");

        var res = await freshDev.Engine.SyncNowAsync();
        Assert.False(res.Ok);
        Assert.Equal(SyncFailure.CorruptData, res.Failure);
        Assert.Null(remote.GetRaw("meta/e2ee.json"));
        Assert.Equal(spoofBytes, remote.GetRaw("manifest.dat"));
        Assert.NotNull(freshDev.Store.Get(localId));
    }

    [Fact]
    public async Task SyncEngine_PriorPlaintextDevice_MigratesToE2eeOnce_WhileFreshDeviceStillRejected()
    {
        var remote = new WeakCasRemote();
        var dirA = SubDir("prior-plain-a");

        string meetingId;
        using (var plainDev = new Device(dirA, remote, encrypt: false))
        {
            meetingId = plainDev.AddMeeting("已有明文设备", "首次明文同步后允许升级E2EE");
            var r1 = await plainDev.Engine.SyncNowAsync();
            Assert.True(r1.Ok, r1.Detail);
            Assert.False(SyncCodec.IsEncrypted(remote.GetRaw("manifest.dat")!));
        }

        // Same device/target upgrades plaintext -> E2EE once cleanly.
        using (var upgradedDev = new Device(dirA, remote, encrypt: true, passphrase: "upgrade-pass-2026"))
        {
            var rMig = await upgradedDev.Engine.SyncNowAsync();
            Assert.True(rMig.Ok, rMig.Detail);
            Assert.NotNull(remote.GetRaw("meta/e2ee.json"));
            Assert.True(SyncCodec.IsEncrypted(remote.GetRaw("manifest.dat")!));
            Assert.NotNull(upgradedDev.Store.Get(meetingId));

            var state = JsonSerializer.Deserialize<LocalSyncState>(File.ReadAllText(upgradedDev.StatePath), Json.Options)!;
            Assert.True(state.E2eeEstablished);
        }

        // Contrast: if server strips meta/e2ee.json and plants plaintext manifest, a fresh device rejects it.
        var strippedRemote = new WeakCasRemote();
        strippedRemote.SetRaw("manifest.dat", SyncCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(new SyncManifest(), Json.Options), null));
        using var freshDev = new Device(SubDir("fresh-contrast"), strippedRemote, encrypt: true, passphrase: "upgrade-pass-2026");
        var rFresh = await freshDev.Engine.SyncNowAsync();
        Assert.False(rFresh.Ok);
        Assert.Equal(SyncFailure.CorruptData, rFresh.Failure);
        Assert.Null(strippedRemote.GetRaw("meta/e2ee.json"));
    }

    [Fact]
    public async Task SyncEngine_InterruptedPlaintextToE2eeMigration_RetriesAndCompletesWithoutDowngradeRejection()
    {
        var remote = new WeakCasRemote();
        var dirA = SubDir("interrupted-mig-a");

        string meetingId;
        using (var plainDev = new Device(dirA, remote, encrypt: false))
        {
            meetingId = plainDev.AddMeeting("中断迁移会议", "先明文同步再开启加密");
            var rPlain = await plainDev.Engine.SyncNowAsync();
            Assert.True(rPlain.Ok, rPlain.Detail);
            Assert.False(SyncCodec.IsEncrypted(remote.GetRaw("manifest.dat")!));
        }

        // First migration attempt uploads meta/e2ee.json, then fails before manifest.dat is re-encrypted.
        using (var interruptedDev = new Device(dirA, remote, encrypt: true, passphrase: "mig-retry-pass-2026"))
        {
            remote.OnManifestGetAsync = (_, _) => throw new SyncTransportException(SyncFailure.NetworkError, "simulated interrupt");
            var rFail = await interruptedDev.Engine.SyncNowAsync();
            Assert.False(rFail.Ok);
            Assert.Equal(SyncFailure.NetworkError, rFail.Failure);
            Assert.NotNull(remote.GetRaw("meta/e2ee.json"));
            Assert.False(SyncCodec.IsEncrypted(remote.GetRaw("manifest.dat")!));

            var midState = JsonSerializer.Deserialize<LocalSyncState>(File.ReadAllText(interruptedDev.StatePath), Json.Options)!;
            Assert.False(midState.E2eeEstablished);
        }

        // Contrast: a brand-new device with no prior plaintext sync on this target still rejects the un-migrated plaintext manifest.
        remote.OnManifestGetAsync = null;
        using (var freshDev = new Device(SubDir("interrupted-mig-fresh"), remote, encrypt: true, passphrase: "mig-retry-pass-2026"))
        {
            var rFresh = await freshDev.Engine.SyncNowAsync();
            Assert.False(rFresh.Ok);
            Assert.Equal(SyncFailure.CorruptData, rFresh.Failure);
        }

        // Retry after restart completes E2EE migration cleanly and locks E2eeEstablished.
        using (var retryDev = new Device(dirA, remote, encrypt: true, passphrase: "mig-retry-pass-2026"))
        {
            var rRetry = await retryDev.Engine.SyncNowAsync();
            Assert.True(rRetry.Ok, rRetry.Detail);
            Assert.True(SyncCodec.IsEncrypted(remote.GetRaw("manifest.dat")!));
            var sessionPath = Assert.Single(remote.Keys, k => k.StartsWith("sessions/", StringComparison.Ordinal));
            Assert.True(SyncCodec.IsEncrypted(remote.GetRaw(sessionPath)!));
            Assert.NotNull(retryDev.Store.Get(meetingId));

            var doneState = JsonSerializer.Deserialize<LocalSyncState>(File.ReadAllText(retryDev.StatePath), Json.Options)!;
            Assert.True(doneState.E2eeEstablished);
        }
    }

    // =========================================================================
    // A3.2 MergeTemplates Conflict Preservation & Idempotency
    // =========================================================================

    [Fact]
    public async Task SyncEngine_MergeTemplates_ConcurrentEditsPreserveConflictCopyAndStayIdempotent()
    {
        var remote = new WeakCasRemote();
        using var devA = new Device(SubDir("tpl-a"), remote, deviceId: "dev-a");
        using var devB = new Device(SubDir("tpl-b"), remote, deviceId: "dev-b");

        NoteTemplate MakeTemplate(string focus, string instruction) => new()
        {
            Id = "tpl-shared",
            Name = "周会模板",
            Category = "我的模板",
            Description = "项目周会模板",
            Focus = focus,
            Topics = true,
            Fishbone = false,
            Terms = true,
            Sections = [new TemplateSection { Key = "risks", Title = "风险", Instruction = instruction, Style = "warn" }],
        };

        devA.SaveTemplates(MakeTemplate("初版聚焦", "记录阻塞"));
        Assert.True((await devA.Engine.SyncNowAsync()).Ok);
        Assert.True((await devB.Engine.SyncNowAsync()).Ok);
        Assert.Single(devB.Templates);

        // Concurrent edits to the same template ID on both devices.
        devA.SaveTemplates(MakeTemplate("A端聚焦", "A端补充风险说明"));
        devB.SaveTemplates(MakeTemplate("B端聚焦", "B端补充风险说明"));

        // B pushes first; A syncs second and detects concurrent edit.
        Assert.True((await devB.Engine.SyncNowAsync()).Ok);
        var resA = await devA.Engine.SyncNowAsync();
        Assert.True(resA.Ok, resA.Detail);
        Assert.Equal(2, devA.Templates.Count);

        var primary = Assert.Single(devA.Templates, t => t.Id == "tpl-shared");
        Assert.Equal("B端聚焦", primary.Focus);
        var conflict = Assert.Single(devA.Templates, t => t.Id.StartsWith("conflict-tpl-shared-", StringComparison.Ordinal));
        Assert.Equal("周会模板 (冲突副本)", conflict.Name);
        Assert.Equal("A端聚焦", conflict.Focus);

        // Converge on B and verify subsequent syncs are strictly idempotent (no duplicate copies).
        Assert.True((await devB.Engine.SyncNowAsync()).Ok);
        Assert.Equal(2, devB.Templates.Count);
        Assert.True((await devA.Engine.SyncNowAsync()).Ok);
        Assert.True((await devB.Engine.SyncNowAsync()).Ok);
        Assert.Equal(2, devA.Templates.Count);
        Assert.Equal(2, devB.Templates.Count);
        Assert.Single(devA.Templates, t => t.Name.Contains("(冲突副本)", StringComparison.Ordinal));

        // Direct MergeTemplates check: re-merging already-resolved conflict copy remains idempotent.
        var payload = new SyncTemplatesPayload { Templates = devA.Templates.ToList() };
        var remerged = SyncEngine.MergeTemplates(payload, payload, localModified: true, remoteModified: true);
        Assert.Equal(2, remerged.Templates.Count);
    }

    // =========================================================================
    // A3.3 Offline Deletion Timestamps (Glossary, Templates, Voices)
    // =========================================================================

    [Fact]
    public async Task SyncEngine_OfflineDeletion_UsesDiskMtimeForGlossaryTemplatesAndVoices_AndNewerVoiceSurvives()
    {
        var remote = new WeakCasRemote();
        var dirA = SubDir("offline-del-a");
        var dirB = SubDir("offline-del-b");
        var oldOfflineTime = DateTime.UtcNow.AddDays(-2);

        string g1Id;
        string v1Id;
        using (var devA = new Device(dirA, remote, deviceId: "dev-a"))
        using (var devB = new Device(dirB, remote, deviceId: "dev-b"))
        {
            var g1 = new GlossaryTerm { Id = "g1", Text = "词条甲" };
            var g2 = new GlossaryTerm { Id = "g2", Text = "词条乙" };
            g1Id = g1.Id;
            devA.Glossary.Save(g1);
            devA.Glossary.Save(g2);

            devA.SaveTemplates(
                new NoteTemplate { Id = "tpl-1", Name = "模板一", Focus = "一" },
                new NoteTemplate { Id = "tpl-2", Name = "模板二", Focus = "二" });

            var v1 = devA.Voices.Enroll("张三", [1f, 0f, 0f])!;
            var v2 = devA.Voices.Enroll("李四", [0f, 1f, 0f])!;
            v1Id = v1.Id;

            Assert.True((await devA.Engine.SyncNowAsync()).Ok);
            Assert.True((await devB.Engine.SyncNowAsync()).Ok);
        }

        // Simulate app closed on Device A: remove g1, tpl-1, and v1 offline on disk with old mtime.
        var glossaryRemaining = JsonSerializer.Deserialize<List<GlossaryTerm>>(File.ReadAllText(Path.Combine(dirA, "glossary.json")), Json.Options)!
            .Where(t => t.Id != g1Id).ToList();
        var glossaryPath = Path.Combine(dirA, "glossary.json");
        var glossaryScopesPath = Path.Combine(dirA, "glossary-groups.json");
        File.WriteAllText(glossaryPath, JsonSerializer.Serialize(glossaryRemaining, Json.Options));
        File.SetLastWriteTimeUtc(glossaryPath, oldOfflineTime);
        if (File.Exists(glossaryScopesPath)) File.SetLastWriteTimeUtc(glossaryScopesPath, oldOfflineTime);

        var templatesPath = Path.Combine(dirA, "templates.json");
        var templatesRemaining = JsonSerializer.Deserialize<List<NoteTemplate>>(File.ReadAllText(templatesPath), Json.Options)!
            .Where(t => t.Id != "tpl-1").ToList();
        File.WriteAllText(templatesPath, JsonSerializer.Serialize(templatesRemaining, Json.Options));
        File.SetLastWriteTimeUtc(templatesPath, oldOfflineTime);

        var voicesPath = Path.Combine(dirA, "voice-library.json");
        var voicesRemaining = JsonSerializer.Deserialize<List<VoiceProfile>>(File.ReadAllText(voicesPath), Json.Options)!
            .Where(v => v.Id != v1Id).ToList();
        File.WriteAllText(voicesPath, JsonSerializer.Serialize(voicesRemaining, Json.Options));
        File.SetLastWriteTimeUtc(voicesPath, oldOfflineTime);

        // Device B concurrently updates v1 with a newer UpdatedAt and syncs.
        using (var devB = new Device(dirB, remote, deviceId: "dev-b"))
        {
            Assert.True(devB.Voices.Rename(v1Id, "张三-最新声纹"));
            Assert.True((await devB.Engine.SyncNowAsync()).Ok);
        }

        // Reopen Device A and sync: offline deletions must use oldOfflineTime (not now),
        // so B's newer VoiceProfile.UpdatedAt survives while g1 and tpl-1 tombstones carry oldOfflineTime.
        using (var devAReopened = new Device(dirA, remote, deviceId: "dev-a"))
        {
            var res = await devAReopened.Engine.SyncNowAsync();
            Assert.True(res.Ok, res.Detail);

            var survivingVoice = Assert.Single(devAReopened.Voices.Profiles, v => v.Id == v1Id);
            Assert.Equal("张三-最新声纹", survivingVoice.Name);

            var persistedState = JsonSerializer.Deserialize<LocalSyncState>(File.ReadAllText(devAReopened.StatePath), Json.Options)!;
            Assert.True(persistedState.DeletedGlossaryIds.TryGetValue(g1Id, out var glDelAt));
            Assert.True(Math.Abs((glDelAt - oldOfflineTime).TotalSeconds) < 2, $"Expected glossary tombstone ~{oldOfflineTime:O}, got {glDelAt:O}");

            Assert.True(persistedState.DeletedTemplateIds.TryGetValue("tpl-1", out var tplDelAt));
            Assert.True(Math.Abs((tplDelAt - oldOfflineTime).TotalSeconds) < 2, $"Expected template tombstone ~{oldOfflineTime:O}, got {tplDelAt:O}");
        }

        // Also verify MergeVoices tombstones when offline delete is newer vs older than remote UpdatedAt.
        var tOld = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        var tDel = new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);
        var tNew = new DateTime(2026, 12, 3, 8, 0, 0, DateTimeKind.Utc);

        var localDeleted = new SyncVoicesPayload
        {
            Profiles = [],
            DeletedIds = new(StringComparer.Ordinal) { ["v-stale"] = tDel, ["v-fresh"] = tDel },
        };
        var remoteVoices = new SyncVoicesPayload
        {
            Profiles =
            [
                new VoiceProfile { Id = "v-stale", Name = "旧声纹", Embedding = [1f, 0f], UpdatedAt = tOld },
                new VoiceProfile { Id = "v-fresh", Name = "新声纹", Embedding = [0f, 1f], UpdatedAt = tNew },
            ],
        };
        var mergedVoices = SyncEngine.MergeVoices(localDeleted, remoteVoices, localModified: true, remoteModified: true);
        Assert.DoesNotContain(mergedVoices.Profiles, p => p.Id == "v-stale");
        Assert.Contains(mergedVoices.Profiles, p => p.Id == "v-fresh");
        Assert.Equal(tDel, mergedVoices.DeletedIds["v-stale"]);
        Assert.False(mergedVoices.DeletedIds.ContainsKey("v-fresh"));
    }

    // =========================================================================
    // A3.4 Weak-CAS Overwrite Guards (SyncEngine, S3Transport, WebDavTransport)
    // =========================================================================

    [Fact]
    public async Task SyncEngine_WeakCasTransport_PrePutAndPostPutConflict_AbortsCommitAndRetriesCleanly()
    {
        // 1. Pre-PUT check detects concurrent manifest update before blind PUT.
        var remote1 = new WeakCasRemote(supportsStrictIfMatch: false, putReturnsETag: false);
        using var devB1 = new Device(SubDir("wcas-b1"), remote1, deviceId: "dev-b");
        var idB = devB1.AddMeeting("B初始会议", "B内容");
        Assert.True((await devB1.Engine.SyncNowAsync()).Ok);
        Assert.Equal(1, remote1.ManifestPutIfAbsentCount);

        using var devC1 = new Device(SubDir("wcas-c1"), remote1, deviceId: "dev-c");
        Assert.True((await devC1.Engine.SyncNowAsync()).Ok);
        var idC = devC1.AddMeeting("C并发会议", "C内容");

        using var devA1 = new Device(SubDir("wcas-a1"), remote1, deviceId: "dev-a");
        var idA = devA1.AddMeeting("A本地会议", "A内容");

        // On A's 2nd manifest GET (pre-PUT check inside CommitManifestWithGuardsAsync), inject C's update.
        var getsBeforeA = remote1.ManifestGetCount;
        var injectedPrePut = false;
        remote1.OnManifestGetAsync = async (_, count) =>
        {
            if (!injectedPrePut && count - getsBeforeA == 2)
            {
                injectedPrePut = true;
                var rC = await devC1.Engine.SyncNowAsync();
                Assert.True(rC.Ok, rC.Detail);
            }
        };

        var resA1 = await devA1.Engine.SyncNowAsync();
        Assert.True(resA1.Ok, resA1.Detail);
        Assert.True(injectedPrePut);
        Assert.NotNull(devA1.Store.Get(idA));
        Assert.NotNull(devA1.Store.Get(idB));
        Assert.NotNull(devA1.Store.Get(idC));

        // 2. Post-PUT readback detects silent overwrite: aborts pendingLocalCommits on failure, then converges on retry.
        var remote2 = new WeakCasRemote(supportsStrictIfMatch: false, putReturnsETag: false);
        using var devSeed = new Device(SubDir("wcas-seed"), remote2, deviceId: "dev-seed");
        var idSeed = devSeed.AddMeeting("远端种子会议", "种子内容");
        Assert.True((await devSeed.Engine.SyncNowAsync()).Ok);

        using var devRacer = new Device(SubDir("wcas-racer"), remote2, deviceId: "dev-racer");
        Assert.True((await devRacer.Engine.SyncNowAsync()).Ok);
        var idRacer = devRacer.AddMeeting("并发覆写会议", "并发内容");

        // Subcase 2a: Race persists across all retries -> ConflictRetryExhausted & local store untouched (pendingLocalCommits aborted).
        using (var devBlocked = new Device(SubDir("wcas-blocked"), remote2, deviceId: "dev-blocked"))
        {
            var idBlockedLocal = devBlocked.AddMeeting("本地未提交会议", "本地内容");
            var originalManifest = remote2.GetRaw("manifest.dat")!;
            var parsedOriginal = JsonSerializer.Deserialize<SyncManifest>(SyncCodec.Decode(originalManifest, null), Json.Options)!;

            remote2.OnManifestPutAsync = (r, _) =>
            {
                var hijack = new SyncManifest
                {
                    Version = 1,
                    UpdatedAt = DateTime.UtcNow,
                    Revision = parsedOriginal.Revision + 99,
                    WriterDeviceId = "other-writer",
                    WriteNonce = "hijack-nonce",
                    Sessions = new(parsedOriginal.Sessions, StringComparer.Ordinal),
                };
                r.SetRaw("manifest.dat", SyncCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(hijack, Json.Options), null), etag: null);
                return Task.CompletedTask;
            };

            var exhausted = await devBlocked.Engine.SyncNowAsync();
            Assert.False(exhausted.Ok);
            Assert.Equal(SyncFailure.ConflictRetryExhausted, exhausted.Failure);
            Assert.Null(devBlocked.Store.Get(idSeed)); // Staged remote download MUST NOT be committed!
            Assert.NotNull(devBlocked.Store.Get(idBlockedLocal));
            remote2.OnManifestPutAsync = null;
            remote2.SetRaw("manifest.dat", originalManifest);
        }

        // Subcase 2b: Race occurs once during attempt 0 PUT, then stops -> attempt 1 merges cleanly!
        using var devRecover = new Device(SubDir("wcas-recover"), remote2, deviceId: "dev-recover");
        var idLocal2 = devRecover.AddMeeting("A恢复会议", "恢复内容");
        var overwrittenOnce = false;
        remote2.OnManifestPutAsync = async (r, _) =>
        {
            if (!overwrittenOnce)
            {
                overwrittenOnce = true;
                r.OnManifestPutAsync = null;
                var rRacer = await devRacer.Engine.SyncNowAsync();
                Assert.True(rRacer.Ok, rRacer.Detail);
            }
        };

        var resRecover = await devRecover.Engine.SyncNowAsync();
        Assert.True(resRecover.Ok, resRecover.Detail);
        Assert.True(overwrittenOnce);
        Assert.NotNull(devRecover.Store.Get(idSeed));
        Assert.NotNull(devRecover.Store.Get(idRacer));
        Assert.NotNull(devRecover.Store.Get(idLocal2));

        var finalManifest = JsonSerializer.Deserialize<SyncManifest>(SyncCodec.Decode(remote2.GetRaw("manifest.dat")!, null), Json.Options)!;
        Assert.Equal("dev-recover", finalManifest.WriterDeviceId);
        Assert.False(string.IsNullOrEmpty(finalManifest.WriteNonce));
        Assert.True(finalManifest.Revision >= 3);
    }

    [Fact]
    public async Task S3Transport_OssAndCos_CapabilitiesSignForbidOverwriteHeadersAndMap409()
    {
        var handler = new CapturingHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict));

        using var oss = new S3Transport(
            "https://oss-cn-hangzhou.aliyuncs.com",
            "my-bucket",
            "cn-hangzhou",
            "FloraSync",
            "AKID_OSS",
            "SECRET_OSS",
            pathStyle: false,
            handler: handler);
        var ossCaps = Assert.IsAssignableFrom<ISyncTransportCapabilities>(oss);
        Assert.False(ossCaps.SupportsStrictIfMatch);
        Assert.True(ossCaps.PutReturnsETag);

        var ossPut = await oss.PutIfAbsentAsync("manifest.dat", "hello"u8.ToArray());
        Assert.Equal(SyncPutStatus.PreconditionFailed, ossPut.Status);
        var ossReq = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, ossReq.Method);
        Assert.Equal("*", ossReq.Headers["If-None-Match"]);
        Assert.Equal("true", ossReq.Headers["x-oss-forbid-overwrite"]);
        Assert.Contains("SignedHeaders=", ossReq.Headers["Authorization"]);
        Assert.Contains("x-oss-forbid-overwrite", ossReq.Headers["Authorization"]);

        handler.Requests.Clear();

        using var cos = new S3Transport(
            "https://cos.ap-shanghai.myqcloud.com",
            "my-bucket",
            "ap-shanghai",
            "FloraSync",
            "AKID_COS",
            "SECRET_COS",
            pathStyle: false,
            handler: handler);
        var cosCaps = Assert.IsAssignableFrom<ISyncTransportCapabilities>(cos);
        Assert.False(cosCaps.SupportsStrictIfMatch);
        Assert.True(cosCaps.PutReturnsETag);

        var cosPut = await cos.PutIfAbsentAsync("manifest.dat", "hello"u8.ToArray());
        Assert.Equal(SyncPutStatus.PreconditionFailed, cosPut.Status);
        var cosReq = Assert.Single(handler.Requests);
        Assert.Equal("*", cosReq.Headers["If-None-Match"]);
        Assert.Equal("true", cosReq.Headers["x-cos-forbid-overwrite"]);
        Assert.Contains("x-cos-forbid-overwrite", cosReq.Headers["Authorization"]);

        handler.Requests.Clear();

        using var genericS3 = new S3Transport(
            "https://s3.amazonaws.com",
            "my-bucket",
            "us-east-1",
            "FloraSync",
            "AKID_S3",
            "SECRET_S3",
            pathStyle: false,
            handler: handler);
        var s3Caps = Assert.IsAssignableFrom<ISyncTransportCapabilities>(genericS3);
        Assert.True(s3Caps.SupportsStrictIfMatch);
        Assert.True(s3Caps.PutReturnsETag);

        var s3Put = await genericS3.PutIfAbsentAsync("manifest.dat", "hello"u8.ToArray());
        Assert.Equal(SyncPutStatus.PreconditionFailed, s3Put.Status);
        var s3Req = Assert.Single(handler.Requests);
        Assert.False(s3Req.Headers.ContainsKey("x-oss-forbid-overwrite"));
        Assert.False(s3Req.Headers.ContainsKey("x-cos-forbid-overwrite"));
    }

    [Fact]
    public void WebDavTransport_NutstoreVsStandard_Capabilities()
    {
        using var handler = new CapturingHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var nutstore = new WebDavTransport("https://dav.jianguoyun.com/dav/", "FloraSync", "u", "p", handler);
        var nutCaps = Assert.IsAssignableFrom<ISyncTransportCapabilities>(nutstore);
        Assert.False(nutCaps.SupportsStrictIfMatch);
        Assert.False(nutCaps.PutReturnsETag);

        using var standard = new WebDavTransport("https://nas.example.com/dav/", "FloraSync", "u", "p", handler);
        var stdCaps = Assert.IsAssignableFrom<ISyncTransportCapabilities>(standard);
        Assert.True(stdCaps.SupportsStrictIfMatch);
        Assert.True(stdCaps.PutReturnsETag);
    }

    // =========================================================================
    // A4 High-Entropy Pairing PIN & allowMissingTimestamp
    // =========================================================================

    [Fact]
    public void ConfigPairing_StrongPinFormattingNormalizationDecodeAndTimestampBoundary()
    {
        const string strongAlphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        var strongPin = ConfigPairing.GenerateStrongPin();
        Assert.Equal(12, strongPin.Length);
        Assert.All(strongPin, c => Assert.Contains(c, strongAlphabet));

        var formatted = ConfigPairing.FormatPin(strongPin);
        Assert.Equal(14, formatted.Length);
        Assert.Equal('-', formatted[4]);
        Assert.Equal('-', formatted[9]);
        Assert.Equal(formatted, ConfigPairing.FormatPin(formatted.ToLowerInvariant().Replace('-', ' ')));
        Assert.Equal("482 910", ConfigPairing.FormatPin("482910"));
        Assert.Equal("my-custom-pass!", ConfigPairing.FormatPin("my-custom-pass!"));

        Assert.Equal(strongPin, ConfigPairing.NormalizePin($" {formatted.ToLowerInvariant()} "));
        Assert.Equal("ABCD2345EFGH", ConfigPairing.NormalizePin(" abcd-2345 efgh "));
        Assert.Equal("482910", ConfigPairing.NormalizePin(" 482-910 "));
        Assert.Equal("my-custom-pass!", ConfigPairing.NormalizePin("  my-custom-pass!  "));

        var payload = new PairingPayload
        {
            Ai = new PairingAiData
            {
                Preset = "deepseek",
                Name = "DeepSeek",
                BaseUrl = "https://api.deepseek.com/v1",
                Model = "deepseek-chat",
                ApiKey = "sk-test-a4",
            },
        };

        // Strong PIN round-trips across formatted, lowercase, and spaced forms.
        var strongCode = ConfigPairing.Encode(payload, strongPin);
        Assert.NotNull(ConfigPairing.Decode(strongCode, strongPin));
        Assert.NotNull(ConfigPairing.Decode(strongCode, formatted));
        Assert.NotNull(ConfigPairing.Decode(strongCode, formatted.ToLowerInvariant()));
        Assert.NotNull(ConfigPairing.Decode(strongCode, $"{strongPin[..4]} {strongPin[4..8]} {strongPin[8..]}"));

        // Legacy 6-digit numeric PIN still round-trips.
        var legacyPin = ConfigPairing.GeneratePin();
        var legacyCode = ConfigPairing.Encode(payload, legacyPin);
        Assert.NotNull(ConfigPairing.Decode(legacyCode, legacyPin));
        Assert.NotNull(ConfigPairing.Decode(legacyCode, $"{legacyPin[..3]} {legacyPin[3..]}"));

        // Custom passphrase preserves case/punctuation and rejects altered case.
        const string customPass = "My-Custom-Passphrase!";
        var customCode = ConfigPairing.Encode(payload, customPass);
        Assert.NotNull(ConfigPairing.Decode(customCode, customPass));
        Assert.Null(ConfigPairing.Decode(customCode, customPass.ToUpperInvariant()));

        // Strict timestamp boundary: missing timestamp allowed in Decode, rejected in DecodeStrict / allowMissingTimestamp: false.
        var noTimestampCode = ConfigPairing.EncodeInternal(payload, strongPin, stampTimestampIfMissing: false);
        Assert.NotNull(ConfigPairing.Decode(noTimestampCode, strongPin));
        Assert.Null(ConfigPairing.DecodeStrict(noTimestampCode, strongPin));
        Assert.Null(ConfigPairing.Decode(noTimestampCode, strongPin, ConfigPairing.DefaultMaxAge, allowMissingTimestamp: false));

        // Expired and future-skewed payloads rejected in both Decode and DecodeStrict.
        var expiredCode = ConfigPairing.Encode(new PairingPayload
        {
            ExportedAtUtc = DateTime.UtcNow.AddMinutes(-20),
            Ai = payload.Ai,
        }, strongPin);
        Assert.Null(ConfigPairing.Decode(expiredCode, strongPin));
        Assert.Null(ConfigPairing.DecodeStrict(expiredCode, strongPin));

        Assert.NotNull(ConfigPairing.DecodeStrict(strongCode, strongPin));
    }

    [Fact]
    public void ConfigPairing_Decode_TreatsUnspecifiedUtcNowAsUtcWithoutLocalTimezoneDrift()
    {
        var strongPin = ConfigPairing.GenerateStrongPin();
        var exportedAt = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var code = ConfigPairing.Encode(new PairingPayload
        {
            ExportedAtUtc = exportedAt,
            Ai = new PairingAiData
            {
                Preset = "deepseek",
                Name = "DeepSeek",
                BaseUrl = "https://api.deepseek.com/v1",
                Model = "deepseek-chat",
                ApiKey = "sk-tz-test",
            },
        }, strongPin);

        var unspecifiedWithinWindow = new DateTime(2026, 12, 20, 10, 10, 0, DateTimeKind.Unspecified);
        var unspecifiedExpired = new DateTime(2026, 12, 20, 10, 16, 0, DateTimeKind.Unspecified);
        var unspecifiedFutureSkew = new DateTime(2026, 12, 20, 9, 54, 0, DateTimeKind.Unspecified);

        Assert.NotNull(ConfigPairing.Decode(code, strongPin, ConfigPairing.DefaultMaxAge, allowMissingTimestamp: false, utcNow: unspecifiedWithinWindow));
        Assert.NotNull(ConfigPairing.DecodeStrict(code, strongPin, utcNow: unspecifiedWithinWindow));
        Assert.Null(ConfigPairing.Decode(code, strongPin, ConfigPairing.DefaultMaxAge, allowMissingTimestamp: false, utcNow: unspecifiedExpired));
        Assert.Null(ConfigPairing.DecodeStrict(code, strongPin, utcNow: unspecifiedExpired));
        Assert.Null(ConfigPairing.DecodeStrict(code, strongPin, utcNow: unspecifiedFutureSkew));
    }
}

[Collection("ProjectMemory")]
public sealed class Wave41ModuleAMcpTests : IDisposable
{
    private readonly string profile = Directory.CreateTempSubdirectory("flora-w41-a5-mcp-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(profile, recursive: true); } catch { }
    }

    [Fact]
    public void MeetingMcp_GetProjectMemory_OmitsCustomerPropertyAndRedactsTextAndSource()
    {
        var store = new SessionStore(Path.Combine(profile, "Sessions"));
        var group = store.CreateGroup("核心交付项目");

        var memory = new ProjectMemory(profile);
        memory.Save(
            group.Id,
            MemoryKind.Requirement,
            "acme corp 要求接口 P99 延迟低于 200ms，ACME CORP 下周验收",
            "与 Acme Corp 张总沟通纪要 (2026-12-20)",
            customer: "Acme Corp");

        new ProjectMemoryAccess(profile).Save([group.Id]);

        var mcp = new MeetingMcp(profile);
        var init = mcp.Respond("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""");
        Assert.NotNull(init);
        Assert.Null(mcp.Respond("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));

        var callRaw = mcp.Respond(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/call",
            @params = new { name = "get_project_memory", arguments = new { } },
        }));
        Assert.NotNull(callRaw);
        Assert.DoesNotContain("Acme Corp", callRaw, StringComparison.OrdinalIgnoreCase);

        using var rpcDoc = JsonDocument.Parse(callRaw!);
        var result = rpcDoc.RootElement.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var isErr) && isErr.GetBoolean());

        var payloadText = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        using var payloadDoc = JsonDocument.Parse(payloadText);
        var note = Assert.Single(payloadDoc.RootElement.GetProperty("notes").EnumerateArray());

        Assert.DoesNotContain(note.EnumerateObject(), p => string.Equals(p.Name, "customer", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("[客户] 要求接口 P99 延迟低于 200ms，[客户] 下周验收", note.GetProperty("text").GetString());
        Assert.Equal("与 [客户] 张总沟通纪要 (2026-12-20)", note.GetProperty("source").GetString());
    }
}
