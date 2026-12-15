namespace Flora;

/// Imported audio yields numbered speakers only. Library matches never become labels
/// or leave the device via meeting sync until the operator accepts one.
public static class VoiceSuggestions
{
    internal static void Capture(Session session, Func<int, float[]?> centroid)
    {
        foreach (var voice in SpeakerLabels.VoiceNumbers(session).Keys)
        {
            if (centroid(voice) is not { } raw || VoiceLibrary.Normalize(raw) is not { } vector) continue;
            (session.VoiceVectors ??= new())[voice.ToString()] = vector;
        }
    }

    public static Dictionary<int, string> For(Session session, VoiceLibrary library)
    {
        var result = new Dictionary<int, string>();
        if (session.EndedAt == null || session.VoiceVectors == null || library.Count == 0) return result;
        var taken = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        var candidates = new Dictionary<int, string>();
        foreach (var voice in SpeakerLabels.VoiceNumbers(session).Keys)
        {
            var key = voice.ToString();
            if (SpeakerLabels.NameOf(session, voice) is { } name) taken.Add(name.Trim());
            // An explicit empty name rejects a proposal and keeps the number, even after a restart.
            if (session.VoiceNames?.ContainsKey(key) == true || session.VoiceGuesses?.ContainsKey(key) == true ||
                !session.VoiceVectors.TryGetValue(key, out var vector)) continue;
            if (library.Match(vector, minSim: 0.70f, margin: 0.10f) is { } match)
                candidates.Add(voice, match.Name.Trim());
        }
        // A split or overlapping speaker can produce multiple matches for one person.
        // Withhold all ambiguous suggestions instead of merging numbered speakers.
        foreach (var group in candidates.GroupBy(p => p.Value, StringComparer.CurrentCultureIgnoreCase))
            if (group.Count() == 1 && !taken.Contains(group.Key)) result.Add(group.Single().Key, group.Key);
        return result;
    }

    // Revalidate at click time. Never let a stale button replace an edit or merge speakers.
    public static bool Confirm(Session session, VoiceLibrary library, int voice, string expected)
    {
        if (!For(session, library).TryGetValue(voice, out var current) || current != expected) return false;
        (session.VoiceNames ??= new())[voice.ToString()] = current;
        return true;
    }
}
