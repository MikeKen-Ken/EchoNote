using System.Text.Json;

namespace Flora;

/// A term the AI's notes picked out of past meetings that the glossary does not have yet: the
/// spelling, what the transcript wrote instead, and in how many meetings it came up.
public sealed record GlossaryCandidate(string Name, string Note, IReadOnlyList<string> Heard, int Meetings);

/// Gathers glossary candidates after the fact, so the user confirms a whole batch in one go instead
/// of adding words one by one from each meeting. Reads only what the notes already hold (their
/// 名词 cards); nothing is sent anywhere.
public static class GlossaryCandidates
{
    /// New terms across `sessions`, corrected spellings first, then the most often met. Terms the
    /// glossary already knows (with all their misheard spellings) and those the user dismissed are left out.
    public static List<GlossaryCandidate> Collect(IEnumerable<Session> sessions, Glossary glossary, IReadOnlySet<string> dismissed)
    {
        var known = glossary.Terms.Select(t => t.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, (string Name, string Note, List<string> Heard, HashSet<string> Meetings)>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sessions)
        {
            if (s.Notes is not { } notes) continue;
            foreach (var t in notes.Terms)
            {
                var name = t.Name.Trim();
                if (name.Length == 0 || dismissed.Contains(name)) continue;
                if (!byName.TryGetValue(name, out var c)) byName[name] = c = (name, "", [], []);
                if (c.Note.Length == 0 && t.Note.Trim().Length > 0) c.Note = t.Note.Trim();
                foreach (var h in t.Heard.Select(h => h.Trim()).Where(h => h.Length > 0 && h != name))
                    if (!c.Heard.Contains(h)) c.Heard.Add(h);
                c.Meetings.Add(s.Id);
                byName[name] = c;
            }
        }
        return byName.Values
            .Where(c => c.Heard.Count > 0 ? !glossary.Knows(c.Name, c.Heard) : !known.Contains(c.Name))
            .Select(c => new GlossaryCandidate(c.Name, c.Note, c.Heard, c.Meetings.Count))
            .OrderByDescending(c => c.Heard.Count > 0).ThenByDescending(c => c.Meetings).ThenBy(c => c.Name, StringComparer.CurrentCulture)
            .ToList();
    }
}

/// Candidates the user said no to, kept beside the glossary so they are not offered again.
public sealed class GlossaryDismissed
{
    private readonly object gate = new();
    private readonly string path;
    private readonly HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);

    public GlossaryDismissed(string? path = null)
    {
        this.path = path ?? Path.Combine(Paths.Roaming, "glossary-dismissed.json");
        try
        {
            if (File.Exists(this.path))
                foreach (var n in JsonSerializer.Deserialize<List<string>>(File.ReadAllText(this.path), Json.Options) ?? [])
                    names.Add(n);
        }
        catch (Exception e) { Log.Debug($"glossary: dismissed list unreadable ({e.GetType().Name})"); }
    }

    public IReadOnlySet<string> Names { get { lock (gate) return names.ToHashSet(StringComparer.OrdinalIgnoreCase); } }

    public void Add(IEnumerable<string> dismissed)
    {
        lock (gate)
        {
            foreach (var n in dismissed) names.Add(n);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(names.Order().ToList(), Json.Options));
                File.Move(tmp, path, true);
            }
            catch (Exception e) { Log.Debug($"glossary: can't save dismissed list ({e.GetType().Name})"); }
        }
    }
}
