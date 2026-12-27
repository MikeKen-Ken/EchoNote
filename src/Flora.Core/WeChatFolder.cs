using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Flora;

/// Only this preference persists. Neither the message cache nor search terms enter settings or sync.
public sealed class WeChatPreference(string profile)
{
    public string Profile => profile;
    public event Action? Changed;
    private readonly string file = Path.Combine(profile, "wechat-folder.txt");

    public string? Load()
    {
        try
        {
            var path = File.ReadAllText(file);
            if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException();
            return path;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void Save(string? path)
    {
        if (path == null) { File.Delete(file); Changed?.Invoke(); return; }
        Directory.CreateDirectory(profile);
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var fullPathBytes = Encoding.UTF8.GetBytes(Path.GetFullPath(path));
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096))
            {
                fs.Write(fullPathBytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, file, overwrite: true);
        }
        finally { File.Delete(temp); }
        Changed?.Invoke();
    }
}

/// A bounded snapshot owned by the open search window. Check timestamps between scans,
/// and never follow junctions or open paths from the contents of a message.
public sealed class WeChatFolder
{
    private const int MaxFiles = 2048;
    private const long MaxTotal = 128L * 1024 * 1024;
    private const int MaxPeekCacheEntries = 4096;

    private sealed record Entry(long Length, DateTime Modified, WeChatExport Export);
    private sealed record PeekCacheEntry(string Scope, long Length, long ModifiedTicksUtc, string ConversationId);
    private sealed class ConversationBucket(
        string conversationId,
        WeChatMessage[] messagesDesc,
        DateTime? firstDate,
        DateTime? lastDate,
        int undated,
        Dictionary<string, Entry> sourceFiles)
    {
        private ChatThread? thread;
        public string ConversationId { get; } = conversationId;
        public WeChatMessage[] MessagesDesc { get; } = messagesDesc;
        public DateTime? FirstDate { get; } = firstDate;
        public DateTime? LastDate { get; } = lastDate;
        public int Undated { get; } = undated;
        public Dictionary<string, Entry> SourceFiles { get; } = sourceFiles;

        public ChatThread GetOrBuildThread()
        {
            var existing = Volatile.Read(ref thread);
            if (existing != null) return existing;
            var count = MessagesDesc.Length;
            var title = count > 0 ? MessagesDesc[0].Chat : "";
            var indexed = new (WeChatMessage Msg, DateTime? When, int Order)[count];
            for (var i = 0; i < count; i++)
                indexed[i] = (MessagesDesc[i], WeChatCoverage.Parse(MessagesDesc[i].Time), i);
            Array.Sort(indexed, static (a, b) =>
            {
                var nullCmp = (a.When == null).CompareTo(b.When == null);
                if (nullCmp != 0) return nullCmp;
                if (a.When.HasValue && b.When.HasValue)
                {
                    var dtCmp = a.When.Value.CompareTo(b.When.Value);
                    if (dtCmp != 0) return dtCmp;
                }
                var timeCmp = string.CompareOrdinal(a.Msg.Time, b.Msg.Time);
                return timeCmp != 0 ? timeCmp : a.Order.CompareTo(b.Order);
            });
            var threadMsgs = new WeChatMessage[count];
            for (var i = 0; i < count; i++)
                threadMsgs[i] = indexed[i].Msg;
            var built = new ChatThread(ConversationId, title, LastDate, threadMsgs);
            Volatile.Write(ref thread, built);
            return built;
        }
    }

    private static readonly ConcurrentDictionary<string, PeekCacheEntry> PeekCache = new(StringComparer.Ordinal);

    public WeChatCoverage Coverage { get; private set; } = new(null, null, null, null, 0);
    private readonly Dictionary<string, Entry> files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConversationBucket> buckets = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, ChatThread>? threadsCache;
    private bool isFiltered;
    public int FileCount => files.Count;
    public int Skipped { get; private set; }
    public bool Limited { get; private set; }
    public IReadOnlyList<WeChatMessage> Messages { get; private set; } = [];

