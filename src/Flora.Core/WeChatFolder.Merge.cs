using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Flora;

public sealed partial class WeChatFolder
{
    private sealed class CandidateSlot(FileInfo file, string scope, string path, DateTime modified, long length)
    {
        public FileInfo File { get; } = file;
        public string Scope { get; } = scope;
        public string Path { get; } = path;
        public DateTime Modified { get; } = modified;
        public long Length { get; } = length;
        public bool LimitExceeded { get; set; }
        public bool WasRead { get; set; }
        public bool TooMany { get; set; }
        public bool Failed { get; set; }
        public Entry? Entry { get; set; }
        public string? ConvId { get; set; }
    }

    private static List<CandidateSlot> PrepareAndReadCandidates(
        List<(FileInfo File, string Scope)> candidates,
        WeChatFolder next,
        WeChatFolder? previous,
        IReadOnlySet<string>? conversationIds,
        Dictionary<string, FileInfo>? deferredBases,
        CancellationToken token)
    {
        var entries = new List<(FileInfo File, string Scope, string Path, DateTime Modified, long Length)>(candidates.Count);
        for (var i = 0; i < candidates.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (file, scope) = candidates[i];
            try
            {
                var length = file.Length;
                if (length > WeChatSnapshot.MaxBytes) { next.Skipped++; continue; }
                entries.Add((file, scope, file.FullName, file.LastWriteTimeUtc, length));
            }
            catch (Exception e) when (ReadError(e)) { next.Skipped++; }
        }
        entries.Sort(static (a, b) =>
        {
            var cmp = b.Modified.CompareTo(a.Modified);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Path, b.Path);
        });

        var accepted = new List<CandidateSlot>(entries.Count);
        var toRead = new List<CandidateSlot>();
        long bytes = 0;

        for (var i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (file, scope, path, mtimeUtc, length) = entries[i];
            if (conversationIds != null
                && TryPeekFileConversationId(path, scope, length, mtimeUtc.Ticks, token, out var peekedConvId)
                && !conversationIds.Contains(peekedConvId!))
            {
                // Remember skipped full baselines in case a child echonote_delta_* matches and needs anchor validation.
                if (file.Name.Equals("chat_full_parsed.json", StringComparison.OrdinalIgnoreCase)
                    && Path.GetDirectoryName(path) is { } baseDir)
                    deferredBases!.TryAdd(baseDir, file);
                continue;
            }

            var slot = new CandidateSlot(file, scope, path, mtimeUtc, length);
            if (bytes + length > MaxTotal)
            {
                slot.LimitExceeded = true;
                accepted.Add(slot);
                continue;
            }
            bytes += length;

            // Targeted verification scans never trust cached length/mtime; always read directly from disk.
            var cached = conversationIds == null ? previous?.files.GetValueOrDefault(path) : null;
            if (cached != null && cached.Length == length && cached.Modified == mtimeUtc)
            {
                slot.Entry = cached;
            }
            else
            {
                slot.WasRead = true;
                toRead.Add(slot);
            }
            accepted.Add(slot);
        }

