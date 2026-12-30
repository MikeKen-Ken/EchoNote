using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flora;
using Flora.Sync;

var tempRoot = Path.Combine(Path.GetTempPath(), $"echonote-perfgate-{Guid.NewGuid():N}");
var sessionsDir = Path.Combine(tempRoot, "sessions");
var wechatDir = Path.Combine(tempRoot, "wechat");
var wechat100kDir = Path.Combine(tempRoot, "wechat-100k");
var profileDir = Path.Combine(tempRoot, "profile");

var failures = new List<string>();

static double Percentile(List<double> sorted, double p)
{
    if (sorted.Count == 0) return 0;
    var idx = (int)Math.Ceiling(p * sorted.Count) - 1;
    return sorted[Math.Clamp(idx, 0, sorted.Count - 1)];
}

static (double MeanMs, double P50Ms, double P95Ms, double MaxMs, double AvgAllocMB) Measure(
    int iterations, Action action, int warmup = 1)
{
    for (var w = 0; w < warmup; w++) action();
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();

    var times = new List<double>(iterations);
    long allocStart = GC.GetTotalAllocatedBytes(true);

    for (var i = 0; i < iterations; i++)
    {
        var sw = Stopwatch.StartNew();
        action();
        sw.Stop();
        times.Add(sw.Elapsed.TotalMilliseconds);
    }

    long allocEnd = GC.GetTotalAllocatedBytes(true);
    times.Sort();
    return (
        times.Average(),
        Percentile(times, 0.50),
        Percentile(times, 0.95),
        times[^1],
        (allocEnd - allocStart) / (1024.0 * 1024.0) / Math.Max(1, iterations));
}

void CheckBudget(string name, double actualMs, double maxBudgetMs, string extra = "")
{
    var ok = actualMs <= maxBudgetMs;
    var status = ok ? "PASS" : "FAIL";
    Console.WriteLine($"[{status}] {name,-42} {actualMs,8:F2} ms  (budget <= {maxBudgetMs:F0} ms){(string.IsNullOrEmpty(extra) ? "" : "  " + extra)}");
    if (!ok)
        failures.Add($"{name}: {actualMs:F2} ms exceeded budget {maxBudgetMs:F0} ms");
}

