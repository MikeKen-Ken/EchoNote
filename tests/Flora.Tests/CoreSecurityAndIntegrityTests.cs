using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace Flora.Tests;

public sealed class CoreSecurityAndIntegrityTests : IDisposable
{
    private readonly string tempDir = Directory.CreateTempSubdirectory("flora-sec-").FullName;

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

    private static Session MakeCompletedSession(string id, DateTime? start = null, string text = "hello world")
    {
        var s0 = start ?? new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        return new Session
        {
            Id = id,
            Title = "Test Meeting",
            Renamed = true,
            StartedAt = s0,
            EndedAt = s0.AddMinutes(5),
            Lines = [new TranscriptLine { Id = "l1", T = 1.0, End = 3.0, Speaker = "them", Voice = 0, Src = text }],
        };
    }

    // ── #1 [P0] MeetingSnapshot.FileName validation & reparse-point checks ──

    [Theory]
    [InlineData("../../outside.txt")]
    [InlineData("..\\..\\outside.png")]
    [InlineData("C:\\outside.png")]
    [InlineData("/etc/passwd.png")]
    [InlineData("bad.exe")]
    [InlineData("a/b.png")]
    [InlineData("")]
    public void SnapshotFileName_ReadJsonRejectsTraversalAndInvalidNames(string badName)
    {
        var session = MakeCompletedSession("s1");
        session.Snapshots = [new MeetingSnapshot { Id = "snap1", T = 1, FileName = badName }];
        var json = JsonSerializer.SerializeToUtf8Bytes(session, Json.Options);
        using var ms = new MemoryStream(json);
        Assert.Throws<InvalidDataException>(() => SessionPackage.ReadJson(ms));
    }

    [Fact]
    public void SnapshotFileName_ReadJsonRejectsOverlongNameAndAcceptsValidFormats()
    {
        var tooLong = MakeCompletedSession("s1");
        tooLong.Snapshots = [new MeetingSnapshot { Id = "snap1", T = 1, FileName = new string('a', 125) + ".png" }];
        using (var ms = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(tooLong, Json.Options)))
            Assert.Throws<InvalidDataException>(() => SessionPackage.ReadJson(ms));

