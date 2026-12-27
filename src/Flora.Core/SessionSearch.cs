namespace Flora;

/// Searches displayed content, including legacy notes and custom template sections.
/// Reuses cached pre-formatted notes text and a per-session bigram pre-filter so repeated
/// queries never re-compile Regexes or allocate temporary arrays on the hot path.
public static class SessionSearch
{
    public static bool Matches(Session session, string query)
    {
        var term = query.AsSpan().Trim();
        if (term.Length == 0) return true;
        var state = session.GetOrBuildSearchState(buildBigramFilter: true);
        return MatchesState(state, term, session);
    }

    internal static bool MatchesState(Session.CachedSearchState state, ReadOnlySpan<char> term, Session? fallbackSession = null)
    {
        if (term.Length == 0) return true;
        if (!Session.MayContainByBigram(state.BigramFilter, term)) return false;

        if (state.DisplayTitle.AsSpan().Contains(term, StringComparison.OrdinalIgnoreCase))
            return true;

        var lines = state.LinesSnapshot;
        for (var i = 0; i < lines.Length; i++)
        {
            var l = lines[i];
            if (l.Src.AsSpan().Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
            if (l.Dst != null && l.Dst.AsSpan().Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
        }

        if (state.FormattedNotesBlob.Length == 0) return false;
        if (term.IndexOf('\0') < 0)
            return state.FormattedNotesBlob.AsSpan().Contains(term, StringComparison.OrdinalIgnoreCase);

        // Pathological query containing a NUL separator: fall back to per-field check.
        if (fallbackSession?.Notes is not { } written) return false;
        var queryStr = term.ToString();
        var names = Session.FastSpeakerNames(fallbackSession);
        bool Contains(string? text) => text?.Contains(queryStr, StringComparison.OrdinalIgnoreCase) == true;
        bool ContainsFormatted(string? text) => !string.IsNullOrEmpty(text) && Contains(Session.FastFormatNameMode(text, names));
        return ContainsFormatted(written.Title) || ContainsFormatted(written.Summary)
            || written.Topics.Any(t => ContainsFormatted(t.Title) || ContainsFormatted(t.Summary) || t.Points.Any(ContainsFormatted)
                || (t.Fishbone is { } f && (ContainsFormatted(f.Question) || f.Branches.Any(b => ContainsFormatted(b.Label) || ContainsFormatted(b.Detail)))))
            || written.Parts().Any(p => Contains(p.Title) || p.Items.Any(i => ContainsFormatted(i.Text) || ContainsFormatted(i.Owner) || Contains(i.Due)))
            || written.Terms.Any(t => Contains(t.Name) || ContainsFormatted(t.Note) || t.Heard.Any(Contains));
    }
}
