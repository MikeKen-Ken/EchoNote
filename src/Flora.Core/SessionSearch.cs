namespace Flora;

/// Searches displayed content, including legacy notes and custom template sections.
public static class SessionSearch
{
    public static bool Matches(Session session, string query)
    {
        query = query.Trim();
        if (query.Length == 0) return true;
        bool Contains(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        if (Contains(session.DisplayTitle) || session.Lines.Any(l => Contains(l.Src) || Contains(l.Dst))) return true;
        if (session.Notes is not { } written) return false;
        var names = SpeakerLabels.Names(session);
        var format = SpeakerLabels.BuildTextFormatter(names, SpeakerDisplayMode.Name);
        bool ContainsFormatted(string? text) => !string.IsNullOrEmpty(text) && Contains(format(text));
        return ContainsFormatted(written.Title) || ContainsFormatted(written.Summary)
            || written.Topics.Any(t => ContainsFormatted(t.Title) || ContainsFormatted(t.Summary) || t.Points.Any(ContainsFormatted)
                || (t.Fishbone is { } f && (ContainsFormatted(f.Question) || f.Branches.Any(b => ContainsFormatted(b.Label) || ContainsFormatted(b.Detail)))))
            || written.Parts().Any(p => Contains(p.Title) || p.Items.Any(i => ContainsFormatted(i.Text) || ContainsFormatted(i.Owner) || Contains(i.Due)))
            || written.Terms.Any(t => Contains(t.Name) || ContainsFormatted(t.Note) || t.Heard.Any(Contains));
    }
}
