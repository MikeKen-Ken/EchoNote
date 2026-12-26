using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Flora;

/// Distinguishes AI-extracted meeting note suggestions from user-confirmed cross-source commitments.
public enum TodoSourceKind
{
    MeetingNote = 0,
    ConfirmedCommitment = 1,
}

/// One aggregated action item surfaced across all meetings in the Global Todo Center.
public sealed record TodoEntry(
    string SessionId,
    string SessionTitle,
    DateTime MeetingStartedAt,
    string? GroupId,
    string GroupName,
    string Text,
    string? Owner,
    string? Due,
    DateTime? DueDate,
    bool Done,
    double? T,
    TodoSourceKind SourceKind = TodoSourceKind.MeetingNote,
    string? LinkedActionId = null,
    ActionState? ActionState = null,
    int SourceCount = 1);

/// Cross-meeting action item aggregator, date resolver, and RFC 5545 (.ics) calendar exporter.
public static partial class TodoCenter
{
    public const string CrossSourceTitle = "跨源承诺 · 微信/多来源";

    public static bool IsTodoSection(NoteSection section) =>
        string.Equals(section.Style, "todo", StringComparison.OrdinalIgnoreCase)
        || string.Equals(section.Key, "todos", StringComparison.OrdinalIgnoreCase);

    /// Aggregates deduplicated action items across meetings (unfinished first, nearest due date first, then newest meeting).
    public static List<TodoEntry> Collect(SessionStore store, bool includeArchived = false)
    {
        var groupNames = store.Groups.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);
        var list = new List<TodoEntry>();

        foreach (var live in store.All)
        {
            if (!includeArchived && store.IsArchived(live.Id)) continue;
            var s = store.SnapshotNotesMetadata(live.Id);
            if (s == null) continue;
            var notes = s.Notes;
            if (notes == null) continue;

            var gid = store.GroupOf(s.Id);
            var gName = gid != null && groupNames.TryGetValue(gid, out var gn) ? gn : "";
            var localStart = s.StartedAt.ToLocalTime();

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var rawItems = new List<NoteItem>();
            if (notes.Sections is { Count: > 0 } sections)
            {
                foreach (var sec in sections)
                    if (IsTodoSection(sec)) rawItems.AddRange(sec.Items);
            }
            rawItems.AddRange(notes.Todos);

            foreach (var item in rawItems)
            {
                var cleanText = (item.Text ?? "").Trim();
                if (cleanText.Length == 0) continue;
                var cleanOwner = string.IsNullOrWhiteSpace(item.Owner) ? null : item.Owner.Trim();
                var cleanDue = string.IsNullOrWhiteSpace(item.Due) ? null : item.Due.Trim();
                var dedupKey = $"{cleanText}|{cleanOwner ?? ""}|{cleanDue ?? ""}";
                if (!seen.Add(dedupKey)) continue;

                var dueDate = ParseDueDate(cleanDue, localStart);
                list.Add(new TodoEntry(
                    s.Id,
                    s.DisplayTitle,
                    s.StartedAt,
                    gid,
                    gName,
                    cleanText,
                    cleanOwner,
                    cleanDue,
                    dueDate,
                    item.Done == true,
                    item.T));
            }
        }