        if (toRead.Count == 1)
        {
            ReadCandidateSlot(toRead[0], allowParallelFileParse: true, token);
        }
        else if (toRead.Count > 1)
        {
            var allowParallelFileParse = toRead.Count <= 2;
            var opts = new ParallelOptions
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 16),
            };
            Parallel.ForEach(toRead, opts, slot => ReadCandidateSlot(slot, allowParallelFileParse, token));
        }

        return accepted;
    }

    private static void ReadCandidateSlot(CandidateSlot slot, bool allowParallelFileParse, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var messages = WeChatSnapshot.ReadExport(slot.Path, slot.Length, slot.Modified, allowParallelFileParse, token, slot.Scope);
            slot.Entry = new Entry(slot.Length, slot.Modified, messages);
            var convName = messages.ChatName.Length != 0 ? messages.ChatName : Path.GetFileName(slot.Scope);
            slot.ConvId = ConversationShelf.Chat(slot.Scope, messages.ChatId, convName);
        }
        catch (WeChatSnapshot.TooManyMessagesException) { slot.TooMany = true; }
        catch (Exception e) when (ReadError(e)) { slot.Failed = true; }
    }

    private static void BuildBucketsParallel(
        Dictionary<string, List<(string Path, string Scope, Entry Entry)>> filesByConv,
        WeChatFolder next,
        WeChatFolder? previous,
        bool canReuseBuckets,
        List<ConversationBucket> changedBuckets,
        HashSet<string>? excludedConvIds,
        out int totalMessages,
        CancellationToken token)
    {
        var toBuild = new List<(string ConvId, List<(string Path, string Scope, Entry Entry)> Files)>();
        totalMessages = 0;

        foreach (var (convId, fileList) in filesByConv)
        {
            token.ThrowIfCancellationRequested();
            if (canReuseBuckets
                && previous!.buckets.TryGetValue(convId, out var prevBucket)
                && SameSourceFiles(prevBucket.SourceFiles, fileList))
            {
                next.buckets[convId] = prevBucket;
                totalMessages += prevBucket.MessagesDesc.Length;
                continue;
            }
            toBuild.Add((convId, fileList));
        }

        if (toBuild.Count == 0) return;

        var built = new ConversationBucket[toBuild.Count];
        if (toBuild.Count == 1)
        {
            built[0] = BuildBucket(toBuild[0].ConvId, toBuild[0].Files, token);
        }
        else
        {
            var opts = new ParallelOptions
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 16),
            };
            Parallel.For(0, toBuild.Count, opts, i =>
            {
                built[i] = BuildBucket(toBuild[i].ConvId, toBuild[i].Files, token);
            });
        }

        for (var i = 0; i < built.Length; i++)
        {
            var b = built[i];
            next.buckets[b.ConversationId] = b;
            totalMessages += b.MessagesDesc.Length;
            if (canReuseBuckets)
            {
                changedBuckets.Add(b);
                excludedConvIds!.Add(b.ConversationId);
            }
        }
    }

    private static ConversationBucket BuildBucket(
        string convId,
        List<(string Path, string Scope, Entry Entry)> fileList,
        CancellationToken token)
    {
        var estimated = 0;
        var sourceMap = new Dictionary<string, Entry>(fileList.Count, StringComparer.Ordinal);
        for (var i = 0; i < fileList.Count; i++)
        {
            estimated += fileList[i].Entry.Export.Rows.Count;
            sourceMap[fileList[i].Path] = fileList[i].Entry;
        }

        Dictionary<string, int>? singleUnique = null;
        Dictionary<(string Scope, string ChatKey, string Key), int>? multiUnique = null;
        string? firstScope = null, firstChatKey = null;
        var result = new List<WeChatMessage>(estimated);
        var sliceEnds = fileList.Count > 1 ? new int[fileList.Count] : null;
        for (var f = 0; f < fileList.Count; f++)
        {
            var (_, scope, entry) = fileList[f];
            var rows = entry.Export.Rows;
            string? fallbackName = null;
            string? lastChatId = null;
            string? lastChat = null;
            string lastChatKey = "";
            for (var r = 0; r < rows.Count; r++)
            {
                if ((r & 255) == 0) token.ThrowIfCancellationRequested();
                var row = rows[r];
                var name = row.Chat.Length != 0 ? row.Chat : (fallbackName ??= Path.GetFileName(scope));
                var message = (ReferenceEquals(row.Chat, name) || row.Chat == name) && (ReferenceEquals(row.ConversationId, convId) || row.ConversationId == convId)
                    ? row : row with { Chat = name, ConversationId = convId };
                if (row.Key != null)
                {
                    if (!string.Equals(row.ChatId, lastChatId, StringComparison.Ordinal)
                        || !string.Equals(row.Chat, lastChat, StringComparison.Ordinal))
                    {
                        lastChatId = row.ChatId;
                        lastChat = row.Chat;
                        lastChatKey = row.ChatId.Length > 0 ? "id:" + row.ChatId : "name:" + row.Chat;
                    }
                    if (multiUnique == null)
                    {
                        if (singleUnique == null)
                        {
                            firstScope = scope;
                            firstChatKey = lastChatKey;
                            singleUnique = new Dictionary<string, int>(estimated, StringComparer.Ordinal);
                        }
                        if (string.Equals(scope, firstScope, StringComparison.Ordinal)
                            && string.Equals(lastChatKey, firstChatKey, StringComparison.Ordinal))
                        {
                            if (singleUnique.TryGetValue(row.Key, out var index))
                            {
                                if (message.Transcribed && !result[index].Transcribed)
                                    result[index] = message with { Attachment = message.Attachment ?? result[index].Attachment };
                                else if (message.Attachment != null && result[index].Attachment == null)
                                    result[index] = result[index] with { Attachment = message.Attachment };
                                continue;
                            }
                            singleUnique.Add(row.Key, result.Count);
                            result.Add(message);
                            continue;
                        }
                        multiUnique = new Dictionary<(string Scope, string ChatKey, string Key), int>(estimated);
                        foreach (var (k, idx) in singleUnique)
                            multiUnique.Add((firstScope!, firstChatKey!, k), idx);
                        singleUnique = null;
                    }

                    var id = (scope, lastChatKey, row.Key);
                    if (multiUnique.TryGetValue(id, out var mIndex))
                    {
                        if (message.Transcribed && !result[mIndex].Transcribed)
                            result[mIndex] = message with { Attachment = message.Attachment ?? result[mIndex].Attachment };
                        else if (message.Attachment != null && result[mIndex].Attachment == null)
                            result[mIndex] = result[mIndex] with { Attachment = message.Attachment };
                        continue;
                    }
                    multiUnique.Add(id, result.Count);
                }
                result.Add(message);
            }
            if (sliceEnds != null) sliceEnds[f] = result.Count;
        }

        var count = result.Count;
        DateTime? first = null, last = null;
        int undated = 0;
        for (var i = 0; i < count; i++)
        {
            var when = WeChatCoverage.Parse(result[i].Time);
            if (when is { } dt)
            {
                if (first == null || first > dt) first = dt;
                if (last == null || last < dt) last = dt;
            }
            else undated++;
        }

        var desc = BuildBucketDesc(result, count, sliceEnds);
        return new ConversationBucket(convId, desc, first, last, undated, sourceMap);
    }

    private static bool TryNormalizeSliceDesc(List<WeChatMessage> result, int start, int length, WeChatMessage[] dst, int dstOffset)
    {
        if (length == 0) return true;
        bool weaklyDesc = true, weaklyAsc = true, strictlyAsc = true;
        var prev = result[start].Time;
        for (var i = start + 1; i < start + length; i++)
        {
            var cur = result[i].Time;
            var cmp = string.CompareOrdinal(prev, cur);
            if (cmp < 0) weaklyDesc = false;
            if (cmp > 0) { weaklyAsc = false; strictlyAsc = false; }
            else if (cmp == 0) strictlyAsc = false;
            if (!weaklyDesc && !weaklyAsc) return false;
            prev = cur;
        }
        if (weaklyDesc)
        {
            result.CopyTo(start, dst, dstOffset, length);
            return true;
        }
        for (var i = 0; i < length; i++)
            dst[dstOffset + i] = result[start + length - 1 - i];
        if (!strictlyAsc)
        {
            var end = dstOffset + length;
            var runStart = dstOffset;
            while (runStart < end)
            {
                var runEnd = runStart + 1;
                var runTime = dst[runStart].Time;
                while (runEnd < end && string.Equals(dst[runEnd].Time, runTime, StringComparison.Ordinal))
                    runEnd++;
                if (runEnd - runStart > 1)
                    Array.Reverse(dst, runStart, runEnd - runStart);
                runStart = runEnd;
            }
        }
        return true;
    }

    private static WeChatMessage[] BuildBucketDesc(List<WeChatMessage> result, int count, int[]? sliceEnds)
    {
        if (count == 0) return [];
        var desc = new WeChatMessage[count];
        if (TryNormalizeSliceDesc(result, 0, count, desc, 0))
            return desc;
        if (sliceEnds is { Length: 2 } && sliceEnds[0] > 0 && sliceEnds[0] < count)
        {
            var len0 = sliceEnds[0];
            var len1 = count - len0;
            if (TryNormalizeSliceDesc(result, 0, len0, desc, 0) && TryNormalizeSliceDesc(result, len0, len1, desc, len0))
            {
                if (string.CompareOrdinal(desc[len0 - 1].Time, desc[len0].Time) >= 0)
                    return desc;
                var merged = new WeChatMessage[count];
                MergeTwoDesc(desc, 0, len0, desc, len0, len1, merged, 0);
                return merged;
            }
        }
        var indexed = new (WeChatMessage Msg, int Order)[count];
        for (var i = 0; i < count; i++)
            indexed[i] = (result[i], i);
        // Descending by Time (Ordinal, stable via original index) for global Messages view.
        Array.Sort(indexed, static (a, b) =>
        {
            var cmp = string.CompareOrdinal(b.Msg.Time, a.Msg.Time);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });
        for (var i = 0; i < count; i++)
            desc[i] = indexed[i].Msg;
        return desc;
    }

    private static WeChatMessage[] MergeIncrementalDesc(
        IReadOnlyList<WeChatMessage> previousMessages,
        HashSet<string> excludedConvIds,
        WeChatMessage[] changedMerged,
        int totalMessages)
    {
        var output = new WeChatMessage[totalMessages];
        var outIdx = 0;
        var prevCount = previousMessages.Count;
        var changedCount = changedMerged.Length;
        var prevIdx = 0;
        var changedIdx = 0;
        var singleExcluded = excludedConvIds.Count == 1 ? excludedConvIds.First() : null;

        if (previousMessages is WeChatMessage[] prevArr)
        {
            while (prevIdx < prevCount && IsExcluded(prevArr[prevIdx], singleExcluded, excludedConvIds)) prevIdx++;
            while (prevIdx < prevCount && changedIdx < changedCount)
            {
                var pm = prevArr[prevIdx];
                var cm = changedMerged[changedIdx];
                if (string.CompareOrdinal(pm.Time, cm.Time) >= 0)
                {
                    output[outIdx++] = pm;
                    prevIdx++;
                    while (prevIdx < prevCount && IsExcluded(prevArr[prevIdx], singleExcluded, excludedConvIds)) prevIdx++;
                }
                else { output[outIdx++] = cm; changedIdx++; }
            }
            while (prevIdx < prevCount)
            {
                output[outIdx++] = prevArr[prevIdx++];
                while (prevIdx < prevCount && IsExcluded(prevArr[prevIdx], singleExcluded, excludedConvIds)) prevIdx++;
            }
        }
        else
        {
            while (prevIdx < prevCount && IsExcluded(previousMessages[prevIdx], singleExcluded, excludedConvIds)) prevIdx++;
            while (prevIdx < prevCount && changedIdx < changedCount)
            {
                var pm = previousMessages[prevIdx];
                var cm = changedMerged[changedIdx];
                if (string.CompareOrdinal(pm.Time, cm.Time) >= 0)
                {
                    output[outIdx++] = pm;
                    prevIdx++;
                    while (prevIdx < prevCount && IsExcluded(previousMessages[prevIdx], singleExcluded, excludedConvIds)) prevIdx++;
                }
                else { output[outIdx++] = cm; changedIdx++; }
            }
            while (prevIdx < prevCount)
            {
                output[outIdx++] = previousMessages[prevIdx++];
                while (prevIdx < prevCount && IsExcluded(previousMessages[prevIdx], singleExcluded, excludedConvIds)) prevIdx++;
            }
        }

        while (changedIdx < changedCount)
            output[outIdx++] = changedMerged[changedIdx++];

        if (outIdx != totalMessages)
            Array.Resize(ref output, outIdx);
        return output;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsExcluded(WeChatMessage m, string? singleExcluded, HashSet<string> excludedConvIds) =>
        singleExcluded != null
            ? string.Equals(m.ConversationId, singleExcluded, StringComparison.Ordinal)
            : excludedConvIds.Contains(m.ConversationId);

    private static WeChatMessage[] MergeSortedDesc(IEnumerable<ConversationBucket> sourceBuckets, int totalMessages)
    {
        var arrays = new List<WeChatMessage[]>();
        foreach (var b in sourceBuckets)
            if (b.MessagesDesc.Length > 0) arrays.Add(b.MessagesDesc);
        if (arrays.Count == 0) return [];
        if (arrays.Count == 1) return arrays[0];
        if (arrays.Count == 2)
        {
            var two = new WeChatMessage[totalMessages];
            MergeTwoDesc(arrays[0], 0, arrays[0].Length, arrays[1], 0, arrays[1].Length, two, 0);
            return two;
        }

        var k = arrays.Count;
        var src = new WeChatMessage[totalMessages];
        var dst = new WeChatMessage[totalMessages];
        var sliceCount = (k + 1) / 2;
        var slices = new (int Offset, int Length)[sliceCount];
        var pairCount = k / 2;
        var offsets = new int[k];
        var off = 0;
        for (var i = 0; i < k; i++)
        {
            offsets[i] = off;
            off += arrays[i].Length;
        }
        for (var p = 0; p < pairCount; p++)
            slices[p] = (offsets[2 * p], arrays[2 * p].Length + arrays[2 * p + 1].Length);
        if ((k & 1) != 0)
            slices[pairCount] = (offsets[k - 1], arrays[k - 1].Length);

        var useParallel = totalMessages >= 8192;
        var parallelOpts = useParallel
            ? new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 16) }
            : null;

        if (useParallel && pairCount >= 2)
        {
            Parallel.For(0, pairCount, parallelOpts!, p =>
            {
                var l = arrays[2 * p];
                var r = arrays[2 * p + 1];
                MergeTwoDesc(l, 0, l.Length, r, 0, r.Length, src, slices[p].Offset);
            });
        }
        else
        {
            for (var p = 0; p < pairCount; p++)
            {
                var l = arrays[2 * p];
                var r = arrays[2 * p + 1];
                MergeTwoDesc(l, 0, l.Length, r, 0, r.Length, src, slices[p].Offset);
            }
        }
        if ((k & 1) != 0)
            Array.Copy(arrays[k - 1], 0, src, slices[pairCount].Offset, arrays[k - 1].Length);

        while (sliceCount > 1)
        {
            var pairs = sliceCount / 2;
            var hasTail = (sliceCount & 1) != 0;
            var nextSlices = new (int Offset, int Length)[pairs + (hasTail ? 1 : 0)];
            for (var p = 0; p < pairs; p++)
                nextSlices[p] = (slices[2 * p].Offset, slices[2 * p].Length + slices[2 * p + 1].Length);
            if (hasTail)
                nextSlices[pairs] = slices[sliceCount - 1];

            if (useParallel && pairs >= 2)
            {
                Parallel.For(0, pairs, parallelOpts!, p =>
                {
                    var ls = slices[2 * p];
                    var rs = slices[2 * p + 1];
                    MergeTwoDesc(src, ls.Offset, ls.Length, src, rs.Offset, rs.Length, dst, ls.Offset);
                });
            }
            else
            {
                for (var p = 0; p < pairs; p++)
                {
                    var ls = slices[2 * p];
                    var rs = slices[2 * p + 1];
                    MergeTwoDesc(src, ls.Offset, ls.Length, src, rs.Offset, rs.Length, dst, ls.Offset);
                }
            }
            if (hasTail)
            {
                var tail = slices[sliceCount - 1];
                Array.Copy(src, tail.Offset, dst, tail.Offset, tail.Length);
            }

            (src, dst) = (dst, src);
            slices = nextSlices;
            sliceCount = nextSlices.Length;
        }

        return src;
    }

    private static void MergeTwoDesc(
        WeChatMessage[] leftSrc, int leftStart, int leftLen,
        WeChatMessage[] rightSrc, int rightStart, int rightLen,
        WeChatMessage[] dst, int dstStart)
    {
        var l = leftStart;
        var lEnd = leftStart + leftLen;
        var r = rightStart;
        var rEnd = rightStart + rightLen;
        var o = dstStart;
        while (l < lEnd && r < rEnd)
        {
            var lm = leftSrc[l];
            var rm = rightSrc[r];
            if (string.CompareOrdinal(lm.Time, rm.Time) >= 0)
            {
                dst[o++] = lm;
                l++;
            }
            else
            {
                dst[o++] = rm;
                r++;
            }
        }
        if (l < lEnd)
            Array.Copy(leftSrc, l, dst, o, lEnd - l);
        else if (r < rEnd)
            Array.Copy(rightSrc, r, dst, o, rEnd - r);
    }
}

