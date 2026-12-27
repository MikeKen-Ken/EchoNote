using System.Security.Cryptography;
using System.Text;
using Flora.Search;

namespace Flora;

public enum RecallCandidateKind
{
    Memory = 0,
    Todo = 1,
    Session = 2,
}

public sealed record PreMeetingCandidate(
    string Id,
    RecallCandidateKind Kind,
    string GroupId,
    string Title,
    string Snippet,
    string SourceLabel,
    double Score,
    DateTime? TimestampUtc = null,
    ProjectNote? MemoryNote = null,
    string? SessionId = null,
    string? Owner = null,
    string? Due = null)
{
    /// Converts an explicitly user-confirmed candidate into a sanitized ProjectNote (Customer stripped)
    /// suitable for LiveCoach's stable prompt prefix.
    public ProjectNote ToApprovedProjectNote()
    {
        if (MemoryNote != null)
            return MemoryNote with { Customer = "" };

        var noteId = CreateDeterministicGuidId($"{Kind}|{GroupId}|{Id}");
        var kind = Kind == RecallCandidateKind.Todo ? MemoryKind.Requirement : MemoryKind.Decision;
        var rawText = string.IsNullOrWhiteSpace(Title) || string.Equals(Title, Snippet, StringComparison.Ordinal)
            ? Snippet
            : $"{Title}：{Snippet}";
        var cleanText = Clip(rawText, 400);
        if (string.IsNullOrWhiteSpace(cleanText)) cleanText = Clip(Title, 400);
        var cleanSource = Clip(SourceLabel, 180);
        var updated = (TimestampUtc ?? DateTime.UtcNow).ToUniversalTime();
        if (updated == DateTime.MaxValue) updated = DateTime.UtcNow;

        return new ProjectNote(noteId, GroupId, kind, cleanText, cleanSource, updated)
        {
            Customer = "",
        };
    }

    private static string CreateDeterministicGuidId(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes).ToString("N");
    }

    private static string Clip(string? text, int maxLen)
    {
        var s = (text ?? "").Trim();
        if (s.Length <= maxLen) return s;
        return maxLen <= 1 ? s[..maxLen] : s[..(maxLen - 1)] + "…";
    }
}

/// 100% local, zero-egress pre-meeting memory recall strictly scoped to the user's selected GroupId.
/// Never reads UserNotes, never exposes ProjectNote.Customer, and never pushes items into LiveCoach
/// without explicit user confirmation.
public sealed class PreMeetingRecall(HybridSearchEngine? searchEngine = null)
{
    private readonly HybridSearchEngine engine = searchEngine ?? new HybridSearchEngine();

    public async Task<IReadOnlyList<PreMeetingCandidate>> RecallAsync(
        SessionStore store,
        ProjectMemory? memory,
        string? groupId,
        string? titleOrSeedQuery = null,
        ResearchBook? researchBook = null,
        int limit = 8,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (limit <= 0 || string.IsNullOrWhiteSpace(groupId))
            return [];

        var targetGroup = groupId.Trim();
        if (!store.Groups.Any(g => string.Equals(g.Id, targetGroup, StringComparison.Ordinal)))
            return [];

        var (groupSessions, allowedSessionIds) = CollectGroupSessions(store, targetGroup);
        var sanitizedMemories = ReadSanitizedGroupMemories(memory, targetGroup);
        var openTodos = CollectOpenGroupTodos(store, researchBook, targetGroup, allowedSessionIds);

        var trimmedQuery = (titleOrSeedQuery ?? "").Trim();
        if (trimmedQuery.Length == 0)
            return BuildDefaultGroupCandidates(groupSessions, sanitizedMemories, openTodos, targetGroup, limit);

        var allowedGroups = new HashSet<string>(StringComparer.Ordinal) { targetGroup };
        var request = new SearchCandidatesRequest(
            trimmedQuery,
            groupSessions,
            allowedSessionIds,
            sanitizedMemories,
            allowedGroups,
            openTodos,
            new HybridSearchOptions
            {
                Limit = Math.Clamp(limit, 1, 24),
                IncludeUserNotes = false,
                IncludeCustomer = false,
                IncludeTranslations = false,
                UseSemanticEmbeddings = false,
                GroupIdFilter = targetGroup,
                SessionGroupLookup = id => allowedSessionIds.Contains(id) ? targetGroup : null,
                SpeakerDisplay = SpeakerDisplayMode.Name,
            });

        var hits = await engine.SearchCandidatesAsync(request, ct).ConfigureAwait(false);
        return MapHits(hits, sanitizedMemories, groupSessions, openTodos, targetGroup);
    }

