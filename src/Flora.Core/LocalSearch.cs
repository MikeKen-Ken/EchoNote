namespace Flora;

public sealed record LocalHit(string Time, string Sender, string Text, string? MeetingId = null, string Chat = "")
{
    [System.Text.Json.Serialization.JsonIgnore] public WeChatMessage? MediaSource { get; init; }
}

/// The list is transient. A meeting is represented once, even when several lines match.
public static class LocalSearch
{
    public static IReadOnlyList<LocalHit> Find(SessionStore store, IReadOnlyList<WeChatMessage> messages,
        string query, CancellationToken token = default, Func<Session, string>? displayTitle = null)
    {
        var term = query.Trim();
        var results = new List<LocalHit>();
        if (term.Length > 0)
        {
            foreach (var session in store.All)
            {
                token.ThrowIfCancellationRequested();
                var s = store.Snapshot(session.Id);
                if (s == null) continue;
                string title = displayTitle?.Invoke(s) ?? s.DisplayTitle;
                string time = s.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                bool Has(string? text) => text?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
                if (!Has(title) && !Has(time) && !Has(s.UserNotes) && !SessionSearch.Matches(s, term)) continue;
                string? excerpt = Has(s.UserNotes) ? s.UserNotes : s.Lines.Select(l => Has(l.Src) ? l.Src : l.Dst).FirstOrDefault(Has);
                excerpt ??= s.Notes?.Summary;
                if (excerpt is { Length: > 200 })
                {
                    int start = Math.Max(0, excerpt.IndexOf(term, StringComparison.OrdinalIgnoreCase) - 64);
                    int end = Math.Min(start + 200, excerpt.Length);
                    if (char.IsLowSurrogate(excerpt[start]) && start > 0) start--;
                    if (char.IsHighSurrogate(excerpt[end - 1])) end--;
                    excerpt = (start == 0 ? "" : "…") + excerpt[start..end] + (end < excerpt.Length ? "…" : "");
                }
                results.Add(new(time, title, excerpt ?? "", s.Id));
            }
        }
        foreach (var row in messages)
        {
            token.ThrowIfCancellationRequested();
            if (term.Length == 0 || row.Matches(term))
                results.Add(new(row.Time, row.Sender, row.Text, Chat: row.Chat == row.Sender ? "" : row.Chat)
                { MediaSource = row.Attachment != null || row.IsVoice ? row : null });
        }
        return results;
    }
}