public static partial class WeChatSnapshot
{
    private static readonly SearchValues<byte> JsonStructBytes = SearchValues.Create("\"{}[]"u8);
    private static readonly SearchValues<byte> JsonStringEscapeBytes = SearchValues.Create("\"\\"u8);

    private static bool TryParseMessagesArrayParallel(
        byte[] buffer, int arrayBodyStart, int jsonEnd, string parent, string chat, string chatId,
        string conversation, bool isFullExport, out List<WeChatMessage> rows,
        out List<(string Author, string Key)>? anchorCandidates,
        out int arrayEndAbsolute, CancellationToken token)
    {
        rows = null!; anchorCandidates = null; arrayEndAbsolute = 0;
        var arraySpan = buffer.AsSpan(arrayBodyStart, jsonEnd - arrayBodyStart);
        var chunks = new List<(int Start, int End)>(4);
        if (!FindMessageArrayChunks(arraySpan, 4, chunks, out var relativeArrayEnd) || chunks.Count <= 1)
            return false;

        arrayEndAbsolute = arrayBodyStart + relativeArrayEnd;
        var tail = buffer.AsSpan(arrayEndAbsolute, jsonEnd - arrayEndAbsolute);
        if (tail.IndexOf("\"messages\""u8) >= 0) return false;

        var chunkRows = new List<WeChatMessage>[chunks.Count];
        var chunkCandidates = isFullExport ? new List<(string Author, string Key)>?[chunks.Count] : null;
        var chunkMsgCounts = new int[chunks.Count];

        try
        {
            Parallel.For(0, chunks.Count, new ParallelOptions { CancellationToken = token }, i =>
            {
                var (start, end) = chunks[i];
                var chunkLen = end - start;
                var buf = ArrayPool<byte>.Shared.Rent(chunkLen + 2);
                try
                {
                    buf[0] = (byte)'[';
                    buffer.AsSpan(arrayBodyStart + start, chunkLen).CopyTo(buf.AsSpan(1));
                    buf[chunkLen + 1] = (byte)']';
                    var r = new Utf8JsonReader(buf.AsSpan(0, chunkLen + 2));
                    if (!r.Read() || r.TokenType != JsonTokenType.StartArray) throw new JsonException();
                    var localRows = new List<WeChatMessage>(Math.Clamp(chunkLen / 180, 32, MaxRows));
                    var localCandidates = isFullExport ? new List<(string Author, string Key)>() : null;
                    ParseMessagesArray(ref r, parent, chat, chatId, conversation, isFullExport,
                        localRows, localCandidates, out var count, token);
                    chunkRows[i] = localRows;
                    chunkMsgCounts[i] = count;
                    if (isFullExport) chunkCandidates![i] = localCandidates;
                }
                finally { ArrayPool<byte>.Shared.Return(buf); }
            });
        }
        catch (AggregateException ae)
        {
            foreach (var inner in ae.Flatten().InnerExceptions)
            {
                if (inner is OperationCanceledException) throw new OperationCanceledException(token);
                if (inner is TooManyMessagesException or JsonException) throw inner;
            }
            throw;
        }

        int totalMsgs = 0, totalRows = 0;
        for (var i = 0; i < chunks.Count; i++)
        {
            totalMsgs += chunkMsgCounts[i];
            if (totalMsgs > MaxRows) throw new TooManyMessagesException();
            totalRows += chunkRows[i].Count;
        }
        rows = new List<WeChatMessage>(totalRows);
        for (var i = 0; i < chunks.Count; i++) rows.AddRange(chunkRows[i]);
        if (isFullExport)
        {
            anchorCandidates = [];
            for (var i = 0; i < chunks.Count; i++)
                if (chunkCandidates![i] is { Count: > 0 } cc) anchorCandidates.AddRange(cc);
        }
        return true;
    }

