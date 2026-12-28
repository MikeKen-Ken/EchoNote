using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flora;

public enum EvidenceKind { Quote, Decision, Task, Message, Revision }

public sealed record Evidence(string Key, EvidenceKind Kind, DateTime? LocalTime, string Source, string Text,
    string? Meeting = null, double? Seconds = null, string? Owner = null, string? Due = null, bool Done = false)
{
    public string? ConversationId { get; init; }
    public string? LegacyKey { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? QuoteLineId { get; init; }
    public static string Excerpt(string text, string term, int length = 360)
    {
        if (text.Length <= length) return text;
        int index = Math.Max(0, text.IndexOf(term, StringComparison.OrdinalIgnoreCase) - length / 5);
        int end = Math.Min(text.Length, index + length);
        if (char.IsLowSurrogate(text[index]) && index > 0) index--;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        return (index > 0 ? "…" : "") + text[index..end] + (end < text.Length ? "…" : "");
    }

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? hashBuffer;

    [ThreadStatic]
    private static Utf8JsonWriter? hashWriter;

    private static Utf8JsonWriter BeginHashWriter(out ArrayBufferWriter<byte> buffer)
    {
        buffer = hashBuffer ??= new ArrayBufferWriter<byte>(512);
        buffer.Clear();
        var writer = hashWriter;
        if (writer == null)
        {
            writer = new Utf8JsonWriter(buffer);
            hashWriter = writer;
        }
        else
        {
            writer.Reset(buffer);
        }
        return writer;
    }

    private static string CompleteHash(ArrayBufferWriter<byte> buffer, Utf8JsonWriter writer)
    {
        writer.WriteEndArray();
        writer.Flush();
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(buffer.WrittenSpan, digest);
        return Convert.ToHexString(digest);
    }

    private static void ReleaseHashWriter(ArrayBufferWriter<byte> buffer, Utf8JsonWriter writer, bool failed)
    {
        if (failed || buffer.Capacity > 64 * 1024)
        {
            buffer.Clear();
            hashBuffer = null;
            hashWriter = null;
            writer.Dispose();
        }
        else
        {
            buffer.Clear();
        }
    }

    private static void WriteStringOrNull(Utf8JsonWriter writer, string? value)
    {
        if (value == null) writer.WriteNullValue();
        else writer.WriteStringValue(value);
    }

    internal static string Hash(params object?[] fields)
    {
        var writer = BeginHashWriter(out var buffer);
        var failed = false;
        try
        {
            writer.WriteStartArray();
            for (var i = 0; i < fields.Length; i++)
            {
                switch (fields[i])
                {
                    case null:
                        writer.WriteNullValue();
                        break;
                    case string s:
                        writer.WriteStringValue(s);
                        break;
                    case EvidenceKind kind:
                        writer.WriteNumberValue((int)kind);
                        break;
                    case int n:
                        writer.WriteNumberValue(n);
                        break;
                    case double d:
                        writer.WriteNumberValue(d);
                        break;
                    case long l:
                        writer.WriteNumberValue(l);
                        break;
                    case bool b:
                        writer.WriteBooleanValue(b);
                        break;
                    case float f:
                        writer.WriteNumberValue(f);
                        break;
                    case decimal m:
                        writer.WriteNumberValue(m);
                        break;
                    case uint u:
                        writer.WriteNumberValue(u);
                        break;
                    case ulong ul:
                        writer.WriteNumberValue(ul);
                        break;
                    case short sh:
                        writer.WriteNumberValue(sh);
                        break;
                    case ushort ush:
                        writer.WriteNumberValue(ush);
                        break;
                    case byte by:
                        writer.WriteNumberValue(by);
                        break;
                    case sbyte sb:
                        writer.WriteNumberValue(sb);
                        break;
                    case object other:
                        JsonSerializer.Serialize(writer, other, other.GetType());
                        break;
                }
            }
            return CompleteHash(buffer, writer);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            ReleaseHashWriter(buffer, writer, failed);
        }
    }

    private static string Hash(string? a, string? b)
    {
        var writer = BeginHashWriter(out var buffer);
        var failed = false;
        try
        {
            writer.WriteStartArray();
            WriteStringOrNull(writer, a);
            WriteStringOrNull(writer, b);
            return CompleteHash(buffer, writer);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            ReleaseHashWriter(buffer, writer, failed);
        }
    }

    private static string Hash(string? a, EvidenceKind kind, double? t, string? text)
    {
        var writer = BeginHashWriter(out var buffer);
        var failed = false;
        try
        {
            writer.WriteStartArray();
            WriteStringOrNull(writer, a);
            writer.WriteNumberValue((int)kind);
            if (t.HasValue) writer.WriteNumberValue(t.Value);
            else writer.WriteNullValue();
            WriteStringOrNull(writer, text);
            return CompleteHash(buffer, writer);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            ReleaseHashWriter(buffer, writer, failed);
        }
    }

    private static string Hash(string? a, string? b, string? c, string? d, string? e)
    {
        var writer = BeginHashWriter(out var buffer);
        var failed = false;
        try
        {
            writer.WriteStartArray();
            WriteStringOrNull(writer, a);
            WriteStringOrNull(writer, b);
            WriteStringOrNull(writer, c);
            WriteStringOrNull(writer, d);
            WriteStringOrNull(writer, e);
            return CompleteHash(buffer, writer);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            ReleaseHashWriter(buffer, writer, failed);
        }
    }

    internal static Evidence Quote(Session s, TranscriptLine line)
    {
        var started = s.StartedAt.ToLocalTime();
        double? t = line.T is >= 0 and <= int.MaxValue && line.T < (DateTime.MaxValue - started).TotalSeconds
            ? line.T : null;
        // Retain keys made when quotes beyond one year had no navigable timestamp.
        return new(Hash(s.Id, EvidenceKind.Quote, t <= 31536000 ? t : null, line.Src), EvidenceKind.Quote,
            started.AddSeconds(t ?? 0), s.DisplayTitle, line.Src, s.Id, t) { QuoteLineId = line.Id };
    }

    public static IEnumerable<Evidence> From(Session s, bool includeQuotes = true)
    {
        string title = s.DisplayTitle;
        Evidence Make(EvidenceKind kind, string text, double? t, string? owner = null, string? due = null, bool done = false)
        {
            if (t is not (>= 0 and <= 31536000)) t = null;
            return new(Hash(s.Id, kind, t, text), kind, s.StartedAt.ToLocalTime().AddSeconds(t ?? 0), title,
                text, s.Id, t, owner, due, done);
        }
        if (s.Notes is { } notes)
        {
            var seen = new HashSet<string>();
            foreach (var section in notes.Parts())
            {
                var kind = TodoCenter.IsTodoSection(section) ? EvidenceKind.Task : EvidenceKind.Decision;
                if (kind != EvidenceKind.Task && section.Key != "conclusions") continue;
                foreach (var item in section.Items)
                {
                    if (string.IsNullOrWhiteSpace(item.Text)) continue;
                    var entry = Make(kind, item.Text, item.T, item.Owner, item.Due, item.Done == true);
                    if (seen.Add(entry.Key)) yield return entry;
                }
            }
        }
        if (includeQuotes)
            foreach (var line in s.Lines)
                if (!string.IsNullOrWhiteSpace(line.Src)) yield return Quote(s, line);
    }

    // A cue marks a possible revision. It never overwrites an earlier decision or a confirmed task.
    private static readonly Regex Change = new(@"改为|改成|调整为|以此为准|取消|推迟|更正|延后|提前到|改期|變更|改為|延期|変更|취소|변경|\b(instead|rescheduled?|cancelled|changed? to|correction)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static Evidence From(WeChatMessage m)
    {
        // Names and appended transcripts can change while the original message stays the same.
        var key = m.Key != null ? Hash(m.ChatId != "" ? "id:" + m.ChatId : "name:" + m.Chat, m.Key)
            : Hash(m.ChatId, m.Chat, m.Sender, m.Time, m.Text);
        var legacy = key;
        if (m.ConversationId.Length > 0) key = Hash(m.ConversationId, legacy);
        var time = WeChatCoverage.Parse(m.Time);
        return new(key, Change.IsMatch(m.Text) ? EvidenceKind.Revision : EvidenceKind.Message, time,
            string.Join(" · ", new[] { m.Chat, m.Sender, m.Time, "#" + key[..10] }.Where(s => !string.IsNullOrEmpty(s))), m.Text)
            { ConversationId = m.ConversationId, LegacyKey = key == legacy ? null : legacy };
    }

    public bool Matches(string term) => Text.Contains(term, StringComparison.OrdinalIgnoreCase)
        || Source.Contains(term, StringComparison.OrdinalIgnoreCase);
}

public enum ActionState { Open, Changed, Done }
public sealed record LinkedAction(string Id, string Title, string Owner, string Due, ActionState State,
    string[] Sources, DateTime Updated)
{
    // Old actions and all chat references retain their existing opaque keys.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? QuoteLineId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? QuoteLineIds { get; init; }

    internal static bool SameQuoteLineIds(IReadOnlyDictionary<string, string>? a, IReadOnlyDictionary<string, string>? b)
    {
        var aCount = a?.Count ?? 0;
        var bCount = b?.Count ?? 0;
        if (aCount != bCount) return false;
        if (aCount == 0) return true;
        foreach (var (k, v) in a!)
            if (!b!.TryGetValue(k, out var bv) || !string.Equals(v, bv, StringComparison.Ordinal))
                return false;
        return true;
    }

    // The same version can be deserialized separately by two open editors.
    public static bool SameVersion(LinkedAction? a, LinkedAction? b) => a == null ? b == null :
        b != null
        && a.Sources.SequenceEqual(b.Sources)
        && SameQuoteLineIds(a.QuoteLineIds, b.QuoteLineIds)
        && a with { Sources = b.Sources, QuoteLineIds = b.QuoteLineIds } == b;
}
public sealed class StaleActionException : InvalidOperationException { }
public sealed record ResearchData(LinkedAction[] Actions, Dictionary<string, string> ChatProjects);

// Only confirmed text and opaque references are persisted. The chat excerpt is resolved from
// the currently linked source, so unlinking or deleting an export removes access to its text.
public sealed class ResearchBook(string profile)
{
    private readonly object gate = new();
    private string FileName => Path.Combine(profile, "research.json");
    public ResearchData Read()
    {
        lock (gate) return ReadLocked();
    }

    private ResearchData ReadLocked()
    {
        if (!File.Exists(FileName)) return new([], new());
        var data = JsonSerializer.Deserialize<ResearchData>(File.ReadAllBytes(FileName));
        if (data?.Actions == null || data.ChatProjects == null || data.Actions.Any(a => a?.Sources == null ||
            a.Sources.Length == 0 || string.IsNullOrWhiteSpace(a.Title) || string.IsNullOrEmpty(a.Id)))
            throw new InvalidDataException();
        return data;
    }

    private void Write(ResearchData data)
    {
        Directory.CreateDirectory(profile);
        if (Directory.Exists(FileName + ".tmp"))
            throw new IOException("Temporary research file path is blocked by a directory.");
        var tmp = $"{FileName}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(data));
            File.Move(tmp, FileName, true);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    public LinkedAction Confirm(string? id, string title, string owner, string due, ActionState state,
        IEnumerable<string> keys, DateTime now, string? quoteLineId = null, LinkedAction? expected = null,
        IReadOnlyDictionary<string, string>? quoteLineIds = null)
    {
        lock (gate)
        {
            var data = ReadLocked();
            var sources = keys.Distinct().Order().ToArray();
            if (string.IsNullOrWhiteSpace(title) || sources.Length == 0 || sources.Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException();
            var old = data.Actions.SingleOrDefault(x => x.Id == id);
            if (expected != null && !LinkedAction.SameVersion(old, expected)) throw new StaleActionException();
            if (id != null && old == null) throw new InvalidOperationException();
            var conflict = data.Actions.FirstOrDefault(x => x.Id != id && x.Sources.Intersect(sources).Any());
            if (conflict != null) throw new InvalidOperationException();
            if (sources.Length != 1) quoteLineId = null;
            else if (old?.QuoteLineId != null && old.Sources.SequenceEqual(sources))
            {
                if (quoteLineId != null && old.QuoteLineId != quoteLineId) throw new InvalidOperationException();
                quoteLineId = old.QuoteLineId;
            }
            Dictionary<string, string>? resolvedQuoteLineIds = null;
            if (quoteLineIds != null)
            {
                if (quoteLineIds.Count > 0)
                {
                    resolvedQuoteLineIds = new Dictionary<string, string>(quoteLineIds.Count, StringComparer.Ordinal);
                    foreach (var (k, v) in quoteLineIds)
                        if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
                            resolvedQuoteLineIds[k] = v;
                    if (resolvedQuoteLineIds.Count == 0) resolvedQuoteLineIds = null;
                }
            }
            else if (old?.QuoteLineIds != null && old.Sources.SequenceEqual(sources))
            {
                resolvedQuoteLineIds = new Dictionary<string, string>(old.QuoteLineIds, StringComparer.Ordinal);
            }
            title = title.Trim(); owner = owner.Trim(); due = due.Trim();
            if (old != null && old.Title == title && old.Owner == owner && old.Due == due &&
                old.State == state && old.Sources.SequenceEqual(sources) && old.QuoteLineId == quoteLineId &&
                LinkedAction.SameQuoteLineIds(old.QuoteLineIds, resolvedQuoteLineIds)) return old;
            var saved = new LinkedAction(id ?? Guid.NewGuid().ToString("N"), title, owner, due, state, sources, now)
            {
                QuoteLineId = quoteLineId,
                QuoteLineIds = resolvedQuoteLineIds,
            };
            Write(data with { Actions = data.Actions.Where(x => x.Id != id).Prepend(saved).ToArray() });
            return saved;
        }
    }

    public void Remove(string id, LinkedAction? expected = null)
    {
        lock (gate)
        {
            var data = ReadLocked();
            if (expected != null && !LinkedAction.SameVersion(data.Actions.SingleOrDefault(a => a.Id == id), expected))
                throw new StaleActionException();
            Write(data with { Actions = data.Actions.Where(x => x.Id != id).ToArray() });
        }
    }

    public void LinkMessages(IEnumerable<Evidence> entries, string? group)
    {
        lock (gate)
        {
            var data = ReadLocked();
            foreach (var e in entries.Where(e => e.Meeting == null))
                if (group == null && string.IsNullOrEmpty(e.ConversationId)) data.ChatProjects.Remove(e.Key);
                else data.ChatProjects[e.Key] = group ?? "";
            Write(data);
        }
    }

    // Legacy references had no directory identity. Rebind just the chosen message after confirmation.
    public void Reconnect(Evidence entry)
    {
        if (entry.LegacyKey is not { } old || string.IsNullOrEmpty(entry.ConversationId)) throw new ArgumentException();
        lock (gate)
        {
            var data = ReadLocked();
            if (data.ChatProjects.ContainsKey(entry.Key) || data.Actions.Any(a => a.Sources.Contains(entry.Key)))
                throw new InvalidOperationException();
            if (data.ChatProjects.Remove(old, out var project)) data.ChatProjects[entry.Key] = project;
            var actions = data.Actions.Select(a => a.Sources.Contains(old)
                ? a with { Sources = a.Sources.Select(k => k == old ? entry.Key : k).Order().ToArray() } : a).ToArray();
            Write(data with { Actions = actions });
        }
    }

    public static (DateTime Start, DateTime End) Period(DateTime date, bool week)
    {
        var start = date.Date;
        if (week) start = start.AddDays(-(((int)start.DayOfWeek + 6) % 7));
        var days = week ? 7 : 1;
        return (start, start > DateTime.MaxValue.AddDays(-days) ? DateTime.MaxValue : start.AddDays(days));
    }

    public static LinkedAction[] Review(IEnumerable<LinkedAction> actions, DateTime start, DateTime end,
        IReadOnlySet<string> evidence, IReadOnlySet<string>? project = null) =>
        actions.Where(a => (project == null || a.Sources.Any(project.Contains))
            && ((a.Updated.ToLocalTime() >= start && a.Updated.ToLocalTime() < end) || a.Sources.Any(evidence.Contains)))
            .OrderBy(a => a.State == ActionState.Done).ThenBy(a => a.Due).ToArray();
}
