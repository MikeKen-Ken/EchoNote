using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using System.Globalization;

namespace Flora;

/// A short-lived view of one explicitly selected export. No connection to the
/// exporter's database, MCP, meeting library or sync engine.
public sealed record WeChatMessage(string Time, string Sender, string Text)
{
    public string Chat { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore] public string ConversationId { get; init; } = "";
    public string ChatId { get; init; } = "";
    internal string? Key { get; init; }
    internal bool Transcribed { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public WeChatMedia? Attachment { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool IsVoice => Transcribed;
    internal string SenderId { get; init; } = "";

    public bool Matches(string query) =>
        Chat.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Time.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Sender.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Text.Contains(query, StringComparison.OrdinalIgnoreCase);
}

public sealed record WeChatExport(IReadOnlyList<WeChatMessage> Rows, DateTime ModifiedUtc, DateTime? Watermark)
{
    internal string Anchor { get; init; } = "";
    internal HashSet<string>? SelfAnchors { get; init; }
    internal string ChatName { get; init; } = "";
    internal string ChatId { get; init; } = "";
}

public sealed record WeChatCoverage(DateTime? ModifiedUtc, DateTime? Watermark,
    DateTime? First, DateTime? Last, int Undated)
{
    private static readonly string[] DateFormats = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd"];

    internal static DateTime? Parse(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        // Zero-allocation fast path for the exact three canonical formats ("yyyy-MM-dd[ HH:mm[:ss]]").
        var len = text.Length;
        if (len is 19 or 16 or 10 && text[4] == '-' && text[7] == '-')
        {
            if (TryParse4(text, 0, out var year)
                && TryParse2(text, 5, out var month)
                && TryParse2(text, 8, out var day)
                && year >= 1 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month))
            {
                if (len == 10)
                    return new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified);
                if (text[10] == ' ' && text[13] == ':'
                    && TryParse2(text, 11, out var hour)
                    && TryParse2(text, 14, out var minute)
                    && hour <= 23 && minute <= 59)
                {
                    if (len == 16)
                        return new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
                    if (text[16] == ':' && TryParse2(text, 17, out var second) && second <= 59)
                        return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
                }
            }
            return null;
        }
        return DateTime.TryParseExact(text, DateFormats,
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
    }

    private static bool TryParse2(string s, int offset, out int value)
    {
        uint d0 = (uint)(s[offset] - '0');
        uint d1 = (uint)(s[offset + 1] - '0');
        if (d0 <= 9 && d1 <= 9)
        {
            value = (int)(d0 * 10 + d1);
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryParse4(string s, int offset, out int value)
    {
        uint d0 = (uint)(s[offset] - '0');
        uint d1 = (uint)(s[offset + 1] - '0');
        uint d2 = (uint)(s[offset + 2] - '0');
        uint d3 = (uint)(s[offset + 3] - '0');
        if (d0 <= 9 && d1 <= 9 && d2 <= 9 && d3 <= 9)
        {
            value = (int)(d0 * 1000 + d1 * 100 + d2 * 10 + d3);
            return true;
        }
        value = 0;
        return false;
    }

    public static WeChatCoverage Measure(IEnumerable<WeChatExport> exports, IEnumerable<WeChatMessage> messages)
    {
        DateTime? modified = null, watermark = null, first = null, last = null;
        int undated = 0;
        foreach (var export in exports)
        {
            if (modified == null || modified < export.ModifiedUtc) modified = export.ModifiedUtc;
            if (watermark == null || watermark < export.Watermark) watermark = export.Watermark;
        }
        foreach (var row in messages)
        {
            if (Parse(row.Time) is not { } date) { undated++; continue; }
            if (first == null || first > date) first = date;
            if (last == null || last < date) last = date;
        }
        return new(modified, watermark, first, last, undated);
    }
}

public static class WeChatSnapshot
{
    private static bool ValidChatId(string id) => id.Length is >= 1 and <= 128 && char.IsAsciiLetterOrDigit(id[0])
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '@' or '.');

    public const int MaxRows = 200_000;
    public sealed class TooManyMessagesException : IOException { }

    public const int MaxBytes = 32 * 1024 * 1024;

    public static IReadOnlyList<WeChatMessage> Read(string path, CancellationToken token = default) =>
        ReadExport(path, token).Rows;

    public static WeChatExport ReadExport(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        var stamp = File.GetLastWriteTimeUtc(path);
        var length = file.Length;
        if (length > MaxBytes) throw new InvalidDataException();
        var bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        if (file.Length != bytes.Length || File.GetLastWriteTimeUtc(path) != stamp) throw new IOException();
        token.ThrowIfCancellationRequested();
        int offset = bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        using var doc = JsonDocument.Parse(bytes.AsMemory(offset));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("messages", out var messages)
            || messages.ValueKind != JsonValueKind.Array)
            throw new JsonException();

        // Check the JSON array before allocating a message object for every row.
        if (messages.GetArrayLength() > MaxRows) throw new TooManyMessagesException();
        var chat = Field(root, "chat_name");
        // Keep a stable conversation identity for deduplication across ordinary exports.
        var chatId = Field(root, "chat_id");
        if (!ValidChatId(chatId)) chatId = "";
        DateTime? updated = root.TryGetProperty("watermark_after", out var mark)
            ? WeChatCoverage.Parse(Field(mark, "updated_at")) : null;
        var rows = new List<WeChatMessage>();
        var parent = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var conversation = ConversationShelf.Chat(parent, chatId, chat.Length > 0 ? chat : Path.GetFileName(parent));
        var anchors = Path.GetFileName(path).Equals("chat_full_parsed.json", StringComparison.OrdinalIgnoreCase)
            ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (var item in messages.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (anchors != null && item.TryGetProperty("is_self", out var self) && self.ValueKind == JsonValueKind.True
                && Field(item, "sender_username") is { Length: > 0 } author && Identity(item) is { } key)
                anchors.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{author}\n{chat}\n{key}"))));
            var text = Field(item, "content");
            var transcript = Field(item, "transcript");
            item.TryGetProperty("media", out var media);
            if (transcript.Length == 0) transcript = Field(media, "transcript");
            var kind = Field(media, "kind");
            var attachment = media.ValueKind == JsonValueKind.Object && media.TryGetProperty("available", out var available)
                && available.ValueKind == JsonValueKind.True ? WeChatMedia.Create(parent, kind, Field(media, "path")) : null;
            if (attachment != null && text.Length == 0) text = kind == "image" ? "[图片]" : "[视频]";
            if (transcript.Length != 0 && !text.Contains(transcript, StringComparison.Ordinal))
                text = text.Length == 0 ? transcript : text + "\n" + transcript;
            if (text.Length != 0) rows.Add(new(Field(item, "time"), Field(item, "sender"), text)
            {
                Chat = chat, ChatId = chatId, ConversationId = conversation, Key = Identity(item), Transcribed = transcript.Length != 0, Attachment = attachment,
                SenderId = Field(item, "sender_username")
            });
        }
        return new(rows, stamp, updated) { Anchor = Field(root, "echonote_anchor"), SelfAnchors = anchors, ChatName = chat, ChatId = chatId };
    }

    // Keep large IDs as text, including those beyond the precision of a double.
    private static string? Identity(JsonElement item)
    {
        string Id(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetRawText() : Field(item, name);
        var server = Id("server_id");
        if (server is not ("" or "0")) return "s:" + server;
        if (item.TryGetProperty("server_id", out var binary) && Field(binary, "encoding") == "hex"
            && Field(binary, "value") is { Length: > 0 } hex) return "h:" + hex;
        var seq = Id("sort_seq");
        var local = Id("local_id");
        var db = Field(item, "source_db");
        if (db.Length == 0) db = Field(item, "_db_rel");
        // Legacy exports lacking an identity must not collapse into one row.
        return (seq is "" or "0") && (local is "" or "0") ? null : $"l:{seq}:{local}:{db}";
    }

    private static string Field(JsonElement item, string name)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var field)
            || field.ValueKind != JsonValueKind.String) return "";
        // JsonDocument may defer decoding malformed Unicode escapes until GetString.
        try { return field.GetString()!.Trim(); }
        catch (InvalidOperationException e) { throw new JsonException("Invalid message encoding.", e); }
    }
}
