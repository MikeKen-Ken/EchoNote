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
            File.WriteAllText(temp, Path.GetFullPath(path));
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
    private sealed record Entry(long Length, DateTime Modified, WeChatExport Export);
    public WeChatCoverage Coverage { get; private set; } = new(null, null, null, null, 0);
    private readonly Dictionary<string, Entry> files = new(StringComparer.Ordinal);
    private bool isFiltered;
    public int FileCount => files.Count;
    public int Skipped { get; private set; }
    public bool Limited { get; private set; }
    public IReadOnlyList<WeChatMessage> Messages { get; private set; } = [];

    public static bool ReadError(Exception e) => e is IOException or UnauthorizedAccessException
        or JsonException or InvalidDataException or ArgumentException or NotSupportedException;

    private static bool ValidChatId(string id) => id.Length is >= 1 and <= 128 && char.IsAsciiLetterOrDigit(id[0])
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '@' or '.');

    /// Streams top-level JSON metadata (`chat_name`, `chat_id`) directly from disk without allocating
    /// a JsonDocument or message objects, returning false if the file should fall back to full parsing.
    private static bool TryPeekFileConversationId(string path, string scope, CancellationToken token, out string? conversationId)
    {
        conversationId = null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
            if (stream.Length > WeChatSnapshot.MaxBytes) return false;

            var buffer = new byte[65536];
            int buffered = 0;
            bool isFinalBlock = false;
            bool bomChecked = false;
            var state = new JsonReaderState();
            int depth = 0;
            string? pendingProp = null;
            string chat = "";
            string chatId = "";
            bool sawRootObject = false;

            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!isFinalBlock)
                {
                    if (buffered == buffer.Length)
                    {
                        if (buffer.Length >= 1024 * 1024) return false;
                        Array.Resize(ref buffer, buffer.Length * 2);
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
                        var val = t == JsonTokenType.String ? (reader.GetString()?.Trim() ?? "") : "";
                        if (pendingProp == "chat_name") chat = val;
                        else if (pendingProp == "chat_id") chatId = val;
                        pendingProp = null;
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
        var scopes = new Dictionary<string, string>();
        Dictionary<string, FileInfo>? deferredBases = conversationIds != null ? new(StringComparer.Ordinal) : null;
        foreach (var (file, scope) in candidates.OrderByDescending(c => c.File.LastWriteTimeUtc)
            .ThenBy(c => c.File.FullName, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (file.Length > WeChatSnapshot.MaxBytes) { next.Skipped++; continue; }
                var path = file.FullName;
                if (conversationIds != null
                    && TryPeekFileConversationId(path, scope, token, out var peekedConvId)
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
                if (cached == null || cached.Length != file.Length || cached.Modified != file.LastWriteTimeUtc)
                {
                    var messages = WeChatSnapshot.ReadExport(path, token);
                    var current = new FileInfo(path);
                    if (current.Length != file.Length || current.LastWriteTimeUtc != file.LastWriteTimeUtc)
                        throw new IOException();
                    cached = new(file.Length, file.LastWriteTimeUtc, messages);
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

        var unique = new Dictionary<(string Scope, string ChatId, string Key), int>();
        var result = new List<WeChatMessage>();
        List<WeChatExport>? measuredExports = conversationIds != null ? [] : null;
        foreach (var (path, entry) in next.files)
        {
            var scope = scopes[path];
            string? thread = null;
            var matchedFile = conversationIds == null;
            foreach (var row in entry.Export.Rows)
            {
                token.ThrowIfCancellationRequested();
                var name = row.Chat.Length != 0 ? row.Chat : Path.GetFileName(scope);
                thread ??= ConversationShelf.Chat(scope, row.ChatId, name);
                if (conversationIds != null && !conversationIds.Contains(thread)) break;
                matchedFile = true;
                var message = row.Chat == name && row.ConversationId == thread ? row : row with { Chat = name, ConversationId = thread };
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
            if (matchedFile && measuredExports != null)
                measuredExports.Add(entry.Export);
        }
        next.Messages = result.OrderByDescending(m => m.Time, StringComparer.Ordinal).ToArray();
        next.Coverage = WeChatCoverage.Measure(measuredExports ?? next.files.Values.Select(e => e.Export), next.Messages);
        return next;
    }
}
