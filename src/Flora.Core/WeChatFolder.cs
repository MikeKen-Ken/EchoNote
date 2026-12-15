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
    public int FileCount => files.Count;
    public int Skipped { get; private set; }
    public bool Limited { get; private set; }
    public IReadOnlyList<WeChatMessage> Messages { get; private set; } = [];

    public static bool ReadError(Exception e) => e is IOException or UnauthorizedAccessException
        or JsonException or InvalidDataException or ArgumentException or NotSupportedException;

    public static WeChatFolder Scan(string folder, WeChatFolder? previous = null, CancellationToken token = default)
    {
        var next = new WeChatFolder();
        var root = new DirectoryInfo(folder);
        token.ThrowIfCancellationRequested();
        if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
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
        foreach (var (file, scope) in candidates.OrderByDescending(c => c.File.LastWriteTimeUtc)
            .ThenBy(c => c.File.FullName, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (file.Length > WeChatSnapshot.MaxBytes) { next.Skipped++; continue; }
                if (bytes + file.Length > MaxTotal || rows >= WeChatSnapshot.MaxRows) { next.Limited = true; next.Skipped++; continue; }
                bytes += file.Length;
                var path = file.FullName;
                var cached = previous?.files.GetValueOrDefault(path);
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
            if (parent == null || !bases.TryGetValue(parent, out var anchors) || !anchors.Contains(entry.Export.Anchor))
            {
                next.files.Remove(path);
                next.Skipped++;
            }
        }

        if (previous != null && previous.Skipped == next.Skipped && previous.Limited == next.Limited
            && previous.files.Count == next.files.Count
            && next.files.All(p => ReferenceEquals(p.Value, previous.files.GetValueOrDefault(p.Key))))
            return previous;

        var unique = new Dictionary<(string Scope, string ChatId, string Key), int>();
        var result = new List<WeChatMessage>();
        foreach (var (path, entry) in next.files)
        {
            var scope = scopes[path];
            string? thread = null;
            foreach (var row in entry.Export.Rows)
            {
                token.ThrowIfCancellationRequested();
                var name = row.Chat.Length != 0 ? row.Chat : Path.GetFileName(scope);
                thread ??= ConversationShelf.Chat(scope, row.ChatId, name);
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
        }
        next.Messages = result.OrderByDescending(m => m.Time, StringComparer.Ordinal).ToArray();
        next.Coverage = WeChatCoverage.Measure(next.files.Values.Select(e => e.Export), next.Messages);
        return next;
    }
}
