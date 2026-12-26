using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Flora;

/// Preserves sub-second UTC precision for internal line-edit and deletion-tombstone timestamps
/// without altering the whole-second <see cref="Iso8601Converter"/> used by Swift-compatible session fields.
internal sealed class PreciseIso8601Converter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String) throw new JsonException("Expected ISO-8601 timestamp string.");
        var raw = reader.GetString();
        if (string.IsNullOrWhiteSpace(raw)
            || !DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
            throw new JsonException("Invalid ISO-8601 timestamp.");
        return dt;
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
}

internal sealed class PreciseNullableIso8601Converter : JsonConverter<DateTime?>
{
    public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.String) throw new JsonException("Expected ISO-8601 timestamp string or null.");
        var raw = reader.GetString();
        if (string.IsNullOrWhiteSpace(raw)
            || !DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
            throw new JsonException("Invalid ISO-8601 timestamp.");
        return dt;
    }

    public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
    {
        if (value is { } dt)
            writer.WriteStringValue(dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
        else
            writer.WriteNullValue();
    }
}

internal sealed class PreciseDateTimeDictionaryConverter : JsonConverter<Dictionary<string, DateTime>?>
{
    public override Dictionary<string, DateTime>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        var dict = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return dict;
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();
            var key = reader.GetString()!;
            if (!reader.Read()) throw new JsonException();
            if (reader.TokenType != JsonTokenType.String) throw new JsonException("Expected ISO-8601 timestamp string.");
            var raw = reader.GetString();
            if (string.IsNullOrWhiteSpace(raw)
                || !DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
                throw new JsonException("Invalid ISO-8601 timestamp.");
            dict[key] = dt;
        }
        throw new JsonException();
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, DateTime>? value, JsonSerializerOptions options)
    {
        if (value == null) { writer.WriteNullValue(); return; }
        writer.WriteStartObject();
        foreach (var (k, v) in value)
            writer.WriteString(k, v.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
        writer.WriteEndObject();
    }
}

// Capture channel and speaker corrections are local hints only. Match by line ID AND time,
// never by array position or by text. No recording, transcript or embedding is copied here.
public sealed partial class SessionStore
{
    private sealed record LineTag(
        string Id,
        double At,
        bool Mic,
        bool Manual,
        string Speaker,
        int? Voice,
        bool Edited = false,
        [property: JsonConverter(typeof(PreciseNullableIso8601Converter))] DateTime? ManualAt = null,
        [property: JsonConverter(typeof(PreciseNullableIso8601Converter))] DateTime? EditedAt = null);

    private static readonly JsonSerializerOptions PreciseTagJsonOptions = CreatePreciseTagJsonOptions();

    private static JsonSerializerOptions CreatePreciseTagJsonOptions()
    {
        var opts = new JsonSerializerOptions(Json.Options);
        for (var i = opts.Converters.Count - 1; i >= 0; i--)
            if (opts.Converters[i] is Iso8601Converter)
                opts.Converters.RemoveAt(i);
        opts.Converters.Insert(0, new PreciseIso8601Converter());
        opts.Converters.Insert(1, new PreciseNullableIso8601Converter());
        return opts;
    }

    private static List<LineTag> LineTags(Session session) => session.Lines
        .Where(l => (l.ViaMicrophone || l.ManualSpeaker || l.ManualText) && !string.IsNullOrEmpty(l.Id))
        .Select(l => new LineTag(l.Id, l.T, l.ViaMicrophone, l.ManualSpeaker, l.Speaker, l.Voice, l.ManualText, l.ManualSpeakerAt, l.ManualTextAt)).ToList();

    private static void LoadTags(string folder, Session session)
    {
        var file = Path.Combine(folder, "line-tags.json");
        if (!File.Exists(file)) return;
        try
        {
            var tags = JsonSerializer.Deserialize<LineTag[]>(File.ReadAllBytes(file), Json.Options);
            if (tags == null || tags.Any(t => t == null || string.IsNullOrEmpty(t.Id))) throw new JsonException();
            var index = tags.ToDictionary(t => (t.Id, t.At));
            ApplyLineTags(session, index);
            session.TagsUnreadable = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            // Do not hide a readable transcript because an optional local file was locked.
            session.TagsUnreadable = true;
            Log.Debug($"store: line tags unavailable ({ex.GetType().Name})");
        }
    }

    private static void SaveTags(string folder, List<LineTag> tags)
    {
        var file = Path.Combine(folder, "line-tags.json");
        if (tags.Count == 0 && !File.Exists(file)) return;
        File.WriteAllBytes(file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(tags, Json.Options));
        File.Move(file + ".tmp", file, true);
    }

    private static void LoadDeletedLines(string folder, Session session)
    {
        var file = Path.Combine(folder, "deleted-lines.json");
        if (!File.Exists(file)) return;
        try
        {
            var deleted = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllBytes(file), PreciseTagJsonOptions);
            if (deleted == null || deleted.Count == 0) return;
            session.DeletedLines = new Dictionary<string, DateTime>(deleted, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            Log.Debug($"store: deleted lines unavailable ({ex.GetType().Name})");
        }
    }

    private static void SaveDeletedLines(string folder, Dictionary<string, DateTime>? deleted)
    {
        var file = Path.Combine(folder, "deleted-lines.json");
        if (deleted == null || deleted.Count == 0)
        {
            if (File.Exists(file))
                try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return;
        }
        File.WriteAllBytes(file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(deleted, PreciseTagJsonOptions));
        File.Move(file + ".tmp", file, true);
    }
}
