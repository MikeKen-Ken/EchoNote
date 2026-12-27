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
        var termSpan = term.AsSpan();
        var results = new List<LocalHit>();
        if (term.Length > 0)
        {
            var allSessions = store.All;
            for (var sIdx = 0; sIdx < allSessions.Count; sIdx++)
            {
                token.ThrowIfCancellationRequested();
                var session = allSessions[sIdx];
                var state = store.GetSearchState(session);
                string title;
                if (displayTitle != null)
                {
                    var snap = store.SnapshotForSearch(session);
                    title = displayTitle(snap);
                }
                else
                {
                    title = state.DisplayTitle;
                }
                var time = state.LocalTimeText;
                var titleHit = title.AsSpan().Contains(termSpan, StringComparison.OrdinalIgnoreCase);
                var timeHit = !titleHit && time.AsSpan().Contains(termSpan, StringComparison.OrdinalIgnoreCase);
                var userNotesHit = !titleHit && !timeHit
                    && state.UserNotes != null
                    && state.UserNotes.AsSpan().Contains(termSpan, StringComparison.OrdinalIgnoreCase);
                if (!titleHit && !timeHit && !userNotesHit && !SessionSearch.MatchesState(state, termSpan, session))
                    continue;

                string? excerpt = null;
                if (userNotesHit || (state.UserNotes != null && state.UserNotes.AsSpan().Contains(termSpan, StringComparison.OrdinalIgnoreCase)))
                {
                    excerpt = state.UserNotes;
                }
                else
                {
                    var lines = state.LinesSnapshot;
                    for (var i = 0; i < lines.Length; i++)
                    {
                        var l = lines[i];
                        if (l.Src.AsSpan().Contains(termSpan, StringComparison.OrdinalIgnoreCase))
                        {
                            excerpt = l.Src;
                            break;
                        }
                        if (l.Dst != null && l.Dst.AsSpan().Contains(termSpan, StringComparison.OrdinalIgnoreCase))
                        {
                            excerpt = l.Dst;
                            break;
                        }
                    }
                }
                excerpt ??= state.NotesSummary;
                if (excerpt is { Length: > 200 })
                {
                    int start = Math.Max(0, excerpt.IndexOf(term, StringComparison.OrdinalIgnoreCase) - 64);
                    int end = Math.Min(start + 200, excerpt.Length);
                    if (char.IsLowSurrogate(excerpt[start]) && start > 0) start--;
                    if (char.IsHighSurrogate(excerpt[end - 1])) end--;
                    excerpt = (start == 0 ? "" : "…") + excerpt[start..end] + (end < excerpt.Length ? "…" : "");
                }
                results.Add(new(time, title, excerpt ?? "", session.Id));
            }
        }

        var msgCount = messages.Count;
        if (msgCount == 0) return results;

        if (term.Length == 0)
        {
            results.EnsureCapacity(results.Count + msgCount);
            if (messages is WeChatMessage[] arr)
            {
                for (var i = 0; i < arr.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var row = arr[i];
                    results.Add(new(row.Time, row.Sender, row.Text, Chat: row.Chat == row.Sender ? "" : row.Chat)
                    { MediaSource = row.Attachment != null || row.IsVoice ? row : null });
                }
            }
            else
            {
                for (var i = 0; i < msgCount; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var row = messages[i];
                    results.Add(new(row.Time, row.Sender, row.Text, Chat: row.Chat == row.Sender ? "" : row.Chat)
                    { MediaSource = row.Attachment != null || row.IsVoice ? row : null });
                }
            }
            return results;
        }

        // Cache repeated Chat and Sender string match outcomes across 100k messages (only ~20 chats / ~30 senders).
        var chatCache = new Dictionary<string, bool>(32, StringComparer.Ordinal);
        var senderCache = new Dictionary<string, bool>(64, StringComparer.Ordinal);

        if (messages is WeChatMessage[] msgArr)
        {
            for (var i = 0; i < msgArr.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = msgArr[i];
                if (MatchesMessage(row, termSpan, chatCache, senderCache))
                    results.Add(new(row.Time, row.Sender, row.Text, Chat: row.Chat == row.Sender ? "" : row.Chat)
                    { MediaSource = row.Attachment != null || row.IsVoice ? row : null });
            }
        }
        else
        {
            for (var i = 0; i < msgCount; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = messages[i];
                if (MatchesMessage(row, termSpan, chatCache, senderCache))
                    results.Add(new(row.Time, row.Sender, row.Text, Chat: row.Chat == row.Sender ? "" : row.Chat)
                    { MediaSource = row.Attachment != null || row.IsVoice ? row : null });
            }
        }
        return results;
    }

    private static bool MatchesMessage(
        WeChatMessage row,
        ReadOnlySpan<char> termSpan,
        Dictionary<string, bool> chatCache,
        Dictionary<string, bool> senderCache)
    {
        const int MaxFieldCache = 512;
        if (row.Chat.Length > 0)
        {
            if (!chatCache.TryGetValue(row.Chat, out var chatHit))
            {
                chatHit = row.Chat.AsSpan().Contains(termSpan, StringComparison.OrdinalIgnoreCase);
                if (chatCache.Count < MaxFieldCache) chatCache[row.Chat] = chatHit;
            }
            if (chatHit) return true;
        }
        if (row.Sender.Length > 0)
        {
            if (!senderCache.TryGetValue(row.Sender, out var senderHit))
            {
                senderHit = row.Sender.AsSpan().Contains(termSpan, StringComparison.OrdinalIgnoreCase);
                if (senderCache.Count < MaxFieldCache) senderCache[row.Sender] = senderHit;
            }
            if (senderHit) return true;
        }
        return row.Text.AsSpan().Contains(termSpan, StringComparison.OrdinalIgnoreCase)
            || row.Time.AsSpan().Contains(termSpan, StringComparison.OrdinalIgnoreCase);
    }
}
