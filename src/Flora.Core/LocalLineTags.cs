using System.Text.Json;

namespace Flora;

// Capture channel and speaker corrections are local hints only. Match by line ID AND time,
// never by array position or by text. No recording, transcript or embedding is copied here.
public sealed partial class SessionStore
{
    private sealed record LineTag(string Id, double At, bool Mic, bool Manual, string Speaker, int? Voice, bool Edited = false);

    private static List<LineTag> LineTags(Session session) => session.Lines
        .Where(l => (l.ViaMicrophone || l.ManualSpeaker || l.ManualText) && !string.IsNullOrEmpty(l.Id))
        .Select(l => new LineTag(l.Id, l.T, l.ViaMicrophone, l.ManualSpeaker, l.Speaker, l.Voice, l.ManualText)).ToList();

    private static void LoadTags(string folder, Session session)
    {
        var file = Path.Combine(folder, "line-tags.json");
        if (!File.Exists(file)) return;
        try
        {
            var tags = JsonSerializer.Deserialize<LineTag[]>(File.ReadAllBytes(file), Json.Options);
            if (tags == null || tags.Any(t => t == null || string.IsNullOrEmpty(t.Id))) throw new JsonException();
            var index = tags.ToDictionary(t => (t.Id, t.At));
            foreach (var l in session.Lines)
                if (index.TryGetValue((l.Id, l.T), out var tag))
                {
                    l.ViaMicrophone = tag.Mic;
                    l.ManualText |= tag.Edited;
                    l.ManualSpeaker = tag.Manual && l.Speaker == tag.Speaker && l.Voice == tag.Voice;
                }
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
}