    /// Incrementally cached per-conversation threads built alongside bucket deduplication.
    public IReadOnlyDictionary<string, ChatThread> Threads => threadsCache ??= BuildThreadsView();

    internal static void ClearPeekCacheForTest() => PeekCache.Clear();

    private IReadOnlyDictionary<string, ChatThread> BuildThreadsView()
    {
        if (buckets.Count == 0) return new Dictionary<string, ChatThread>(StringComparer.Ordinal);
        var dict = new Dictionary<string, ChatThread>(buckets.Count, StringComparer.Ordinal);
        foreach (var (id, bucket) in buckets)
            dict[id] = bucket.GetOrBuildThread();
        return dict;
    }

    public static bool ReadError(Exception e) => e is IOException or UnauthorizedAccessException
        or JsonException or InvalidDataException or ArgumentException or NotSupportedException;

    private static bool ValidChatId(string id) => id.Length is >= 1 and <= 128 && char.IsAsciiLetterOrDigit(id[0])
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '@' or '.');

    private static void StorePeekCache(string path, string scope, long length, long modifiedTicksUtc, string conversationId)
    {
        if (PeekCache.Count >= MaxPeekCacheEntries)
            PeekCache.Clear();
        PeekCache[path] = new PeekCacheEntry(scope, length, modifiedTicksUtc, conversationId);
    }

    /// Streams top-level JSON metadata (`chat_name`, `chat_id`) directly from disk without allocating
    /// a JsonDocument or message objects, returning false if the file should fall back to full parsing.
    /// Uses `(path, scope, Length, LastWriteTimeUtc)` cache and early-stops only once both `chat_name`
    /// and `chat_id` have been captured (never invokes `TrySkip()` on the 64KB streaming reader).
    private static bool TryPeekFileConversationId(
        string path,
        string scope,
        long fileLength,
        long modifiedTicksUtc,
        CancellationToken token,
        out string? conversationId)
    {
        conversationId = null;
        if (PeekCache.TryGetValue(path, out var cached)
            && cached.Length == fileLength
            && cached.ModifiedTicksUtc == modifiedTicksUtc
            && string.Equals(cached.Scope, scope, StringComparison.Ordinal))
        {
            conversationId = cached.ConversationId;
            return true;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
            if (stream.Length > WeChatSnapshot.MaxBytes) return false;

            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                int buffered = 0;
                bool isFinalBlock = false;
                bool bomChecked = false;
                var state = new JsonReaderState();
                int depth = 0;
                string? pendingProp = null;
                string chat = "";
                string chatId = "";
                bool sawRootObject = false;
                bool sawChatName = false;
                bool sawChatId = false;

                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (!isFinalBlock)
                    {
                        if (buffered == buffer.Length)
                        {
                            if (buffer.Length >= 1024 * 1024) return false;
                            var bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                            Buffer.BlockCopy(buffer, 0, bigger, 0, buffered);
                            ArrayPool<byte>.Shared.Return(buffer);
                            buffer = bigger;
                        }
                        int n = stream.Read(buffer, buffered, buffer.Length - buffered);
                        if (n == 0) isFinalBlock = true;
                        else buffered += n;
                    }

                    int start = 0;
                    if (!bomChecked)
                    {
                        if (buffered < 3 && !isFinalBlock) continue;
                        bomChecked = true;
                        if (buffered >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                            start = 3;
                    }

                    var span = buffer.AsSpan(start, buffered - start);
                    var reader = new Utf8JsonReader(span, isFinalBlock, state);
                    while (reader.Read())
                    {
                        var t = reader.TokenType;
                        if (t == JsonTokenType.StartObject)
                        {
                            if (depth == 0) sawRootObject = true;
                            else if (depth == 1 && pendingProp != null)
                            {
                                if (pendingProp == "chat_name") chat = "";
                                else if (pendingProp == "chat_id") chatId = "";
                                pendingProp = null;
                            }
                            depth++;
                        }
                        else if (t == JsonTokenType.EndObject)
                        {
                            depth--;
                            if (depth == 0)
                            {
                                if (!sawRootObject) return false;
                                if (!ValidChatId(chatId)) chatId = "";
                                var name = chat.Length != 0 ? chat : Path.GetFileName(scope);
                                conversationId = ConversationShelf.Chat(scope, chatId, name);
                                StorePeekCache(path, scope, fileLength, modifiedTicksUtc, conversationId);
                                return true;
                            }
                        }
                        else if (t == JsonTokenType.StartArray)
                        {
                            if (depth == 0) return false;
                            if (depth == 1 && pendingProp != null)
                            {
                                if (pendingProp == "chat_name") chat = "";
                                else if (pendingProp == "chat_id") chatId = "";
                                pendingProp = null;
                            }
                            depth++;
                        }
                        else if (t == JsonTokenType.EndArray)
                        {
                            depth--;
                        }
                        else if (depth == 1 && t == JsonTokenType.PropertyName)
                        {
                            if (reader.ValueTextEquals("chat_name"u8)) pendingProp = "chat_name";
                            else if (reader.ValueTextEquals("chat_id"u8)) pendingProp = "chat_id";
                            else pendingProp = null;
                        }
                        else if (depth == 1 && pendingProp != null)
                        {
                            var isString = t == JsonTokenType.String;
                            var val = isString ? (reader.GetString()?.Trim() ?? "") : "";
                            if (pendingProp == "chat_name")
                            {
                                chat = val;
                                if (isString) sawChatName = true;
                            }
                            else if (pendingProp == "chat_id")
                            {
                                chatId = val;
                                if (isString) sawChatId = true;
                            }
                            pendingProp = null;

                            if (sawRootObject && sawChatName && sawChatId)
                            {
                                if (!ValidChatId(chatId)) chatId = "";
                                var name = chat.Length != 0 ? chat : Path.GetFileName(scope);
                                conversationId = ConversationShelf.Chat(scope, chatId, name);
                                StorePeekCache(path, scope, fileLength, modifiedTicksUtc, conversationId);
                                return true;
                            }
                        }
                    }

                    state = reader.CurrentState;
                    int consumed = start + (int)reader.BytesConsumed;
                    int leftover = buffered - consumed;
                    if (leftover > 0 && consumed > 0)
                        Buffer.BlockCopy(buffer, consumed, buffer, 0, leftover);
                    buffered = leftover;

                    if (isFinalBlock)
                        return false;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return false;
        }
    }

    public static WeChatFolder Scan(string folder, WeChatFolder? previous = null, CancellationToken token = default, IReadOnlySet<string>? conversationIds = null)
    {
        var next = new WeChatFolder { isFiltered = conversationIds != null };
        var root = new DirectoryInfo(folder);
        token.ThrowIfCancellationRequested();
        if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        if (conversationIds != null && conversationIds.Count == 0) return next;
        var candidates = new List<(FileInfo File, string Scope)>();
        int visited = 0;
        static bool Batch(string name) => name.StartsWith("delta_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("echonote_delta_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("range_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("full_", StringComparison.OrdinalIgnoreCase);

        // Root can be a batch or one contact. Only the exporter's batch subdirectories
        // need a second level, never arbitrary attachment trees.
        void Find(DirectoryInfo dir, int depth, string scope)
        {
            try
            {
                foreach (var entry in dir.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (++visited > 50_000 || candidates.Count >= MaxFiles) { next.Limited = true; return; }
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (entry is FileInfo info && info.Name.EndsWith("_parsed.json", StringComparison.OrdinalIgnoreCase))
                        candidates.Add((info, scope));
                    if (entry is DirectoryInfo sub && (depth == 0 || depth == 1 && Batch(sub.Name)))
                    {
                        Find(sub, depth + 1, depth == 0 && !Batch(sub.Name) ? sub.FullName : scope);
                        if (next.Limited) return;
                    }
                }
            }
            catch (Exception e) when (depth > 0 && ReadError(e)) { next.Skipped++; }
        }
        Find(root, 0, root.FullName);
        long bytes = 0;
        int rows = 0;
        var scopes = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, FileInfo>? deferredBases = conversationIds != null ? new(StringComparer.Ordinal) : null;
        foreach (var (file, scope) in candidates.OrderByDescending(c => c.File.LastWriteTimeUtc)
            .ThenBy(c => c.File.FullName, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (file.Length > WeChatSnapshot.MaxBytes) { next.Skipped++; continue; }
                var path = file.FullName;
                var mtimeUtc = file.LastWriteTimeUtc;
                if (conversationIds != null
                    && TryPeekFileConversationId(path, scope, file.Length, mtimeUtc.Ticks, token, out var peekedConvId)
                    && !conversationIds.Contains(peekedConvId!))
                {
                    // Remember skipped full baselines in case a child echonote_delta_* matches and needs anchor validation.
                    if (file.Name.Equals("chat_full_parsed.json", StringComparison.OrdinalIgnoreCase)
                        && Path.GetDirectoryName(path) is { } baseDir)
                        deferredBases!.TryAdd(baseDir, file);
                    continue;
                }
                if (bytes + file.Length > MaxTotal || rows >= WeChatSnapshot.MaxRows) { next.Limited = true; next.Skipped++; continue; }
                bytes += file.Length;
                // Targeted verification scans never trust cached length/mtime; always read directly from disk.
                var cached = conversationIds == null ? previous?.files.GetValueOrDefault(path) : null;
                if (cached == null || cached.Length != file.Length || cached.Modified != mtimeUtc)
                {
                    var messages = WeChatSnapshot.ReadExport(path, token);
                    var current = new FileInfo(path);
                    if (current.Length != file.Length || current.LastWriteTimeUtc != mtimeUtc)
                        throw new IOException();
                    cached = new(file.Length, mtimeUtc, messages);
                    var convName = messages.ChatName.Length != 0 ? messages.ChatName : Path.GetFileName(scope);
                    StorePeekCache(path, scope, file.Length, mtimeUtc.Ticks, ConversationShelf.Chat(scope, messages.ChatId, convName));
                }
                if (rows + cached.Export.Rows.Count > WeChatSnapshot.MaxRows) { next.Limited = true; next.Skipped++; continue; }
                next.files.Add(path, cached);
                scopes.Add(path, scope);
                rows += cached.Export.Rows.Count;
            }
            catch (WeChatSnapshot.TooManyMessagesException) { next.Skipped++; next.Limited = true; }
            catch (Exception e) when (ReadError(e)) { next.Skipped++; }
        }

        // A new full export may have reused a previous account's or contact's directory.
        // Hide orphaned worker results even during a normal read-only refresh.
        var bases = next.files.Where(p => p.Value.Export.SelfAnchors != null)
            .ToDictionary(p => Path.GetDirectoryName(p.Key)!, p => p.Value.Export.SelfAnchors!, StringComparer.Ordinal);
        foreach (var (path, entry) in next.files.ToArray())
        {
            var dir = Path.GetDirectoryName(path)!;
            if (entry.Export.Anchor.Length == 0 &&
                !Path.GetFileName(dir).StartsWith("echonote_delta_", StringComparison.OrdinalIgnoreCase)) continue;
            var parent = Path.GetDirectoryName(dir);
            if (parent != null && !bases.ContainsKey(parent) && deferredBases != null && deferredBases.TryGetValue(parent, out var baseFile))
            {
                deferredBases.Remove(parent);
                try
                {
                    var baseExport = WeChatSnapshot.ReadExport(baseFile.FullName, token);
                    var current = new FileInfo(baseFile.FullName);
                    if (current.Length == baseFile.Length && current.LastWriteTimeUtc == baseFile.LastWriteTimeUtc
                        && baseExport.SelfAnchors != null)
                        bases[parent] = baseExport.SelfAnchors;
                }
                catch (Exception e) when (ReadError(e)) { }
            }
            if (parent == null || !bases.TryGetValue(parent, out var anchors) || !anchors.Contains(entry.Export.Anchor))
            {
                next.files.Remove(path);
                next.Skipped++;
            }
        }

        if (conversationIds == null && previous != null && !previous.isFiltered
            && previous.Skipped == next.Skipped && previous.Limited == next.Limited
            && previous.files.Count == next.files.Count
            && next.files.All(p => ReferenceEquals(p.Value, previous.files.GetValueOrDefault(p.Key))))
            return previous;

        // Group files by ConversationId so single-delta updates only rebuild the affected bucket(s).
        var filesByConv = new Dictionary<string, List<(string Path, string Scope, Entry Entry)>>(StringComparer.Ordinal);
        List<WeChatExport>? measuredExports = conversationIds != null ? [] : null;
        foreach (var (path, entry) in next.files)
        {
            token.ThrowIfCancellationRequested();
            var scope = scopes[path];
            var export = entry.Export;
            if (export.Rows.Count == 0)
            {
                if (measuredExports != null)
                {
                    var emptyName = export.ChatName.Length != 0 ? export.ChatName : Path.GetFileName(scope);
                    var emptyConv = ConversationShelf.Chat(scope, export.ChatId, emptyName);
                    if (conversationIds!.Contains(emptyConv)) measuredExports.Add(export);
                }
                continue;
            }
            var firstRow = export.Rows[0];
            var name = firstRow.Chat.Length != 0 ? firstRow.Chat : Path.GetFileName(scope);
            var convId = ConversationShelf.Chat(scope, firstRow.ChatId, name);
            if (conversationIds != null && !conversationIds.Contains(convId)) continue;
            if (measuredExports != null) measuredExports.Add(export);
            if (!filesByConv.TryGetValue(convId, out var list))
                filesByConv[convId] = list = [];
            list.Add((path, scope, entry));
        }

        var canReuseBuckets = conversationIds == null && previous != null && !previous.isFiltered && previous.buckets.Count > 0;
        var changedBuckets = new List<ConversationBucket>();
        var excludedConvIds = canReuseBuckets ? new HashSet<string>(StringComparer.Ordinal) : null;
        var totalMessages = 0;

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

            var built = BuildBucket(convId, fileList, token);
            next.buckets[convId] = built;
            totalMessages += built.MessagesDesc.Length;
            if (canReuseBuckets)
            {
                changedBuckets.Add(built);
                excludedConvIds!.Add(convId);
            }
        }

        if (canReuseBuckets)
        {
            foreach (var prevConvId in previous!.buckets.Keys)
            {
                if (!next.buckets.ContainsKey(prevConvId))
                    excludedConvIds!.Add(prevConvId);
            }
        }

        // Assemble sorted global Messages list (descending by Time, Ordinal) via incremental 2-way merge or K-way heap merge.
        if (totalMessages == 0)
        {
            next.Messages = [];
        }
        else if (next.buckets.Count == 1)
        {
            foreach (var b in next.buckets.Values)
            {
                next.Messages = b.MessagesDesc;
                break;
            }
        }
        else if (canReuseBuckets && previous!.Messages.Count > 0 && excludedConvIds!.Count > 0)
        {
            var changedCount = 0;
            for (var i = 0; i < changedBuckets.Count; i++) changedCount += changedBuckets[i].MessagesDesc.Length;
            if (changedCount * 2 < totalMessages)
            {
                var changedMerged = changedBuckets.Count switch
                {
                    0 => [],
                    1 => changedBuckets[0].MessagesDesc,
                    _ => MergeSortedDesc(changedBuckets, changedCount),
                };
                next.Messages = MergeIncrementalDesc(previous.Messages, excludedConvIds, changedMerged, totalMessages);
            }
            else
            {
                next.Messages = MergeSortedDesc(next.buckets.Values, totalMessages);
            }
        }
        else
        {
            next.Messages = MergeSortedDesc(next.buckets.Values, totalMessages);
        }

        // Aggregate coverage in O(files + buckets) without re-parsing all 100k timestamps.
        DateTime? modified = null, watermark = null, first = null, last = null;
        int undated = 0;
        if (measuredExports != null)
        {
            for (var i = 0; i < measuredExports.Count; i++)
            {
                var exp = measuredExports[i];
                if (modified == null || modified < exp.ModifiedUtc) modified = exp.ModifiedUtc;
                if (watermark == null || watermark < exp.Watermark) watermark = exp.Watermark;
            }
        }
        else
        {
            foreach (var entry in next.files.Values)
            {
                var exp = entry.Export;
                if (modified == null || modified < exp.ModifiedUtc) modified = exp.ModifiedUtc;
                if (watermark == null || watermark < exp.Watermark) watermark = exp.Watermark;
            }
        }
        foreach (var bucket in next.buckets.Values)
        {
            undated += bucket.Undated;
            if (bucket.FirstDate is { } bf && (first == null || first > bf)) first = bf;
            if (bucket.LastDate is { } bl && (last == null || last < bl)) last = bl;
        }
        next.Coverage = new WeChatCoverage(modified, watermark, first, last, undated);
        return next;
    }

    private static bool SameSourceFiles(
        Dictionary<string, Entry> previousFiles,
        List<(string Path, string Scope, Entry Entry)> currentFiles)
    {
        if (previousFiles.Count != currentFiles.Count) return false;
        for (var i = 0; i < currentFiles.Count; i++)
        {
            var (path, _, entry) = currentFiles[i];
            if (!previousFiles.TryGetValue(path, out var prevEntry) || !ReferenceEquals(prevEntry, entry))
                return false;
        }
        return true;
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

        var unique = new Dictionary<(string Scope, string ChatKey, string Key), int>(estimated);
        var result = new List<WeChatMessage>(estimated);
        for (var f = 0; f < fileList.Count; f++)
        {
            var (_, scope, entry) = fileList[f];
            var rows = entry.Export.Rows;
            string? fallbackName = null;
            for (var r = 0; r < rows.Count; r++)
            {
                token.ThrowIfCancellationRequested();
                var row = rows[r];
                var name = row.Chat.Length != 0 ? row.Chat : (fallbackName ??= Path.GetFileName(scope));
                var message = row.Chat == name && row.ConversationId == convId ? row : row with { Chat = name, ConversationId = convId };
                if (row.Key != null)
                {
                    var id = (scope, row.ChatId.Length > 0 ? "id:" + row.ChatId : "name:" + row.Chat, row.Key);
                    if (unique.TryGetValue(id, out var index))
                    {
                        if (message.Transcribed && !result[index].Transcribed)
                            result[index] = message with { Attachment = message.Attachment ?? result[index].Attachment };
                        else if (message.Attachment != null && result[index].Attachment == null)
                            result[index] = result[index] with { Attachment = message.Attachment };
                        continue;
                    }
                    unique.Add(id, result.Count);
                }
                result.Add(message);
            }
        }

        var count = result.Count;
        var indexed = new (WeChatMessage Msg, int Order)[count];
        DateTime? first = null, last = null;
        int undated = 0;
        for (var i = 0; i < count; i++)
        {
            var msg = result[i];
            indexed[i] = (msg, i);
            var when = WeChatCoverage.Parse(msg.Time);
            if (when is { } dt)
            {
                if (first == null || first > dt) first = dt;
                if (last == null || last < dt) last = dt;
            }
            else undated++;
        }

        // Descending by Time (Ordinal, stable via original index) for global Messages view.
        Array.Sort(indexed, static (a, b) =>
        {
            var cmp = string.CompareOrdinal(b.Msg.Time, a.Msg.Time);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });
        var desc = new WeChatMessage[count];
        for (var i = 0; i < count; i++)
            desc[i] = indexed[i].Msg;

        return new ConversationBucket(convId, desc, first, last, undated, sourceMap);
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

        bool IsExcluded(WeChatMessage m) => singleExcluded != null
            ? string.Equals(m.ConversationId, singleExcluded, StringComparison.Ordinal)
            : excludedConvIds.Contains(m.ConversationId);

        while (prevIdx < prevCount && IsExcluded(previousMessages[prevIdx]))
            prevIdx++;

        while (prevIdx < prevCount && changedIdx < changedCount)
        {
            var pm = previousMessages[prevIdx];
            var cm = changedMerged[changedIdx];
            if (string.CompareOrdinal(pm.Time, cm.Time) >= 0)
            {
                output[outIdx++] = pm;
                prevIdx++;
                while (prevIdx < prevCount && IsExcluded(previousMessages[prevIdx]))
                    prevIdx++;
            }
            else
            {
                output[outIdx++] = cm;
                changedIdx++;
            }
        }

        while (prevIdx < prevCount)
        {
            output[outIdx++] = previousMessages[prevIdx++];
            while (prevIdx < prevCount && IsExcluded(previousMessages[prevIdx]))
                prevIdx++;
        }

        while (changedIdx < changedCount)
            output[outIdx++] = changedMerged[changedIdx++];

        if (outIdx != totalMessages)
            Array.Resize(ref output, outIdx);
        return output;
    }

    private static WeChatMessage[] MergeSortedDesc(IEnumerable<ConversationBucket> sourceBuckets, int totalMessages)
    {
        var arrays = new List<WeChatMessage[]>();
        foreach (var b in sourceBuckets)
            if (b.MessagesDesc.Length > 0) arrays.Add(b.MessagesDesc);
        if (arrays.Count == 0) return [];
        if (arrays.Count == 1) return arrays[0];

        var output = new WeChatMessage[totalMessages];
        var k = arrays.Count;
        // Small binary max-heap over bucket heads (K is typically 2..50 conversations).
        var heap = new (int BucketIdx, int MsgIdx, string Time)[k];
        var heapSize = 0;

        static bool Greater((int BucketIdx, int MsgIdx, string Time) a, (int BucketIdx, int MsgIdx, string Time) b)
        {
            var cmp = string.CompareOrdinal(a.Time, b.Time);
            return cmp != 0 ? cmp > 0 : a.BucketIdx < b.BucketIdx;
        }

        void Push((int BucketIdx, int MsgIdx, string Time) item)
        {
            var i = heapSize++;
            heap[i] = item;
            while (i > 0)
            {
                var p = (i - 1) >> 1;
                if (!Greater(heap[i], heap[p])) break;
                (heap[i], heap[p]) = (heap[p], heap[i]);
                i = p;
            }
        }

        void SiftDown(int i)
        {
            while (true)
            {
                var left = (i << 1) + 1;
                if (left >= heapSize) break;
                var best = left;
                var right = left + 1;
                if (right < heapSize && Greater(heap[right], heap[left])) best = right;
                if (!Greater(heap[best], heap[i])) break;
                (heap[i], heap[best]) = (heap[best], heap[i]);
                i = best;
            }
        }

        for (var i = 0; i < k; i++)
            Push((i, 0, arrays[i][0].Time));

        var outIdx = 0;
        while (heapSize > 0)
        {
            var top = heap[0];
            var arr = arrays[top.BucketIdx];
            output[outIdx++] = arr[top.MsgIdx];
            var nextMsg = top.MsgIdx + 1;
            if (nextMsg < arr.Length)
            {
                heap[0] = (top.BucketIdx, nextMsg, arr[nextMsg].Time);
                SiftDown(0);
            }
            else
            {
                heapSize--;
                if (heapSize > 0)
                {
                    heap[0] = heap[heapSize];
                    SiftDown(0);
                }
            }
        }
        return output;
    }
}
