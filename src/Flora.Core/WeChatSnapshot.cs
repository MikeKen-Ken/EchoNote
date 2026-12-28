using System.Buffers;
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

public static partial class WeChatSnapshot
{
    private static bool ValidChatId(string id) => id.Length is >= 1 and <= 128 && char.IsAsciiLetterOrDigit(id[0])
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '@' or '.');

    public const int MaxRows = 200_000;
    public sealed class TooManyMessagesException : IOException { }

    public const int MaxBytes = 32 * 1024 * 1024;

    private const int SharedPoolMaxBytes = 1024 * 1024;
    private const int LargePoolMaxBytes = 4 * 1024 * 1024;
    private static readonly ArrayPool<byte> LargeReadPool = ArrayPool<byte>.Create(LargePoolMaxBytes, 4);

    public static IReadOnlyList<WeChatMessage> Read(string path, CancellationToken token = default) =>
        ReadExport(path, token).Rows;

    public static WeChatExport ReadExport(string path, CancellationToken token = default) =>
        ReadExportCore(path, expectedLength: null, expectedModifiedUtc: null, allowParallel: false, token);

    internal static WeChatExport ReadExport(string path, long expectedLength, DateTime expectedModifiedUtc, bool allowParallel = false, CancellationToken token = default) =>
        ReadExportCore(path, expectedLength, expectedModifiedUtc, allowParallel, token);

    private static WeChatExport ReadExportCore(string path, long? expectedLength, DateTime? expectedModifiedUtc, bool allowParallel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        var stamp = expectedModifiedUtc ?? File.GetLastWriteTimeUtc(path);
        var lengthLong = file.Length;
        if (lengthLong > MaxBytes) throw new InvalidDataException();
        if (expectedLength.HasValue && lengthLong != expectedLength.Value) throw new IOException();
        var length = (int)lengthLong;
        ArrayPool<byte>? pool = length <= SharedPoolMaxBytes
            ? ArrayPool<byte>.Shared
            : (length <= LargePoolMaxBytes ? LargeReadPool : null);
        var bytes = pool != null ? pool.Rent(length) : new byte[length];
        try
        {
            file.ReadExactly(bytes.AsSpan(0, length));
            if (file.Length != length || File.GetLastWriteTimeUtc(path) != stamp) throw new IOException();
            token.ThrowIfCancellationRequested();
            int offset = bytes.AsSpan(0, length).StartsWith("\uFEFF"u8) ? 3 : 0;
            return ParseExportUtf8(bytes, offset, length - offset, path, stamp, allowParallel, token);
        }
        finally
        {
            pool?.Return(bytes);
        }
    }

    private static WeChatExport ParseExportUtf8(byte[] buffer, int jsonOffset, int jsonLength, string path, DateTime stamp, bool allowParallel, CancellationToken token)
    {
        var reader = new Utf8JsonReader(buffer.AsSpan(jsonOffset, jsonLength));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException();

        var parent = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var folderName = Path.GetFileName(parent);
        var isFullExport = Path.GetFileName(path).Equals("chat_full_parsed.json", StringComparison.OrdinalIgnoreCase);

        string chat = "";
        string chatId = "";
        string anchor = "";
        DateTime? updated = null;
        bool sawChatName = false;
        bool sawMessages = false;
        bool rootClosed = false;
        string? chatAtMessages = null;
        string? chatIdAtMessages = null;
        string? conversationAtMessages = null;

        List<WeChatMessage>? rows = null;
        HashSet<string>? anchors = isFullExport ? new HashSet<string>(StringComparer.Ordinal) : null;
        ArrayBufferWriter<byte>? anchorBuffer = isFullExport ? new ArrayBufferWriter<byte>(256) : null;
        List<(string Author, string Key)>? deferredAnchors = null;
        var initialCapacity = Math.Clamp(jsonLength / 180, 64, MaxRows);

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();

            if (reader.ValueTextEquals("messages"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                    throw new JsonException();
                var canParallel = allowParallel && !sawMessages && jsonLength >= 512 * 1024 && Environment.ProcessorCount >= 4;
                sawMessages = true;
                var validCurChatId = ValidChatId(chatId) ? chatId : "";
                chatAtMessages = chat;
                chatIdAtMessages = validCurChatId;
                conversationAtMessages = ConversationShelf.Chat(parent, validCurChatId, chat.Length > 0 ? chat : folderName);

                if (canParallel && TryParseMessagesArrayParallel(
                    buffer, jsonOffset + (int)reader.BytesConsumed, jsonOffset + jsonLength,
                    parent, chat, validCurChatId, conversationAtMessages, sawChatName, isFullExport,
                    out rows, out var pAnchors, out deferredAnchors, out var arrayEndAbs, token))
                {
                    if (pAnchors != null) anchors = pAnchors;
                    ParseRootTail(buffer.AsSpan(arrayEndAbs, jsonOffset + jsonLength - arrayEndAbs),
                        ref chat, ref chatId, ref anchor, ref updated, ref sawChatName);
                    rootClosed = true;
                    break;
                }

                rows = new List<WeChatMessage>(initialCapacity);
                anchors?.Clear();
                deferredAnchors?.Clear();
                ParseMessagesArray(
                    ref reader, parent, chat, validCurChatId, conversationAtMessages,
                    sawChatName, isFullExport, rows, anchors, anchorBuffer, ref deferredAnchors, out _, token);
            }
            else if (reader.ValueTextEquals("chat_name"u8))
            {
                if (!reader.Read()) throw new JsonException();
                if (reader.TokenType == JsonTokenType.String) { chat = ReadTrimmedString(ref reader); sawChatName = true; }
                else { chat = ""; reader.Skip(); }
            }
            else if (reader.ValueTextEquals("chat_id"u8))
            {
                if (!reader.Read()) throw new JsonException();
                chatId = reader.TokenType == JsonTokenType.String ? ReadTrimmedString(ref reader) : SkipReturnEmpty(ref reader);
            }
            else if (reader.ValueTextEquals("echonote_anchor"u8))
            {
                if (!reader.Read()) throw new JsonException();
                anchor = reader.TokenType == JsonTokenType.String ? ReadTrimmedString(ref reader) : SkipReturnEmpty(ref reader);
            }
            else if (reader.ValueTextEquals("watermark_after"u8))
            {
                if (!reader.Read()) throw new JsonException();
                updated = reader.TokenType == JsonTokenType.StartObject ? ParseWatermark(ref reader) : null;
                if (reader.TokenType != JsonTokenType.EndObject) reader.Skip();
            }
            else { if (!reader.Read()) throw new JsonException(); reader.Skip(); }
        }

        if (!rootClosed && reader.Read()) throw new JsonException();
        if (!sawMessages || rows == null) throw new JsonException();

        if (!ValidChatId(chatId)) chatId = "";
        var conversation = (chat == chatAtMessages && chatId == chatIdAtMessages && conversationAtMessages != null)
            ? conversationAtMessages
            : ConversationShelf.Chat(parent, chatId, chat.Length > 0 ? chat : folderName);

        if (!string.Equals(conversation, conversationAtMessages, StringComparison.Ordinal)
            || !string.Equals(chat, chatAtMessages, StringComparison.Ordinal)
            || !string.Equals(chatId, chatIdAtMessages, StringComparison.Ordinal))
        {
            for (var i = 0; i < rows.Count; i++)
                rows[i] = rows[i] with { Chat = chat, ChatId = chatId, ConversationId = conversation };
        }

        if (deferredAnchors != null && anchors != null)
        {
            for (var i = 0; i < deferredAnchors.Count; i++)
            {
                var (author, key) = deferredAnchors[i];
                anchors.Add(ComputeAnchorHash(anchorBuffer!, author, chat, key));
            }
        }

        return new(rows, stamp, updated) { Anchor = anchor, SelfAnchors = anchors, ChatName = chat, ChatId = chatId };
    }

    private static DateTime? ParseWatermark(ref Utf8JsonReader reader)
    {
        DateTime? updated = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();
            var isUpdatedAt = reader.ValueTextEquals("updated_at"u8);
            if (!reader.Read()) throw new JsonException();
            if (isUpdatedAt)
            {
                updated = reader.TokenType == JsonTokenType.String
                    ? WeChatCoverage.Parse(ReadTrimmedString(ref reader))
                    : null;
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
            }
            else
            {
                reader.Skip();
            }
        }
        return updated;
    }

    private static void ParseMessagesArray(
        ref Utf8JsonReader reader,
        string parent,
        string chat,
        string chatId,
        string conversation,
        bool sawChatName,
        bool isFullExport,
        List<WeChatMessage> rows,
        HashSet<string>? anchors,
        ArrayBufferWriter<byte>? anchorBuffer,
        ref List<(string Author, string Key)>? deferredAnchors,
        out int msgCount,
        CancellationToken token)
    {
        msgCount = 0;
        var stringPool = new Utf8StringPool();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) break;
            if (++msgCount > MaxRows) throw new TooManyMessagesException();
            if ((msgCount & 255) == 0) token.ThrowIfCancellationRequested();

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }

            string time = "", sender = "", senderUsername = "", content = "", transcript = "";
            string serverKey = "", hexServerId = "", sortSeq = "", localId = "", sourceDb = "", dbRel = "";
            string mediaTranscript = "", mediaKind = "", mediaPath = "";
            bool isSelf = false, mediaAvailable = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();

                var propId = IdentifyMessageProp(ref reader);
                if (!reader.Read()) throw new JsonException();

                switch (propId)
                {
                    case 1: time = reader.TokenType == JsonTokenType.String ? ReadTrimmedString(ref reader) : SkipReturnEmpty(ref reader); break;
                    case 2: sender = reader.TokenType == JsonTokenType.String ? stringPool.GetOrAddTrimmed(ref reader) : SkipReturnEmpty(ref reader); break;
                    case 3: content = reader.TokenType == JsonTokenType.String ? ReadTrimmedString(ref reader) : SkipReturnEmpty(ref reader); break;
                    case 4: transcript = reader.TokenType == JsonTokenType.String ? ReadTrimmedString(ref reader) : SkipReturnEmpty(ref reader); break;
                    case 5: senderUsername = reader.TokenType == JsonTokenType.String ? stringPool.GetOrAddTrimmed(ref reader) : SkipReturnEmpty(ref reader); break;
                    case 6:
                        isSelf = reader.TokenType == JsonTokenType.True;
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
                        break;
                    case 7:
                        if (reader.TokenType == JsonTokenType.StartObject)
                            ParseServerIdObject(ref reader, out serverKey, out hexServerId);
                        else
                        {
                            hexServerId = "";
                            serverKey = ReadServerIdKey(ref reader);
                        }
                        break;
                    case 8: sortSeq = ReadIdValue(ref reader); break;
                    case 9: localId = ReadIdValue(ref reader); break;
                    case 10: sourceDb = reader.TokenType == JsonTokenType.String ? stringPool.GetOrAddTrimmed(ref reader) : SkipReturnEmpty(ref reader); break;
                    case 11: dbRel = reader.TokenType == JsonTokenType.String ? stringPool.GetOrAddTrimmed(ref reader) : SkipReturnEmpty(ref reader); break;
                    case 12:
                        if (reader.TokenType == JsonTokenType.StartObject)
                            ParseMediaObject(ref reader, out mediaTranscript, out mediaKind, out mediaAvailable, out mediaPath);
                        else
                        {
                            mediaTranscript = ""; mediaKind = ""; mediaPath = ""; mediaAvailable = false;
                            reader.Skip();
                        }
                        break;
                    default: reader.Skip(); break;
                }
            }

            string? key = null;
            if (serverKey.Length != 0) key = serverKey;
            else if (hexServerId.Length != 0) key = "h:" + hexServerId;
            else if ((sortSeq.Length != 0 && sortSeq != "0") || (localId.Length != 0 && localId != "0"))
                key = $"l:{sortSeq}:{localId}:{(sourceDb.Length != 0 ? sourceDb : dbRel)}";

            if (isFullExport && isSelf && senderUsername.Length > 0 && key != null)
            {
                if (sawChatName) anchors!.Add(ComputeAnchorHash(anchorBuffer!, senderUsername, chat, key));
                else (deferredAnchors ??= []).Add((senderUsername, key));
            }

            var attachment = mediaAvailable ? WeChatMedia.Create(parent, mediaKind, mediaPath) : null;
            if (transcript.Length == 0) transcript = mediaTranscript;
            if (attachment != null && content.Length == 0) content = mediaKind == "image" ? "[图片]" : "[视频]";
            if (transcript.Length != 0 && !content.Contains(transcript, StringComparison.Ordinal))
                content = content.Length == 0 ? transcript : content + "\n" + transcript;
            if (content.Length != 0)
            {
                rows.Add(new(time, sender, content)
                {
                    Chat = chat,
                    ChatId = chatId,
                    ConversationId = conversation,
                    Key = key,
                    Transcribed = transcript.Length != 0,
                    Attachment = attachment,
                    SenderId = senderUsername,
                });
            }
        }
    }

    private static int IdentifyMessageProp(ref Utf8JsonReader reader)
    {
        if (!reader.ValueIsEscaped && !reader.HasValueSequence)
        {
            var span = reader.ValueSpan;
            return span.Length switch
            {
                4 => span.SequenceEqual("time"u8) ? 1 : 0,
                5 => span.SequenceEqual("media"u8) ? 12 : 0,
                6 => span.SequenceEqual("sender"u8) ? 2 : 0,
                7 => span.SequenceEqual("content"u8) ? 3 : span.SequenceEqual("is_self"u8) ? 6 : span.SequenceEqual("_db_rel"u8) ? 11 : 0,
                8 => span.SequenceEqual("sort_seq"u8) ? 8 : span.SequenceEqual("local_id"u8) ? 9 : 0,
                9 => span.SequenceEqual("server_id"u8) ? 7 : span.SequenceEqual("source_db"u8) ? 10 : 0,
                10 => span.SequenceEqual("transcript"u8) ? 4 : 0,
                15 => span.SequenceEqual("sender_username"u8) ? 5 : 0,
                _ => 0,
            };
        }
        if (reader.ValueTextEquals("time"u8)) return 1;
        if (reader.ValueTextEquals("sender"u8)) return 2;
        if (reader.ValueTextEquals("content"u8)) return 3;
        if (reader.ValueTextEquals("transcript"u8)) return 4;
        if (reader.ValueTextEquals("sender_username"u8)) return 5;
        if (reader.ValueTextEquals("is_self"u8)) return 6;
        if (reader.ValueTextEquals("server_id"u8)) return 7;
        if (reader.ValueTextEquals("sort_seq"u8)) return 8;
        if (reader.ValueTextEquals("local_id"u8)) return 9;
        if (reader.ValueTextEquals("source_db"u8)) return 10;
        if (reader.ValueTextEquals("_db_rel"u8)) return 11;
        if (reader.ValueTextEquals("media"u8)) return 12;
        return 0;
    }

    private static void ParseServerIdObject(ref Utf8JsonReader reader, out string serverId, out string hexServerId)
    {
        serverId = "";
        string encoding = "", val = "";
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();
            var isEnc = reader.ValueTextEquals("encoding"u8);
            var isVal = !isEnc && reader.ValueTextEquals("value"u8);
            if (!reader.Read()) throw new JsonException();
            if (isEnc) encoding = reader.TokenType == JsonTokenType.String ? ReadTrimmedString(ref reader) : SkipReturnEmpty(ref reader);
            else if (isVal) val = reader.TokenType == JsonTokenType.String ? ReadTrimmedString(ref reader) : SkipReturnEmpty(ref reader);
            else reader.Skip();
        }
        hexServerId = encoding == "hex" && val.Length > 0 ? val : "";
    }

    private static void ParseMediaObject(
        ref Utf8JsonReader reader,
        out string transcript,
        out string kind,
        out bool available,
        out string path)
    {
        transcript = ""; kind = ""; available = false; path = "";
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();
            var isTr = reader.ValueTextEquals("transcript"u8);
            var isKd = !isTr && reader.ValueTextEquals("kind"u8);
            var isAv = !isTr && !isKd && reader.ValueTextEquals("available"u8);
            var isPt = !isTr && !isKd && !isAv && reader.ValueTextEquals("path"u8);
            if (!reader.Read()) throw new JsonException();
            if (isTr) transcript = reader.TokenType == JsonTokenType.String ? ReadTrimmedString(ref reader) : SkipReturnEmpty(ref reader);
            else if (isKd) kind = reader.TokenType == JsonTokenType.String ? ReadTrimmedString(ref reader) : SkipReturnEmpty(ref reader);
            else if (isAv)
            {
                available = reader.TokenType == JsonTokenType.True;
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
            }
            else if (isPt) path = reader.TokenType == JsonTokenType.String ? ReadTrimmedString(ref reader) : SkipReturnEmpty(ref reader);
            else reader.Skip();
        }
    }

    private static string ReadServerIdKey(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            var span = reader.ValueSpan;
            if (span.Length == 0 || (span.Length == 1 && span[0] == (byte)'0')) return "";
            if (span.Length <= 64)
            {
                Span<char> chars = stackalloc char[span.Length];
                for (var i = 0; i < span.Length; i++) chars[i] = (char)span[i];
                return string.Concat("s:", chars);
            }
            return "s:" + Encoding.UTF8.GetString(span);
        }
        if (reader.TokenType == JsonTokenType.String)
        {
            if (!reader.ValueIsEscaped && !reader.HasValueSequence)
            {
                var span = reader.ValueSpan;
                if (span.Length == 0 || (span.Length == 1 && span[0] == (byte)'0')) return "";
                if (span.Length <= 64 && IsTrimmedAscii(span))
                {
                    Span<char> chars = stackalloc char[span.Length];
                    for (var i = 0; i < span.Length; i++) chars[i] = (char)span[i];
                    return string.Concat("s:", chars);
                }
            }
            var s = ReadTrimmedString(ref reader);
            return (s.Length == 0 || s == "0") ? "" : "s:" + s;
        }
        reader.Skip();
        return "";
    }

    private static bool IsTrimmedAscii(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i < span.Length; i++)
            if (span[i] is < 0x21 or > 0x7E) return false;
        return true;
    }

    private static string ReadIdValue(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            var span = reader.ValueSpan;
            if (span.Length == 0) return "";
            if (span.Length == 1 && span[0] == (byte)'0') return "0";
            return Encoding.UTF8.GetString(span);
        }
        if (reader.TokenType == JsonTokenType.String) return ReadTrimmedString(ref reader);
        reader.Skip();
        return "";
    }

    private static string SkipReturnEmpty(ref Utf8JsonReader reader)
    {
        reader.Skip();
        return "";
    }

    private static string ReadTrimmedString(ref Utf8JsonReader reader)
    {
        if (!reader.HasValueSequence)
        {
            var span = reader.ValueSpan;
            if (span.Length == 0) return "";
            if (reader.ValueIsEscaped && span.Length <= 1024 && TryUnescapeAsciiTrimmed(span, out var unescaped))
                return unescaped;
        }
        string s;
        try { s = reader.GetString() ?? ""; }
        catch (InvalidOperationException e) { throw new JsonException("Invalid message encoding.", e); }
        if (s.Length == 0) return "";
        return (char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[^1])) ? s.Trim() : s;
    }

    private static bool TryUnescapeAsciiTrimmed(ReadOnlySpan<byte> span, out string result)
    {
        Span<char> buf = stackalloc char[1024];
        int i = 0, o = 0;
        while (i < span.Length)
        {
            byte b = span[i++];
            if (b >= 0x80) { result = ""; return false; }
            if (b != (byte)'\\')
            {
                buf[o++] = (char)b;
                continue;
            }
            if (i >= span.Length) { result = ""; return false; }
            byte esc = span[i++];
            switch (esc)
            {
                case (byte)'"': buf[o++] = '"'; break;
                case (byte)'\\': buf[o++] = '\\'; break;
                case (byte)'/': buf[o++] = '/'; break;
                case (byte)'b': buf[o++] = '\b'; break;
                case (byte)'f': buf[o++] = '\f'; break;
                case (byte)'n': buf[o++] = '\n'; break;
                case (byte)'r': buf[o++] = '\r'; break;
                case (byte)'t': buf[o++] = '\t'; break;
                case (byte)'u':
                    if (i + 4 > span.Length) { result = ""; return false; }
                    if (!TryParseHex4(span.Slice(i, 4), out int code) || (code is >= 0xD800 and <= 0xDFFF))
                    {
                        result = "";
                        return false;
                    }
                    i += 4;
                    buf[o++] = (char)code;
                    break;
                default:
                    result = "";
                    return false;
            }
        }
        var trimmed = buf[..o].Trim();
        result = trimmed.Length == 0 ? "" : new string(trimmed);
        return true;
    }

    private static bool TryParseHex4(ReadOnlySpan<byte> hex, out int code)
    {
        code = 0;
        for (var i = 0; i < 4; i++)
        {
            byte c = hex[i];
            int digit;
            if (c is >= (byte)'0' and <= (byte)'9') digit = c - '0';
            else if (c is >= (byte)'a' and <= (byte)'f') digit = c - 'a' + 10;
            else if (c is >= (byte)'A' and <= (byte)'F') digit = c - 'A' + 10;
            else return false;
            code = (code << 4) | digit;
        }
        return true;
    }

    private sealed class Utf8StringPool
    {
        private const int Size = 64;
        private const int Mask = Size - 1;
        private readonly (int Hash, byte[] Bytes, int Length, string Value)[] slots = new (int, byte[], int, string)[Size];

        public string GetOrAddTrimmed(ref Utf8JsonReader reader)
        {
            if (reader.ValueIsEscaped || reader.HasValueSequence)
                return ReadTrimmedString(ref reader);

            var span = reader.ValueSpan;
            if (span.Length == 0) return "";
            if (span.Length > 64 || span[0] <= 0x20 || span[^1] <= 0x20)
                return ReadTrimmedString(ref reader);

            var hash = ComputeFnv1a(span);
            ref var slot = ref slots[hash & Mask];
            if (slot.Value != null && slot.Hash == hash && slot.Length == span.Length
                && slot.Bytes.AsSpan(0, slot.Length).SequenceEqual(span))
                return slot.Value;

            string s;
            try { s = reader.GetString() ?? ""; }
            catch (InvalidOperationException e) { throw new JsonException("Invalid message encoding.", e); }
            if (s.Length > 0 && (char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[^1])))
                return s.Trim();

            var buf = slot.Bytes;
            if (buf == null || buf.Length < span.Length)
                buf = new byte[Math.Max(span.Length, 32)];
            span.CopyTo(buf);
            slot = (hash, buf, span.Length, s);
            return s;
        }

        private static int ComputeFnv1a(ReadOnlySpan<byte> span)
        {
            unchecked
            {
                uint h = 2166136261u;
                for (var i = 0; i < span.Length; i++)
                    h = (h ^ span[i]) * 16777619u;
                return (int)h;
            }
        }
    }

    private static string ComputeAnchorHash(ArrayBufferWriter<byte> buf, string author, string chat, string key)
    {
        buf.Clear();
        WriteUtf8(buf, author);
        buf.GetSpan(1)[0] = (byte)'\n';
        buf.Advance(1);
        WriteUtf8(buf, chat);
        buf.GetSpan(1)[0] = (byte)'\n';
        buf.Advance(1);
        WriteUtf8(buf, key);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(buf.WrittenSpan, digest);
        return Convert.ToHexString(digest);
    }

    private static void WriteUtf8(ArrayBufferWriter<byte> buf, string text)
    {
        if (text.Length == 0) return;
        var span = buf.GetSpan(Encoding.UTF8.GetMaxByteCount(text.Length));
        var written = Encoding.UTF8.GetBytes(text.AsSpan(), span);
        buf.Advance(written);
    }
}
