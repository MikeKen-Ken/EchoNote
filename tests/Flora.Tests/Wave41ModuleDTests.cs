using System.Security.Cryptography;
using System.Text;
using Flora.Speech;
using Xunit;

namespace Flora.Tests;

public sealed class Wave41ModuleDTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("flora-w41-d-").FullName;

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

    private static string AnchorHash(string senderUsername, string chatName, string serverId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{senderUsername}\n{chatName}\ns:{serverId}")));

    // =========================================================================
    // 1. WeChatFolder Cold & 1-Delta Equivalence / Tie-Breaks / Edge Cases
    // =========================================================================

    [Fact]
    public void WeChatFolder_ColdAndOneDelta_PreserveEqualTimestampTieBreaksAndMatchFreshColdScan()
    {
        var wxDir = SubDir("wechat-equiv");
        var baseUtc = new DateTime(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc);

        // c0: multi-file contact whose delta will be mutated in the 1-delta step.
        var c0Dir = Path.Combine(wxDir, "chat_00");
        var c0DeltaDir = Path.Combine(c0Dir, "echonote_delta_001");
        Directory.CreateDirectory(c0DeltaDir);
        var c0Anchor = AnchorHash("me_0", "研发群_00", "1001");
        var c0FullPath = Path.Combine(c0Dir, "chat_full_parsed.json");
        var c0DeltaPath = Path.Combine(c0DeltaDir, "chat_delta_parsed.json");
        File.WriteAllText(c0FullPath, $$"""
            {
              "chat_name": "研发群_00",
              "chat_id": "wx_room_00",
              "watermark_after": { "updated_at": "2026-06-01 09:00:01" },
              "messages": [
                { "time": "2026-06-01 08:00:01", "sender": "我", "sender_username": "me_0", "is_self": true, "server_id": "1001", "content": "c0-a" },
                { "time": "2026-06-01 08:05:01", "sender": "张三", "server_id": "1002", "content": "c0-b" },
                { "time": "2026-06-01 08:10:01", "sender": "张三", "server_id": "1003", "content": "c0-c" }
              ]
            }
            """);
        File.WriteAllText(c0DeltaPath, $$"""
            {
              "chat_name": "研发群_00",
              "chat_id": "wx_room_00",
              "echonote_anchor": "{{c0Anchor}}",
              "watermark_after": { "updated_at": "2026-06-02 10:00:01" },
              "messages": [
                { "time": "2026-06-02 09:00:01", "sender": "李四", "server_id": "1004", "content": "c0-delta-1" },
                { "time": "2026-06-02 09:05:01", "sender": "李四", "server_id": "1005", "content": "c0-delta-2" }
              ]
            }
            """);
        File.SetLastWriteTimeUtc(c0FullPath, baseUtc.AddSeconds(1));
        File.SetLastWriteTimeUtc(c0DeltaPath, baseUtc.AddSeconds(2));

        // c1: weakly ascending across delta (newer mtime -> fileOrder 0) and full (older mtime -> fileOrder 1)
        // with equal timestamps both within files and across files.
        var c1Dir = Path.Combine(wxDir, "chat_01");
        var c1DeltaDir = Path.Combine(c1Dir, "echonote_delta_001");
        Directory.CreateDirectory(c1DeltaDir);
        var c1Anchor = AnchorHash("me_1", "产品群_01", "2001");
        var c1FullPath = Path.Combine(c1Dir, "chat_full_parsed.json");
        var c1DeltaPath = Path.Combine(c1DeltaDir, "chat_delta_parsed.json");
        File.WriteAllText(c1DeltaPath, $$"""
            {
              "chat_name": "产品群_01",
              "chat_id": "wx_room_01",
              "echonote_anchor": "{{c1Anchor}}",
              "messages": [
                { "time": "2026-06-05 10:00:02", "sender": "王五", "server_id": "2010", "content": "eq-d0" },
                { "time": "2026-06-05 10:00:02", "sender": "王五", "server_id": "2011", "content": "eq-d1" }
              ]
            }
            """);
        File.WriteAllText(c1FullPath, """
            {
              "chat_name": "产品群_01",
              "chat_id": "wx_room_01",
              "messages": [
                { "time": "2026-06-05 10:00:02", "sender": "我", "sender_username": "me_1", "is_self": true, "server_id": "2001", "content": "eq-f0" },
                { "time": "2026-06-05 10:00:02", "sender": "赵六", "server_id": "2002", "content": "eq-f1" },
                { "time": "2026-06-05 11:00:02", "sender": "赵六", "server_id": "2003", "content": "after-eq" }
              ]
            }
            """);
        File.SetLastWriteTimeUtc(c1FullPath, baseUtc.AddSeconds(3));
        File.SetLastWriteTimeUtc(c1DeltaPath, baseUtc.AddSeconds(4));

        // c2: weakly descending timestamps with equal-timestamp tie breaks.
        var c2Dir = Path.Combine(wxDir, "chat_02");
        Directory.CreateDirectory(c2Dir);
        var c2FullPath = Path.Combine(c2Dir, "chat_full_parsed.json");
        File.WriteAllText(c2FullPath, """
            {
              "chat_name": "测试群_02",
              "chat_id": "wx_room_02",
              "messages": [
                { "time": "2026-06-06 12:00:03", "sender": "A", "server_id": "3001", "content": "desc-1" },
                { "time": "2026-06-06 10:30:03", "sender": "A", "server_id": "3002", "content": "desc-eq-1" },
                { "time": "2026-06-06 10:30:03", "sender": "B", "server_id": "3003", "content": "desc-eq-2" },
                { "time": "2026-06-06 09:00:03", "sender": "B", "server_id": "3004", "content": "desc-last" }
              ]
            }
            """);
        File.SetLastWriteTimeUtc(c2FullPath, baseUtc.AddSeconds(5));

        // c3: out-of-order timestamps + equal-timestamp tie breaks + 1 undated message.
        var c3Dir = Path.Combine(wxDir, "chat_03");
        Directory.CreateDirectory(c3Dir);
        var c3FullPath = Path.Combine(c3Dir, "chat_full_parsed.json");
        File.WriteAllText(c3FullPath, """
            {
              "chat_name": "运维群_03",
              "chat_id": "wx_room_03",
              "messages": [
                { "time": "2026-06-08 09:00:04", "sender": "C", "server_id": "4001", "content": "oo-early" },
                { "time": "2026-06-08 13:00:04", "sender": "C", "server_id": "4002", "content": "oo-top" },
                { "time": "2026-06-08 11:00:04", "sender": "C", "server_id": "4003", "content": "oo-eq-1" },
                { "time": "13:17", "sender": "C", "server_id": "4004", "content": "oo-undated" },
                { "time": "2026-06-08 11:00:04", "sender": "D", "server_id": "4005", "content": "oo-eq-2" },
                { "time": "2026-06-08 10:00:04", "sender": "D", "server_id": "4006", "content": "oo-mid" }
              ]
            }
            """);
        File.SetLastWriteTimeUtc(c3FullPath, baseUtc.AddSeconds(6));

        // c4: single-file strictly ascending timestamps.
        var c4Dir = Path.Combine(wxDir, "chat_04");
        Directory.CreateDirectory(c4Dir);
        var c4FullPath = Path.Combine(c4Dir, "chat_full_parsed.json");
        File.WriteAllText(c4FullPath, """
            {
              "chat_name": "设计群_04",
              "chat_id": "wx_room_04",
              "messages": [
                { "time": "2026-06-07 07:00:05", "sender": "E", "server_id": "5001", "content": "asc-1" },
                { "time": "2026-06-07 07:05:05", "sender": "E", "server_id": "5002", "content": "asc-2" },
                { "time": "2026-06-07 07:10:05", "sender": "E", "server_id": "5003", "content": "asc-3" }
              ]
            }
            """);
        File.SetLastWriteTimeUtc(c4FullPath, baseUtc.AddSeconds(7));

        var cold = WeChatFolder.Scan(wxDir);
        Assert.Equal(5, cold.Threads.Count);
        Assert.Equal(23, cold.Messages.Count);
        Assert.Equal(1, cold.Coverage.Undated);
        Assert.Equal(new DateTime(2026, 6, 1, 8, 0, 1), cold.Coverage.First);
        Assert.Equal(new DateTime(2026, 6, 8, 13, 0, 4), cold.Coverage.Last);
        Assert.Equal(new DateTime(2026, 6, 2, 10, 0, 1), cold.Coverage.Watermark);

        // Verify global descending ordinal order.
        for (var i = 1; i < cold.Messages.Count; i++)
            Assert.True(string.CompareOrdinal(cold.Messages[i - 1].Time, cold.Messages[i].Time) >= 0);

        // Verify equal-timestamp (fileOrder, rowOrder) tie-breaks in both Messages and Threads.
        var c1Conv = cold.Messages.First(m => m.ChatId == "wx_room_01").ConversationId;
        Assert.Equal(["after-eq", "eq-d0", "eq-d1", "eq-f0", "eq-f1"],
            cold.Messages.Where(m => m.ConversationId == c1Conv).Select(m => m.Text).ToArray());
        Assert.Equal(["eq-d0", "eq-d1", "eq-f0", "eq-f1", "after-eq"],
            cold.Threads[c1Conv].Messages.Select(m => m.Text).ToArray());

        var c2Conv = cold.Messages.First(m => m.ChatId == "wx_room_02").ConversationId;
        Assert.Equal(["desc-1", "desc-eq-1", "desc-eq-2", "desc-last"],
            cold.Messages.Where(m => m.ConversationId == c2Conv).Select(m => m.Text).ToArray());
        Assert.Equal(["desc-last", "desc-eq-1", "desc-eq-2", "desc-1"],
            cold.Threads[c2Conv].Messages.Select(m => m.Text).ToArray());

        var c3Conv = cold.Messages.First(m => m.ChatId == "wx_room_03").ConversationId;
        Assert.Equal(["oo-top", "oo-eq-1", "oo-eq-2", "oo-mid", "oo-early", "oo-undated"],
            cold.Messages.Where(m => m.ConversationId == c3Conv).Select(m => m.Text).ToArray());
        Assert.Equal(["oo-early", "oo-mid", "oo-eq-1", "oo-eq-2", "oo-top", "oo-undated"],
            cold.Threads[c3Conv].Messages.Select(m => m.Text).ToArray());

        var c4Conv = cold.Messages.First(m => m.ChatId == "wx_room_04").ConversationId;
        Assert.Equal(["asc-3", "asc-2", "asc-1"],
            cold.Messages.Where(m => m.ConversationId == c4Conv).Select(m => m.Text).ToArray());
        Assert.Equal(["asc-1", "asc-2", "asc-3"],
            cold.Threads[c4Conv].Messages.Select(m => m.Text).ToArray());

        // 1-delta update on c0 (adds a newer message, an equal-timestamp message, and advances watermark).
        var c0Conv = cold.Messages.First(m => m.ChatId == "wx_room_00").ConversationId;
        var prevThreads = cold.Threads.Where(kv => kv.Key != c0Conv).ToDictionary(kv => kv.Key, kv => kv.Value);
        File.WriteAllText(c0DeltaPath, $$"""
            {
              "chat_name": "研发群_00",
              "chat_id": "wx_room_00",
              "echonote_anchor": "{{c0Anchor}}",
              "watermark_after": { "updated_at": "2026-06-09 14:00:01" },
              "messages": [
                { "time": "2026-06-02 09:00:01", "sender": "李四", "server_id": "1004", "content": "c0-delta-1" },
                { "time": "2026-06-02 09:05:01", "sender": "李四", "server_id": "1005", "content": "c0-delta-2" },
                { "time": "2026-06-02 09:05:01", "sender": "李四", "server_id": "1006", "content": "c0-delta-2b" },
                { "time": "2026-06-09 14:00:01", "sender": "李四", "server_id": "1007", "content": "c0-delta-3" }
              ]
            }
            """);
        File.SetLastWriteTimeUtc(c0DeltaPath, baseUtc.AddSeconds(20));

        var incremental = WeChatFolder.Scan(wxDir, previous: cold);
        var freshCold = WeChatFolder.Scan(wxDir);

        Assert.Equal(freshCold.Coverage, incremental.Coverage);
        Assert.Equal(freshCold.Messages.Count, incremental.Messages.Count);
        for (var i = 0; i < freshCold.Messages.Count; i++)
        {
            var expected = freshCold.Messages[i];
            var actual = incremental.Messages[i];
            Assert.Equal(expected.ConversationId, actual.ConversationId);
            Assert.Equal(expected.ChatId, actual.ChatId);
            Assert.Equal(expected.Time, actual.Time);
            Assert.Equal(expected.Sender, actual.Sender);
            Assert.Equal(expected.Text, actual.Text);
        }

        Assert.Equal(freshCold.Threads.Count, incremental.Threads.Count);
        foreach (var (cid, expectedThread) in freshCold.Threads)
        {
            Assert.True(incremental.Threads.TryGetValue(cid, out var actualThread));
            Assert.Equal(expectedThread.Title, actualThread.Title);
            Assert.Equal(expectedThread.Last, actualThread.Last);
            Assert.Equal(expectedThread.Messages.Length, actualThread.Messages.Length);
            for (var i = 0; i < expectedThread.Messages.Length; i++)
            {
                Assert.Equal(expectedThread.Messages[i].Time, actualThread.Messages[i].Time);
                Assert.Equal(expectedThread.Messages[i].Text, actualThread.Messages[i].Text);
            }
        }

        // Unchanged contacts reuse the exact same ChatThread instance.
        foreach (var (cid, thread) in prevThreads)
            Assert.Same(thread, incremental.Threads[cid]);
    }

    [Fact]
    public void WeChatFolder_BoundaryCases_TargetedScan_OrphanedDelta_MaxBytes_MaxRows_AndMaxTotal()
    {
        // 1. TargetedScan + orphaned echonote_delta_* without valid anchor + MaxBytes skip.
        var wxDir = SubDir("wechat-boundaries");
        var validDir = Path.Combine(wxDir, "valid_chat");
        var validDeltaDir = Path.Combine(validDir, "echonote_delta_001");
        Directory.CreateDirectory(validDeltaDir);
        var validAnchor = AnchorHash("me_v", "有效群", "1");
        File.WriteAllText(Path.Combine(validDir, "chat_full_parsed.json"), """
            {"chat_name":"有效群","chat_id":"wx_valid","messages":[{"time":"2026-07-01 09:00:00","sender":"我","sender_username":"me_v","is_self":true,"server_id":"1","content":"valid-base"}]}
            """);
        File.WriteAllText(Path.Combine(validDeltaDir, "chat_delta_parsed.json"), $$"""
            {"chat_name":"有效群","chat_id":"wx_valid","echonote_anchor":"{{validAnchor}}","messages":[{"time":"2026-07-01 10:00:00","sender":"友","server_id":"2","content":"valid-delta"}]}
            """);

        // Orphaned delta with wrong anchor inside valid_chat -> must be skipped.
        var badAnchorDir = Path.Combine(validDir, "echonote_delta_999");
        Directory.CreateDirectory(badAnchorDir);
        File.WriteAllText(Path.Combine(badAnchorDir, "chat_delta_parsed.json"), """
            {"chat_name":"有效群","chat_id":"wx_valid","echonote_anchor":"0000000000000000000000000000000000000000000000000000000000000000","messages":[{"time":"2026-07-01 11:00:00","sender":"假","server_id":"3","content":"orphan-wrong-anchor"}]}
            """);

        // Orphaned delta with no parent baseline at all -> must be skipped.
        var orphanDir = Path.Combine(wxDir, "orphan_only", "echonote_delta_001");
        Directory.CreateDirectory(orphanDir);
        File.WriteAllText(Path.Combine(orphanDir, "chat_delta_parsed.json"), $$"""
            {"chat_name":"孤立群","chat_id":"wx_orphan","echonote_anchor":"{{validAnchor}}","messages":[{"time":"2026-07-01 12:00:00","sender":"孤","server_id":"4","content":"orphan-no-base"}]}
            """);

        // Other valid contact (should be excluded by TargetedScan) + oversized > MaxBytes file.
        var otherDir = Path.Combine(wxDir, "other_chat");
        Directory.CreateDirectory(otherDir);
        File.WriteAllText(Path.Combine(otherDir, "chat_full_parsed.json"), """
            {"chat_name":"其他群","chat_id":"wx_other","messages":[{"time":"2026-07-01 08:00:00","sender":"乙","server_id":"5","content":"other-msg"}]}
            """);
        var hugeDir = Path.Combine(wxDir, "too_big");
        Directory.CreateDirectory(hugeDir);
        using (var fs = File.Create(Path.Combine(hugeDir, "chat_full_parsed.json")))
            fs.SetLength(WeChatSnapshot.MaxBytes + 1);

        var fullScan = WeChatFolder.Scan(wxDir);
        Assert.True(fullScan.Skipped >= 3);
        Assert.DoesNotContain(fullScan.Messages, m => m.Text.Contains("orphan"));
        Assert.Equal(3, fullScan.Messages.Count);

        // Empty conversationIds returns empty snapshot cleanly.
        var emptyTargeted = WeChatFolder.Scan(wxDir, conversationIds: new HashSet<string>(StringComparer.Ordinal));
        Assert.Empty(emptyTargeted.Messages);
        Assert.Empty(emptyTargeted.Threads);
        Assert.Equal(0, emptyTargeted.FileCount);

        // Single conversationIds returns only valid_chat and skips other_chat while still excluding orphan deltas.
        var validConvId = fullScan.Messages.First(m => m.ChatId == "wx_valid").ConversationId;
        var targeted = WeChatFolder.Scan(wxDir, conversationIds: new HashSet<string>(StringComparer.Ordinal) { validConvId });
        Assert.Equal(2, targeted.Messages.Count);
        Assert.All(targeted.Messages, m => Assert.Equal(validConvId, m.ConversationId));
        Assert.DoesNotContain(targeted.Messages, m => m.Text.Contains("orphan"));

        // 2. MaxTotal (128 MB) limit triggers Limited = true and Skipped >= 1.
        var totalDir = SubDir("wechat-max-total");
        var baseTime = new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc);
        var padding = new string(' ', 28 * 1024 * 1024); // 28 MB < 32 MB MaxBytes; 5 * 28 MB = 140 MB > 128 MB MaxTotal.
        for (var i = 0; i < 5; i++)
        {
            var contactDir = Path.Combine(totalDir, $"big_{i}");
            Directory.CreateDirectory(contactDir);
            var p = Path.Combine(contactDir, "chat_full_parsed.json");
            File.WriteAllText(p, $$"""{"chat_name":"大群_{{i}}","chat_id":"wx_big_{{i}}","messages":[{"time":"2026-07-02 09:0{{i}}:00","sender":"A","server_id":"{{i + 1}}","content":"msg-{{i}}"}]}""" + padding);
            File.SetLastWriteTimeUtc(p, baseTime.AddSeconds(i));
        }
        var maxTotalScan = WeChatFolder.Scan(totalDir);
        Assert.True(maxTotalScan.Limited);
        Assert.Equal(1, maxTotalScan.Skipped);
        Assert.Equal(4, maxTotalScan.FileCount);

        // 3. MaxRows (200,000) across files triggers Limited = true and Skipped >= 1.
        var rowsDir = SubDir("wechat-max-rows");
        static string BuildRowsJson(string chatName, string chatId, int count, int startId)
        {
            var sb = new StringBuilder(count * 68 + 128);
            sb.Append("{\"chat_name\":\"").Append(chatName).Append("\",\"chat_id\":\"").Append(chatId).Append("\",\"messages\":[");
            for (var i = 0; i < count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"time\":\"2026-07-03 10:00:00\",\"sender\":\"U\",\"server_id\":\"")
                  .Append(startId + i).Append("\",\"content\":\"r\"}");
            }
            sb.Append("]}");
            return sb.ToString();
        }
        var rDir1 = Path.Combine(rowsDir, "r1");
        var rDir2 = Path.Combine(rowsDir, "r2");
        Directory.CreateDirectory(rDir1);
        Directory.CreateDirectory(rDir2);
        var rFile1 = Path.Combine(rDir1, "chat_full_parsed.json");
        var rFile2 = Path.Combine(rDir2, "chat_full_parsed.json");
        File.WriteAllText(rFile1, BuildRowsJson("行群1", "wx_rows_1", 120_000, 1));
        File.WriteAllText(rFile2, BuildRowsJson("行群2", "wx_rows_2", 90_000, 200_000));
        File.SetLastWriteTimeUtc(rFile1, baseTime.AddSeconds(10));
        File.SetLastWriteTimeUtc(rFile2, baseTime.AddSeconds(5));

        var maxRowsScan = WeChatFolder.Scan(rowsDir);
        Assert.True(maxRowsScan.Limited);
        Assert.True(maxRowsScan.Skipped >= 1);
        Assert.Equal(120_000, maxRowsScan.Messages.Count);
    }

    // =========================================================================
    // 2. TurnSplitter Embedding Cache Hit Count (including null memoization)
    // =========================================================================

    [Fact]
    public void TurnSplitter_MemoizesWindowEmbeddingsAcrossRecursion_IncludingNulls()
    {
        const int rate = Recognizer.SampleRate; // 16000
        // 14.0s buffer with speaker changes at 2.5s, 5.0s, and 9.5s so recursive Find runs multiple levels
        // on both Find(0, cut) and Find(cut, len).
        var totalSamples = 14 * rate;
        var audio = new float[totalSamples];
        for (var i = 0; i < totalSamples; i++)
            audio[i] = i;

        static float[]? SpeakerVectorForRange(int start, int length)
        {
            var mid = start + length / 2;
            if (mid < (int)(2.5 * rate)) return [1f, 0f, 0f, 0f];
            if (mid < (int)(5.0 * rate)) return [0f, 1f, 0f, 0f];
            if (mid < (int)(9.5 * rate)) return [0f, 0f, 1f, 0f];
            return [0f, 0f, 0f, 1f];
        }

        // Phase A: all windows non-null.
        var callCounts = new Dictionary<(int Start, int Length), int>();
        var totalCalls = 0;
        float[]? Embed(float[] slice)
        {
            totalCalls++;
            var key = ((int)slice[0], slice.Length);
            callCounts[key] = callCounts.GetValueOrDefault(key) + 1;
            return SpeakerVectorForRange(key.Item1, key.Length);
        }

        var cuts = TurnSplitter.Points(audio, Embed);
        Assert.True(cuts.Count >= 2, $"Expected >= 2 speaker cut points, got {cuts.Count}");

        var windowSamples = (int)(TurnSplitter.Window * rate);
        var hopSamples = (int)(TurnSplitter.Hop * rate);
        var maxUniqueWindows = 1 + (totalSamples - windowSamples) / hopSamples; // 25 windows for 14s

        Assert.True(totalCalls <= maxUniqueWindows, $"Expected <= {maxUniqueWindows} cached calls, got {totalCalls}");
        Assert.All(callCounts, kv => Assert.Equal(1, kv.Value));

        // Verify uncached recursive Find would have evaluated strictly more windows (proving multi-level reuse).
        int uncachedEquivalent = CountUncachedEvaluations(0, totalSamples, cuts, windowSamples, hopSamples, (int)(TurnSplitter.MinLine * rate));
        Assert.True(totalCalls < uncachedEquivalent, $"Expected {totalCalls} < uncached {uncachedEquivalent}");

        // Phase B: null-returning windows are ALSO memoized (called at most once per (st, w)).
        var nullTargetStarts = new HashSet<int> { 16_000, 96_000, 160_000 };
        var nullCallCounts = new Dictionary<(int Start, int Length), int>();
        var nullTotalCalls = 0;
        float[]? EmbedWithNulls(float[] slice)
        {
            nullTotalCalls++;
            var st = (int)slice[0];
            var key = (st, slice.Length);
            nullCallCounts[key] = nullCallCounts.GetValueOrDefault(key) + 1;
            if (nullTargetStarts.Contains(st)) return null;
            return SpeakerVectorForRange(st, slice.Length);
        }

        var cutsWithNulls = TurnSplitter.Points(audio, EmbedWithNulls);
        Assert.True(cutsWithNulls.Count >= 2);
        Assert.True(nullTotalCalls <= maxUniqueWindows);
        Assert.All(nullCallCounts, kv => Assert.Equal(1, kv.Value));
        foreach (var nullSt in nullTargetStarts)
        {
            if (nullCallCounts.TryGetValue((nullSt, windowSamples), out var c))
                Assert.Equal(1, c);
        }
    }

    private static int CountUncachedEvaluations(int from, int to, List<int> cuts, int w, int hop, int minLine)
    {
        if (to - from < minLine) return 0;
        var count = 0;
        for (var st = from; st + w <= to; st += hop) count++;
        var innerCut = cuts.FirstOrDefault(c => c > from && c < to);
        if (innerCut > 0)
        {
            count += CountUncachedEvaluations(from, innerCut, cuts, w, hop, minLine);
            count += CountUncachedEvaluations(innerCut, to, cuts, w, hop, minLine);
        }
        return count;
    }

    // =========================================================================
    // 3. MeetingRedo No-Cut Skips Re-ASR & Preserves Original Text/Lang
    // =========================================================================

    [Fact]
    public void MeetingRedo_SingleSpeakerLinesWithNoCuts_SkipRecognizeAndPreserveText()
    {
        const int rate = Recognizer.SampleRate; // 16000
        // 30s audio buffer where sample value encodes exact sample index.
        var audio = new float[30 * rate];
        for (var i = 0; i < audio.Length; i++)
            audio[i] = i;

        // Speaker A: [0s, 10s) and [22s, 25s)
        // Speaker B: [10s, 21.8s) and [25s, 28s)
        // Line l4 (1.8s) and l5 (5.0s) are single-speaker B lines (>= 1.4s), given wrong live Voice=0
        // so Plan records them as relabelled while skipping recognize() completely.
        // Line l6 (6.0s: 22s..28s) switches from A to B at 25s (3.0s into clip).
        var lines = new List<TranscriptLine>
        {
            new() { Id = "l1", T = 0.0, End = 5.0, Speaker = "them", Voice = 0, Src = "Speaker A line 1", SrcLang = "en" },
            new() { Id = "l2", T = 5.0, End = 10.0, Speaker = "them", Voice = 0, Src = "Speaker A line 2", SrcLang = "en" },
            new() { Id = "l3", T = 10.0, End = 15.0, Speaker = "them", Voice = 1, Src = "发言人B第一句", SrcLang = "zh" },
            new() { Id = "l4", T = 15.0, End = 16.8, Speaker = "them", Voice = 0, Src = "Short single speaker 1.8s", SrcLang = "en" },
            new() { Id = "l5", T = 16.8, End = 21.8, Speaker = "them", Voice = 0, Src = "Long single speaker 5.0s", SrcLang = "ja" },
            new() { Id = "l6", T = 22.0, End = 28.0, Speaker = "them", Voice = 0, Src = "Mixed speakers to split", SrcLang = "zh" },
        };

        float[]? Embed(float[] slice)
        {
            if (slice.Length == 0) return null;
            var mid = (int)slice[slice.Length / 2];
            var sec = mid / (double)rate;
            if (sec < 10.0 || (sec >= 22.0 && sec < 25.0))
                return [1f, 0f];
            return [0f, 1f];
        }

        var recognizeCalls = new List<(int FirstSample, int Length)>();
        Recognized Recognize(float[] slice)
        {
            recognizeCalls.Add(((int)slice[0], slice.Length));
            var mid = (int)slice[slice.Length / 2];
            return mid < 25 * rate
                ? new Recognized("Split part A", "en")
                : new Recognized("切分部分B", "zh");
        }

        var plan = MeetingRedo.Run(audio, lines, Embed, Recognize);

        // Only the split line l6's 2 sub-segments were passed to recognize().
        // Zero recognize() calls for l1..l5 (including 1.8s l4 and 5.0s l5)!
        Assert.Equal(2, recognizeCalls.Count);
        Assert.All(recognizeCalls, c =>
        {
            Assert.True(c.FirstSample >= 22 * rate, $"Unexpected recognize call starting at sample {c.FirstSample}");
            Assert.True(c.Length < 6 * rate, $"Unexpected whole-clip recognize call of length {c.Length}");
        });

        Assert.Equal(1, plan.Split);
        Assert.Equal(2, plan.Relabelled);

        // Single-speaker relabelled lines preserve exact original Src and SrcLang.
        var p4 = Assert.Single(plan.Lines["l4"]);
        Assert.Equal("Short single speaker 1.8s", p4.Text);
        Assert.Equal("en", p4.Lang);
        Assert.Equal(1, p4.Voice);

        var p5 = Assert.Single(plan.Lines["l5"]);
        Assert.Equal("Long single speaker 5.0s", p5.Text);
        Assert.Equal("ja", p5.Lang);
        Assert.Equal(1, p5.Voice);

        // Split line produces 2 distinct speaker pieces with re-recognized text/lang.
        var p6 = plan.Lines["l6"];
        Assert.Equal(2, p6.Count);
        Assert.Equal("Split part A", p6[0].Text);
        Assert.Equal("en", p6[0].Lang);
        Assert.Equal(0, p6[0].Voice);
        Assert.Equal("切分部分B", p6[1].Text);
        Assert.Equal("zh", p6[1].Lang);
        Assert.Equal(1, p6[1].Voice);
    }

    // =========================================================================
    // 4. TodoCenter Multi-Source / Multi-Hit Legacy Quote Migration & No-Rescan
    // =========================================================================

    [Fact]
    public async Task TodoCenter_MigratesMultiSourceAndMultiHitLegacyQuotes_PreservesOnConfirm_AndSkipsHistoricalRescan()
    {
        var store = new SessionStore(SubDir("todo-m4-store"));
        var book = new ResearchBook(SubDir("todo-m4-book"));

        // Session A (older) and Session B (newer) for a multi-source legacy commitment.
        var sA = store.Begin();
        store.Mutate(sA.Id, x =>
        {
            x.Title = "历史评审A";
            x.StartedAt = new DateTime(2026, 9, 1, 9, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { Id = "line-a-1", T = 10.0, Speaker = "them", Src = "A会议承诺内容" });
        });
        store.End();

        var sB = store.Begin();
        store.Mutate(sB.Id, x =>
        {
            x.Title = "历史评审B";
            x.StartedAt = new DateTime(2026, 9, 10, 9, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { Id = "line-b-1", T = 20.0, Speaker = "them", Src = "B会议补充承诺" });
        });
        store.End();

        // Session C with two lines that hash to the exact same legacy Quote key (multi-hit).
        var sC = store.Begin();
        store.Mutate(sC.Id, x =>
        {
            x.Title = "多命中会议C";
            x.StartedAt = new DateTime(2026, 9, 15, 9, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { Id = "line-c-2", T = 30.0, Speaker = "them", Src = "重复时间句" });
            x.Lines.Add(new TranscriptLine { Id = "line-c-1", T = 30.0, Speaker = "them", Src = "重复时间句" });
        });
        store.End();

        // Session D created then deleted -> unresolvable legacy key.
        var sDeleted = store.Begin();
        store.Mutate(sDeleted.Id, x =>
        {
            x.Title = "已删除会议D";
            x.StartedAt = new DateTime(2026, 9, 20, 9, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { Id = "line-d-1", T = 5.0, Speaker = "them", Src = "已删除的承诺" });
        });
        store.End();

        // Seed 60 extra historical sessions to verify unchanged sessions are not re-scanned on subsequent live bumps.
        for (var i = 0; i < 60; i++)
        {
            var sh = store.Begin();
            store.Mutate(sh.Id, x =>
            {
                x.Title = $"历史归档 #{i}";
                x.StartedAt = new DateTime(2026, 8, 1, 9, 0, 0, DateTimeKind.Utc).AddHours(i);
                for (var j = 0; j < 20; j++)
                    x.Lines.Add(new TranscriptLine { Id = $"h-{i}-{j}", T = j * 2.0, Speaker = "them", Src = $"历史句子 {i}-{j}" });
            });
            store.End();
        }

        var keyA = Evidence.From(store.Snapshot(sA.Id)!, includeQuotes: true).Single(e => e.QuoteLineId == "line-a-1").Key;
        var keyB = Evidence.From(store.Snapshot(sB.Id)!, includeQuotes: true).Single(e => e.QuoteLineId == "line-b-1").Key;
        var keyMulti = Evidence.From(store.Snapshot(sC.Id)!, includeQuotes: true).First(e => e.QuoteLineId == "line-c-1").Key;
        var keyDeleted = Evidence.From(store.Snapshot(sDeleted.Id)!, includeQuotes: true).Single(e => e.QuoteLineId == "line-d-1").Key;
        store.Delete(sDeleted.Id);

        var multiSourceAction = book.Confirm(
            null, "多源遗留承诺", "Alice", "2026-10-10", ActionState.Open,
            [keyA, keyB], DateTime.UtcNow, quoteLineId: null, quoteLineIds: null);
        var multiHitAction = book.Confirm(
            null, "多命中遗留承诺", "Bob", "2026-10-12", ActionState.Open,
            [keyMulti], DateTime.UtcNow, quoteLineId: null, quoteLineIds: null);
        var unresolvableAction = book.Confirm(
            null, "未解析遗留承诺", "Carol", "2026-10-15", ActionState.Open,
            [keyDeleted], DateTime.UtcNow, quoteLineId: null, quoteLineIds: null);

        Assert.Null(multiSourceAction.QuoteLineId);
        Assert.Null(multiSourceAction.QuoteLineIds);
        Assert.Null(multiHitAction.QuoteLineId);
        Assert.Null(multiHitAction.QuoteLineIds);

        // First CollectUnified migrates multi-source and multi-hit legacy quotes into QuoteLineIds.
        var entries = TodoCenter.CollectUnified(store, book, includeArchived: true, out var snapshot);
        var byId = book.Read().Actions.ToDictionary(a => a.Id);

        var migratedMulti = byId[multiSourceAction.Id];
        Assert.Null(migratedMulti.QuoteLineId);
        Assert.NotNull(migratedMulti.QuoteLineIds);
        Assert.Equal("line-a-1", migratedMulti.QuoteLineIds![keyA]);
        Assert.Equal("line-b-1", migratedMulti.QuoteLineIds[keyB]);
        Assert.Equal(sB.Id, Assert.Single(entries, e => e.LinkedActionId == multiSourceAction.Id).SessionId);

        var migratedHit = byId[multiHitAction.Id];
        Assert.Null(migratedHit.QuoteLineId);
        Assert.NotNull(migratedHit.QuoteLineIds);
        // Deterministic ordinal LineId winner ("line-c-1" < "line-c-2").
        Assert.Equal("line-c-1", migratedHit.QuoteLineIds![keyMulti]);
        Assert.Equal(sC.Id, Assert.Single(entries, e => e.LinkedActionId == multiHitAction.Id).SessionId);

        var unresolvedAfter = byId[unresolvableAction.Id];
        Assert.Null(unresolvedAfter.QuoteLineId);
        Assert.Null(unresolvedAfter.QuoteLineIds);
        Assert.Equal("", Assert.Single(entries, e => e.LinkedActionId == unresolvableAction.Id).SessionId);

        // ResearchBook.Confirm edit with quoteLineIds: null must preserve migrated QuoteLineIds!
        var expectedMulti = snapshot[multiSourceAction.Id];
        var editedMulti = book.Confirm(
            expectedMulti.Id, "多源遗留承诺（已更新）", "Alice", "2026-10-11", ActionState.Changed,
            expectedMulti.Sources, DateTime.UtcNow, quoteLineId: null, expected: expectedMulti, quoteLineIds: null);
        Assert.NotNull(editedMulti.QuoteLineIds);
        Assert.Equal("line-a-1", editedMulti.QuoteLineIds![keyA]);
        Assert.Equal("line-b-1", editedMulti.QuoteLineIds[keyB]);

        // StaleActionException check: old pre-migration snapshot is rejected cleanly, and value-equal clone succeeds.
        Assert.Throws<StaleActionException>(() => book.Confirm(
            multiSourceAction.Id, "过期写入", "Alice", "2026-10-11", ActionState.Done,
            multiSourceAction.Sources, DateTime.UtcNow, expected: multiSourceAction));
        var clonedExpected = editedMulti with
        {
            Sources = [.. editedMulti.Sources],
            QuoteLineIds = new Dictionary<string, string>(editedMulti.QuoteLineIds, StringComparer.Ordinal),
        };
        Assert.True(LinkedAction.SameVersion(editedMulti, clonedExpected));
        var doneMulti = book.Confirm(
            clonedExpected.Id, clonedExpected.Title, clonedExpected.Owner, clonedExpected.Due, ActionState.Done,
            clonedExpected.Sources, DateTime.UtcNow, expected: clonedExpected);
        Assert.Equal(ActionState.Done, doneMulti.State);

        // Record EditVersions of historical sessions + research.json write timestamp before live mutation.
        var verA = store.GetEditVersion(sA.Id);
        var verB = store.GetEditVersion(sB.Id);
        var verC = store.GetEditVersion(sC.Id);
        var researchPath = Path.Combine(root, "todo-m4-book", "research.json");
        var researchStampBefore = File.GetLastWriteTimeUtc(researchPath);
        var mutationBefore = store.StoreMutationVersion;

        // Add and mutate an unrelated live session -> StoreMutationVersion bumps, historical EditVersions stay unchanged.
        var sLive = store.Begin();
        for (var k = 0; k < 5; k++)
        {
            store.UpsertLine(sLive.Id, new TranscriptLine { Id = $"live-{k}", T = k + 1, Speaker = "them", Src = $"实时发言 {k}" });
            var count = TodoCenter.CountPendingUnified(store, book, includeArchived: false);
            Assert.Equal(2, count); // multiHitAction + unresolvableAction (doneMulti is Done)
        }
        Assert.True(store.StoreMutationVersion > mutationBefore);
        Assert.Equal(verA, store.GetEditVersion(sA.Id));
        Assert.Equal(verB, store.GetEditVersion(sB.Id));
        Assert.Equal(verC, store.GetEditVersion(sC.Id));
        Assert.Equal(researchStampBefore, File.GetLastWriteTimeUtc(researchPath));

        // Explicit MigrateLegacyQuotesAsync also handles un-migrated actions and respects concurrency safely.
        var sE = store.Begin();
        store.Mutate(sE.Id, x =>
        {
            x.Title = "异步迁移会议E";
            x.StartedAt = new DateTime(2026, 9, 25, 9, 0, 0, DateTimeKind.Utc);
            x.Lines.Add(new TranscriptLine { Id = "line-e-1", T = 12.0, Speaker = "them", Src = "异步迁移原话一" });
            x.Lines.Add(new TranscriptLine { Id = "line-e-2", T = 15.0, Speaker = "them", Src = "异步迁移原话二" });
        });
        store.End();
        var snapE = store.Snapshot(sE.Id)!;
        var keyE1 = Evidence.From(snapE, includeQuotes: true).Single(e => e.QuoteLineId == "line-e-1").Key;
        var keyE2 = Evidence.From(snapE, includeQuotes: true).Single(e => e.QuoteLineId == "line-e-2").Key;
        var asyncAction = book.Confirm(null, "异步迁移待办", "Dave", "2026-10-20", ActionState.Open, [keyE1, keyE2], DateTime.UtcNow);
        Assert.Null(asyncAction.QuoteLineIds);

        await TodoCenter.MigrateLegacyQuotesAsync(store, book);
        var afterAsync = book.Read().Actions.Single(a => a.Id == asyncAction.Id);
        Assert.NotNull(afterAsync.QuoteLineIds);
        Assert.Equal("line-e-1", afterAsync.QuoteLineIds![keyE1]);
        Assert.Equal("line-e-2", afterAsync.QuoteLineIds[keyE2]);
    }

    // =========================================================================
    // 5. UiRefreshCoalescer & StoreMutationVersion Invalidation Logic
    // =========================================================================

    [Fact]
    public void UiRefreshCoalescer_CoalescesBursts_EscalatesFull_EnforcesCooldown_AndCancelsCleanly()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UiRefreshCoalescer(-1));

        long nowMs = 1000;
        var coalescer = new UiRefreshCoalescer(180, () => nowMs);

        // Rapid LinesOnly bursts coalesce into a single timer schedule.
        Assert.Equal(180, coalescer.Request(false));
        Assert.Null(coalescer.Request(false));
        Assert.Null(coalescer.Request(false));

        // Full dominates pending LinesOnly without scheduling a second timer.
        Assert.Null(coalescer.Request(true));
        Assert.Null(coalescer.Request(false));

        Assert.True(coalescer.TryConsume(out var full1));
        Assert.True(full1);
        Assert.False(coalescer.TryConsume(out var fullAfter));
        Assert.False(fullAfter);

        // Cooldown window: 50ms after consume -> remaining delay is 130ms.
        nowMs = 1050;
        Assert.Equal(130, coalescer.Request(false));
        nowMs = 1180;
        Assert.True(coalescer.TryConsume(out var full2));
        Assert.False(full2);

        // Very near end of cooldown (179ms elapsed) -> minimum 1ms delay.
        nowMs = 1359;
        Assert.Equal(1, coalescer.Request(false));
        coalescer.Cancel();
        Assert.False(coalescer.TryConsume(out _));

        // Past cooldown window -> full 180ms delay; Cancel clears pendingFull as well.
        nowMs = 2000;
        Assert.Equal(180, coalescer.Request(true));
        coalescer.Cancel();
        Assert.False(coalescer.TryConsume(out var canceledFull));
        Assert.False(canceledFull);

        // Fresh LinesOnly after Cancel starts clean (not escalated).
        Assert.Equal(180, coalescer.Request(false));
        Assert.True(coalescer.TryConsume(out var freshFull));
        Assert.False(freshFull);
    }

    [Fact]
    public async Task UiRefreshCoalescer_IsThreadSafeUnderConcurrentRequestsConsumesAndCancels()
    {
        var coalescer = new UiRefreshCoalescer(10);
        using var startGate = new ManualResetEventSlim(false);
        var tasks = new Task[8];
        for (var t = 0; t < tasks.Length; t++)
        {
            var tid = t;
            tasks[t] = Task.Run(() =>
            {
                startGate.Wait();
                for (var i = 0; i < 500; i++)
                {
                    coalescer.Request((tid + i) % 3 == 0);
                    if (i % 5 == 0) coalescer.TryConsume(out _);
                    if (i % 17 == 0) coalescer.Cancel();
                }
            });
        }
        startGate.Set();
        await Task.WhenAll(tasks);

        // After quiescence, Cancel -> Request(true) -> TryConsume always behaves deterministically.
        coalescer.Cancel();
        Assert.Equal(10, coalescer.Request(true));
        Assert.True(coalescer.TryConsume(out var full));
        Assert.True(full);
    }

    [Fact]
    public async Task TodoCenter_ConcurrentHeterogeneousLegacyScans_PreserveHitsAcrossEditVersionChanges()
    {
        // Exercises concurrent ResolveLegacyHitsIncremental callers with disjoint legacy key sets
        // while a session's EditVersion advances, verifying PruneHitsBySessions never erases
        // another caller's newly discovered hits in HitsByKey while CheckedKeys retains the key.
        for (var round = 0; round < 20; round++)
        {
            var store = new SessionStore(SubDir($"todo-race-store-{round}"));
            var bookSeed = new ResearchBook(SubDir($"todo-race-seed-{round}"));
            var bookA = new ResearchBook(SubDir($"todo-race-a-{round}"));
            var bookB = new ResearchBook(SubDir($"todo-race-b-{round}"));
            var bookVerify = new ResearchBook(SubDir($"todo-race-verify-{round}"));

            var s1 = store.Begin();
            store.Mutate(s1.Id, x =>
            {
                x.Title = $"并发会话_{round}";
                x.StartedAt = new DateTime(2026, 10, 1, 9, 0, 0, DateTimeKind.Utc);
                x.Lines.Add(new TranscriptLine { Id = "l1", T = 5.0, Speaker = "them", Src = "第一条遗留承诺" });
                x.Lines.Add(new TranscriptLine { Id = "l2", T = 10.0, Speaker = "them", Src = "第二条遗留承诺" });
            });
            store.End();

            var snap = store.Snapshot(s1.Id)!;
            var key1 = Evidence.From(snap, includeQuotes: true).Single(e => e.QuoteLineId == "l1").Key;
            var key2 = Evidence.From(snap, includeQuotes: true).Single(e => e.QuoteLineId == "l2").Key;

            // Seed CheckedKeys with key1 and ScannedSessionVersions[s1] before bumping s1.EditVersion.
            bookSeed.Confirm(null, "预热承诺1", "A", "2026-10-10", ActionState.Open, [key1], DateTime.UtcNow);
            Assert.Single(TodoCenter.CollectUnified(store, bookSeed, includeArchived: true));

            bookA.Confirm(null, "并发承诺A", "A", "2026-10-11", ActionState.Open, [key1], DateTime.UtcNow);
            bookB.Confirm(null, "并发承诺B", "B", "2026-10-12", ActionState.Open, [key2], DateTime.UtcNow);
            bookVerify.Confirm(null, "校验承诺B", "B", "2026-10-12", ActionState.Open, [key2], DateTime.UtcNow);

            // Advance s1.EditVersion so both concurrent callers observe changedMetas = [s1].
            store.Mutate(s1.Id, x => x.Lines.Add(new TranscriptLine { Id = "l3", T = 15.0, Speaker = "them", Src = "新增触发变更" }));

            using var gate = new ManualResetEventSlim(false);
            var tA = Task.Run(() =>
            {
                gate.Wait();
                return TodoCenter.CollectUnified(store, bookA, includeArchived: false);
            });
            var tB = Task.Run(() =>
            {
                gate.Wait();
                return TodoCenter.CollectUnified(store, bookB, includeArchived: true);
            });
            gate.Set();
            var results = await Task.WhenAll(tA, tB);

            Assert.Equal(s1.Id, Assert.Single(results[0]).SessionId);
            Assert.Equal(s1.Id, Assert.Single(results[1]).SessionId);

            // Fresh un-migrated bookVerify referencing key2 must still resolve key2 to s1 via cached HitsByKey
            // (proving caller A's prune did not wipe caller B's key2 hit while key2 stayed in CheckedKeys).
            var verified = TodoCenter.CollectUnified(store, bookVerify, includeArchived: true);
            Assert.Equal(s1.Id, Assert.Single(verified).SessionId);
            Assert.Equal("l2", bookVerify.Read().Actions.Single().QuoteLineId);
        }
    }

    [Fact]
    public void SessionStore_MutationVersion_BumpsOnLibraryStateChangesForAsyncSearchCacheInvalidation()
    {
        var store = new SessionStore(SubDir("store-mutation-ver"));
        var s = store.Begin();
        var v0 = store.StoreMutationVersion;

        store.UpsertLine(s.Id, new TranscriptLine { Id = "l1", T = 1.0, Speaker = "them", Src = "测试句子" });
        var v1 = store.StoreMutationVersion;
        Assert.True(v1 > v0);

        store.End();
        var v2 = store.StoreMutationVersion;
        Assert.True(v2 > v1);

        var grp = store.CreateGroup("核心项目");
        store.MoveToGroup(s.Id, grp.Id);
        var v3 = store.StoreMutationVersion;
        Assert.True(v3 > v2);

        store.SetArchived(s.Id, true);
        var v4 = store.StoreMutationVersion;
        Assert.True(v4 > v3);

        store.Delete(s.Id);
        Assert.True(store.StoreMutationVersion > v4);
    }

    [Fact]
    public void WeChatFolder_ParallelExport_RejectsTrailingCommaInMessagesArray()
    {
        // Regression test for FindMessageArrayChunks: when a >=512KB export splits into
        // parallel chunks right before a trailing comma (", ]"), it must throw JsonException
        // and be skipped by WeChatFolder.Scan identically to single-threaded Utf8JsonReader.
        var wxDir = SubDir("wechat-trailing-comma");
        var chatDir = Path.Combine(wxDir, "chat_trail");
        Directory.CreateDirectory(chatDir);
        var jsonPath = Path.Combine(chatDir, "chat_full_parsed.json");

        var pad = new string('A', 200_000);
        var json =
            "{\"chat_name\":\"Trail\",\"chat_id\":\"wx_trail\",\"messages\":[" +
            $"{{\"time\":\"2026-08-01 10:00:00\",\"sender\":\"U\",\"server_id\":\"1\",\"content\":\"{pad}\"}}," +
            $"{{\"time\":\"2026-08-01 10:00:01\",\"sender\":\"U\",\"server_id\":\"2\",\"content\":\"{pad}\"}}," +
            $"{{\"time\":\"2026-08-01 10:00:02\",\"sender\":\"U\",\"server_id\":\"3\",\"content\":\"{pad}\"}}, ]}}";
        File.WriteAllText(jsonPath, json);

        Assert.ThrowsAny<System.Text.Json.JsonException>(() => WeChatSnapshot.ReadExport(jsonPath));

        var fi = new FileInfo(jsonPath);
        Assert.ThrowsAny<System.Text.Json.JsonException>(() =>
            WeChatSnapshot.ReadExport(jsonPath, fi.Length, fi.LastWriteTimeUtc, allowParallel: true));

        var scan = WeChatFolder.Scan(wxDir);
        Assert.Empty(scan.Messages);
        Assert.Equal(1, scan.Skipped);
    }
}
