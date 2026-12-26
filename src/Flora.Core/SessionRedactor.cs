namespace Flora;

/// Single source of truth for projecting a session under its effective <see cref="SpeakerDisplayMode"/>
/// without mutating the stored <see cref="Session"/> instance.
public static class SessionRedactor
{
    /// Collects all known speaker names for a session, including voices not currently in VoiceNumbers
    /// (for example, a 1-line or deleted-line speaker), so anonymization never misses a stored real name.
    internal static Dictionary<int, string> AllKnownNames(Session session)
    {
        var result = new Dictionary<int, string>(SpeakerLabels.Names(session));
        var voiceNumbers = SpeakerLabels.VoiceNumbers(session);
        var usedNumbers = new HashSet<int>(result.Keys.Concat(voiceNumbers.Values));
        var seen = new HashSet<string>(
            result.Values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var nextKey = usedNumbers.Count == 0 ? 1 : usedNumbers.Max() + 1;

        void AddIfMissing(string? raw)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrEmpty(trimmed) || !seen.Add(trimmed)) return;
            while (usedNumbers.Contains(nextKey)) nextKey++;
            usedNumbers.Add(nextKey);
            result[nextKey++] = trimmed;
        }

        if (session.VoiceNames != null)
            foreach (var name in session.VoiceNames.Values)
                AddIfMissing(name);
        if (session.VoiceGuesses != null)
            foreach (var guess in session.VoiceGuesses.Values)
                AddIfMissing(guess?.Name);

        return result;
    }

    internal static string RedactText(string text, Session session, SpeakerDisplayMode defaultDisplay, Func<int, string>? numbered = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var mode = SpeakerLabels.DisplayModeOf(session, defaultDisplay);
        var names = mode == SpeakerDisplayMode.NumberOnly ? AllKnownNames(session) : SpeakerLabels.Names(session);
        return SpeakerLabels.FormatText(text, names, mode, numbered);
    }

    public static Session RedactForDisplay(Session session, SpeakerDisplayMode defaultDisplay, Func<int, string>? numbered = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var mode = SpeakerLabels.DisplayModeOf(session, defaultDisplay);

        if (mode == SpeakerDisplayMode.NumberOnly)
        {
            var allNames = AllKnownNames(session);
            var voiceNumbers = SpeakerLabels.VoiceNumbers(session);
            var format = SpeakerLabels.BuildTextFormatter(allNames, SpeakerDisplayMode.NumberOnly, numbered);

            var anonVoiceNames = new Dictionary<string, string>(voiceNumbers.Count, StringComparer.Ordinal);
            foreach (var (voiceId, number) in voiceNumbers)
            {
                var label = numbered != null ? numbered(number) : $"发言人 {number}";
                anonVoiceNames[voiceId.ToString()] = label;
            }

            var lines = new List<TranscriptLine>(session.Lines.Count);
            foreach (var l in session.Lines)
            {
                var copy = l.ForNotes();
                copy.Src = format(copy.Src);
                if (copy.Dst != null) copy.Dst = format(copy.Dst);
                lines.Add(copy);
            }

            return new Session
            {
                Id = session.Id,
                Title = format(session.Title),
                StartedAt = session.StartedAt,
                EndedAt = session.EndedAt,
                Lines = lines,
                HasAudio = session.HasAudio,
                AudioStart = session.AudioStart,
                AutomaticNotesDisabled = session.AutomaticNotesDisabled,
                Notes = session.Notes == null ? null : SpeakerLabels.FormatNotes(session.Notes, allNames, SpeakerDisplayMode.NumberOnly, numbered),
                Renamed = session.Renamed,
                TemplateId = session.TemplateId,
                VoiceNames = anonVoiceNames,
                VoiceGuesses = null,
                SpeakerDisplay = SpeakerDisplayMode.NumberOnly,
                UserNotes = session.UserNotes == null ? null : format(session.UserNotes),
                VoiceVectors = session.VoiceVectors,
                Snapshots = session.Snapshots?.Select(snap => new MeetingSnapshot
                {
                    Id = snap.Id,
                    T = snap.T,
                    FileName = snap.FileName,
                    Caption = snap.Caption == null ? null : format(snap.Caption),
                    CreatedAt = snap.CreatedAt,
                }).ToList(),
            };
        }

        var names = SpeakerLabels.Names(session);
        return new Session
        {
            Id = session.Id,
            Title = SpeakerLabels.FormatText(session.Title, names, mode, numbered),
            StartedAt = session.StartedAt,
            EndedAt = session.EndedAt,
            Lines = session.Lines,
            HasAudio = session.HasAudio,
            AudioStart = session.AudioStart,
            AutomaticNotesDisabled = session.AutomaticNotesDisabled,
            Notes = session.Notes == null ? null : SpeakerLabels.FormatNotes(session.Notes, names, mode, numbered),
            Renamed = session.Renamed,
            TemplateId = session.TemplateId,
            VoiceNames = session.VoiceNames,
            VoiceGuesses = session.VoiceGuesses,
            SpeakerDisplay = session.SpeakerDisplay,
            UserNotes = session.UserNotes,
            VoiceVectors = session.VoiceVectors,
            Snapshots = session.Snapshots,
        };
    }
}
