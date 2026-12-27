using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flora.Audio;
using Flora.Speech;
using Flora.Sync;

namespace Flora.Tests;

/// Gate 4: Deterministic (<10s) chaos and property-based invariant tests covering
/// E2EE downgrade rejection, multi-device clock-skew sync convergence,
/// WAV/disk-full crash preservation, and LanTransfer concurrency/auth isolation.
public sealed class ChaosInvariantTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("flora-chaos-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    // =========================================================================
    // 1. E2EE Downgrade & Mutation Property Invariants
    // =========================================================================

    [Fact]
    public async Task E2eeProperty_MutatedPayloadsHeadersAndDowngrades_AlwaysRejected()
    {
        var rng = new Random(20261227);
        var key = SyncCodec.DeriveKey("chaos-e2ee-master-2026", SyncCodec.GenerateSalt());
        var otherKey = SyncCodec.DeriveKey("wrong-e2ee-master-2026", SyncCodec.GenerateSalt());

        // Property check over 25 deterministic random payload mutations.
        for (var trial = 0; trial < 25; trial++)
        {
            var plain = new byte[128 + trial * 37];
            rng.NextBytes(plain);
            var aad = $"sessions/2026-12/m-{trial:D2}.dat";
            var encoded = SyncCodec.EncodeWithAad(plain, key, aad);

            Assert.Equal(plain, SyncCodec.DecodeWithAad(encoded, key, aad, requireEncrypted: true));

            // Mutation A: wrong AAD path must fail authentication.
            Assert.Throws<SyncTransportException>(() =>
                SyncCodec.DecodeWithAad(encoded, key, $"sessions/2026-12/other-{trial}.dat", requireEncrypted: true));

            // Mutation B: wrong key must fail authentication.
            Assert.Throws<SyncTransportException>(() =>
                SyncCodec.DecodeWithAad(encoded, otherKey, aad, requireEncrypted: true));

            // Mutation C: random single-byte flip anywhere in header/nonce/tag/ciphertext.
            var mutated = (byte[])encoded.Clone();
            var flipIdx = rng.Next(0, mutated.Length);
            mutated[flipIdx] ^= (byte)(1 + rng.Next(1, 255));
            Assert.Throws<SyncTransportException>(() =>
                SyncCodec.DecodeWithAad(mutated, key, aad, requireEncrypted: true));

            // Mutation D: truncated payload must fail cleanly without unhandled crypto/IO exceptions.
            var truncated = encoded[..rng.Next(0, encoded.Length)];
            Assert.Throws<SyncTransportException>(() =>
                SyncCodec.DecodeWithAad(truncated, key, aad, requireEncrypted: true));

            // Mutation E: plaintext GZip downgrade rejected when requireEncrypted: true.
            var plaintextGz = SyncCodec.Encode(plain, key: null);
            var ex = Assert.Throws<SyncTransportException>(() =>
                SyncCodec.DecodeWithAad(plaintextGz, key, aad, requireEncrypted: true));
            Assert.Equal(SyncFailure.CorruptData, ex.Failure);
        }

        // End-to-end SyncEngine downgrade/tamper resistance.
        var remote = new ChaosSyncTransport();
        using var dev = new ChaosDevice(SubDir("e2ee-dev"), remote, encrypt: true, passphrase: "chaos-e2ee-passphrase");
        var id = dev.AddMeeting("机密评审", "不可被云端降级抹除的关键记录", DateTime.UtcNow.AddMinutes(-10));
        var init = await dev.Engine.SyncNowAsync();
        Assert.True(init.Ok, init.Detail);

        var validManifest = remote.GetRaw("manifest.dat")!;
        var validHeader = remote.GetRaw("meta/e2ee.json")!;
        var sessionKey = remote.Keys.Single(k => k.StartsWith("sessions/", StringComparison.Ordinal));
        var validBlob = remote.GetRaw(sessionKey)!;

        // Attack 1: Replace manifest with plaintext GZip tombstone.
        var spoofManifest = new SyncManifest
        {
            Version = 1,
            UpdatedAt = DateTime.UtcNow.AddHours(1),
            Encrypted = false,
            Sessions = new(StringComparer.Ordinal)
            {
                [id] = new SyncSessionEntry { Id = id, Path = "", UpdatedAt = DateTime.UtcNow.AddHours(1), Sha256 = "", Deleted = true },
            },
        };
        remote.SetRaw("manifest.dat", SyncCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(spoofManifest, Json.Options), null));
        var r1 = await dev.Engine.SyncNowAsync();
        Assert.False(r1.Ok);
        Assert.Equal(SyncFailure.CorruptData, r1.Failure);
        Assert.True(dev.Store.HasSession(id));

        // Attack 2: Restore valid manifest, strip meta/e2ee.json.
        remote.SetRaw("manifest.dat", validManifest);
        remote.RemoveRaw("meta/e2ee.json");
        var r2 = await dev.Engine.SyncNowAsync();
        Assert.False(r2.Ok);
        Assert.Equal(SyncFailure.CorruptData, r2.Failure);

        // Attack 3: Restore header, corrupt session blob magic/bytes; fresh joiner must reject without partial data corruption.
        remote.SetRaw("meta/e2ee.json", validHeader);
        var tamperedBlob = (byte[])validBlob.Clone();
        tamperedBlob[^1] ^= 0x5A;
        remote.SetRaw(sessionKey, tamperedBlob);
        using var joiner = new ChaosDevice(SubDir("e2ee-joiner"), remote, encrypt: true, passphrase: "chaos-e2ee-passphrase");
        var r3 = await joiner.Engine.SyncNowAsync();
        Assert.False(r3.Ok);
        Assert.False(joiner.Store.HasSession(id));

        // Attack 4: Attempt to disable encryption on established device.
        remote.SetRaw(sessionKey, validBlob);
        dev.Settings.EncryptEnabled = false;
        var r4 = await dev.Engine.SyncNowAsync();
        Assert.False(r4.Ok);
        Assert.Equal(SyncFailure.PassphraseRequired, r4.Failure);
        Assert.True(dev.Store.HasSession(id));
    }

    // =========================================================================
    // 2. Multi-Device Offline Clock-Skew Conflict State Machine
    // =========================================================================

    [Fact]
    public async Task MultiDeviceSyncChaos_OfflineClockSkewEditsAndDeletes_NeverWipeNewerEditsAndConverge()
    {
        var rng = new Random(42);
        var remote = new ChaosSyncTransport();
        var devices = new[]
        {
            new ChaosDevice(SubDir("sync-d0"), remote),
            new ChaosDevice(SubDir("sync-d1"), remote),
            new ChaosDevice(SubDir("sync-d2"), remote),
        };

        try
        {
            var anchorNow = DateTime.UtcNow;
            var knownIds = new List<string>();

            // Seed 4 meetings 5 days ago and converge all 3 devices.
            for (var i = 0; i < 4; i++)
            {
                var createdAt = anchorNow.AddDays(-5).AddMinutes(i * 10);
                var id = devices[0].AddMeeting($"基线会议 {i}", $"初始内容 {i}", createdAt);
                SetSessionFilesMtime(devices[0].Store.SessionFolder(id), createdAt);
                knownIds.Add(id);
            }
            foreach (var d in devices) Assert.True((await d.Engine.SyncNowAsync()).Ok);

            // Track latest genuine timestamp & expected edit marker for meetings edited more recently than any deletion.
            var latestEditAt = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            var latestDeleteAt = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            var latestUserNote = new Dictionary<string, string>(StringComparer.Ordinal);
            var unsyncedDeviceEdits = new HashSet<(int DevIdx, string Id)>();
            foreach (var id in knownIds) latestEditAt[id] = anchorNow.AddDays(-5);

            // Execute 24 deterministic randomized offline mutations + skewed sync steps.
            for (var step = 0; step < 24; step++)
            {
                var devIdx = rng.Next(devices.Length);
                var dev = devices[devIdx];
                var action = rng.Next(100);

                if (action < 45 && knownIds.Count > 0)
                {
                    // Offline edit on an existing local session with realistic relative timestamp (-48h .. -2m).
                    var id = knownIds[rng.Next(knownIds.Count)];
                    if (!dev.Store.HasSession(id)) continue;

                    var ageMinutes = rng.Next(2, 48 * 60);
                    var editUtc = anchorNow.AddMinutes(-ageMinutes);
                    var marker = $"step{step}-dev{devIdx}";
                    dev.Store.Mutate(id, s =>
                    {
                        s.Lines.Add(new TranscriptLine
                        {
                            Id = $"l-{step}-{rng.Next(1000, 9999)}",
                            T = s.Lines.Count * 3.0 + 1.0,
                            Speaker = "them",
                            Src = $"补充发言 {marker}",
                        });
                        s.UserNotes = $"笔记:{marker}";
                    });
                    dev.Store.SaveNow(id);
                    SetSessionFilesMtime(dev.Store.SessionFolder(id), editUtc);
                    unsyncedDeviceEdits.Add((devIdx, id));

                    if (!latestEditAt.TryGetValue(id, out var prev) || editUtc > prev)
                    {
                        latestEditAt[id] = editUtc;
                        latestUserNote[id] = marker;
                    }
                }
                else if (action < 65 && knownIds.Count > 1)
                {
                    // Offline delete with older backdated timestamp (-72h .. -24h) vs recent edits on other devices.
                    var id = knownIds[rng.Next(knownIds.Count)];
                    if (!dev.Store.HasSession(id) || unsyncedDeviceEdits.Contains((devIdx, id))) continue;

                    var delUtc = anchorNow.AddHours(-rng.Next(24, 72));
                    dev.Store.Delete(id);
                    var state = JsonSerializer.Deserialize<LocalSyncState>(File.ReadAllText(dev.StatePath), Json.Options)!;
                    if (state.DeletedAtUtc != null && state.DeletedAtUtc.ContainsKey(id))
                    {
                        state.DeletedAtUtc[id] = delUtc;
                        File.WriteAllText(dev.StatePath, JsonSerializer.Serialize(state, Json.Options));
                    }
                    if (!latestDeleteAt.TryGetValue(id, out var prevDel) || delUtc > prevDel)
                        latestDeleteAt[id] = delUtc;
                }
                else if (action < 78)
                {
                    // Create a brand new meeting on a random device.
                    var createdAt = anchorNow.AddMinutes(-rng.Next(1, 300));
                    var id = dev.AddMeeting($"新建混沌会 {step}", $"新建发言 {step}", createdAt);
                    SetSessionFilesMtime(dev.Store.SessionFolder(id), createdAt);
                    knownIds.Add(id);
                    unsyncedDeviceEdits.Add((devIdx, id));
                    latestEditAt[id] = createdAt;
                    latestUserNote[id] = $"新建发言 {step}";
                }
                else
                {
                    // Toggle archive state.
                    var id = knownIds[rng.Next(knownIds.Count)];
                    if (dev.Store.HasSession(id))
                        dev.Store.SetArchived(id, !dev.Store.IsArchived(id));
                }

                // Random device syncs.
                var syncIdx = rng.Next(devices.Length);
                var syncRes = await devices[syncIdx].Engine.SyncNowAsync();
                Assert.True(syncRes.Ok, $"Sync failed at step {step}: {syncRes.Detail}");
                unsyncedDeviceEdits.RemoveWhere(x => x.DevIdx == syncIdx);
            }

            // Two full convergence passes across all 3 devices.
            for (var round = 0; round < 2; round++)
            {
                foreach (var d in devices)
                {
                    var r = await d.Engine.SyncNowAsync();
                    Assert.True(r.Ok, r.Detail);
                }
            }

            // Invariant 1: Any meeting whose latest edit is strictly newer than any deletion (> 5s margin)
            // MUST survive on ALL devices (never silently wiped by an older offline deletion).
            foreach (var id in knownIds)
            {
                var edited = latestEditAt[id];
                var deleted = latestDeleteAt.GetValueOrDefault(id, DateTime.MinValue);
                if (edited > deleted.AddSeconds(5))
                {
                    foreach (var d in devices)
                        Assert.True(d.Store.HasSession(id), $"Meeting {id} edited at {edited:O} was silently wiped despite older delete {deleted:O}");
                }
            }

            // Invariant 2: All 3 devices converge to identical session sets, line IDs, and archive flags.
            var expectedIds = devices[0].Store.All.Select(s => s.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            foreach (var d in devices.Skip(1))
            {
                var actualIds = d.Store.All.Select(s => s.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                Assert.Equal(expectedIds, actualIds);
                foreach (var id in expectedIds)
                {
                    var s0 = devices[0].Store.Snapshot(id)!;
                    var sd = d.Store.Snapshot(id)!;
                    Assert.Equal(
                        s0.Lines.Select(l => l.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                        sd.Lines.Select(l => l.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray());
                    Assert.Equal(devices[0].Store.IsArchived(id), d.Store.IsArchived(id));
                }
            }
        }
        finally
        {
            foreach (var d in devices) d.Dispose();
        }
    }

    // =========================================================================
    // 3. Truncated / Odd-Byte WAV & Simulated Disk-Full IOException Preservation
    // =========================================================================

    [Fact]
    public void WavAndDiskFullChaos_TruncatedOddByteWavAndIoException_PreservePriorData()
    {
        var rng = new Random(9001);

        // Part A: Property check over 12 crash truncations (odd bytes + zeroed RIFF/data headers + append resume).
        Span<byte> zero = stackalloc byte[4];
        for (var i = 0; i < 12; i++)
        {
            var wavPath = Path.Combine(root, $"crash-{i:D2}.wav");
            var sampleCount = 1600 + rng.Next(200, 3200);
            var samples = new float[sampleCount];
            for (var s = 0; s < sampleCount; s++)
                samples[s] = 0.2f * MathF.Sin((i + 1) * s * 0.02f);

            using (var w = new Pcm16WavWriter(wavPath, 16000))
                w.Write(samples);

            // Corrupt header to initial 0-byte crash state and append 1 stray odd byte (half-sample crash).
            using (var fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                BinaryPrimitives.WriteUInt32LittleEndian(zero, 36);
                fs.Seek(4, SeekOrigin.Begin);
                fs.Write(zero);
                BinaryPrimitives.WriteUInt32LittleEndian(zero, 0);
                fs.Seek(40, SeekOrigin.Begin);
                fs.Write(zero);
                fs.Seek(0, SeekOrigin.End);
                fs.WriteByte((byte)rng.Next(0, 255));
            }
            Assert.Equal(1, (new FileInfo(wavPath).Length - 44) % 2);

            // Append resume must align cleanly, keep all prior frames, and add new samples.
            var extraSamples = new float[800];
            Array.Fill(extraSamples, 0.1f);
            using (var resumed = new Pcm16WavWriter(wavPath, 16000, append: true))
            {
                Assert.Equal(sampleCount * 2L, resumed.DataBytes);
                resumed.Write(extraSamples);
            }

            var finalLen = new FileInfo(wavPath).Length;
            Assert.Equal(0, (finalLen - 44) % 2);
            Assert.Equal(44 + (sampleCount + extraSamples.Length) * 2L, finalLen);
            Assert.True(Pcm16WavWriter.TryRepairHeader(wavPath));
        }

        // Part B: Simulated disk-full IOException mid-recording in MeetingController (KeepLocalWav = true)
        // must not throw on the capture thread and must preserve prior valid WAV audio + WAL transcript lines.
        var profile = SubDir("diskfull-profile");
        var store = new SessionStore(Path.Combine(profile, "Sessions"));
        var settings = new AppSettings { KeepAudio = true, LiveNotes = false, TranslationOn = false };
        var ai = new AiClient();
        using var listen = new ListenEngine(null!, new ModelStore(Path.Combine(profile, "models")));

        var controller = new MeetingController(
            settings, store, new TranslationService(ai), new NotesEngine(ai, store),
            listen, () => ["zh-CN"])
        {
            KeepLocalWav = true,
        };

        var errors = new List<string>();
        controller.Error += msg => errors.Add(msg);

        var source = new ChaosAudioSource();
        controller.Start(source);
        var sid = controller.SessionId!;

        // Write valid speech audio + WAL transcript line before disk fills up.
        controller.Record(0, Enumerable.Repeat(0.2f, 3200).ToArray());
        Assert.True(store.UpsertLine(sid, new TranscriptLine { Id = "pre-full", T = 1.0, Speaker = "them", Src = "磁盘满之前的重要内容" }));

        var recField = typeof(MeetingController).GetField("recording", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var writers = (Pcm16WavWriter?[])recField.GetValue(controller)!;
        Assert.NotNull(writers[0]);
        writers[0]!.Dispose();

        // Replace writer with a stream that succeeds for the first write then throws ENOSPC/ERROR_DISK_FULL.
        var diskFullStream = new ChaosDiskFullStream(failAfterWrites: 0);
        writers[0] = new Pcm16WavWriter(diskFullStream, Recognizer.SampleRate);
        diskFullStream.Armed = true;

        var ex = Record.Exception(() => controller.Record(0, new float[320]));
        Assert.Null(ex);
        Assert.Single(errors);
        Assert.Null(writers[0]);

        controller.Stop();

        // Prior transcript line and prior valid WAV file on disk remain intact & repairable.
        var reopened = new SessionStore(Path.Combine(profile, "Sessions"));
        var recoveredSession = reopened.Get(sid);
        Assert.NotNull(recoveredSession);
        Assert.Contains(recoveredSession!.Lines, l => l.Id == "pre-full" && l.Src == "磁盘满之前的重要内容");
        var audioFile = Path.Combine(reopened.SessionFolder(sid), "audio.wav");
        Assert.True(File.Exists(audioFile));
        Assert.True(Pcm16WavWriter.TryRepairHeader(audioFile));
        Assert.True(new FileInfo(audioFile).Length >= 44 + 6400);
    }

    // =========================================================================
    // 4. LanTransfer Concurrent Session Isolation & Secret Verification
    // =========================================================================

    [Fact]
    public async Task LanTransferChaos_ConcurrentUploadsAndMutatedSecrets_IsolatedAndVerified()
    {
        var rng = new Random(777);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;

        var lanDir = SubDir("lan-chaos");
        var queue = new RecordingInbox(Path.Combine(lanDir, "queue"));
        var staging = SubDir("lan-chaos-staging");
        var identity = LanReceiver.CreateIdentity();
        var validSecret = LanPeer.Secret();

        using var receiver = new LanReceiver(
            IPAddress.Loopback, 0, identity, validSecret,
            _ => Task.FromResult(false), _ => true, queue, staging);

        var validPeer = receiver.Invite() with { Token = validSecret };

        // Verify non-local IP rejection at parse boundary.
        Assert.Throws<InvalidDataException>(() => LanPeer.Parse($"EN1|8.8.8.8|47777|{new string('A', 64)}|{new string('B', 64)}"));
        Assert.Throws<InvalidDataException>(() => LanPeer.Parse($"EN1|172.32.0.1|47777|{new string('A', 64)}|{new string('B', 64)}"));

        // Prepare 4 valid concurrent WAV uploads.
        var validUploads = new List<(string Path, Guid Id, DateTime Recorded, byte[] Bytes, string Hash)>();
        for (var i = 0; i < 4; i++)
        {
            var wavPath = Path.Combine(lanDir, $"valid-{i}.wav");
            var samples = new float[8000 + i * 1600];
            for (var s = 0; s < samples.Length; s++)
                samples[s] = 0.25f * MathF.Sin((i + 1) * s * 0.015f);
            using (var w = new Pcm16WavWriter(wavPath)) w.Write(samples);
            var bytes = File.ReadAllBytes(wavPath);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            validUploads.Add((wavPath, Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-(i + 1)), bytes, hash));
        }

        // Prepare 5 concurrent adversarial/mutated-secret upload attempts.
        var bogusWav = validUploads[0].Path;
        var adversarialTasks = Enumerable.Range(0, 5).Select(async k =>
        {
            var chars = validSecret.ToCharArray();
            var idx = rng.Next(chars.Length);
            chars[idx] = chars[idx] == '0' ? '1' : '0';
            var badToken = k == 4 ? "" : new string(chars);
            var badPeer = validPeer with { Token = badToken };
            await Assert.ThrowsAnyAsync<Exception>(() =>
                badPeer.SendAsync(bogusWav, Guid.NewGuid(), DateTime.UtcNow, null, ct));
        }).ToArray();

        // Run valid uploads concurrently with adversarial attempts!
        var validTasks = validUploads.Select(u =>
            validPeer.SendAsync(u.Path, u.Id, u.Recorded, null, ct)).ToArray();

        await Task.WhenAll(adversarialTasks.Concat(validTasks));

        Assert.Equal(4, queue.Items.Length);
        foreach (var u in validUploads)
        {
            var item = Assert.Single(queue.Items, x => x.Hash == u.Hash);
            Assert.Equal(u.Bytes, File.ReadAllBytes(queue.Input(item)));
        }
        Assert.Empty(Directory.GetFiles(staging));
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static void SetSessionFilesMtime(string sessionFolder, DateTime utcTime)
    {
        foreach (var name in new[] { "session.json", "line-tags.json", "deleted-lines.json", "lines.wal.jsonl" })
        {
            var p = Path.Combine(sessionFolder, name);
            if (File.Exists(p)) File.SetLastWriteTimeUtc(p, utcTime);
        }
    }

    private sealed class ChaosAudioSource : IAudioSource
    {
        public event Action<float[]>? Samples { add { } remove { } }
        public event Action<string>? Failed { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class ChaosDiskFullStream(int failAfterWrites) : MemoryStream
    {
        private int writeCount;
        public bool Armed { get; set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Armed && writeCount++ >= failAfterWrites)
                throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Armed && writeCount++ >= failAfterWrites)
                throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
            base.Write(buffer);
        }
    }

    private sealed class ChaosSyncTransport : ISyncTransport
    {
        private readonly object gate = new();
        private readonly Dictionary<string, (byte[] Data, string ETag)> files = new(StringComparer.Ordinal);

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
                if (!string.IsNullOrEmpty(ifMatch) && files.TryGetValue(relativePath, out var existing)
                    && !string.Equals(ifMatch, existing.ETag, StringComparison.Ordinal))
                    return Task.FromResult(new SyncPutResult(SyncPutStatus.PreconditionFailed));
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

    private sealed class ChaosDevice : IDisposable
    {
        public string StatePath { get; }
        public SessionStore Store { get; }
        public Glossary Glossary { get; }
        public VoiceLibrary Voices { get; }
        public SyncSettings Settings { get; }
        public SyncEngine Engine { get; }

        public ChaosDevice(string dir, ISyncTransport remote, bool encrypt = false, string? passphrase = null)
        {
            Directory.CreateDirectory(dir);
            StatePath = Path.Combine(dir, "sync-state.json");
            Store = new SessionStore(Path.Combine(dir, "Sessions"));
            Glossary = new Glossary(Path.Combine(dir, "glossary.json"));
            Voices = new VoiceLibrary(Path.Combine(dir, "voice-library.json"));
            var templates = new List<NoteTemplate>();
            Settings = new SyncSettings
            {
                Enabled = true,
                ServerUrl = "https://dav.jianguoyun.com/dav/",
                RemoteFolder = "FloraSync",
                Username = "chaos@example.com",
                EncryptEnabled = encrypt,
            };
            Engine = new SyncEngine(
                () => Settings,
                Store,
                Glossary,
                () => templates,
                next => templates = next.ToList(),
                _ => remote,
                () => "app-pass",
                () => passphrase,
                StatePath,
                Voices);
        }

        public string AddMeeting(string title, string text, DateTime startedAtUtc)
        {
            var s = Store.Begin();
            Store.Mutate(s.Id, x =>
            {
                x.StartedAt = startedAtUtc;
                x.Title = title;
                x.Renamed = true;
                x.Lines.Add(new TranscriptLine { Id = "l1", T = 1.0, Speaker = "them", Src = text });
            });
            Store.End(startedAtUtc.AddMinutes(3));
            return s.Id;
        }

        public void Dispose() => Engine.Dispose();
    }
}