    public static ProjectNote[] ConfirmSelection(
        string? groupId,
        IEnumerable<PreMeetingCandidate> candidates,
        IEnumerable<string> checkedCandidateIds)
    {
        if (string.IsNullOrWhiteSpace(groupId) || candidates == null || checkedCandidateIds == null)
            return [];

        var checkedSet = checkedCandidateIds as IReadOnlySet<string>
            ?? checkedCandidateIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
        if (checkedSet.Count == 0) return [];

        var selected = new List<ProjectNote>(ProjectContext.Limit);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cand in candidates)
        {
            if (selected.Count >= ProjectContext.Limit) break;
            if (!string.Equals(cand.GroupId, groupId, StringComparison.Ordinal)) continue;
            if (!checkedSet.Contains(cand.Id)) continue;
            var note = cand.ToApprovedProjectNote();
            if (string.IsNullOrWhiteSpace(note.Text) || !seenIds.Add(note.Id)) continue;
            selected.Add(note with { Customer = "" });
        }
        return selected.ToArray();
    }

    private static (List<Session> Sessions, HashSet<string> AllowedIds) CollectGroupSessions(SessionStore store, string groupId)
    {
        var sessions = new List<Session>();
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in store.All)
        {
            if (s.EndedAt == null) continue;
            if (!string.Equals(store.GroupOf(s.Id), groupId, StringComparison.Ordinal)) continue;
            var snap = store.Snapshot(s.Id) ?? s;
            sessions.Add(snap);
            allowed.Add(snap.Id);
        }
        return (sessions, allowed);
    }

    private static ProjectNote[] ReadSanitizedGroupMemories(ProjectMemory? memory, string groupId)
    {
        if (memory == null) return [];
        try
        {
            return memory.Read(groupId)
                .Select(n => n with { Customer = "" })
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return [];
        }
    }

    private static List<TodoEntry> CollectOpenGroupTodos(
        SessionStore store,
        ResearchBook? researchBook,
        string groupId,
        IReadOnlySet<string> allowedSessionIds)
    {
        var all = researchBook != null
            ? TodoCenter.CollectUnified(store, researchBook, includeArchived: false)
            : TodoCenter.Collect(store, includeArchived: false);

        var filtered = new List<TodoEntry>();
        foreach (var t in all)
        {
            if (t.Done) continue;
            var inGroup = string.Equals(t.GroupId, groupId, StringComparison.Ordinal);
            if (!inGroup) continue;
            if (!string.IsNullOrEmpty(t.SessionId) && !allowedSessionIds.Contains(t.SessionId))
                continue;
            filtered.Add(t);
        }
        return filtered;
    }

    private static IReadOnlyList<PreMeetingCandidate> BuildDefaultGroupCandidates(
        List<Session> sessions,
        ProjectNote[] memories,
        List<TodoEntry> todos,
        string groupId,
        int limit)
    {
        var results = new List<PreMeetingCandidate>(limit);

        foreach (var m in memories.OrderByDescending(x => x.UpdatedUtc))
        {
            if (results.Count >= limit) break;
            results.Add(new PreMeetingCandidate(
                Id: $"mem:{m.Id}",
                Kind: RecallCandidateKind.Memory,
                GroupId: groupId,
                Title: m.Kind.ToString(),
                Snippet: m.Text,
                SourceLabel: m.Source,
                Score: 1.0,
                TimestampUtc: m.UpdatedUtc,
                MemoryNote: m with { Customer = "" }));
        }

        foreach (var t in todos)
        {
            if (results.Count >= limit) break;
            var meta = string.Join(" · ", new[] { t.Owner, t.Due, t.SessionTitle }.Where(x => !string.IsNullOrWhiteSpace(x)));
            results.Add(new PreMeetingCandidate(
                Id: $"todo:{t.LinkedActionId ?? $"{t.SessionId}:{t.Text}"}",
                Kind: RecallCandidateKind.Todo,
                GroupId: groupId,
                Title: t.Text,
                Snippet: t.Text,
                SourceLabel: meta,
                Score: 0.8,
                TimestampUtc: t.MeetingStartedAt.ToUniversalTime(),
                SessionId: string.IsNullOrEmpty(t.SessionId) ? null : t.SessionId,
                Owner: t.Owner,
                Due: t.Due));
        }

        foreach (var s in sessions.OrderByDescending(x => x.StartedAt))
        {
            if (results.Count >= limit) break;
            var excerpt = ExtractSafeSessionExcerpt(s);
            if (string.IsNullOrWhiteSpace(excerpt)) continue;
            results.Add(new PreMeetingCandidate(
                Id: $"sess:{s.Id}",
                Kind: RecallCandidateKind.Session,
                GroupId: groupId,
                Title: s.DisplayTitle,
                Snippet: excerpt,
                SourceLabel: s.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                Score: 0.6,
                TimestampUtc: s.StartedAt.ToUniversalTime(),
                SessionId: s.Id));
        }

        return results;
    }

    private static IReadOnlyList<PreMeetingCandidate> MapHits(
        IReadOnlyList<RetrievalCandidate> hits,
        ProjectNote[] memories,
        List<Session> sessions,
        List<TodoEntry> todos,
        string groupId)
    {
        var memById = memories.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var sessById = sessions.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var results = new List<PreMeetingCandidate>(hits.Count);

        foreach (var hit in hits)
        {
            if (hit.Kind == CandidateKind.Memory)
            {
                if (!memById.TryGetValue(hit.Id, out var note)) continue;
                var cleanNote = note with { Customer = "" };
                results.Add(new PreMeetingCandidate(
                    Id: $"mem:{cleanNote.Id}",
                    Kind: RecallCandidateKind.Memory,
                    GroupId: groupId,
                    Title: cleanNote.Kind.ToString(),
                    Snippet: cleanNote.Text,
                    SourceLabel: cleanNote.Source,
                    Score: hit.Score,
                    TimestampUtc: cleanNote.UpdatedUtc,
                    MemoryNote: cleanNote));
            }
            else if (hit.Kind == CandidateKind.Todo)
            {
                var todo = todos.FirstOrDefault(t =>
                    string.Equals(t.LinkedActionId ?? $"{t.SessionId}:{t.Text}", hit.Id, StringComparison.Ordinal));
                var meta = string.Join(" · ", new[] { hit.Owner, hit.Due, todo?.SessionTitle ?? hit.Title }.Where(x => !string.IsNullOrWhiteSpace(x)));
                results.Add(new PreMeetingCandidate(
                    Id: $"todo:{hit.Id}",
                    Kind: RecallCandidateKind.Todo,
                    GroupId: groupId,
                    Title: hit.Text,
                    Snippet: hit.Text,
                    SourceLabel: meta,
                    Score: hit.Score,
                    TimestampUtc: hit.TimestampUtc,
                    SessionId: hit.SessionId,
                    Owner: hit.Owner,
                    Due: hit.Due));
            }
            else if (hit.Kind == CandidateKind.Session && hit.SessionId != null && sessById.TryGetValue(hit.SessionId, out var sess))
            {
                results.Add(new PreMeetingCandidate(
                    Id: $"sess:{sess.Id}",
                    Kind: RecallCandidateKind.Session,
                    GroupId: groupId,
                    Title: sess.DisplayTitle,
                    Snippet: hit.Text,
                    SourceLabel: sess.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                    Score: hit.Score,
                    TimestampUtc: sess.StartedAt.ToUniversalTime(),
                    SessionId: sess.Id));
            }
        }

        return results;
    }

    private static string ExtractSafeSessionExcerpt(Session s)
    {
        if (s.Notes is { IsEmpty: false } n)
        {
            if (!string.IsNullOrWhiteSpace(n.Summary)) return Evidence.Excerpt(n.Summary, "", 160);
            var firstConc = n.Conclusions.FirstOrDefault()?.Text;
            if (!string.IsNullOrWhiteSpace(firstConc)) return Evidence.Excerpt(firstConc, "", 160);
        }
        var firstLine = s.Lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.Src))?.Src;
        return string.IsNullOrWhiteSpace(firstLine) ? "" : Evidence.Excerpt(firstLine, "", 160);
    }
}
