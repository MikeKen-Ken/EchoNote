using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flora.Audio;
using Flora.Speech;
using Xunit;

namespace Flora.Tests;

[Collection("ProjectMemory")]
public sealed class Wave1StoragePerfTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("flora-w1-sp-").FullName;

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
    // 1. SessionStore parallel FileStream load, index.json & O(1) summary cache
    // =========================================================================

    [Fact]
    public void SessionStore_ParallelLoadAndIndexJson_ReconcilesDiskChangesAndSeedsSummaryCache()
    {
        var dir = SubDir("parallel-index");
        var store = new SessionStore(dir);
        var t0 = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
        var ids = new List<string>();

        for (var i = 0; i < 16; i++)
        {
            var s = store.Begin();
            store.Mutate(s.Id, x =>
            {
                x.StartedAt = t0.AddHours(i);
                x.Title = $"周例会 #{i:D2}";
                x.Renamed = true;
                x.Lines.Add(new TranscriptLine { Id = "l1", T = 2, Speaker = "them", Voice = 0, Src = "发言人确认本周发布计划与里程碑" });
                x.Lines.Add(new TranscriptLine { Id = "l2", T = 8, Speaker = "them", Voice = 0, Src = "第二句实质发言内容用于计数" });
                x.Lines.Add(new TranscriptLine { Id = "l3", T = 14, Speaker = "them", Voice = 1, Src = "另一个人提出性能测试方案" });
                x.Lines.Add(new TranscriptLine { Id = "l4", T = 20, Speaker = "them", Voice = 1, Src = "另一位发言人的第二句完整发言" });
                x.VoiceNames = new() { ["0"] = "张明", ["1"] = "Alex" };
                x.Notes = new MeetingNotes
                {
                    Title = $"评审 #{i}",
                    Summary = "张明（发言人 1）与发言人 2 对齐了发布节点，Alex (Speaker 2) 负责压测。",
                };
            });
            store.End(t0.AddHours(i).AddMinutes(10));
            ids.Add(s.Id);
        }

        // Persist lightweight index.json and verify fast TryReadIndex matches GetSummaries().
        store.SaveIndex();
        Assert.True(File.Exists(Path.Combine(dir, "index.json")));
        var indexed = SessionStore.TryReadIndex(dir);
        Assert.NotNull(indexed);
        Assert.Equal(16, indexed!.Count);
        var expectedSummaries = store.GetSummaries();
        for (var i = 0; i < expectedSummaries.Count; i++)
        {
            Assert.Equal(expectedSummaries[i].Id, indexed[i].Id);
            Assert.Equal(expectedSummaries[i].SpeakerCount, indexed[i].SpeakerCount);
            Assert.Equal(expectedSummaries[i].Preview, indexed[i].Preview);
            Assert.Equal(2, indexed[i].SpeakerCount);
            Assert.Equal("张明与Alex 对齐了发布节点，Alex 负责压测。", indexed[i].Preview);
        }

        // Mutate disk externally behind index.json: delete ids[0], edit ids[1], add a brand-new session on disk.
        Directory.Delete(Path.Combine(dir, ids[0]), recursive: true);

        var modifiedPath = Path.Combine(dir, ids[1], "session.json");
        var modifiedObj = JsonSerializer.Deserialize<Session>(File.ReadAllText(modifiedPath), Json.Options)!;
        modifiedObj.Title = "磁盘外部更新后的标题";
        modifiedObj.Lines.Add(new TranscriptLine { Id = "l5", T = 30, Speaker = "me", Src = "外部新增的一句" });
        File.WriteAllText(modifiedPath, JsonSerializer.Serialize(modifiedObj, Json.Options));

        var addedId = "20261110-120000-abcd";
        var addedFolder = Path.Combine(dir, addedId);
        Directory.CreateDirectory(addedFolder);
        File.WriteAllText(Path.Combine(addedFolder, "session.json"), JsonSerializer.Serialize(new Session
        {
            Id = addedId,
            Title = "磁盘新增会议",
            Renamed = true,
            StartedAt = t0.AddDays(5),
            EndedAt = t0.AddDays(5).AddMinutes(15),
            Lines = [new TranscriptLine { Id = "a1", T = 1, Speaker = "them", Src = "新增会议首句" }],
        }, Json.Options));

        // Reopen: constructor must return immediately usable with full Lines & reconciled disk truth.
        var reloaded = new SessionStore(dir);
        Assert.Equal(16, reloaded.All.Count);
        Assert.Null(reloaded.Get(ids[0]));
        Assert.Equal("磁盘外部更新后的标题", reloaded.Get(ids[1])!.Title);
        Assert.Equal(5, reloaded.Get(ids[1])!.Lines.Count);
        Assert.Equal("磁盘外部更新后的标题", reloaded.GetSummary(ids[1])!.Title);
        Assert.NotNull(reloaded.Get(addedId));
        Assert.Equal("新增会议首句", reloaded.Get(addedId)!.Lines[0].Src);
        Assert.Equal("新增会议首句", reloaded.GetSummary(addedId)!.Preview);

        // Unchanged ended session returns identical cached SessionSummary reference on repeated GetSummary calls.
        var s2First = reloaded.GetSummary(ids[2]);
        var s2Second = reloaded.GetSummary(ids[2]);
        Assert.Same(s2First, s2Second);

        // Mutating voice name invalidates cached summary immediately.
        reloaded.SetVoiceName(ids[2], 0, "李华");
        var s2After = reloaded.GetSummary(ids[2]);
        Assert.NotSame(s2First, s2After);
        Assert.Contains("李华", s2After!.Preview);
    }

    [Fact]
    public void SessionStore_GetSummary_RefreshesLiveDurationWhileCachingStaticFields()
    {
        var store = new SessionStore(SubDir("live-summary"));
        var s = store.Begin();
        store.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Speaker = "them", Src = "正在开会" }));

        var first = store.GetSummary(s.Id)!;
        Thread.Sleep(30);
        var second = store.GetSummary(s.Id)!;

        Assert.Equal(first.Preview, second.Preview);
        Assert.True(second.Duration >= first.Duration);
        store.End();

        var ended1 = store.GetSummary(s.Id)!;
        var ended2 = store.GetSummary(s.Id)!;
        Assert.Same(ended1, ended2);
    }

    [Fact]
    public void AudioArchive_PruneExpired_SkipsSessionsWithoutHasAudioFlag()
    {
        var store = new SessionStore(SubDir("prune-skip"));
        var sNoFlag = store.Begin();
        store.Mutate(sNoFlag.Id, x => x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "no audio flag" }));
        store.End();

        var sWithFlag = store.Begin();
        store.Mutate(sWithFlag.Id, x => x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "has audio flag" }));
        store.End();

        var wavNoFlag = Path.Combine(store.SessionFolder(sNoFlag.Id), "audio.wav");
        var wavWithFlag = Path.Combine(store.SessionFolder(sWithFlag.Id), "audio.wav");
        using (var w = new Pcm16WavWriter(wavNoFlag, 16000)) w.Write(Enumerable.Repeat(0.2f, 800).ToArray());
        using (var w = new Pcm16WavWriter(wavWithFlag, 16000)) w.Write(Enumerable.Repeat(0.2f, 800).ToArray());
        store.SetHasAudio(sWithFlag.Id, true);

        var oldDate = DateTime.UtcNow.AddDays(-60);
        File.SetLastWriteTimeUtc(wavNoFlag, oldDate);
        File.SetLastWriteTimeUtc(wavWithFlag, oldDate);

        var pruned = AudioArchive.PruneExpired(store, retentionDays: 30);
        Assert.Equal(1, pruned);
        Assert.True(File.Exists(wavNoFlag));
        Assert.False(File.Exists(wavWithFlag));
        Assert.False(store.Get(sWithFlag.Id)!.HasAudio);
    }

    // =========================================================================
    // 2. SessionSearch & LocalSearch formatted-notes cache + fast matching
    // =========================================================================

    [Fact]
    public void SessionSearchAndLocalSearch_CacheFormattedNotesAndInvalidateOnChanges()
    {
        var dir = SubDir("fast-search");
        var store = new SessionStore(dir);
        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.Title = "架构对齐会";
            x.Renamed = true;
            x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Speaker = "them", Voice = 0, Src = "这是第一句实质中文发言内容", Dst = "First substantive line" });
            x.Lines.Add(new TranscriptLine { Id = "l2", T = 5, Speaker = "them", Voice = 0, Src = "这是第二句实质中文发言内容" });
            x.VoiceNames = new() { ["0"] = "王芳" };
            x.UserNotes = "个人备忘：确认灰度发布窗口";
            x.Notes = new MeetingNotes
            {
                Title = "发言人 1 主持评审",
                Summary = "发言人 1 确认了压测指标。",
                Topics =
                [
                    new NoteTopic
                    {
                        Title = "冷启动优化",
                        Summary = "发言人1 提出并行流式反序列化",
                        Points = ["消除锁内 Regex 编译"],
                        Fishbone = new Fishbone
                        {
                            Question = "为何卡顿",
                            Branches = [new FishboneBranch { Label = "存储", Detail = "同步 ReadAllText" }],
                        },
                    },
                ],
                Todos = [new NoteItem { Text = "补齐 WAL 单测", Owner = "发言人 1", Due = "2026-12-30" }],
                Terms = [new NoteTerm { Name = "EchoNote", Note = "发言人1 推荐的客户端", Heard = ["艾克诺特"] }],
            };
        });
        store.End();

        var live = store.Get(s.Id)!;
        // First call populates cache; subsequent calls hit cache.
        Assert.True(SessionSearch.Matches(live, "王芳"));
        Assert.False(SessionSearch.Matches(live, "发言人 1"));
        Assert.False(SessionSearch.Matches(live, "发言人1"));
        Assert.True(SessionSearch.Matches(live, "并行流式反序列化"));
        Assert.True(SessionSearch.Matches(live, "ReadAllText"));
        Assert.True(SessionSearch.Matches(live, "艾克诺特"));
        Assert.True(SessionSearch.Matches(live, "王")); // 1-char query bypasses bigram filter safely
        Assert.False(SessionSearch.Matches(live, "完全不存在的词999"));

        // LocalSearch hits UserNotes, formatted notes, transcript Dst, and WeChat messages accurately.
        var wx = new[] { new WeChatMessage("2026-12-01 10:00:00", "张明", "收到压测报告") { Chat = "研发群" } };
        Assert.Single(LocalSearch.Find(store, wx, "灰度发布窗口"));
        Assert.Single(LocalSearch.Find(store, wx, "王芳"));
        Assert.Single(LocalSearch.Find(store, wx, "substantive"));
        Assert.Single(LocalSearch.Find(store, wx, "张明"));
        Assert.Empty(LocalSearch.Find(store, wx, "不存在XYZ"));

        // Renaming speaker invalidates formatted-notes cache cleanly.
        store.SetVoiceName(s.Id, 0, "陈强");
        Assert.True(SessionSearch.Matches(live, "陈强"));
        Assert.False(SessionSearch.Matches(live, "王芳"));
        Assert.Single(LocalSearch.Find(store, wx, "陈强"));
        Assert.Empty(LocalSearch.Find(store, wx, "王芳"));
    }

    // =========================================================================
    // 3. Upsert/Patch WAL (lines.wal.jsonl), crash replay, auto-checkpoint, SaveFailed
    // =========================================================================

    [Fact]
    public void SessionStore_WalReplaysUpsertPatchDeleteVoiceMergeAfterCrashAndSkipsTruncatedTail()
    {
        var dir = SubDir("wal-crash");
        var store = new SessionStore(dir) { WalCheckpointThreshold = 100 };
        var s = store.Begin();
        var id = s.Id;
        var folder = store.Folder(id);
        var sessionFile = Path.Combine(folder, "session.json");
        var walFile = Path.Combine(folder, "lines.wal.jsonl");

        // Perform live WAL operations BEFORE any session.json exists on disk.
        Assert.True(store.UpsertLine(id, new TranscriptLine
        {
            Id = "l1", T = 1.0, End = 3.0, Speaker = "them", Voice = 0,
            Src = "初始一句", SrcLang = "zh", DstLang = "en", ViaMicrophone = true,
        }));
        Assert.True(store.UpsertLine(id, new TranscriptLine
        {
            Id = "l2", T = 4.0, End = 6.0, Speaker = "them", Voice = 1,
            Src = "第二句内容", SrcLang = "zh", DstLang = "en",
        }));
        Assert.True(store.UpsertLine(id, new TranscriptLine
        {
            Id = "l3", T = 7.0, End = 9.0, Speaker = "them", Voice = 1,
            Src = "稍后删除的一句", SrcLang = "zh", DstLang = "en",
        }));

        // Patch l1 with translation, appended text, glossary fix, and star.
        Assert.True(store.PatchLine(id, "l1", _ => new SessionStore.WalLinePatch(
            Src: "初始一句（已修正）",
            Dst: "Initial sentence (fixed)",
            End: 3.5,
            Fixes: [new LineFix { From = "初使", To = "初始" }],
            Starred: true)));

        // Delete l3 via WAL and merge voice 1 into voice 0 via WAL.
        Assert.True(store.DeleteLineWal(id, "l3"));
        Assert.True(store.MergeVoiceWal(id, 1, 0));

        // session.json was NOT rewritten on every op; small WAL holds all durable records.
        Assert.False(File.Exists(sessionFile));
        Assert.True(File.Exists(walFile));
        Assert.True(new FileInfo(walFile).Length < 4096);

        // Simulate abrupt crash leaving a truncated partial JSON line at WAL tail.
        File.AppendAllText(walFile, "{\"op\":\"upsert\",\"lineId\":\"broken-tail");

        // Reopen store without calling End() or SaveNow(): WAL must recover full state and compact.
        var recoveredStore = new SessionStore(dir);
        var recovered = recoveredStore.Get(id);
        Assert.NotNull(recovered);
        Assert.Equal(2, recovered!.Lines.Count);

        var r1 = recovered.Lines[0];
        Assert.Equal("l1", r1.Id);
        Assert.Equal("初始一句（已修正）", r1.Src);
        Assert.Equal("Initial sentence (fixed)", r1.Dst);
        Assert.Equal(3.5, r1.End);
        Assert.True(r1.ViaMicrophone);
        Assert.True(r1.Starred);
        Assert.Single(r1.Fixes!);

        var r2 = recovered.Lines[1];
        Assert.Equal("l2", r2.Id);
        Assert.Equal(0, r2.Voice); // Merged from 1 -> 0 via voiceMerge WAL op!

        Assert.True(recovered.DeletedLines?.ContainsKey("l3") == true);

        // Crash recovery self-healed by compacting WAL into session.json and deleting lines.wal.jsonl.
        Assert.True(File.Exists(sessionFile));
        Assert.False(File.Exists(walFile));
    }

    [Fact]
    public void SessionStore_WalAutoCheckpointsAtThresholdAndCleansUpOnEnd()
    {
        var dir = SubDir("wal-checkpoint");
        var store = new SessionStore(dir) { WalCheckpointThreshold = 5 };
        var s = store.Begin();
        var id = s.Id;
        var walFile = Path.Combine(store.Folder(id), "lines.wal.jsonl");
        var sessionFile = Path.Combine(store.Folder(id), "session.json");

        for (var i = 1; i <= 4; i++)
            Assert.True(store.UpsertLine(id, new TranscriptLine { Id = $"l{i}", T = i, Src = $"line {i}" }));

        Assert.True(File.Exists(walFile));
        Assert.False(File.Exists(sessionFile));

        // 5th WAL op triggers automatic atomic checkpoint and cleans up WAL.
        Assert.True(store.UpsertLine(id, new TranscriptLine { Id = "l5", T = 5, Src = "line 5" }));
        Assert.False(File.Exists(walFile));
        Assert.True(File.Exists(sessionFile));

        // Additional WAL op before End() gets compacted cleanly by End().
        Assert.True(store.UpsertLine(id, new TranscriptLine { Id = "l6", T = 6, Src = "line 6" }));
        Assert.True(File.Exists(walFile));
        store.End();
        Assert.False(File.Exists(walFile));

        var reopened = new SessionStore(dir);
        Assert.Equal(6, reopened.Get(id)!.Lines.Count);
    }

    [Fact]
    public void SessionStore_SaveFailed_ReportsErrorAndRecoversWhenPathUnblocked()
    {
        var dir = SubDir("save-failed");
        var store = new SessionStore(dir);
        var s = store.Begin();
        store.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "hello" }));

        // Block session.json.tmp with a directory to force a deterministic IO/UnauthorizedAccess failure.
        var blockerDir = Path.Combine(store.Folder(s.Id), "session.json.tmp");
        Directory.CreateDirectory(blockerDir);

        var failedEvents = new List<(string Id, Exception Ex)>();
        store.SaveFailed += (sid, ex) => failedEvents.Add((sid, ex));

        store.SaveNow(s.Id);
        Assert.Single(failedEvents);
        Assert.Equal(s.Id, failedEvents[0].Id);
        Assert.Equal(1, store.ConsecutiveSaveFailures);
        Assert.False(string.IsNullOrEmpty(store.LastSaveError));

        // Verify disk-full detector recognizes standard Windows and POSIX disk-full IOExceptions.
        Assert.True(SessionStore.IsDiskFull(new IOException("There is not enough space on the disk.", unchecked((int)0x80070070))));
        Assert.True(SessionStore.IsDiskFull(new IOException("No space left on device", 28)));
        Assert.False(SessionStore.IsDiskFull(new IOException("Sharing violation", unchecked((int)0x80070020))));

        // Unblock and verify clean recovery resets failure counters.
        Directory.Delete(blockerDir, recursive: true);
        store.SaveNow(s.Id);
        Assert.Equal(0, store.ConsecutiveSaveFailures);
        Assert.Null(store.LastSaveError);
        Assert.True(File.Exists(Path.Combine(store.Folder(s.Id), "session.json")));
    }

    [Fact]
    public async Task ProjectMemory_Mutate_RetriesTransientLockAndSucceeds()
    {
        var dir = SubDir("pm-retry");
        var lockPath = Path.Combine(dir, "project-memory.json.lock");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var locker = Task.Run(async () =>
        {
            using var fs = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            held.TrySetResult();
            await Task.Delay(120);
        });

        await held.Task;
        var db = new ProjectMemory(dir);
        var saved = db.Save("grp-1", MemoryKind.Decision, "并发重试保存成功", "meeting");
        await locker;

        Assert.Equal("并发重试保存成功", saved.Text);
        Assert.Single(new ProjectMemory(dir).Read("grp-1"));
    }

    // =========================================================================
    // 4. Pcm16WavWriter periodic header flush, odd-byte append, repair & orphan recovery
    // =========================================================================

    [Fact]
    public void Pcm16WavWriter_PeriodicFlush_OddByteAppend_RepairHeader_AndRecoverOrphans()
    {
        var dir = SubDir("wav-recovery");

        // 1. Periodic header flush updates RIFF/data sizes on disk once >= 160KB is written (before Dispose).
        var periodicPath = Path.Combine(dir, "periodic.wav");
        using (var writer = new Pcm16WavWriter(periodicPath, 16000))
        {
            var chunk = Enumerable.Repeat(0.25f, 80_000).ToArray(); // 160,000 bytes == 5s @ 16kHz
            writer.Write(chunk);
            Assert.True(writer.HeaderFlushCount >= 1);
            var (riff, data) = writer.ReadHeaderSizesForTest();
            Assert.Equal((uint)160_000, data);
            Assert.Equal((uint)160_036, riff);
        }

        // 2. Odd trailing byte (crash mid-sample) + zeroed header: append:true aligns cleanly instead of throwing.
        var oddPath = Path.Combine(dir, "odd-crash.wav");
        using (var w = new Pcm16WavWriter(oddPath, 16000))
            w.Write(Enumerable.Repeat(0.3f, 16_000).ToArray()); // 32,000 bytes = 1.0s
        // Corrupt header sizes to 0 (simulating pre-flush crash) and append 1 stray odd byte.
        using (var fs = new FileStream(oddPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Span<byte> zero = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(zero, 36);
            fs.Seek(4, SeekOrigin.Begin);
            fs.Write(zero);
            BinaryPrimitives.WriteUInt32LittleEndian(zero, 0);
            fs.Seek(40, SeekOrigin.Begin);
            fs.Write(zero);
            fs.Seek(0, SeekOrigin.End);
            fs.WriteByte(0x7F);
        }
        Assert.Equal(44 + 32_001, new FileInfo(oddPath).Length);

        using (var appendWriter = new Pcm16WavWriter(oddPath, 16000, append: true))
        {
            Assert.Equal(32_000, appendWriter.DataBytes);
            appendWriter.Write(Enumerable.Repeat(0.4f, 8_000).ToArray()); // +0.5s
        }
        using (var reader = new RecordingReader(oddPath))
            Assert.Equal(1.5, reader.Seconds, 3);

        // Incompatible non-WAV file MUST still throw InvalidDataException and remain untouched.
        var notWav = Path.Combine(dir, "not-a-wav.wav");
        var junk = Encoding.UTF8.GetBytes("NOT_A_RIFF_WAV_FILE_CONTENT_LONGER_THAN_44_BYTES_12345");
        File.WriteAllBytes(notWav, junk);
        Assert.Throws<InvalidDataException>(() => new Pcm16WavWriter(notWav, 16000, append: true));
        Assert.Equal(junk, File.ReadAllBytes(notWav));

        // 3. TryRepairHeader fixes zeroed RIFF/data header + trims odd byte in place.
        var repairPath = Path.Combine(dir, "repair.wav");
        using (var w = new Pcm16WavWriter(repairPath, 16000))
            w.Write(Enumerable.Repeat(0.2f, 16_000).ToArray());
        using (var fs = new FileStream(repairPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Span<byte> zero = stackalloc byte[4];
            fs.Seek(40, SeekOrigin.Begin);
            fs.Write(zero);
            fs.Seek(0, SeekOrigin.End);
            fs.WriteByte(0xAA);
        }
        Assert.True(Pcm16WavWriter.TryRepairHeader(repairPath));
        Assert.Equal(44 + 32_000, new FileInfo(repairPath).Length);
        using (var reader = new RecordingReader(repairPath))
            Assert.Equal(1.0, reader.Seconds, 3);

        // 4. RecoverOrphanRecordings rescues crashed desktop recordings & unfinalized session audio.wav.
        var storeDir = SubDir("orphan-store");
        var recDir = SubDir("orphan-recordings");
        var store = new SessionStore(storeDir);

        var sDesktop = store.Begin();
        store.Mutate(sDesktop.Id, x => x.Lines.Add(new TranscriptLine { Id = "d1", T = 1, Src = "桌面崩溃会议" }));
        store.End();

        var sMobile = store.Begin();
        store.Mutate(sMobile.Id, x => x.Lines.Add(new TranscriptLine { Id = "m1", T = 1, Src = "移动端崩溃会议" }));
        store.End();

        // Create crashed (zero-header) orphan files in recordingsDir for sDesktop.
        var orphanCh0 = Path.Combine(recDir, $"{sDesktop.Id}.wav");
        var orphanCh1 = Path.Combine(recDir, $"{sDesktop.Id}-mic.wav");
        using (var w = new Pcm16WavWriter(orphanCh0, 16000)) w.Write(Enumerable.Repeat(0.2f, 16_000).ToArray());
        using (var w = new Pcm16WavWriter(orphanCh1, 16000)) w.Write(Enumerable.Repeat(0.1f, 16_000).ToArray());
        using (var fs = new FileStream(orphanCh0, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fs.Seek(40, SeekOrigin.Begin);
            fs.Write(new byte[4]);
        }

        // Create crashed (zero-header) unfinalized audio.wav in sMobile folder with HasAudio == false.
        var mobileAudio = Path.Combine(store.SessionFolder(sMobile.Id), "audio.wav");
        using (var w = new Pcm16WavWriter(mobileAudio, 16000)) w.Write(Enumerable.Repeat(0.25f, 8_000).ToArray());
        using (var fs = new FileStream(mobileAudio, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fs.Seek(40, SeekOrigin.Begin);
            fs.Write(new byte[4]);
        }

        var result = Pcm16WavWriter.RecoverOrphanRecordings(recDir, store, keepAudio: true);
        Assert.Equal(2, result.RecoveredSessions);
        Assert.True(result.RepairedFiles >= 3);
        Assert.True(store.Get(sDesktop.Id)!.HasAudio);
        Assert.True(store.Get(sMobile.Id)!.HasAudio);
        Assert.False(File.Exists(orphanCh0));
        Assert.False(File.Exists(orphanCh1));

        using (var rDesktop = new RecordingReader(Path.Combine(store.SessionFolder(sDesktop.Id), "audio.wav")))
            Assert.Equal(1.0, rDesktop.Seconds, 3);
        using (var rMobile = new RecordingReader(mobileAudio))
            Assert.Equal(0.5, rMobile.Seconds, 3);
    }

    // =========================================================================
    // 5. MeetingController desktop IOException safety & desktop resume recording/redo
    // =========================================================================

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

    private sealed class DiskFullThrowingStream : MemoryStream
    {
        public bool FailWrites { get; set; }
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (FailWrites) throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (FailWrites) throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
            base.Write(buffer);
        }
    }

    [Fact]
    public async Task MeetingController_DesktopResumeRecordsAndRunsRedo_AndRecordCatchesIoException()
    {
        var tempProfile = SubDir("mc-profile");
        var prevRoaming = Paths.Roaming;
        Paths.Roaming = tempProfile;
        try
        {
            var store = new SessionStore(Path.Combine(tempProfile, "Sessions"));
            var settings = new AppSettings
            {
                KeepAudio = true,
                SpeakerVoices = true,
                RedoSpeakers = true,
                LiveNotes = false,
                TranslationOn = false,
            };
            var ai = new AiClient();
            using var listen = new ListenEngine(null!, new ModelStore(Path.Combine(tempProfile, "models")));

            var archiveCalls = 0;
            var redoBatches = new List<(int LineCount, int SlicedSamples)>();

            var controller = new MeetingController(
                settings, store, new TranslationService(ai), new NotesEngine(ai, store),
                listen, () => ["zh-CN"])
            {
                KeepLocalWav = false,
                ArchiveAudio = (sid, paths) =>
                {
                    Interlocked.Increment(ref archiveCalls);
                    var dest = Path.Combine(store.SessionFolder(sid), "audio.wav");
                    return AudioArchive.MixWavsToMonoPcm16(paths, dest) ? dest : null;
                },
                Redo = (slice, lines, step) =>
                {
                    var totalSliced = 0;
                    foreach (var l in lines)
                        if (l.End is { } e && e > l.T)
                            totalSliced += slice(l.T, e).Length;
                    lock (redoBatches) redoBatches.Add((lines.Count, totalSliced));
                    return new MeetingRedo.Plan(new(), 0, 0);
                },
            };

            var onFinal = typeof(MeetingController).GetMethod("OnFinal", BindingFlags.Instance | BindingFlags.NonPublic)!;

            // Take 1 (normal desktop start): 4 distinct sentences so RedoSpeakers runs (>= 4 "them" lines).
            var src1 = new PushAudioSource();
            controller.Start(src1);
            var id = controller.SessionId!;
            controller.Record(0, Enumerable.Repeat(0.2f, 16_000).ToArray()); // 1.0s
            for (var i = 0; i < 4; i++)
                onFinal.Invoke(controller, [new HeardSegment($"第一段语句 {i}。", "zh", i * 0.2, i * 0.2 + 0.15, false, null, NewSpeaker: true)]);
            controller.Stop();
            await controller.WaitPostProcessAsync();

            Assert.Equal(1, archiveCalls);
            Assert.True(store.Get(id)!.HasAudio);
            var take1Audio = Path.Combine(store.SessionFolder(id), "audio.wav");
            using (var r1 = new RecordingReader(take1Audio))
                Assert.Equal(1.0, r1.Seconds, 3);

            // Take 2 (desktop resume!): must record audio, preserve take 1 + take 2, AND run Redo on resumed lines with rebased timestamps!
            var src2 = new PushAudioSource();
            controller.Start(src2, resumeSessionId: id);
            controller.Record(0, Enumerable.Repeat(0.35f, 16_000).ToArray()); // +1.0s
            for (var i = 0; i < 4; i++)
                onFinal.Invoke(controller, [new HeardSegment($"续录语句 {i}。", "zh", i * 0.2, i * 0.2 + 0.15, false, null, NewSpeaker: true)]);
            controller.Stop();
            await controller.WaitPostProcessAsync();

            Assert.Equal(2, archiveCalls);
            Assert.Equal(2, redoBatches.Count);
            Assert.Equal(4, redoBatches[1].LineCount);
            Assert.True(redoBatches[1].SlicedSamples > 0, "Resumed take Redo must rebase timestamps into the resumed WAV.");
            using (var r2 = new RecordingReader(take1Audio))
                Assert.Equal(2.0, r2.Seconds, 3);

            // Desktop Record() must catch real disk-full IOException cleanly without throwing on capture thread.
            var errors = new List<string>();
            controller.Error += msg => errors.Add(msg);
            var src3 = new PushAudioSource();
            controller.Start(src3);
            var recField = typeof(MeetingController).GetField("recording", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var writers = (Pcm16WavWriter?[])recField.GetValue(controller)!;
            Assert.NotNull(writers[0]);
            writers[0]!.Dispose();
            var fullStream = new DiskFullThrowingStream();
            writers[0] = new Pcm16WavWriter(fullStream, Recognizer.SampleRate);
            fullStream.FailWrites = true;

            var ex = Record.Exception(() => controller.Record(0, new float[160]));
            Assert.Null(ex);
            Assert.Single(errors);
            Assert.Null(writers[0]);
            controller.Stop();
        }
        finally
        {
            Paths.Roaming = prevRoaming;
        }
    }

    // =========================================================================
    // 6. SessionMerge emits SessionDeleted and prevents locked-folder resurrection
    // =========================================================================

    [Fact]
    public void SessionMerge_EmitsSessionDeletedAndPreventsResurrectionWhenSourceFolderLocked()
    {
        var dir = SubDir("merge-hardening");
        var store = new SessionStore(dir);
        var t0 = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

        var s1 = store.Begin();
        store.Mutate(s1.Id, x => { x.StartedAt = t0; x.Title = "片段一"; x.Renamed = true; x.Lines.Add(new TranscriptLine { Id = "a1", T = 1, Src = "第一段" }); });
        store.End(t0.AddMinutes(2));

        var s2 = store.Begin();
        store.Mutate(s2.Id, x => { x.StartedAt = t0.AddMinutes(5); x.Title = "片段二"; x.Renamed = true; x.Lines.Add(new TranscriptLine { Id = "b1", T = 1, Src = "第二段" }); });
        store.End(t0.AddMinutes(7));

        var deletedEvents = new List<string>();
        store.SessionDeleted += sid => deletedEvents.Add(sid);

        // Lock a file inside s1's folder so Directory.Delete(oldFolder, true) fails on Windows.
        var lockedMedia = Path.Combine(store.Folder(s1.Id), "audio.wav");
        File.WriteAllBytes(lockedMedia, new byte[100]);
        Session merged;
        using (var lockHandle = new FileStream(lockedMedia, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            merged = store.MergeSessions([s1.Id, s2.Id], "合并后会议");

            // SessionDeleted must fire for BOTH absorbed sources.
            Assert.Equal(2, deletedEvents.Count);
            Assert.Contains(s1.Id, deletedEvents);
            Assert.Contains(s2.Id, deletedEvents);

            // Even if a stubborn file kept s1's folder on disk (or even if session.json were still locked),
            // reopening SessionStore must NEVER resurrect s1!
            var reloadedWhileLocked = new SessionStore(dir);
            var only = Assert.Single(reloadedWhileLocked.All);
            Assert.Equal(merged.Id, only.Id);
        }

        // Once the lock is released, next load cleans up the deferred folder automatically.
        var reloadedAfterUnlock = new SessionStore(dir);
        Assert.Single(reloadedAfterUnlock.All);
        Assert.False(Directory.Exists(Path.Combine(dir, s1.Id)));
    }

    // =========================================================================
    // 7. WeChatFolder incremental bucket cache, Threads reuse & TryPeek early-stop
    // =========================================================================

    [Fact]
    public void WeChatFolder_IncrementalSingleDeltaReusesUnchangedBucketsAndTryPeekHandlesAllKeyOrders()
    {
        WeChatFolder.ClearPeekCacheForTest();
        var wxDir = SubDir("wechat-buckets");
        string? delta0Path = null;
        string? conv0Id = null;

        for (var c = 0; c < 5; c++)
        {
            var contactDir = Path.Combine(wxDir, $"chat_{c:D2}");
            var deltaDir = Path.Combine(contactDir, "echonote_delta_001");
            Directory.CreateDirectory(deltaDir);
            var chatName = $"项目群_{c:D2}";
            var chatId = $"wx_room_{c:D2}";
            var anchorHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"me_{c}\n{chatName}\ns:100")));

            File.WriteAllText(Path.Combine(contactDir, "chat_full_parsed.json"),
                $$"""{"chat_name":"{{chatName}}","chat_id":"{{chatId}}","messages":[{"time":"2026-06-01 09:00:00","sender":"我","sender_username":"me_{{c}}","is_self":true,"server_id":"100","content":"基线消息 {{c}}"}]}""");

            var dp = Path.Combine(deltaDir, "chat_delta_parsed.json");
            if (c == 0) delta0Path = dp;
            File.WriteAllText(dp,
                $$"""{"chat_name":"{{chatName}}","chat_id":"{{chatId}}","echonote_anchor":"{{anchorHash}}","messages":[{"time":"2026-06-02 10:00:00","sender":"张三","server_id":"200","content":"增量消息 {{c}}"}]}""");
        }

        // Also add a chat with NO chat_id and a chat with chat_id AFTER messages to verify TryPeek never skips/breaks.
        var noIdDir = Path.Combine(wxDir, "NoChatId");
        Directory.CreateDirectory(noIdDir);
        File.WriteAllText(Path.Combine(noIdDir, "chat_full_parsed.json"),
            """{"chat_name":"无ID群","messages":[{"time":"2026-06-01 08:00:00","sender":"李四","server_id":"300","content":"无chat_id内容"}]}""");

        var tailIdDir = Path.Combine(wxDir, "TailChatId");
        Directory.CreateDirectory(tailIdDir);
        var bigPad = string.Join(',', Enumerable.Range(0, 200).Select(i =>
            $$"""{"time":"2026-05-01 08:{{i % 60:D2}}:00","sender":"王五","server_id":"{{400 + i}}","content":"填充消息 {{i}}"}"""));
        File.WriteAllText(Path.Combine(tailIdDir, "chat_full_parsed.json"),
            $$"""{"messages":[{{bigPad}}],"chat_name":"尾部ID群","chat_id":"wx_tail_room"}""");

        var initial = WeChatFolder.Scan(wxDir);
        Assert.Equal(7, initial.Threads.Count);
        conv0Id = initial.Messages.First(m => m.ChatId == "wx_room_00").ConversationId;
        var unchangedBefore = initial.Threads.Where(kv => kv.Key != conv0Id).ToDictionary(kv => kv.Key, kv => kv.Value);

        // Update ONLY delta0Path (add a new message) and rescan incrementally.
        var anchor0 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("me_0\n项目群_00\ns:100")));
        File.WriteAllText(delta0Path!,
            $$"""{"chat_name":"项目群_00","chat_id":"wx_room_00","echonote_anchor":"{{anchor0}}","messages":[{"time":"2026-06-02 10:00:00","sender":"张三","server_id":"200","content":"增量消息 0"},{"time":"2026-06-03 11:00:00","sender":"张三","server_id":"201","content":"最新增量"}]}""");
        File.SetLastWriteTimeUtc(delta0Path!, DateTime.UtcNow.AddSeconds(5));

        var updated = WeChatFolder.Scan(wxDir, previous: initial);
        Assert.Equal(initial.Messages.Count + 1, updated.Messages.Count);
        Assert.Equal("最新增量", updated.Messages[0].Text);
        Assert.Equal(3, updated.Threads[conv0Id].Messages.Length);

        // All 6 untouched conversations must reuse the EXACT same ChatThread object instance!
        foreach (var (cid, prevThread) in unchangedBefore)
            Assert.Same(prevThread, updated.Threads[cid]);

        // Verify parity with ChatThread.Build(updated.Messages).
        var rebuilt = ChatThread.Build(updated.Messages);
        Assert.Equal(rebuilt.Count, updated.Threads.Count);
        foreach (var (cid, expectedThread) in rebuilt)
        {
            var actualThread = updated.Threads[cid];
            Assert.Equal(expectedThread.Title, actualThread.Title);
            Assert.Equal(expectedThread.Last, actualThread.Last);
            Assert.Equal(expectedThread.Messages.Select(m => m.Text), actualThread.Messages.Select(m => m.Text));
        }

        // Targeted scans for each special file format (normal early-stop, no chat_id, tail chat_id) must work twice (cold + peek cache).
        var noIdConv = updated.Messages.First(m => m.Chat == "无ID群").ConversationId;
        var tailConv = updated.Messages.First(m => m.ChatId == "wx_tail_room").ConversationId;
        foreach (var targetConv in new[] { conv0Id, noIdConv, tailConv })
        {
            var set = new HashSet<string>(StringComparer.Ordinal) { targetConv };
            var scan1 = WeChatFolder.Scan(wxDir, conversationIds: set);
            var scan2 = WeChatFolder.Scan(wxDir, conversationIds: set);
            Assert.All(scan1.Messages, m => Assert.Equal(targetConv, m.ConversationId));
            Assert.Equal(scan1.Messages.Count, scan2.Messages.Count);
            Assert.Equal(updated.Threads[targetConv].Messages.Length, scan1.Messages.Count);
        }

        // Verify fast WeChatCoverage.Parse date parser edge cases.
        Assert.Equal(new DateTime(2026, 10, 15, 13, 19, 20), WeChatCoverage.Parse("2026-10-15 13:19:20"));
        Assert.Equal(new DateTime(2026, 10, 15, 13, 19, 0), WeChatCoverage.Parse("2026-10-15 13:19"));
        Assert.Equal(new DateTime(2026, 10, 15, 0, 0, 0), WeChatCoverage.Parse("2026-10-15"));
        Assert.Null(WeChatCoverage.Parse("2026-02-30"));
        Assert.Null(WeChatCoverage.Parse("13:17"));
        Assert.Null(WeChatCoverage.Parse(""));
    }

    // =========================================================================
    // 8. TodoCenter legacy QuoteLineId one-time migration & fast CollectUnified
    // =========================================================================

    [Fact]
    public void TodoCenter_MigratesLegacyQuoteLineIdOnce_AndPreservesOptimisticConcurrencySnapshot()
    {
        var store = new SessionStore(SubDir("todo-migrate-store"));
        var book = new ResearchBook(SubDir("todo-migrate-book"));

        var archived = store.Begin();
        store.Mutate(archived.Id, x =>
        {
            x.Title = "已归档会议";
            x.StartedAt = new DateTime(2026, 10, 1, 9, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { Id = "legacy-line-42", T = 18.0, Speaker = "them", Src = "十月中旬交付老版迁移清单" });
        });
        store.End();
        store.SetArchived(archived.Id, true);

        var active = store.Begin();
        store.Mutate(active.Id, x =>
        {
            x.Title = "活跃项目会";
            x.StartedAt = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { Id = "active-line-7", T = 25.0, Speaker = "them", Src = "本周五完成上线验证" });
            x.Notes = new MeetingNotes
            {
                Todos = [new NoteItem { Text = "更新部署文档", Owner = "Bob", Due = "2026-11-05", T = 25.0 }],
            };
        });
        store.End();

        var archQuote = Evidence.From(store.Snapshot(archived.Id)!, includeQuotes: true).Single(e => e.QuoteLineId == "legacy-line-42");
        var actQuote = Evidence.From(store.Snapshot(active.Id)!, includeQuotes: true).Single(e => e.QuoteLineId == "active-line-7");

        // Confirm legacy commitments WITHOUT QuoteLineId.
        var legacyArch = book.Confirm(null, "老版归档引用承诺", "Alice", "2026-10-15", ActionState.Open, [archQuote.Key], DateTime.UtcNow, quoteLineId: null);
        var legacyAct = book.Confirm(null, "老版活跃引用承诺", "Alice", "2026-11-06", ActionState.Open, [actQuote.Key], DateTime.UtcNow, quoteLineId: null);
        Assert.Null(legacyArch.QuoteLineId);
        Assert.Null(legacyAct.QuoteLineId);

        // First call resolves archived filtering accurately AND performs one-time migration backfilling QuoteLineId!
        Assert.Equal(2, TodoCenter.CountPendingUnified(store, book, includeArchived: false)); // 1 active note + 1 active commitment
        Assert.Equal(3, TodoCenter.CountPendingUnified(store, book, includeArchived: true));

        var afterMigrate = book.Read().Actions.ToDictionary(a => a.Id);
        Assert.Equal("legacy-line-42", afterMigrate[legacyArch.Id].QuoteLineId);
        Assert.Equal("active-line-7", afterMigrate[legacyAct.Id].QuoteLineId);

        // CollectUnified returns exact entries and up-to-date actionsSnapshot for optimistic concurrency.
        var unified = TodoCenter.CollectUnified(store, book, includeArchived: false, out var snapshot);
        Assert.Equal(2, unified.Count);
        var actEntry = Assert.Single(unified, e => e.LinkedActionId == legacyAct.Id);
        Assert.Equal(active.Id, actEntry.SessionId);
        Assert.Equal(25.0, actEntry.T);

        // Updating using actionsSnapshot[id] as expected succeeds without StaleActionException.
        var expected = snapshot[legacyAct.Id];
        var updated = book.Confirm(expected.Id, expected.Title, expected.Owner, expected.Due, ActionState.Done, expected.Sources, DateTime.UtcNow, expected.QuoteLineId, expected: expected);
        Assert.Equal(ActionState.Done, updated.State);
    }

    // =========================================================================
    // 9. MeetingVoices.AverageLink SIMD correctness across dimensions & scale
    // =========================================================================

    [Theory]
    [InlineData(3)]
    [InlineData(16)]
    [InlineData(192)]
    [InlineData(195)]
    public void MeetingVoices_AverageLink_SimdMatchesBruteForceAcrossDimensions(int dim)
    {
        var rnd = new Random(dim * 17 + 3);
        float[] RandUnit()
        {
            var v = new float[dim];
            double sq = 0;
            for (var i = 0; i < dim; i++) { v[i] = (float)(rnd.NextDouble() * 2 - 1); sq += v[i] * v[i]; }
            var norm = (float)Math.Sqrt(sq);
            for (var i = 0; i < dim; i++) v[i] /= norm;
            return v;
        }
        float[] Near(float[] center)
        {
            var v = new float[dim];
            double sq = 0;
            for (var i = 0; i < dim; i++) { v[i] = center[i] + (float)(rnd.NextDouble() * 2 - 1) * 0.45f; sq += v[i] * v[i]; }
            var norm = (float)Math.Sqrt(sq);
            for (var i = 0; i < dim; i++) v[i] /= norm;
            return v;
        }

        var centers = Enumerable.Range(0, 4).Select(_ => RandUnit()).ToList();
        var vecs = Enumerable.Range(0, 28).Select(_ => Near(centers[rnd.Next(centers.Count)])).ToList();

        // Textbook brute-force reference
        var groups = Enumerable.Range(0, vecs.Count).Select(i => new HashSet<int> { i }).ToList();
        static float ScalarDot(float[] a, float[] b)
        {
            float d = 0;
            for (var k = 0; k < a.Length; k++) d += a[k] * b[k];
            return d;
        }
        while (groups.Count > 1)
        {
            var best = (A: -1, B: -1, Sim: float.NegativeInfinity);
            for (var a = 0; a < groups.Count; a++)
                for (var b = a + 1; b < groups.Count; b++)
                {
                    var s = groups[a].SelectMany(i => groups[b].Select(j => ScalarDot(vecs[i], vecs[j]))).Average();
                    if (s > best.Sim) best = (a, b, s);
                }
            if (best.Sim < 0.5f) break;
            groups[best.A].UnionWith(groups[best.B]);
            groups.RemoveAt(best.B);
        }

        var got = MeetingVoices.AverageLink(vecs, 0.5f);
        var gotSets = got.Select((g, i) => (g, i)).GroupBy(x => x.g).Select(x => x.Select(y => y.i).OrderBy(i => i).ToArray()).OrderBy(s => s[0]).ToList();
        var wantSets = groups.Select(s => s.OrderBy(i => i).ToArray()).OrderBy(s => s[0]).ToList();
        Assert.Equal(wantSets.Count, gotSets.Count);
        for (var k = 0; k < wantSets.Count; k++) Assert.Equal(wantSets[k], gotSets[k]);
    }

    [Fact]
    public void MeetingVoices_AverageLink_HandlesNonUniformDimensionsAndLarge192DimBatch()
    {
        // Mismatched dimensions stay safely separated without crashing.
        var mixed = new List<float[]> { new[] { 1f, 0f }, new[] { 1f, 0f, 0f }, new[] { 0.99f, 0.1f } };
        var resMixed = MeetingVoices.AverageLink(mixed, 0.5f);
        Assert.Equal(3, resMixed.Length);
        Assert.Equal(resMixed[0], resMixed[2]);
        Assert.NotEqual(resMixed[0], resMixed[1]);

        // 1,000 x 192-dim clustering should complete quickly with SIMD acceleration.
        var rnd = new Random(99);
        var centers = new float[5][];
        for (var c = 0; c < 5; c++)
        {
            centers[c] = new float[192];
            double sq = 0;
            for (var i = 0; i < 192; i++) { centers[c][i] = (float)(rnd.NextDouble() * 2 - 1); sq += centers[c][i] * centers[c][i]; }
            var norm = (float)Math.Sqrt(sq);
            for (var i = 0; i < 192; i++) centers[c][i] /= norm;
        }
        var batch = new List<float[]>(1000);
        for (var n = 0; n < 1000; n++)
        {
            var center = centers[n % 5];
            var v = new float[192];
            double sq = 0;
            for (var i = 0; i < 192; i++) { v[i] = center[i] + (float)(rnd.NextDouble() * 2 - 1) * 0.08f; sq += v[i] * v[i]; }
            var norm = (float)Math.Sqrt(sq);
            for (var i = 0; i < 192; i++) v[i] /= norm;
            batch.Add(v);
        }

        var sw = Stopwatch.StartNew();
        var clusters = MeetingVoices.AverageLink(batch, 0.5f);
        sw.Stop();

        Assert.Equal(5, clusters.Distinct().Count());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"SIMD AverageLink(1000x192) took {sw.Elapsed.TotalMilliseconds:F1} ms");
    }
}