        var valid = MakeCompletedSession("s2");
        valid.Snapshots =
        [
            new MeetingSnapshot { Id = "s1", T = 1, FileName = "abc_123-x.png" },
            new MeetingSnapshot { Id = "s2", T = 2, FileName = "photo1.jpg" },
            new MeetingSnapshot { Id = "s3", T = 3, FileName = "photo2.jpeg" },
            new MeetingSnapshot { Id = "s4", T = 4, FileName = "photo3.webp" },
        ];
        using (var ms = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(valid, Json.Options)))
        {
            var parsed = SessionPackage.ReadJson(ms);
            Assert.Equal(4, parsed.Snapshots!.Count);
        }
    }

    [Fact]
    public void SnapshotFileName_ImportUpsertAddRemoveAndMergeNeverTouchOutsideFiles()
    {
        var storeRoot = SubDir("store-snap");
        var outsideFile = Path.Combine(tempDir, "outside-secret.png");
        File.WriteAllBytes(outsideFile, "TOP_SECRET"u8.ToArray());

        var store = new SessionStore(storeRoot);

        // Import strips traversal and rooted snapshot names while keeping valid ones.
        var imp = MakeCompletedSession("imp-1");
        imp.Snapshots =
        [
            new MeetingSnapshot { Id = "bad1", T = 1, FileName = "../../../outside-secret.png" },
            new MeetingSnapshot { Id = "bad2", T = 2, FileName = outsideFile },
            new MeetingSnapshot { Id = "ok1", T = 3, FileName = "valid_1.png" },
        ];
        var impId = store.Import(imp);
        var loadedImp = store.Snapshot(impId)!;
        Assert.Single(loadedImp.Snapshots!);
        Assert.Equal("valid_1.png", loadedImp.Snapshots![0].FileName);

        // UpsertSynced also strips invalid snapshot names.
        var synced = MakeCompletedSession("synced-1");
        synced.Snapshots =
        [
            new MeetingSnapshot { Id = "bad1", T = 1, FileName = "../../../outside-secret.png" },
            new MeetingSnapshot { Id = "bad2", T = 2, FileName = outsideFile },
        ];
        Assert.True(store.UpsertSynced(synced));
        Assert.Null(store.Snapshot("synced-1")!.Snapshots);

        // AddSnapshot rejects invalid extensions.
        Assert.Null(store.AddSnapshot(impId, 5, [1, 2, 3], "../../evil.txt"));
        Assert.Null(store.AddSnapshot(impId, 5, [1, 2, 3], ".exe"));
        Assert.Null(store.AddSnapshot(impId, 5, [1, 2, 3], ".png/../../x"));
        Assert.NotNull(store.AddSnapshot(impId, 5, [1, 2, 3], ".webp"));

        // Defense in depth: even if a tampered session.json already exists on disk with traversal/rooted FileName,
        // RemoveSnapshot must not delete outsideFile and MergeSessions must not copy outsideFile.
        var tamperedId1 = "tampered-1";
        var tamperedId2 = "tampered-2";
        var t0 = new DateTime(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);
        var tampered1 = MakeCompletedSession(tamperedId1, t0, "part one");
        tampered1.Snapshots =
        [
            new MeetingSnapshot { Id = "rel", T = 1, FileName = "../../../outside-secret.png" },
            new MeetingSnapshot { Id = "abs", T = 2, FileName = outsideFile },
        ];
        var tampered2 = MakeCompletedSession(tamperedId2, t0.AddMinutes(10), "part two");
        tampered2.Snapshots = [new MeetingSnapshot { Id = "abs2", T = 3, FileName = outsideFile }];

        Directory.CreateDirectory(Path.Combine(storeRoot, tamperedId1));
        Directory.CreateDirectory(Path.Combine(storeRoot, tamperedId2));
        File.WriteAllText(Path.Combine(storeRoot, tamperedId1, "session.json"), JsonSerializer.Serialize(tampered1, Json.Options));
        File.WriteAllText(Path.Combine(storeRoot, tamperedId2, "session.json"), JsonSerializer.Serialize(tampered2, Json.Options));

        var reloaded = new SessionStore(storeRoot);
        reloaded.RemoveSnapshot(tamperedId1, "rel");
        Assert.True(File.Exists(outsideFile));

        var merged = reloaded.MergeSessions([tamperedId1, tamperedId2], "merged");
        Assert.True(File.Exists(outsideFile));
        Assert.Null(merged.Snapshots);
        Assert.False(Directory.Exists(Path.Combine(reloaded.Folder(merged.Id), "snapshots")));
    }

    // ── #2 [P0] Strict ID validation in Folder / UpsertSynced / DeleteSynced ──

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData(".. ")]
    [InlineData("../other")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("")]
    public void SessionIdValidation_RejectsTraversalAndLeavesParentIntact(string badId)
    {
        var profile = SubDir("profile-id-test");
        var sentinel = Path.Combine(profile, "settings.json");
        File.WriteAllText(sentinel, "{\"keep\":true}");
        var sessionsDir = Path.Combine(profile, "Sessions");
        var store = new SessionStore(sessionsDir);

        Assert.Throws<ArgumentException>(() => store.Folder(badId));

        var malicious = MakeCompletedSession(badId);
        Assert.False(store.UpsertSynced(malicious));
        Assert.False(store.DeleteSynced(badId));
        Assert.True(File.Exists(sentinel));
        Assert.Equal("{\"keep\":true}", File.ReadAllText(sentinel));
    }

    // ── #3 [P1] Zip bomb & JSON byte cap in SessionPackage ──

    [Fact]
    public void SessionPackage_RejectsTooManyZipEntries()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < SessionPackage.MaxZipEntries + 1; i++)
                zip.CreateEntry($"e{i}.txt");
        }
        ms.Position = 0;
        Assert.Throws<InvalidDataException>(() => SessionPackage.ReadZip(ms));
    }

    [Fact]
    public void SessionPackage_RejectsZipBombWithoutFullAllocation()
    {
        // Build a highly compressed zip whose session.json decompresses past 64 MB.
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("session.json", CompressionLevel.Fastest);
            using var s = entry.Open();
            var spaces = new byte[64 * 1024];
            Array.Fill(spaces, (byte)' ');
            for (var i = 0; i < 1025; i++) // 64 MB + 64 KB
                s.Write(spaces, 0, spaces.Length);
            s.Write("{}"u8);
        }
        ms.Position = 0;
        Assert.Throws<InvalidDataException>(() => SessionPackage.ReadZip(ms));
    }

    private sealed class RepeatingSpaceStream(long totalBytes) : Stream
    {
        private long pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            var rem = totalBytes - pos;
            if (rem <= 0) return 0;
            var n = (int)Math.Min(count, rem);
            Array.Fill(buffer, (byte)' ', offset, n);
            pos += n;
            return n;
        }
    }

    [Fact]
    public void SessionPackage_ReadJsonCapsNonSeekableStreamAt64MB()
    {
        using var stream = new RepeatingSpaceStream(SessionPackage.MaxSessionJsonBytes + 1024);
        Assert.Throws<InvalidDataException>(() => SessionPackage.ReadJson(stream));
    }

    // ── #10 [P1] SaveSnapshot retry, fail-closed VoiceLibrary & Glossary, atomic NoteTemplates ──

    [Fact]
    public void SaveSnapshot_ReaddsDirtyAndFlushesAfterTransientLock()
    {
        var dir = SubDir("save-retry");
        var store = new SessionStore(dir);
        var s = store.Begin();
        store.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "initial" }));
        store.End();

        var sessionFile = Path.Combine(store.Folder(s.Id), "session.json");
        using (new FileStream(sessionFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store.Mutate(s.Id, x => x.Title = "Updated After Lock");
            store.SaveNow(s.Id); // Fails due to lock; id must remain dirty!
        }

        // Now unlocked: Flush must persist the pending update.
        store.Flush();

        var reloaded = new SessionStore(dir);
        Assert.Equal("Updated After Lock", reloaded.Snapshot(s.Id)!.Title);
    }

    [Fact]
    public void VoiceLibrary_FailClosedOnCorruptFileAndHandlesNullEmbedding()
    {
        var corruptPath = Path.Combine(tempDir, "voice-corrupt.json");
        File.WriteAllText(corruptPath, "{not valid json");
        var lib = new VoiceLibrary(corruptPath);
        Assert.Equal(0, lib.Count);
        Assert.Null(lib.Enroll("Alice", [1f, 0f, 0f]));
        Assert.Throws<IOException>(() => lib.ApplySynced([new VoiceProfile { Id = "v1", Name = "Alice", Embedding = [1f, 0f] }]));
        Assert.Equal("{not valid json", File.ReadAllText(corruptPath));

        // Null embedding in valid JSON array must not throw NullReferenceException.
        var nullEmbPath = Path.Combine(tempDir, "voice-null-emb.json");
        File.WriteAllText(nullEmbPath, """[{"id":"v1","name":"Bad","embedding":null},{"id":"v2","name":"Good","embedding":[1,0]}]""");
        var lib2 = new VoiceLibrary(nullEmbPath);
        var single = Assert.Single(lib2.Profiles);
        Assert.Equal("Good", single.Name);
    }

    [Fact]
    public void Glossary_FailClosedOnCorruptFile()
    {
        var corruptPath = Path.Combine(tempDir, "glossary-corrupt.json");
        File.WriteAllText(corruptPath, "{corrupt glossary");
        var g = new Glossary(corruptPath);
        Assert.Empty(g.Terms);
        g.Save(new GlossaryTerm { Text = "网关" });
        g.Learn("压测", ["亚测"]);
        var (added, updated) = g.Import("测试\t策试");
        Assert.Equal((0, 0), (added, updated));
        g.ApplySynced([new GlossaryTerm { Text = "同步" }], new Dictionary<string, List<string>>());
        Assert.Equal("{corrupt glossary", File.ReadAllText(corruptPath));
    }

    [Fact]
    public void NoteTemplates_SaveMineWritesAtomicallyWithoutTempResidue()
    {
        var dir = SubDir("templates-atomic");
        var path = Path.Combine(dir, "templates.json");
        var mine = new List<NoteTemplate> { NoteTemplates.Find("retro", []).CopyAsMine("我的复盘") };
        NoteTemplates.SaveMine(mine, path);

        Assert.True(File.Exists(path));
        Assert.Single(Directory.GetFiles(dir)); // No leftover .tmp files
        var parsed = JsonSerializer.Deserialize<List<NoteTemplate>>(File.ReadAllText(path), Json.Options);
        Assert.Single(parsed!);
        Assert.Equal("我的复盘", parsed![0].Name);
    }

    // ── #11 [P1] MergeSessions cleanup on failure & concurrent SaveNow safety ──

    [Fact]
    public void MergeSessions_CleansUpOrphanFolderWhenCoachHistoryFails()
    {
        var dir = SubDir("merge-cleanup");
        var store = new SessionStore(dir);
        var t0 = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);

        var s1 = store.Begin();
        store.Mutate(s1.Id, x => { x.StartedAt = t0; x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "one" }); });
        store.End(t0.AddMinutes(2));

        var s2 = store.Begin();
        store.Mutate(s2.Id, x => { x.StartedAt = t0.AddMinutes(5); x.Lines.Add(new TranscriptLine { Id = "l2", T = 1, Src = "two" }); });
        store.End(t0.AddMinutes(7));

        // Corrupt coach-history.jsonl in s1 so MergeCoachHistory throws IOException.
        File.WriteAllText(Path.Combine(store.Folder(s1.Id), "coach-history.jsonl"), "{corrupt-json-line");

        Assert.Throws<IOException>(() => store.MergeSessions([s1.Id, s2.Id], "should fail"));

        // Source sessions remain intact and no orphan merged folder is left behind.
        Assert.NotNull(store.Get(s1.Id));
        Assert.NotNull(store.Get(s2.Id));
        var dirs = Directory.GetDirectories(dir).Select(Path.GetFileName).Order().ToArray();
        Assert.Equal(new[] { s1.Id, s2.Id }.Order().ToArray(), dirs);
    }

    [Fact]
    public async Task MergeSessions_ConcurrentSaveNowDoesNotResurrectDeletedFolder()
    {
        var dir = SubDir("merge-race");
        var store = new SessionStore(dir);
        var t0 = new DateTime(2026, 12, 12, 11, 0, 0, DateTimeKind.Utc);

        var s1 = store.Begin();
        store.Mutate(s1.Id, x => { x.StartedAt = t0; x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "one" }); });
        store.End(t0.AddMinutes(2));

        var s2 = store.Begin();
        store.Mutate(s2.Id, x => { x.StartedAt = t0.AddMinutes(5); x.Lines.Add(new TranscriptLine { Id = "l2", T = 1, Src = "two" }); });
        store.End(t0.AddMinutes(7));

        using var cts = new CancellationTokenSource();
        var saver = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                store.SaveNow(s1.Id);
                store.SaveNow(s2.Id);
            }
        });

        var merged = store.MergeSessions([s1.Id, s2.Id], "merged");
        cts.Cancel();
        await saver;

        Assert.False(Directory.Exists(Path.Combine(dir, s1.Id)));
        Assert.False(Directory.Exists(Path.Combine(dir, s2.Id)));
        Assert.True(Directory.Exists(store.Folder(merged.Id)));
    }

    // ── #12 [P1] LanReceiver bounded concurrent handling & disposal safety ──

    [Fact]
    public async Task LanReceiver_StalledSocketDoesNotBlockPairedFetchAndDisposesCleanly()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;

        var lanDir = SubDir("lan-concurrency");
        var queue = new RecordingInbox(Path.Combine(lanDir, "queue"));
        var staging = SubDir("lan-staging");
        var identity = LanReceiver.CreateIdentity();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        LanReceiver receiver = new(IPAddress.Loopback, 0, identity, token, _ => Task.FromResult(false), _ => true, queue, staging);
        var peer = receiver.Invite() with { Token = token };

        // Open a stalled TCP connection that never performs a TLS handshake.
        using var stalled = new TcpClient();
        await stalled.ConnectAsync(IPAddress.Loopback, receiver.Port, ct);

        // Give the server a moment to accept the stalled socket, then verify a paired client completes immediately.
        await Task.Delay(50, ct);
        var sw = Stopwatch.StartNew();
        var recId = Guid.NewGuid();
        var fakeHash = new string('A', 64);
        var (result, rev) = await peer.FetchAsync(recId, fakeHash, null, ct);
        sw.Stop();

        Assert.NotNull(result);
        Assert.Null(result!.Meeting);
        Assert.Equal(64, rev.Length);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"FetchAsync took {sw.Elapsed.TotalSeconds:F2}s (blocked by stalled socket)");

        receiver.Dispose();
        await receiver.Completion.WaitAsync(ct);
        Assert.Throws<ObjectDisposedException>(() => receiver.Invite());
    }

    // ── #13 [P1] WordExport XML 1.0 sanitization & NotesBatch trailing lone surrogate ──

    [Fact]
    public void WordExport_SanitizesIllegalXmlControlCharsAndLoneSurrogates()
    {
        var session = MakeCompletedSession("word-xml");
        session.Title = "Title\0With\u000BControl\u000CChars\u001F\uD800And🚀";
        session.Lines[0].Src = "Line\0with\u0001bad\u0008chars\uDC00 and emoji 🎉";
        session.Notes = new MeetingNotes
        {
            Title = "Notes\0Title",
            Summary = "Summary\u000Btext\uD800end",
            Todos = [new NoteItem { Text = "Do\u001Ftask", Owner = "Bob\0", Due = "2026-12-31\u000C" }],
        };

        var docxBytes = WordExport.Create(session);
        using var ms = new MemoryStream(docxBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var docEntry = zip.GetEntry("word/document.xml")!;
        using var docStream = docEntry.Open();
        var xdoc = XDocument.Load(docStream); // Must parse strictly as valid XML 1.0!
        var allText = xdoc.Root!.Value;
        Assert.Contains("TitleWithControlCharsAnd🚀", allText, StringComparison.Ordinal);
        Assert.Contains("Linewithbadchars and emoji 🎉", allText, StringComparison.Ordinal);
        Assert.Contains("Summarytextend", allText, StringComparison.Ordinal);
        Assert.DoesNotContain('\0', allText);
        Assert.DoesNotContain('\u000B', allText);
        Assert.DoesNotContain('\u000C', allText);
        Assert.DoesNotContain('\u001F', allText);
    }

    [Fact]
    public async Task NotesBatch_TrailingLoneHighSurrogateInPriorNotesTerminatesCleanly()
    {
        var prior = new MeetingNotes { Summary = "prior summary\uD800" };
        var lines = new List<TranscriptLine>
        {
            new() { Id = "1", T = 1, Speaker = "them", Src = "今天确定发布时间。" },
        };
        var template = NoteTemplates.BuiltIn[0];
        var reply = """{"title":"发布","summary":"今天确定发布时间。","topics":[],"conclusions":[],"todos":[],"terms":[]}""";

        var task = NotesBatch.Generate(
            lines,
            "Simplified Chinese",
            null,
            template,
            new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc),
            _ => Task.FromResult(reply),
            previous: prior);

        var notes = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("发布", notes.Summary);
    }

    // ── #14 [P1] GlossaryAiCheck.Accept, MeetingVoices.AverageLink, Rediarizer.Map ──

    [Fact]
    public void GlossaryAiCheck_AcceptDoesNotThrowOutOfRangeOnMultipleDiffsInOneTerm()
    {
        var res = GlossaryAiCheck.Accept("x", "axb", ["axb"]);
        Assert.Null(res);
    }

    [Fact]
    public void MeetingVoices_HandlesNonFiniteVectorsWithoutCrashing()
    {
        var groups = MeetingVoices.AverageLink([[float.NaN, 0f], [1f, 0f], [float.PositiveInfinity, 1f]], 0.5f);
        Assert.Equal(3, groups.Length);

        var voices = MeetingVoices.Group([
            ([float.NaN, 1f], 12.0),
            ([1f, 0f], 12.0),
            ([0f, float.NegativeInfinity], 12.0),
        ]);
        Assert.Equal(1, voices.Known);
        Assert.Null(voices.Closest([float.NaN, 0f]));
        Assert.Equal(0, voices.Closest([1f, 0f]));
    }

    [Fact]
    public void Rediarizer_MapHandlesEmptyLinesWithoutThrowing()
    {
        var res = Rediarizer.Map([(0f, 3f, 0), (3f, 6f, 1)], []);
        Assert.Empty(res.Voices);
        Assert.Equal(0, res.Speakers);
        Assert.Equal(0, res.Changed);
    }

    // ── #15 [P2] TermFixer/Pinyin, FormatNotes, LocalSearch/SessionSearch perf & equivalence ──

    [Fact]
    public void TermFixer_LargeTranscriptPerformanceAndEquivalence()
    {
        var terms = new List<GlossaryTerm>
        {
            new() { Text = "伊丽静", Misheard = ["毕丽静"] },
            new() { Text = "帆船赛" },
            new() { Text = "网关" },
            new() { Text = "Kubernetes", Misheard = ["酷伯奈提斯"] },
        };
        for (var i = 0; i < 25; i++)
            terms.Add(new GlossaryTerm { Text = $"专有词{i}" });

        var fixer = new TermFixer(terms);
        var chunk = "今天大家一起讨论系统架构和kubernetes部署计划，毕丽静提到犯船赛和网管配置需要周末前完成。";
        var sb = new StringBuilder(52000);
        while (sb.Length < 50000) sb.Append(chunk);
        var transcript = sb.ToString();

        var sw = Stopwatch.StartNew();
        var (fixedText, fixes) = fixer.Fix(transcript);
        var suspects = fixer.Suspects(transcript);
        sw.Stop();

        Assert.Contains("Kubernetes", fixedText);
        Assert.Contains("伊丽静", fixedText);
        Assert.Contains("帆船赛", fixedText);
        Assert.Contains("网关", fixedText);
        Assert.True(fixes.Count > 100);
        Assert.NotNull(suspects);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"TermFixer took {sw.Elapsed.TotalMilliseconds:F0} ms on 50k chars");
    }

    [Fact]
    public void LocalSearchAndSessionSearch_200SessionsFastAndAccurate()
    {
        var dir = SubDir("search-200");
        var store = new SessionStore(dir);
        var t0 = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var vec = new float[192];
        vec[0] = 1f;

        for (var i = 0; i < 200; i++)
        {
            var s = MakeCompletedSession($"m-{i:D3}", t0.AddHours(i), $"这是第 {i} 场常规讨论会议的内容，记录架构与进度。");
            s.Lines.Add(new TranscriptLine { Id = $"l2-{i}", T = 5, Speaker = "them", Voice = 0, Src = "第二句实质发言内容。" });
            s.VoiceNames = new() { ["0"] = i == 137 ? "张伟明" : "普通发言人" };
            s.VoiceVectors = new() { ["0"] = (float[])vec.Clone() };
            s.Notes = new MeetingNotes
            {
                Title = $"会议纪要 {i}",
                Summary = "发言人1 汇报了本周核心进展。",
                Todos = [new NoteItem { Text = "发言人1 跟进测试", Owner = "发言人1" }],
            };
            Assert.True(store.UpsertSynced(s));
        }

        // Verify FormatNotes does not mutate original notes.
        var target = store.Snapshot("m-137")!;
        var formatted = SpeakerLabels.FormatNotes(target.Notes!, SpeakerLabels.Names(target), SpeakerDisplayMode.Name);
        Assert.Contains("张伟明", formatted.Summary);
        Assert.Contains("发言人1", target.Notes!.Summary);

        var sw = Stopwatch.StartNew();
        var hits = LocalSearch.Find(store, [], "张伟明");
        sw.Stop();

        var hit = Assert.Single(hits);
        Assert.Equal("m-137", hit.MeetingId);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"LocalSearch over 200 sessions took {sw.Elapsed.TotalMilliseconds:F0} ms");
    }

    // ── #17 [P2] CoachJournal missing session directory ──

    [Fact]
    public void CoachJournal_MissingSessionDirectoryIsNotPartialAndWritesCleanly()
    {
        var dir = SubDir("coach-missing-dir");
        var store = new SessionStore(dir);
        var s = store.Begin();
        store.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine { Id = "l1", T = 5, Src = "确认发布时间" }));
        store.End();

        // Remove the session directory on disk while session exists in memory.
        Directory.Delete(store.Folder(s.Id), true);
        Assert.False(Directory.Exists(store.Folder(s.Id)));

        var history = store.GetCoachHistory(s.Id);
        Assert.False(history.Partial);
        Assert.Empty(history.Entries);

        store.RecordCoach(s.Id, new CoachBrief("发布时间", "需求", "风险", "回应", "追问", "确认发布时间", 5));
        var after = store.GetCoachHistory(s.Id);
        Assert.False(after.Partial);
        Assert.False(after.Pending);
        var entry = Assert.Single(after.Entries);
        Assert.True(store.SetCoachFavorite(s.Id, entry.Id, true));
    }

    // ── #18 [P2] RecordingInbox & TodoCenter.EscapeIcs ──

    [Theory]
    [InlineData("""{"Folder":null,"Paused":false,"Seen":{},"Items":null,"PhoneIds":{}}""")]
    [InlineData("""{"Folder":null,"Paused":false,"Seen":null,"Items":[],"PhoneIds":{}}""")]
    [InlineData("""{"Folder":null,"Paused":false,"Seen":{},"Items":[],"PhoneIds":null}""")]
    public void RecordingInbox_RejectsNullCollectionsWithInvalidDataException(string json)
    {
        var dir = SubDir("inbox-null-" + Guid.NewGuid().ToString("N")[..6]);
        File.WriteAllText(Path.Combine(dir, "queue.json"), json);
        Assert.Throws<InvalidDataException>(() => new RecordingInbox(dir));
    }

    [Fact]
    public async Task RecordingInbox_TrimsRootTrailingSlashAndReturnsUpdatedShownItem()
    {
        var dir = SubDir("inbox-slash");
        var rootWithSlash = dir + Path.DirectorySeparatorChar;
        var inbox = new RecordingInbox(rootWithSlash);

        // Watching root (with or without trailing slash) must be rejected.
        Assert.Throws<IOException>(() => inbox.Watch(dir));
        Assert.Throws<IOException>(() => inbox.Watch(rootWithSlash));

        // Add -> mark Complete -> Remove (clears Title) -> re-add same file -> must return updated Title (shown).
        var audio = Path.Combine(tempDir, "sample-audio.wav");
        File.WriteAllBytes(audio, "RIFF1234WAVEfmt data1234567890"u8.ToArray());

        var first = await inbox.AddAsync(audio);
        inbox.Change(first.Id, InboxState.Complete);
        inbox.Remove(first.Id);
        Assert.Equal("", inbox.Items.Single().Title);

        var readded = await inbox.AddAsync(audio);
        Assert.Equal(first.Id, readded.Id);
        Assert.Equal("sample-audio", readded.Title);
    }

    [Fact]
    public void TodoCenter_ExportIcsEscapesBareCarriageReturns()
    {
        var entry = new TodoEntry(
            "s1",
            "评审会\r标题",
            new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc),
            null,
            "",
            "第一行\r第二行\n第三行\r\n第四行",
            "张三\rA",
            "12月15日",
            new DateTime(2026, 12, 15),
            false,
            10);

        var ics = TodoCenter.ExportIcs([entry]);
        // Split strictly on CRLF: no individual ICS content line may contain a bare \r or \n.
        var lines = ics.Split("\r\n");
        foreach (var line in lines)
        {
            Assert.DoesNotContain('\r', line);
            Assert.DoesNotContain('\n', line);
        }
        Assert.Contains(@"第一行\n第二行\n第三行\n第四行", ics);
    }

    // ── #19a [P2] ResearchBook concurrent writes ──

    [Fact]
    public async Task ResearchBook_ConcurrentConfirmsPreserveAllActionsWithoutTempResidue()
    {
        var dir = SubDir("research-concurrent");
        var book = new ResearchBook(dir);
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

        var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
            book.Confirm(null, $"Action {i}", "Owner", "2026-12-20", ActionState.Open, [$"key-{i}"], now))).ToArray();

        await Task.WhenAll(tasks);

        var data = book.Read();
        Assert.Equal(16, data.Actions.Length);
        Assert.Single(Directory.GetFiles(dir)); // Only research.json, no .tmp residue
    }
}