try
{
    Directory.CreateDirectory(sessionsDir);
    Directory.CreateDirectory(wechatDir);
    Directory.CreateDirectory(wechat100kDir);
    Directory.CreateDirectory(profileDir);

    var totalSw = Stopwatch.StartNew();
    var baseTime = new DateTime(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);

    string[] cnPhrases =
    [
        "我们需要在本周五之前确认客户端版本发布方案，重点排查同步模块的数据一致性问题。",
        "关于语音识别和声纹分离的延迟优化，目前在长会议场景下内存占用还需要进一步压测。",
        "客户端冷启动时间目标控制在八百毫秒以内，同时历史搜索要保证低延迟响应。",
        "产品经理刚才提到下个迭代优先支持离线导入与多语言字幕导出，大家核对一下排期。",
        "这里有一个高优先级的回归风险，就是断网重连之后云端清单的冲突合并逻辑。",
        "我建议先把逐字稿增量落盘和索引构建拆开做，避免每两秒重写一次完整会话文件。"
    ];
    string[] enPhrases =
    [
        "We need to finalize the release checklist before Friday and verify sync conflict resolution.",
        "Let's check latency budgets for cold startup, local search P95, and live transcript rendering.",
        "The customer requested bilingual SRT export and speaker diarization accuracy improvements.",
        "Please follow up with the backend team on WebDAV ETag caching and AES-GCM encryption throughput."
    ];
    string[] speakerNames = ["张明", "李华", "王芳", "陈强", "Alex Chen", "Sarah Lin"];
    string[] topicTitles = ["版本发布与里程碑", "性能瓶颈排查", "同步架构评审", "客户端体验优化"];

    static float[] MakeVec(int seed)
    {
        var r = new Random(seed);
        var v = new float[192];
        double sum = 0;
        for (var i = 0; i < v.Length; i++) { v[i] = (float)(r.NextDouble() * 2 - 1); sum += v[i] * v[i]; }
        var n = (float)Math.Sqrt(sum);
        for (var i = 0; i < v.Length; i++) v[i] /= n;
        return v;
    }

    Session BuildSyntheticSession(string id, int idx, int lineCount, int speakerCount, bool richNotes)
    {
        var started = baseTime.AddHours(idx * 4);
        var lines = new List<TranscriptLine>(lineCount);
        double t = 1.5;
        for (var i = 0; i < lineCount; i++)
        {
            var isMe = (i % 7) == 0;
            var voice = isMe ? (int?)null : (i % speakerCount);
            var src = (i % 4 == 0)
                ? enPhrases[(i + idx) % enPhrases.Length] + $" [turn-{i}]"
                : cnPhrases[(i + idx) % cnPhrases.Length] + $"（第{i}句）";
            var dst = (i % 4 == 0)
                ? $"[译] 我们需要在周五前确认发布清单与延迟指标。（第{i}句）"
                : (i % 3 == 0 ? $"[EN] Confirming release plan and performance budget item {i}." : null);
            var dur = 3.2 + (i % 4) * 0.7;
            lines.Add(new TranscriptLine
            {
                Id = $"ln{idx:D4}{i:D5}",
                T = Math.Round(t, 2),
                End = Math.Round(t + dur, 2),
                Speaker = isMe ? "me" : "them",
                Voice = voice,
                Src = src,
                Dst = dst,
                SrcLang = i % 4 == 0 ? "en" : "zh",
                DstLang = i % 4 == 0 ? "zh-CN" : "en",
                Starred = (i % 40 == 0) ? true : null,
            });
            t += dur + 0.5;
        }

        var voiceNames = new Dictionary<string, string>();
        var voiceVectors = new Dictionary<string, float[]>();
        for (var v = 0; v < speakerCount; v++)
        {
            voiceNames[v.ToString(CultureInfo.InvariantCulture)] = speakerNames[v % speakerNames.Length];
            voiceVectors[v.ToString(CultureInfo.InvariantCulture)] = MakeVec(idx * 31 + v);
        }

        var topics = new List<NoteTopic>(richNotes ? 8 : 2);
        for (var k = 0; k < (richNotes ? 8 : 2); k++)
        {
            topics.Add(new NoteTopic
            {
                Start = 1.5 + k * 10,
                Title = $"{topicTitles[k % topicTitles.Length]} #{k + 1}",
                Summary = $"发言人 1 与 发言人 2 围绕{topicTitles[k % topicTitles.Length]}达成阶段共识。",
                Points = [$"发言人 {(k % speakerCount) + 1} 提出落实第 {k + 1} 项指标与上线验收标准。"],
                PointTimes = [1.5 + k * 10],
            });
        }

        var notes = new MeetingNotes
        {
            Title = $"项目架构与性能评审会 #{idx}",
            Summary = "本次会议同步了版本进度、压测指标与风险清单。",
            Topics = topics,
            Conclusions = [new NoteItem { Text = "确认按两周节奏推进性能优化专项", Owner = "发言人 1", T = lines[0].T }],
            Todos = [new NoteItem { Text = $"跟进会议 {idx} 任务项", Owner = "发言人 1", Due = "2026-06-15", T = lines[0].T }],
            Terms = [new NoteTerm { Name = "EchoNote", Note = "会议记录客户端", Heard = ["艾克诺特"] }],
            UpdatedAt = started.AddMinutes(45),
            Final = true,
            Covered = lineCount,
        };

        return new Session
        {
            Id = id,
            Title = $"项目评审会议 {idx:D4}",
            Renamed = true,
            StartedAt = started,
            EndedAt = started.AddSeconds(t),
            Lines = lines,
            HasAudio = idx % 5 == 0,
            Notes = notes,
            VoiceNames = voiceNames,
            VoiceVectors = voiceVectors,
            UserNotes = $"个人随手记 #{idx}：重点关注启动耗时、搜索 P95 与长会内存峰值。",
        };
    }

    // -----------------------------------------------------------------------
    // 0. Deterministic seed dataset: 400 sessions (1 x 5,000 lines + 20 x 400 + 379 x 100 = 50,900 lines)
    //    + 20,000 WeChat messages across 10 contacts.
    // -----------------------------------------------------------------------
    const int TotalSessions = 400;
    string longSessionId = "";
    var setupSw = Stopwatch.StartNew();

    for (var i = 0; i < TotalSessions; i++)
    {
        var lineCount = i == 0 ? 5000 : (i < 21 ? 400 : 100);
        var spkCount = i == 0 ? 6 : 3;
        var started = baseTime.AddHours(i * 4);
        var id = started.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + $"-{i:X4}";
        if (i == 0) longSessionId = id;

        var sess = BuildSyntheticSession(id, i, lineCount, spkCount, richNotes: i == 0);
        var folder = Path.Combine(sessionsDir, id);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "session.json"), JsonSerializer.SerializeToUtf8Bytes(sess, Json.Options));

        var tags = new List<object>();
        for (var j = 0; j < sess.Lines.Count; j += 5)
        {
            var l = sess.Lines[j];
            tags.Add(new { id = l.Id, at = l.T, mic = j % 10 == 0, manual = false, speaker = l.Speaker, voice = l.Voice, edited = false });
        }
        File.WriteAllBytes(Path.Combine(folder, "line-tags.json"), JsonSerializer.SerializeToUtf8Bytes(tags, Json.Options));
    }

    const int WeChatContacts = 10;
    const int FullPerContact = 1800;
    const int DeltaPerContact = 200;
    void SeedWeChatDataset(string targetDir, int contacts, int fullCount, int deltaCount, out string? firstDeltaPath)
    {
        firstDeltaPath = null;
        for (var c = 0; c < contacts; c++)
        {
            var contactDir = Path.Combine(targetDir, $"contact_{c:D2}");
            var deltaDir = Path.Combine(contactDir, "echonote_delta_001");
            Directory.CreateDirectory(deltaDir);
            var chatName = $"产品研发群_{c:D2}";
            var chatId = $"wxid_group_{c:D2}";
            var anchorAuthor = $"wxid_self_{c:D2}";
            var anchorServerId = $"{1000000 + c * 10000}";
            var anchorHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{anchorAuthor}\n{chatName}\ns:{anchorServerId}")));

            var fullPath = Path.Combine(contactDir, "chat_full_parsed.json");
            using (var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var w = new Utf8JsonWriter(fs))
            {
                w.WriteStartObject();
                w.WriteString("chat_name", chatName);
                w.WriteString("chat_id", chatId);
                w.WriteStartArray("messages");
                var msgTime = new DateTime(2026, 1, 1, 8, 0, 0);
                for (var m = 0; m < fullCount; m++)
                {
                    var isSelf = m == 0 || (m % 7 == 0);
                    var sid = m == 0 ? anchorServerId : $"{1000000 + c * 10000 + m}";
                    w.WriteStartObject();
                    w.WriteString("time", msgTime.AddMinutes(m * 3).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    w.WriteString("sender", isSelf ? "我自己" : speakerNames[(c + m) % speakerNames.Length]);
                    w.WriteString("sender_username", isSelf ? anchorAuthor : $"wxid_user_{(c + m) % 20}");
                    w.WriteBoolean("is_self", isSelf);
                    w.WriteString("server_id", sid);
                    w.WriteString("content", cnPhrases[(c + m) % cnPhrases.Length] + $" [wx-{c}-{m}]");
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }

            var deltaPath = Path.Combine(deltaDir, "chat_delta_parsed.json");
            if (c == 0) firstDeltaPath = deltaPath;
            using (var fs = new FileStream(deltaPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var w = new Utf8JsonWriter(fs))
            {
                w.WriteStartObject();
                w.WriteString("chat_name", chatName);
                w.WriteString("chat_id", chatId);
                w.WriteString("echonote_anchor", anchorHash);
                w.WriteStartArray("messages");
                var msgTime = new DateTime(2026, 5, 1, 8, 0, 0);
                for (var m = 0; m < deltaCount; m++)
                {
                    w.WriteStartObject();
                    w.WriteString("time", msgTime.AddMinutes(m * 2).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    w.WriteString("sender", speakerNames[(c + m) % speakerNames.Length]);
                    w.WriteString("sender_username", $"wxid_user_{(c + m) % 20}");
                    w.WriteBoolean("is_self", false);
                    w.WriteString("server_id", $"{9000000 + c * 10000 + m}");
                    w.WriteString("content", enPhrases[(c + m) % enPhrases.Length] + $" [delta-{c}-{m}]");
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
        }
    }

    SeedWeChatDataset(wechatDir, WeChatContacts, FullPerContact, DeltaPerContact, out _);
    SeedWeChatDataset(wechat100kDir, contacts: 20, fullCount: 4500, deltaCount: 500, out var sampleDelta100kPath);

    setupSw.Stop();
    Console.WriteLine($"EchoNote PerfGate (.NET {Environment.Version}, {Environment.ProcessorCount} cores, setup={setupSw.ElapsedMilliseconds}ms, 400 sessions / 50,900 lines / 20k WeChat)");

    // -----------------------------------------------------------------------
    // 1. SessionStore Cold Load
    // -----------------------------------------------------------------------
    var swLoad = Stopwatch.StartNew();
    var store = new SessionStore(sessionsDir);
    swLoad.Stop();
    if (store.All.Count != TotalSessions)
        failures.Add($"SessionStore loaded {store.All.Count} sessions, expected {TotalSessions}");
    CheckBudget("SessionStore.ColdLoad(400)", swLoad.Elapsed.TotalMilliseconds, 2000);

    // -----------------------------------------------------------------------
    // 2. GetSummaries()
    // -----------------------------------------------------------------------
    var mSummaries = Measure(10, () => _ = store.GetSummaries(), warmup: 2);
    CheckBudget("SessionStore.GetSummaries(400) P95", mSummaries.P95Ms, 50, $"(alloc={mSummaries.AvgAllocMB:F2}MB)");

    // -----------------------------------------------------------------------
    // 3. WeChatFolder.Scan + LocalSearch.Find
    // -----------------------------------------------------------------------
    var wxFolder = WeChatFolder.Scan(wechatDir);
    string[] queries =
    [
        "不存在的冷门关键词xyz999",
        "missing_token_42",
        "声纹分离",
        "冷启动",
        "WebDAV",
        "turn-4999",
        "delta-9-199",
        "wx-5-1500",
        "张明",
        "Sarah Lin",
    ];
    // Warm up formatted-notes cache once (mirrors real app after initial index/search), then measure query latency.
    _ = LocalSearch.Find(store, wxFolder.Messages, queries[0]);
    var qTimes = new List<double>(queries.Length);
    foreach (var q in queries)
    {
        var swQ = Stopwatch.StartNew();
        _ = LocalSearch.Find(store, wxFolder.Messages, q);
        swQ.Stop();
        qTimes.Add(swQ.Elapsed.TotalMilliseconds);
    }
    qTimes.Sort();
    CheckBudget("LocalSearch.Find(400+20k) P95", Percentile(qTimes, 0.95), 400, $"(mean={qTimes.Average():F1}ms)");

    // -----------------------------------------------------------------------
    // 3b. WeChatFolder 100k ColdScan, Delta1Scan & TargetedScan
    // -----------------------------------------------------------------------
    var swWxCold = Stopwatch.StartNew();
    var wx100k = WeChatFolder.Scan(wechat100kDir);
    swWxCold.Stop();
    if (wx100k.Messages.Count != 100_000)
        failures.Add($"WeChatFolder 100k ColdScan returned {wx100k.Messages.Count} messages, expected 100000");
    CheckBudget("WeChatFolder.ColdScan(100k)", swWxCold.Elapsed.TotalMilliseconds, 400, $"(msgs={wx100k.Messages.Count})");

    var rng100k = new Random(100);
    var deltaBump = 10;
    var mWxDelta1 = Measure(5, () =>
    {
        File.SetLastWriteTimeUtc(sampleDelta100kPath!, DateTime.UtcNow.AddSeconds(deltaBump += rng100k.Next(1, 50)));
        var next = WeChatFolder.Scan(wechat100kDir, previous: wx100k);
        _ = next.Threads;
        wx100k = next;
    }, warmup: 1);
    CheckBudget("WeChatFolder.Delta1Scan(100k) P95", mWxDelta1.P95Ms, 40, $"(mean={mWxDelta1.MeanMs:F2}ms)");

    var targetConvId = wx100k.Threads.Keys.First();
    var targetConvSet = new HashSet<string>(StringComparer.Ordinal) { targetConvId };
    var mWxTargeted = Measure(5, () =>
    {
        var tScan = WeChatFolder.Scan(wechat100kDir, previous: null, conversationIds: targetConvSet);
        if (tScan.Messages.Count != 5000)
            failures.Add($"WeChatFolder 100k TargetedScan returned {tScan.Messages.Count} messages, expected 5000");
    }, warmup: 1);
    CheckBudget("WeChatFolder.TargetedScan(100k) P95", mWxTargeted.P95Ms, 40, $"(mean={mWxTargeted.MeanMs:F2}ms)");

    // -----------------------------------------------------------------------
    // 4. 5,000-line WAL UpsertLine & Mutate + SaveNow
    // -----------------------------------------------------------------------
    var walSess = store.Begin();
    for (var k = 0; k < 200; k++)
    {
        store.UpsertLine(walSess.Id, new TranscriptLine
        {
            Id = $"w{k:D4}",
            T = k * 2.0,
            End = k * 2.0 + 1.5,
            Speaker = "them",
            Voice = 0,
            Src = $"WAL benchmark seed line {k}",
        });
    }
    var mWalUpsert = Measure(15, () =>
    {
        store.UpsertLine(walSess.Id, new TranscriptLine
        {
            Id = $"w{Guid.NewGuid():N}"[..10],
            T = 999.0,
            End = 1001.0,
            Speaker = "them",
            Voice = 0,
            Src = "新增实时 WAL 增量语句，应保持亚十毫秒级追加。",
        });
    }, warmup: 2);
    CheckBudget("SessionStore.WalUpsertLine P95", mWalUpsert.P95Ms, 50, $"(alloc={mWalUpsert.AvgAllocMB:F3}MB)");
    store.End();

    var mSaveNow = Measure(5, () =>
    {
        store.Mutate(longSessionId, s => s.Lines.Add(new TranscriptLine
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            T = s.Lines[^1].T + 2.0,
            End = s.Lines[^1].T + 3.5,
            Speaker = "them",
            Voice = 1,
            Src = "新增的一条实时转写语句。",
        }));
        store.SaveNow(longSessionId);
    }, warmup: 1);
    CheckBudget("SessionStore.Mutate+SaveNow(5k) P95", mSaveNow.P95Ms, 300, $"(alloc={mSaveNow.AvgAllocMB:F2}MB)");

    // -----------------------------------------------------------------------
    // 5. SyncEngine Cold-Restart 304 No-Op (E2EE enabled, 0 re-serializations)
    // -----------------------------------------------------------------------
    var mockTransport = new InMemorySyncTransport();
    var syncCfg = new SyncSettings
    {
        Enabled = true,
        AutoSync = true,
        EncryptEnabled = true,
        Preset = SyncPresets.NutstoreId,
        ServerUrl = "https://mock.local/dav/",
        Username = "perfgate",
        RemoteFolder = "FloraSync",
    };
    var glossary = new Glossary(Path.Combine(profileDir, "glossary.json"));
    var voices = new VoiceLibrary(Path.Combine(profileDir, "voice-library.json"));
    var syncStatePath = Path.Combine(profileDir, "sync-state.json");

    using (var engine1 = new SyncEngine(
        () => syncCfg, store, glossary, () => [], _ => { },
        transportFactory: _ => new NonDisposingTransportWrapper(mockTransport),
        readPassword: () => "pwd",
        readPassphrase: () => "PerfGatePassphrase!2026",
        stateFilePath: syncStatePath,
        voices: voices))
    {
        var rInit = await engine1.SyncNowAsync();
        if (!rInit.Ok)
            failures.Add($"SyncEngine initial upload failed: {rInit.Detail}");
    }

    using (var engine2 = new SyncEngine(
        () => syncCfg, store, glossary, () => [], _ => { },
        transportFactory: _ => new NonDisposingTransportWrapper(mockTransport),
        readPassword: () => "pwd",
        readPassphrase: () => "PerfGatePassphrase!2026",
        stateFilePath: syncStatePath,
        voices: voices))
    {
        var swCold304 = Stopwatch.StartNew();
        var rCold = await engine2.SyncNowAsync();
        swCold304.Stop();

        var serProp = typeof(SyncEngine).GetProperty("SessionSerializeCountForTest", BindingFlags.Instance | BindingFlags.NonPublic);
        var serCount = Convert.ToInt32(serProp?.GetValue(engine2) ?? -1, CultureInfo.InvariantCulture);

        if (!rCold.Ok || rCold.Summary?.SkippedNotModified != true)
            failures.Add($"SyncEngine cold 304 check failed: Ok={rCold.Ok}, Skipped={rCold.Summary?.SkippedNotModified}, Detail={rCold.Detail}");
        if (serCount != 0)
            failures.Add($"SyncEngine cold 304 pathological re-serialization: count={serCount} (expected 0)");

        CheckBudget("SyncEngine.ColdRestart304(400,E2EE)", swCold304.Elapsed.TotalMilliseconds, 800, $"(reSerialized={serCount})");
    }

    totalSw.Stop();
    Console.WriteLine($"PerfGate completed in {totalSw.Elapsed.TotalSeconds:F2}s.");
    if (failures.Count > 0)
    {
        Console.Error.WriteLine("PerfGate FAILED:");
        foreach (var f in failures) Console.Error.WriteLine($"  - {f}");
        return 1;
    }

    Console.WriteLine("PASS: All performance budgets and invariants satisfied.");
    return 0;
}
finally
{
    try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
}

sealed class InMemorySyncTransport : ISyncTransport
{
    private readonly ConcurrentDictionary<string, (byte[] Data, string ETag)> blobs = new(StringComparer.Ordinal);
    private int etagSeq;

    public Task<SyncTestResult> TestConnectionAsync(CancellationToken ct = default) => Task.FromResult(new SyncTestResult(true));

    public Task<SyncBlobResult> GetAsync(string relativePath, string? ifNoneMatch = null, CancellationToken ct = default)
    {
        if (!blobs.TryGetValue(relativePath, out var entry))
            return Task.FromResult(new SyncBlobResult(SyncBlobStatus.NotFound));
        if (!string.IsNullOrEmpty(ifNoneMatch) && string.Equals(ifNoneMatch, entry.ETag, StringComparison.Ordinal))
            return Task.FromResult(new SyncBlobResult(SyncBlobStatus.NotModified, ETag: entry.ETag));
        return Task.FromResult(new SyncBlobResult(SyncBlobStatus.Ok, entry.Data, entry.ETag));
    }

    public Task<SyncPutResult> PutAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", string? ifMatch = null, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(ifMatch) && blobs.TryGetValue(relativePath, out var existing) && existing.ETag != ifMatch)
            return Task.FromResult(new SyncPutResult(SyncPutStatus.PreconditionFailed));
        var nextTag = $"\"e{Interlocked.Increment(ref etagSeq)}\"";
        blobs[relativePath] = (data, nextTag);
        return Task.FromResult(new SyncPutResult(SyncPutStatus.Ok, nextTag));
    }

    public Task<SyncPutResult> PutIfAbsentAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", CancellationToken ct = default)
    {
        var nextTag = $"\"e{Interlocked.Increment(ref etagSeq)}\"";
        if (!blobs.TryAdd(relativePath, (data, nextTag)))
            return Task.FromResult(new SyncPutResult(SyncPutStatus.PreconditionFailed));
        return Task.FromResult(new SyncPutResult(SyncPutStatus.Ok, nextTag));
    }

    public Task DeleteAsync(string relativePath, CancellationToken ct = default)
    {
        blobs.TryRemove(relativePath, out _);
        return Task.CompletedTask;
    }

    public Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() { }
}

sealed class NonDisposingTransportWrapper(ISyncTransport inner) : ISyncTransport
{
    public Task<SyncTestResult> TestConnectionAsync(CancellationToken ct = default) => inner.TestConnectionAsync(ct);
    public Task<SyncBlobResult> GetAsync(string relativePath, string? ifNoneMatch = null, CancellationToken ct = default) => inner.GetAsync(relativePath, ifNoneMatch, ct);
    public Task<SyncPutResult> PutAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", string? ifMatch = null, CancellationToken ct = default) => inner.PutAsync(relativePath, data, contentType, ifMatch, ct);
    public Task<SyncPutResult> PutIfAbsentAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", string? ifMatch = null, CancellationToken ct = default) => inner.PutIfAbsentAsync(relativePath, data, contentType, ct);
    public Task DeleteAsync(string relativePath, CancellationToken ct = default) => inner.DeleteAsync(relativePath, ct);
    public Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default) => inner.EnsureDirectoryAsync(relativeDir, ct);
    public void Dispose() { }
}