    private static bool FindMessageArrayChunks(ReadOnlySpan<byte> span, int numChunks, List<(int Start, int End)> chunks, out int arrayEnd)
    {
        chunks.Clear(); arrayEnd = -1;
        int pos = 0, depth = 0, chunkStart = 0, targetSize = Math.Max(64 * 1024, span.Length / numChunks);
        bool inStr = false;
        while (pos < span.Length)
        {
            if (inStr)
            {
                int h = span[pos..].IndexOfAny(JsonStringEscapeBytes);
                if (h < 0) return false;
                if (span[pos + h] == (byte)'\\') { pos += h + 2; if (pos > span.Length) return false; }
                else { inStr = false; pos += h + 1; }
                continue;
            }
            int s = span[pos..].IndexOfAny(JsonStructBytes);
            if (s < 0) return false;
            byte ch = span[pos + s];
            pos += s + 1;
            if (ch == (byte)'"') { inStr = true; }
            else if (ch is (byte)'{' or (byte)'[') { depth++; }
            else if (depth == 0)
            {
                if (ch != (byte)']') return false;
                if (pos - 1 > chunkStart) chunks.Add((chunkStart, pos - 1));
                arrayEnd = pos;
                return true;
            }
            else if (--depth == 0 && ch == (byte)'}' && pos - chunkStart >= targetSize && chunks.Count < numChunks - 1)
            {
                int p = pos;
                while (p < span.Length && span[p] <= 0x20) p++;
                if (p < span.Length && span[p] == (byte)',')
                {
                    p++;
                    while (p < span.Length && span[p] <= 0x20) p++;
                    if (p >= span.Length || span[p] is (byte)']' or (byte)',') return false;
                    chunks.Add((chunkStart, pos));
                    chunkStart = pos = p;
                }
            }
        }
        return false;
    }

