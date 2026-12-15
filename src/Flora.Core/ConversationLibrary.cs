using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Flora;

/// Device-local metadata only. Meeting organization stays in SessionStore.
public sealed record ConversationMark(bool Favorite = false, string Tags = "", bool Archived = false, string? Group = null)
{
    public static readonly ConversationMark Empty = new();
    public static string Normalize(string input)
    {
        var tags = input.Split([',', '，', '、', ';', '；', '#', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (tags.Length > 10 || tags.Any(t => t.Length > 32 || t.Any(char.IsControl))) throw new ArgumentException();
        return string.Join(", ", tags);
    }
    public bool MatchesTag(string q) => Tags.Split(", ", StringSplitOptions.RemoveEmptyEntries)
        .Any(t => t.Equals(q, StringComparison.OrdinalIgnoreCase));
}

public sealed class ConversationShelf(string profile)
{
    private static readonly object Gate = new();
    private readonly string file = Path.Combine(profile, "conversation-marks.json");
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string Meeting(string id) => "m:" + Hash(id);
    internal static string Chat(string scope, string id, string name)
    {
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope));
        if (OperatingSystem.IsWindows()) dir = dir.ToUpperInvariant();
        return "w:" + Hash(dir + "\0" + (id.Length > 0 ? "id:" + id : "name:" + name));
    }

    private static bool Valid(string key, ConversationMark? mark) =>
        key.Length == 66 && (key.StartsWith("m:", StringComparison.Ordinal) || key.StartsWith("w:", StringComparison.Ordinal))
        && key.Skip(2).All(char.IsAsciiHexDigit) && mark != null && mark.Tags is { Length: <= 338 }
        && (mark.Group == null || mark.Group.Length is > 0 and <= 128)
        && (key[0] == 'w' || (!mark.Archived && mark.Group == null));

    private Dictionary<string, ConversationMark> Load()
    {
        try
        {
            var rows = JsonSerializer.Deserialize<Dictionary<string, ConversationMark>>(File.ReadAllBytes(file));
            if (rows == null || rows.Any(p => !Valid(p.Key, p.Value))) throw new InvalidDataException();
            return rows;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (JsonException e) { throw new InvalidDataException("Invalid conversation metadata", e); }
    }

    public IReadOnlyDictionary<string, ConversationMark> Read() { lock (Gate) return Load(); }

    public IReadOnlyDictionary<string, ConversationMark> Save(string key, ConversationMark expected, ConversationMark next)
    {
        next = next with { Tags = ConversationMark.Normalize(next.Tags) };
        if (!Valid(key, next)) throw new ArgumentException();
        lock (Gate)
        {
            Directory.CreateDirectory(profile);
            using var lease = File.Open(file + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            var rows = Load();
            var current = rows.GetValueOrDefault(key, ConversationMark.Empty);
            if (current == next) return rows;
            if (current != expected) throw new InvalidOperationException();
            if (next == ConversationMark.Empty) rows.Remove(key);
            else rows[key] = next;
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(rows));
                File.Move(temp, file, true);
            }
            finally { File.Delete(temp); }
            return rows;
        }
    }
}

public sealed record ChatThread(string Id, string Title, DateTime? Last, WeChatMessage[] Messages)
{
    public static IReadOnlyDictionary<string, ChatThread> Build(IReadOnlyList<WeChatMessage> messages, CancellationToken ct = default)
    {
        var result = new Dictionary<string, ChatThread>();
        foreach (var group in messages.Where(m => m.ConversationId.Length > 0).GroupBy(m => m.ConversationId))
        {
            ct.ThrowIfCancellationRequested();
            var sorted = group.Select(m => (Row: m, When: WeChatCoverage.Parse(m.Time)))
                .OrderBy(x => x.When == null).ThenBy(x => x.When).ThenBy(x => x.Row.Time, StringComparer.Ordinal).ToArray();
            var title = group.First().Chat;
            result.Add(group.Key, new(group.Key, title, sorted.Max(x => x.When), sorted.Select(x => x.Row).ToArray()));
        }
        return result;
    }
}