        return list
            .OrderBy(t => t.Done)
            .ThenBy(t => t.DueDate.HasValue ? 0 : 1)
            .ThenBy(t => t.DueDate ?? DateTime.MaxValue)
            .ThenByDescending(t => t.MeetingStartedAt)
            .ToList();
    }

    /// Aggregates dual-track todos: cloud-synced meeting-note suggestions (SessionStore) plus
    /// local-only confirmed cross-source commitments (ResearchBook). Corrupt/unreadable research data
    /// degrades gracefully without affecting the meeting-note list.
    public static List<TodoEntry> CollectUnified(SessionStore store, ResearchBook? book, bool includeArchived = false) =>
        CollectUnified(store, book, includeArchived, out _);

    /// Aggregates dual-track todos and outputs the exact LinkedAction snapshot read from ResearchBook
    /// so UI callers can enforce optimistic concurrency against the rendered version.
    public static List<TodoEntry> CollectUnified(
        SessionStore store,
        ResearchBook? book,
        bool includeArchived,
        out Dictionary<string, LinkedAction> actionsSnapshot)
    {
        actionsSnapshot = new Dictionary<string, LinkedAction>(StringComparer.Ordinal);
        var noteEntries = Collect(store, includeArchived);
        if (book == null) return noteEntries;

        ResearchData data;
        try
        {
            data = book.Read();
        }
        catch (Exception ex)
        {
            Log.Debug($"todo-unified: research read failed ({ex.GetType().Name})");
            return noteEntries;
        }

        if (data.Actions.Length == 0) return noteEntries;

        var groupNames = store.Groups.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);
        var neededKeys = new HashSet<string>(StringComparer.Ordinal);
        var neededLineIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in data.Actions)
        {
            actionsSnapshot[action.Id] = action;
            foreach (var key in action.Sources)
                if (!string.IsNullOrEmpty(key)) neededKeys.Add(key);
            if (!string.IsNullOrEmpty(action.QuoteLineId))
                neededLineIds.Add(action.QuoteLineId);
        }

        var activeByKey = new Dictionary<string, List<(Session Session, Evidence Evidence)>>(StringComparer.Ordinal);
        var archivedByKey = new Dictionary<string, List<(Session Session, Evidence Evidence)>>(StringComparer.Ordinal);
        var byLineId = new Dictionary<string, List<(Session Session, Evidence Evidence, bool IsArchived)>>(StringComparer.Ordinal);

        foreach (var live in store.All)
        {
            var snap = store.Snapshot(live.Id);
            if (snap == null) continue;
            var isArchived = store.IsArchived(live.Id);
            var keyIndex = isArchived ? archivedByKey : activeByKey;

            foreach (var ev in Evidence.From(snap, includeQuotes: true))
            {
                if (neededKeys.Contains(ev.Key))
                {
                    if (!keyIndex.TryGetValue(ev.Key, out var bucket))
                    {
                        bucket = [];
                        keyIndex[ev.Key] = bucket;
                    }
                    bucket.Add((snap, ev));
                }
                if (!string.IsNullOrEmpty(ev.QuoteLineId) && neededLineIds.Contains(ev.QuoteLineId))
                {
                    if (!byLineId.TryGetValue(ev.QuoteLineId, out var lineBucket))
                    {
                        lineBucket = [];
                        byLineId[ev.QuoteLineId] = lineBucket;
                    }
                    lineBucket.Add((snap, ev, isArchived));
                }
            }
        }

        var confirmedEntries = new List<TodoEntry>(data.Actions.Length);
        var includedSourceKeys = new HashSet<string>(StringComparer.Ordinal);
        var coveredSessionTexts = new HashSet<string>(StringComparer.Ordinal);

        foreach (var action in data.Actions)
        {
            var cleanText = (action.Title ?? "").Trim();
            if (cleanText.Length == 0) continue;

            if (!includeArchived && AreAllActionSourcesArchived(action, activeByKey, archivedByKey, byLineId))
                continue;

            var cleanOwner = string.IsNullOrWhiteSpace(action.Owner) ? null : action.Owner.Trim();
            var cleanDue = string.IsNullOrWhiteSpace(action.Due) ? null : action.Due.Trim();

            var matched = ResolveActionMeeting(action, includeArchived, activeByKey, archivedByKey, byLineId);

            string sessionId;
            string sessionTitle;
            DateTime startedAt;
            string? gid = null;
            string gName = "";
            double? t = null;

            if (matched.HasValue)
            {
                var (session, ev) = matched.Value;
                sessionId = session.Id;
                sessionTitle = session.DisplayTitle;
                startedAt = session.StartedAt;
                gid = store.GroupOf(session.Id);
                gName = gid != null && groupNames.TryGetValue(gid, out var gn) ? gn : "";
                t = ev.Seconds;
            }
            else
            {
                sessionId = "";
                sessionTitle = CrossSourceTitle;
                startedAt = action.Updated.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(action.Updated, DateTimeKind.Utc)
                    : action.Updated.ToUniversalTime();
            }

            if (gid == null && data.ChatProjects.Count > 0)
            {
                foreach (var srcKey in action.Sources)
                {
                    if (data.ChatProjects.TryGetValue(srcKey, out var chatGroupId)
                        && !string.IsNullOrWhiteSpace(chatGroupId)
                        && groupNames.TryGetValue(chatGroupId, out var chatGroupName))
                    {
                        gid = chatGroupId;
                        gName = chatGroupName;
                        break;
                    }
                }
            }

            foreach (var srcKey in action.Sources)
                if (!string.IsNullOrEmpty(srcKey)) includedSourceKeys.Add(srcKey);
            if (sessionId.Length > 0)
                coveredSessionTexts.Add(SessionTextKey(sessionId, cleanText));

            var dueReferenceLocal = matched.HasValue
                ? startedAt.ToLocalTime()
                : action.Updated.ToLocalTime();
            var dueDate = ParseDueDate(cleanDue, dueReferenceLocal);
            confirmedEntries.Add(new TodoEntry(
                sessionId,
                sessionTitle,
                startedAt,
                gid,
                gName,
                cleanText,
                cleanOwner,
                cleanDue,
                dueDate,
                action.State == ActionState.Done,
                t,
                TodoSourceKind.ConfirmedCommitment,
                action.Id,
                action.State,
                Math.Max(1, action.Sources.Length)));
        }

        var coveredTaskKeys = CollectCoveredTaskKeys(includedSourceKeys, activeByKey, includeArchived ? archivedByKey : null);
        var merged = new List<TodoEntry>(noteEntries.Count + confirmedEntries.Count);
        foreach (var note in noteEntries)
        {
            if (IsCoveredByCommitment(note, coveredTaskKeys, coveredSessionTexts)) continue;
            merged.Add(note);
        }
        merged.AddRange(confirmedEntries);

        return merged
            .OrderBy(t => t.Done)
            .ThenBy(t => t.DueDate.HasValue ? 0 : 1)
            .ThenBy(t => t.DueDate ?? DateTime.MaxValue)
            .ThenBy(t => t.SourceKind == TodoSourceKind.ConfirmedCommitment ? 0 : 1)
            .ThenByDescending(t => t.MeetingStartedAt)
            .ToList();
    }

    /// Fast pending-todo counter across both tracks using SnapshotNotesMetadata + ResearchBook.Read()
    /// with zero transcript Lines copies, keeping MainWindow's todo badge consistent and lightweight.
    public static int CountPendingUnified(SessionStore store, ResearchBook? book, bool includeArchived = false)
    {
        var noteEntries = Collect(store, includeArchived);
        if (book == null) return noteEntries.Count(t => !t.Done);

        ResearchData data;
        try
        {
            data = book.Read();
        }
        catch (Exception ex)
        {
            Log.Debug($"todo-count: research read failed ({ex.GetType().Name})");
            return noteEntries.Count(t => !t.Done);
        }

        if (data.Actions.Length == 0) return noteEntries.Count(t => !t.Done);

        var neededKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in data.Actions)
        {
            foreach (var key in action.Sources)
                if (!string.IsNullOrEmpty(key)) neededKeys.Add(key);
        }

        var activeNoteEvByKey = new Dictionary<string, List<(Session Session, Evidence Evidence)>>(StringComparer.Ordinal);
        var archivedNoteEvByKey = new Dictionary<string, List<(Session Session, Evidence Evidence)>>(StringComparer.Ordinal);
        var archivedMetas = new List<Session>();
        var activeSessionIds = new List<string>();

        foreach (var live in store.All)
        {
            var meta = store.SnapshotNotesMetadata(live.Id);
            if (meta == null) continue;
            var isArchived = store.IsArchived(live.Id);
            if (isArchived) archivedMetas.Add(meta);
            else activeSessionIds.Add(live.Id);
            var keyIndex = isArchived ? archivedNoteEvByKey : activeNoteEvByKey;

            foreach (var ev in Evidence.From(meta, includeQuotes: false))
            {
                if (!neededKeys.Contains(ev.Key)) continue;
                if (!keyIndex.TryGetValue(ev.Key, out var bucket))
                {
                    bucket = [];
                    keyIndex[ev.Key] = bucket;
                }
                bucket.Add((meta, ev));
            }
        }

        // Lazily index transcript Quote keys only if a legacy commitment lacks QuoteLineId
        // and cannot be classified from notes metadata alone (keeps normal badge counts zero-copy).
        HashSet<string>? activeQuoteKeys = null;
        HashSet<string>? archivedQuoteKeys = null;
        void EnsureQuoteKeys()
        {
            if (activeQuoteKeys != null) return;
            activeQuoteKeys = new HashSet<string>(StringComparer.Ordinal);
            archivedQuoteKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sid in activeSessionIds)
            {
                var meta = store.SnapshotNotesMetadata(sid);
                if (meta == null) continue;
                foreach (var line in store.LinesOf(sid))
                    if (!string.IsNullOrWhiteSpace(line.Src))
                        activeQuoteKeys.Add(Evidence.Quote(meta, line).Key);
            }
            foreach (var archMeta in archivedMetas)
            {
                foreach (var line in store.LinesOf(archMeta.Id))
                    if (!string.IsNullOrWhiteSpace(line.Src))
                        archivedQuoteKeys.Add(Evidence.Quote(archMeta, line).Key);
            }
        }

        var notesByNormalizedText = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var note in noteEntries)
        {
            if (note.Done || string.IsNullOrEmpty(note.SessionId)) continue;
            var norm = note.Text.Trim().ToUpperInvariant();
            if (!notesByNormalizedText.TryGetValue(norm, out var sessionIds))
            {
                sessionIds = [];
                notesByNormalizedText[norm] = sessionIds;
            }
            if (!sessionIds.Contains(note.SessionId, StringComparer.Ordinal))
                sessionIds.Add(note.SessionId);
        }

        var pendingCommitments = 0;
        var includedSourceKeys = new HashSet<string>(StringComparer.Ordinal);
        var coveredSessionTexts = new HashSet<string>(StringComparer.Ordinal);

        foreach (var action in data.Actions)
        {
            var cleanText = (action.Title ?? "").Trim();
            if (cleanText.Length == 0) continue;

            if (!includeArchived && IsArchivedActionWithoutLinesCopy(action, store, activeSessionIds, activeNoteEvByKey, archivedNoteEvByKey, archivedMetas, EnsureQuoteKeys, () => activeQuoteKeys, () => archivedQuoteKeys))
                continue;

            if (action.State != ActionState.Done) pendingCommitments++;

            foreach (var srcKey in action.Sources)
                if (!string.IsNullOrEmpty(srcKey)) includedSourceKeys.Add(srcKey);

            var matchedSessionId = ResolveActionSessionIdFromNotes(action, includeArchived, activeNoteEvByKey, archivedNoteEvByKey);
            if (matchedSessionId != null)
            {
                coveredSessionTexts.Add(SessionTextKey(matchedSessionId, cleanText));
            }
            else if (!string.IsNullOrEmpty(action.QuoteLineId)
                && notesByNormalizedText.TryGetValue(cleanText.ToUpperInvariant(), out var candidateSessions))
            {
                foreach (var sid in candidateSessions)
                {
                    if (store.TryGetLine(sid, action.QuoteLineId) != null)
                    {
                        coveredSessionTexts.Add(SessionTextKey(sid, cleanText));
                        break;
                    }
                }
            }
        }

        var coveredTaskKeys = CollectCoveredTaskKeys(includedSourceKeys, activeNoteEvByKey, includeArchived ? archivedNoteEvByKey : null);
        var pendingNotes = 0;
        foreach (var note in noteEntries)
        {
            if (note.Done) continue;
            if (IsCoveredByCommitment(note, coveredTaskKeys, coveredSessionTexts)) continue;
            pendingNotes++;
        }

        return pendingNotes + pendingCommitments;
    }

    /// Explicitly promotes an AI-extracted meeting-note todo into a user-confirmed commitment in ResearchBook.
    /// Never fabricates a source key: requires a traceable Evidence (Task match first, then time-proximate Quote).
    public static LinkedAction? PromoteToCommitment(
        SessionStore store,
        ResearchBook book,
        TodoEntry noteEntry,
        out string? error)
    {
        error = null;
        if (noteEntry == null)
        {
            error = "待办条目无效。";
            return null;
        }
        if (noteEntry.SourceKind == TodoSourceKind.ConfirmedCommitment)
        {
            error = "该待办已是已确认承诺。";
            return null;
        }

        var targetText = (noteEntry.Text ?? "").Trim();
        if (targetText.Length == 0)
        {
            error = "待办内容为空，无法转为确认承诺。";
            return null;
        }
        if (string.IsNullOrWhiteSpace(noteEntry.SessionId))
        {
            error = "缺少来源会议，无法关联原始证据。";
            return null;
        }

        var session = store.Snapshot(noteEntry.SessionId);
        if (session == null)
        {
            error = "原会议记录不存在或已删除，无法转为确认承诺。";
            return null;
        }

        var evidences = Evidence.From(session, includeQuotes: true).ToList();
        var matched = FindMatchingEvidence(evidences, noteEntry, targetText);
        if (matched == null)
        {
            error = "未在原会议中找到可追溯的纪要待办或邻近原话来源，无法转为确认承诺。";
            return null;
        }

        try
        {
            var existing = book.Read();
            if (existing.Actions.Any(a => a.Sources.Contains(matched.Key, StringComparer.Ordinal)))
            {
                error = "该待办来源已在其他已确认承诺中，无需重复转换。";
                return null;
            }

            return book.Confirm(
                null,
                targetText,
                noteEntry.Owner ?? "",
                noteEntry.Due ?? "",
                noteEntry.Done ? ActionState.Done : ActionState.Open,
                [matched.Key],
                DateTime.UtcNow,
                matched.QuoteLineId);
        }
        catch (InvalidOperationException)
        {
            error = "该待办来源已在其他已确认承诺中，或承诺台账已变更。";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            Log.Debug($"todo-promote: confirm failed ({ex.GetType().Name})");
            error = "无法读取或写入本机承诺台账，请检查磁盘空间与权限。";
            return null;
        }
    }

    private static bool AreAllActionSourcesArchived(
        LinkedAction action,
        Dictionary<string, List<(Session Session, Evidence Evidence)>> activeByKey,
        Dictionary<string, List<(Session Session, Evidence Evidence)>> archivedByKey,
        Dictionary<string, List<(Session Session, Evidence Evidence, bool IsArchived)>> byLineId)
    {
        if (action.Sources.Length == 0) return false;
        var allArchivedByKey = true;
        foreach (var srcKey in action.Sources)
        {
            if (string.IsNullOrEmpty(srcKey) || activeByKey.ContainsKey(srcKey) || !archivedByKey.ContainsKey(srcKey))
            {
                allArchivedByKey = false;
                break;
            }
        }
        if (allArchivedByKey) return true;

        if (action.Sources.Length == 1
            && !string.IsNullOrEmpty(action.QuoteLineId)
            && !activeByKey.ContainsKey(action.Sources[0])
            && !archivedByKey.ContainsKey(action.Sources[0])
            && byLineId.TryGetValue(action.QuoteLineId, out var lineHits)
            && lineHits.Count == 1
            && lineHits[0].IsArchived)
        {
            return true;
        }

        return false;
    }

    private static bool IsArchivedActionWithoutLinesCopy(
        LinkedAction action,
        SessionStore store,
        List<string> activeSessionIds,
        Dictionary<string, List<(Session Session, Evidence Evidence)>> activeNoteEvByKey,
        Dictionary<string, List<(Session Session, Evidence Evidence)>> archivedNoteEvByKey,
        List<Session> archivedMetas,
        Action ensureQuoteKeys,
        Func<HashSet<string>?> getActiveQuoteKeys,
        Func<HashSet<string>?> getArchivedQuoteKeys)
    {
        if (action.Sources.Length == 0) return false;
        var allArchivedByNoteKey = true;
        foreach (var srcKey in action.Sources)
        {
            if (string.IsNullOrEmpty(srcKey) || activeNoteEvByKey.ContainsKey(srcKey) || !archivedNoteEvByKey.ContainsKey(srcKey))
            {
                allArchivedByNoteKey = false;
                break;
            }
        }
        if (allArchivedByNoteKey) return true;

        if (archivedMetas.Count > 0
            && action.Sources.Length == 1
            && !string.IsNullOrEmpty(action.QuoteLineId)
            && !activeNoteEvByKey.ContainsKey(action.Sources[0])
            && !archivedNoteEvByKey.ContainsKey(action.Sources[0]))
        {
            foreach (var sid in activeSessionIds)
                if (store.TryGetLine(sid, action.QuoteLineId) != null)
                    return false;
            foreach (var archMeta in archivedMetas)
                if (store.TryGetLine(archMeta.Id, action.QuoteLineId) != null)
                    return true;
            return false;
        }

        // Legacy quote commitments without QuoteLineId: match CollectUnified's archived-source rule lazily.
        if (archivedMetas.Count > 0 && string.IsNullOrEmpty(action.QuoteLineId))
        {
            ensureQuoteKeys();
            var activeQuotes = getActiveQuoteKeys();
            var archivedQuotes = getArchivedQuoteKeys();
            foreach (var srcKey in action.Sources)
            {
                if (string.IsNullOrEmpty(srcKey)) return false;
                var inActive = activeNoteEvByKey.ContainsKey(srcKey) || activeQuotes?.Contains(srcKey) == true;
                var inArchived = archivedNoteEvByKey.ContainsKey(srcKey) || archivedQuotes?.Contains(srcKey) == true;
                if (inActive || !inArchived) return false;
            }
            return true;
        }

        return false;
    }

    private static (Session Session, Evidence Evidence)? ResolveActionMeeting(
        LinkedAction action,
        bool includeArchived,
        Dictionary<string, List<(Session Session, Evidence Evidence)>> activeByKey,
        Dictionary<string, List<(Session Session, Evidence Evidence)>> archivedByKey,
        Dictionary<string, List<(Session Session, Evidence Evidence, bool IsArchived)>> byLineId)
    {
        var activeHits = PickBestMeetingCandidate(action, activeByKey);
        if (activeHits.HasValue) return activeHits;

        if (includeArchived)
        {
            var archivedHits = PickBestMeetingCandidate(action, archivedByKey);
            if (archivedHits.HasValue) return archivedHits;
        }

        if (!string.IsNullOrEmpty(action.QuoteLineId) && byLineId.TryGetValue(action.QuoteLineId, out var lineHits))
        {
            var scoped = includeArchived ? lineHits : lineHits.Where(x => !x.IsArchived).ToList();
            if (scoped.Count == 1)
                return (scoped[0].Session, scoped[0].Evidence);
        }

        return null;
    }

    private static (Session Session, Evidence Evidence)? PickBestMeetingCandidate(
        LinkedAction action,
        Dictionary<string, List<(Session Session, Evidence Evidence)>> byKey)
    {
        var candidates = new List<(Session Session, Evidence Evidence)>();
        foreach (var srcKey in action.Sources)
        {
            if (byKey.TryGetValue(srcKey, out var hits))
                candidates.AddRange(hits);
        }
        if (candidates.Count == 0) return null;

        if (!string.IsNullOrEmpty(action.QuoteLineId))
        {
            (Session Session, Evidence Evidence)? exactLine = null;
            foreach (var c in candidates)
            {
                if (!string.Equals(c.Evidence.QuoteLineId, action.QuoteLineId, StringComparison.Ordinal)) continue;
                if (exactLine == null || c.Session.StartedAt > exactLine.Value.Session.StartedAt)
                    exactLine = c;
            }
            if (exactLine != null) return exactLine;
        }

        return candidates
            .OrderBy(c => c.Evidence.Kind == EvidenceKind.Task ? 0 : 1)
            .ThenByDescending(c => c.Session.StartedAt)
            .First();
    }

    private static string? ResolveActionSessionIdFromNotes(
        LinkedAction action,
        bool includeArchived,
        Dictionary<string, List<(Session Session, Evidence Evidence)>> activeNoteEvByKey,
        Dictionary<string, List<(Session Session, Evidence Evidence)>> archivedNoteEvByKey)
    {
        var active = PickBestMeetingCandidate(action, activeNoteEvByKey);
        if (active.HasValue) return active.Value.Session.Id;
        if (includeArchived)
        {
            var archived = PickBestMeetingCandidate(action, archivedNoteEvByKey);
            if (archived.HasValue) return archived.Value.Session.Id;
        }
        return null;
    }

    private static HashSet<string> CollectCoveredTaskKeys(
        HashSet<string> includedSourceKeys,
        Dictionary<string, List<(Session Session, Evidence Evidence)>> activeByKey,
        Dictionary<string, List<(Session Session, Evidence Evidence)>>? archivedByKey)
    {
        var covered = new HashSet<string>(StringComparer.Ordinal);
        void AddFrom(Dictionary<string, List<(Session Session, Evidence Evidence)>> index)
        {
            foreach (var srcKey in includedSourceKeys)
            {
                if (!index.TryGetValue(srcKey, out var hits)) continue;
                foreach (var (session, ev) in hits)
                {
                    if (ev.Kind == EvidenceKind.Task)
                        covered.Add(TaskIdentityKey(session.Id, ev.Text, ev.Owner, ev.Due));
                }
            }
        }
        AddFrom(activeByKey);
        if (archivedByKey != null) AddFrom(archivedByKey);
        return covered;
    }

    private static bool IsCoveredByCommitment(
        TodoEntry note,
        HashSet<string> coveredTaskKeys,
        HashSet<string> coveredSessionTexts)
    {
        if (string.IsNullOrEmpty(note.SessionId)) return false;
        if (coveredTaskKeys.Contains(TaskIdentityKey(note.SessionId, note.Text, note.Owner, note.Due)))
            return true;
        return coveredSessionTexts.Contains(SessionTextKey(note.SessionId, note.Text));
    }

    private static string TaskIdentityKey(string sessionId, string? text, string? owner, string? due)
    {
        var t = (text ?? "").Trim();
        var o = string.IsNullOrWhiteSpace(owner) ? "" : owner.Trim();
        var d = string.IsNullOrWhiteSpace(due) ? "" : due.Trim();
        return $"{sessionId}\0{t}\0{o}\0{d}";
    }

    private static string SessionTextKey(string sessionId, string? text) =>
        $"{sessionId}\0{(text ?? "").Trim().ToUpperInvariant()}";

    private static Evidence? FindMatchingEvidence(List<Evidence> evidences, TodoEntry noteEntry, string targetText)
    {
        var targetOwner = string.IsNullOrWhiteSpace(noteEntry.Owner) ? null : noteEntry.Owner.Trim();
        var targetDue = string.IsNullOrWhiteSpace(noteEntry.Due) ? null : noteEntry.Due.Trim();

        var taskMatches = evidences
            .Where(e => e.Kind == EvidenceKind.Task
                && string.Equals(e.Text.Trim(), targetText, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (taskMatches.Count > 0)
        {
            return taskMatches
                .OrderByDescending(e => string.Equals(e.Text.Trim(), targetText, StringComparison.Ordinal))
                .ThenByDescending(e => string.Equals(
                    string.IsNullOrWhiteSpace(e.Owner) ? null : e.Owner.Trim(),
                    targetOwner,
                    StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(e => string.Equals(
                    string.IsNullOrWhiteSpace(e.Due) ? null : e.Due.Trim(),
                    targetDue,
                    StringComparison.OrdinalIgnoreCase))
                .ThenBy(e => noteEntry.T.HasValue && e.Seconds.HasValue
                    ? Math.Abs(e.Seconds.Value - noteEntry.T.Value)
                    : double.MaxValue)
                .First();
        }

        if (noteEntry.T is double targetT)
        {
            var nearQuote = evidences
                .Where(e => e.Kind == EvidenceKind.Quote
                    && e.Seconds.HasValue
                    && Math.Abs(e.Seconds.Value - targetT) <= 60.0)
                .OrderBy(e => Math.Abs(e.Seconds!.Value - targetT))
                .FirstOrDefault();
            if (nearQuote != null) return nearQuote;
        }

        return null;
    }

    /// Parses common Chinese and ISO due-date strings ("11月6日（周三）", "2026-12-05", "12/05") relative to the meeting's local date.
    public static DateTime? ParseDueDate(string? due, DateTime referenceLocal)
    {
        if (string.IsNullOrWhiteSpace(due)) return null;
        var s = due.Trim();

        var iso = IsoDateRegex().Match(s);
        if (iso.Success
            && int.TryParse(iso.Groups[1].Value, out var y)
            && int.TryParse(iso.Groups[2].Value, out var m)
            && int.TryParse(iso.Groups[3].Value, out var d)
            && TryBuildDate(y, m, d, out var isoDt))
            return isoDt;

        var cn = CnDateRegex().Match(s);
        if (cn.Success
            && int.TryParse(cn.Groups[1].Value, out var cm)
            && int.TryParse(cn.Groups[2].Value, out var cd))
        {
            var year = referenceLocal.Year;
            if (TryBuildDate(year, cm, cd, out var dt))
            {
                // Roll to next year if e.g. a Dec meeting mentions Jan 5.
                if (dt < referenceLocal.Date.AddDays(-60) && TryBuildDate(year + 1, cm, cd, out var nextYear))
                    return nextYear;
                return dt;
            }
        }

        var slash = SlashDateRegex().Match(s);
        if (slash.Success
            && int.TryParse(slash.Groups[1].Value, out var sm)
            && int.TryParse(slash.Groups[2].Value, out var sd))
        {
            var year = referenceLocal.Year;
            if (TryBuildDate(year, sm, sd, out var dt))
            {
                if (dt < referenceLocal.Date.AddDays(-60) && TryBuildDate(year + 1, sm, sd, out var nextYear))
                    return nextYear;
                return dt;
            }
        }

        return null;
    }

    private static bool TryBuildDate(int year, int month, int day, out DateTime dt)
    {
        dt = default;
        if (year is < 2000 or > 2100 || month is < 1 or > 12 || day is < 1 or > 31) return false;
        if (day > DateTime.DaysInMonth(year, month)) return false;
        dt = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Local);
        return true;
    }

    /// Exports action items as an RFC 5545 iCalendar (.ics) file compatible with Outlook, Windows, Apple, and Android calendars.
    public static string ExportIcs(IEnumerable<TodoEntry> items, string calendarName = "EchoNote Todos")
    {
        var sb = new StringBuilder();
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        sb.Append("BEGIN:VCALENDAR\r\n");
        sb.Append("VERSION:2.0\r\n");
        sb.Append("PRODID:-//Flora//Meeting Todos//ZH\r\n");
        sb.Append("CALSCALE:GREGORIAN\r\n");
        sb.Append("X-WR-CALNAME:").Append(EscapeIcs(calendarName)).Append("\r\n");

        foreach (var item in items)
        {
            var fallbackDate = item.MeetingStartedAt > new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                ? item.MeetingStartedAt.ToLocalTime().Date.AddDays(1)
                : DateTime.Today.AddDays(1);
            var startDate = (item.DueDate ?? fallbackDate).Date;
            var endDate = startDate.AddDays(1);
            var uidSeed = item.SourceKind == TodoSourceKind.ConfirmedCommitment
                ? (!string.IsNullOrWhiteSpace(item.LinkedActionId)
                    ? $"commitment|{item.LinkedActionId}"
                    : $"commitment|{item.SessionId}|{item.Text}|{item.Owner}|{item.Due}")
                : $"{item.SessionId}|{item.Text}|{item.Owner}|{item.Due}";
            var uidHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uidSeed))).ToLowerInvariant()[..16];

            var summary = string.IsNullOrWhiteSpace(item.Owner)
                ? item.Text
                : $"[{item.Owner}] {item.Text}";

            var descParts = new List<string>();
            if (item.SourceKind == TodoSourceKind.ConfirmedCommitment)
            {
                descParts.Add(item.SourceCount > 1
                    ? $"来源类型：已确认承诺（跨 {item.SourceCount} 处来源）"
                    : "来源类型：已确认承诺");
                var stateLabel = (item.ActionState ?? (item.Done ? ActionState.Done : ActionState.Open)) switch
                {
                    ActionState.Done => "已完成",
                    ActionState.Changed => "已变更",
                    _ => "待处理",
                };
                descParts.Add($"状态：{stateLabel}");
                var originTitle = string.IsNullOrWhiteSpace(item.SessionTitle) ? CrossSourceTitle : item.SessionTitle;
                descParts.Add(string.IsNullOrWhiteSpace(item.SessionId) ? $"来源：{originTitle}" : $"来源会议：{originTitle}");
            }
            else
            {
                descParts.Add("来源类型：纪要建议（AI 推断）");
                descParts.Add($"状态：{(item.Done ? "已完成" : "待完成")}");
                descParts.Add($"来源会议：{item.SessionTitle}");
            }
            if (!string.IsNullOrWhiteSpace(item.Owner)) descParts.Add($"负责人：{item.Owner}");
            if (!string.IsNullOrWhiteSpace(item.Due)) descParts.Add($"截止：{item.Due}");
            if (!string.IsNullOrWhiteSpace(item.GroupName)) descParts.Add($"分组：{item.GroupName}");

            sb.Append("BEGIN:VEVENT\r\n");
            sb.Append("UID:flora-todo-").Append(uidHash).Append("@flora.local\r\n");
            sb.Append("DTSTAMP:").Append(stamp).Append("\r\n");
            sb.Append("DTSTART;VALUE=DATE:").Append(startDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append("DTEND;VALUE=DATE:").Append(endDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append("SUMMARY:").Append(EscapeIcs(summary)).Append("\r\n");
            sb.Append("DESCRIPTION:").Append(EscapeIcs(string.Join("\n", descParts))).Append("\r\n");
            sb.Append("STATUS:").Append(item.Done ? "COMPLETED" : "CONFIRMED").Append("\r\n");
            sb.Append("END:VEVENT\r\n");
        }

        sb.Append("END:VCALENDAR\r\n");
        return sb.ToString();
    }

    private static string EscapeIcs(string value) =>
        value.Replace("\\", "\\\\")
             .Replace(";", "\\;")
             .Replace(",", "\\,")
             .Replace("\r\n", "\\n")
             .Replace("\r", "\\n")
             .Replace("\n", "\\n");

    [GeneratedRegex(@"(\d{4})[-/年](\d{1,2})[-/月](\d{1,2})")]
    private static partial Regex IsoDateRegex();

    [GeneratedRegex(@"(\d{1,2})\s*月\s*(\d{1,2})\s*[日号]?")]
    private static partial Regex CnDateRegex();

    [GeneratedRegex(@"(?<!\d)(\d{1,2})/(\d{1,2})(?!\d)")]
    private static partial Regex SlashDateRegex();
}