    private static void ParseRootTail(
        ReadOnlySpan<byte> tail, ref string chat, ref string chatId,
        ref string anchor, ref DateTime? updated)
    {
        int p = 0;
        while (p < tail.Length && tail[p] <= 0x20) p++;
        if (p >= tail.Length) throw new JsonException();
        if (tail[p] == (byte)'}')
        {
            for (p++; p < tail.Length; p++)
                if (tail[p] > 0x20) throw new JsonException();
            return;
        }
        if (tail[p] != (byte)',') throw new JsonException();
        p++;
        while (p < tail.Length && tail[p] <= 0x20) p++;
        if (p >= tail.Length || tail[p] != (byte)'"') throw new JsonException();

        var subLen = tail.Length - p + 1;
        var buf = ArrayPool<byte>.Shared.Rent(subLen);
        try
        {
            buf[0] = (byte)'{';
            tail[p..].CopyTo(buf.AsSpan(1));
            var r = new Utf8JsonReader(buf.AsSpan(0, subLen));
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) throw new JsonException();
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject) break;
                if (r.TokenType != JsonTokenType.PropertyName) throw new JsonException();
                if (r.ValueTextEquals("chat_name"u8))
                {
                    if (!r.Read()) throw new JsonException();
                    chat = r.TokenType == JsonTokenType.String ? ReadTrimmedString(ref r) : SkipReturnEmpty(ref r);
                }
                else if (r.ValueTextEquals("chat_id"u8))
                {
                    if (!r.Read()) throw new JsonException();
                    chatId = r.TokenType == JsonTokenType.String ? ReadTrimmedString(ref r) : SkipReturnEmpty(ref r);
                }
                else if (r.ValueTextEquals("echonote_anchor"u8))
                {
                    if (!r.Read()) throw new JsonException();
                    anchor = r.TokenType == JsonTokenType.String ? ReadTrimmedString(ref r) : SkipReturnEmpty(ref r);
                }
                else if (r.ValueTextEquals("watermark_after"u8))
                {
                    if (!r.Read()) throw new JsonException();
                    updated = r.TokenType == JsonTokenType.StartObject ? ParseWatermark(ref r) : null;
                    if (r.TokenType != JsonTokenType.EndObject) r.Skip();
                }
                else { if (!r.Read()) throw new JsonException(); r.Skip(); }
            }
            if (r.Read()) throw new JsonException();
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
}
