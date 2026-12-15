namespace Flora;

public sealed record SpeechTurn(string Id, double Start, double? End);

public sealed record SpeakerTrack(string Key, SpeechTurn[] Turns, double Seconds, bool HasMissingEnds);

public static class SpeakerTimeline
{
    // Group by raw voice, not display name. Unknown turns are sources, not inferred identities.
    public static IReadOnlyList<SpeakerTrack> Build(Session session)
    {
        var tracks = new List<SpeakerTrack>();
        foreach (var group in session.Lines.Where(l => !string.IsNullOrWhiteSpace(l.Id) &&
            !string.IsNullOrWhiteSpace(l.Src) && l.T is >= 0 and <= int.MaxValue).OrderBy(l => l.T)
            .GroupBy(l => l.Speaker == "me" ? "me" : l.Voice is >= 0 ? "v" + l.Voice :
                l.ViaMicrophone ? "mic" : "unknown"))
        {
            double seconds = 0, through = 0;
            var turns = new List<SpeechTurn>();
            var incomplete = false;
            foreach (var l in group)
            {
                if (l.End is { } end && end > l.T && end <= int.MaxValue)
                {
                    seconds += Math.Max(0, end - Math.Max(through, l.T));
                    through = Math.Max(through, end);
                    turns.Add(new(l.Id, l.T, end));
                }
                else
                {
                    turns.Add(new(l.Id, l.T, null));
                    incomplete = true;
                }
            }
            tracks.Add(new(group.Key, turns.ToArray(), seconds, incomplete));
        }
        return tracks;
    }
}
