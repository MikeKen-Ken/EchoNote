using System.Globalization;
using System.Runtime.CompilerServices;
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

    private sealed class LegacyQuoteCache
    {
        public readonly object Gate = new();
        public long StoreVersion = -1;
        public readonly Dictionary<string, List<(string SessionId, string LineId)>> ResolvedByKey = new(StringComparer.Ordinal);
    }

    private static readonly ConditionalWeakTable<SessionStore, LegacyQuoteCache> LegacyQuoteCaches = new();

    /// Aggregates deduplicated action items across meetings (unfinished first, nearest due date first, then newest meeting).
    public static List<TodoEntry> Collect(SessionStore store, bool includeArchived = false)
    {
        var groupNames = store.Groups.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);
        var metas = store.GetTodoMetadataSnapshots(includeArchived);
        var list = new List<TodoEntry>(metas.Count * 2);

        for (var i = 0; i < metas.Count; i++)
        {
            var meta = metas[i];
            var notes = meta.Notes;
            if (notes == null) continue;

            var gid = meta.GroupId;
            var gName = gid != null && groupNames.TryGetValue(gid, out var gn) ? gn : "";
            var localStart = meta.StartedAt.ToLocalTime();

            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (notes.Sections is { Count: > 0 } sections)
            {
                for (var sIdx = 0; sIdx < sections.Count; sIdx++)
                {
                    var sec = sections[sIdx];
                    if (!IsTodoSection(sec)) continue;
                    AppendUniqueTodoItems(sec.Items, meta, gid, gName, localStart, seen, list);
                }
            }
            AppendUniqueTodoItems(notes.Todos, meta, gid, gName, localStart, seen, list);
        }

        return list
            .OrderBy(t => t.Done)
            .ThenBy(t => t.DueDate.HasValue ? 0 : 1)
            .ThenBy(t => t.DueDate ?? DateTime.MaxValue)
            .ThenByDescending(t => t.MeetingStartedAt)
            .ToList();
    }

    private static void AppendUniqueTodoItems(
        List<NoteItem> items,
        SessionStore.TodoSessionMeta meta,
        string? gid,
        string gName,
        DateTime localStart,
        HashSet<string> seen,
        List<TodoEntry> list)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var cleanText = (item.Text ?? "").Trim();
            if (cleanText.Length == 0) continue;
            var cleanOwner = string.IsNullOrWhiteSpace(item.Owner) ? null : item.Owner.Trim();
            var cleanDue = string.IsNullOrWhiteSpace(item.Due) ? null : item.Due.Trim();
            var dedupKey = $"{cleanText}|{cleanOwner ?? ""}|{cleanDue ?? ""}";
            if (!seen.Add(dedupKey)) continue;

            var dueDate = ParseDueDate(cleanDue, localStart);
            list.Add(new TodoEntry(
                meta.Id,
                meta.DisplayTitle,
                meta.StartedAt,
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

    private readonly record struct ResolvedMetaEvidence(SessionStore.TodoSessionMeta Meta, Evidence Evidence);

    private static void IndexNotesEvidence(
        List<SessionStore.TodoSessionMeta> metas,
        HashSet<string> neededKeys,
        Dictionary<string, List<ResolvedMetaEvidence>> activeByKey,
        Dictionary<string, List<ResolvedMetaEvidence>> archivedByKey)
    {
        for (var i = 0; i < metas.Count; i++)
        {
            var meta = metas[i];
            var items = meta.NoteEvidences;
            if (items == null || items.Length == 0) continue;
            var keyIndex = meta.IsArchived ? archivedByKey : activeByKey;
            for (var j = 0; j < items.Length; j++)
            {
                var item = items[j];
                if (!neededKeys.Contains(item.Key)) continue;
                var ev = new Evidence(item.Key, item.Kind, meta.StartedAt.ToLocalTime().AddSeconds(item.T ?? 0),
                    meta.DisplayTitle, item.Text, meta.Id, item.T, item.Owner, item.Due, item.Done);
                if (!keyIndex.TryGetValue(item.Key, out var bucket))
                {
                    bucket = [];
                    keyIndex[item.Key] = bucket;
                }
                bucket.Add(new ResolvedMetaEvidence(meta, ev));
            }
        }
    }

    private static Evidence QuoteFromMeta(SessionStore.TodoSessionMeta meta, TranscriptLine line)
    {
        var started = meta.StartedAt.ToLocalTime();
        double? t = line.T is >= 0 and <= int.MaxValue && line.T < (DateTime.MaxValue - started).TotalSeconds
            ? line.T : null;
        var key = Evidence.Hash(meta.Id, EvidenceKind.Quote, t <= 31536000 ? t : null, line.Src);
        return new Evidence(key, EvidenceKind.Quote, started.AddSeconds(t ?? 0), meta.DisplayTitle, line.Src, meta.Id, t)
        {
            QuoteLineId = line.Id,
        };
    }

    private static void ResolveQuoteLineIdsAndLegacy(
        SessionStore store,
        ResearchBook book,
        ResearchData data,
        LinkedAction[] actions,
        Dictionary<string, LinkedAction>? actionsSnapshot,
        List<SessionStore.TodoSessionMeta> allMetas,
        Dictionary<string, SessionStore.TodoSessionMeta> metaById,
        HashSet<string> neededKeys,
        HashSet<string> neededLineIds,
        Dictionary<string, List<ResolvedMetaEvidence>> activeByKey,
        Dictionary<string, List<ResolvedMetaEvidence>> archivedByKey,
        Dictionary<string, List<(SessionStore.TodoSessionMeta Meta, Evidence Evidence, bool IsArchived)>> byLineId,
        bool onlyNeedArchiveCheck)
    {
        // Step 2: Direct lookup by QuoteLineId (zero full-store SHA-256 hashing).
        if (neededLineIds.Count > 0)
        {
            var matchedLines = store.FindLinesByIds(neededLineIds);
            for (var i = 0; i < matchedLines.Count; i++)
            {
                var (meta, line) = matchedLines[i];
                if (string.IsNullOrWhiteSpace(line.Src)) continue;
                var ev = QuoteFromMeta(meta, line);
                var keyIndex = meta.IsArchived ? archivedByKey : activeByKey;
                if (neededKeys.Contains(ev.Key))
                {
                    if (!keyIndex.TryGetValue(ev.Key, out var bucket))
                    {
                        bucket = [];
                        keyIndex[ev.Key] = bucket;
                    }
                    bucket.Add(new ResolvedMetaEvidence(meta, ev));
                }
                if (!byLineId.TryGetValue(line.Id, out var lineBucket))
                {
                    lineBucket = [];
                    byLineId[line.Id] = lineBucket;
                }
                lineBucket.Add((meta, ev, meta.IsArchived));
            }
        }

        // Step 3: Find unresolved legacy keys on actions lacking QuoteLineId.
        var hasArchived = false;
        if (onlyNeedArchiveCheck)
        {
            for (var i = 0; i < allMetas.Count; i++)
            {
                if (allMetas[i].IsArchived) { hasArchived = true; break; }
            }
            if (!hasArchived) return;
        }

        HashSet<string>? unresolvedLegacyKeys = null;
        for (var i = 0; i < actions.Length; i++)
        {
            var action = actions[i];
            if (!string.IsNullOrEmpty(action.QuoteLineId)) continue;
            // For archive-only counting, if any source is already known active, the action cannot be all-archived.
            if (onlyNeedArchiveCheck && action.Sources.Any(k => !string.IsNullOrEmpty(k) && activeByKey.ContainsKey(k)))
                continue;
            foreach (var srcKey in action.Sources)
            {
                if (string.IsNullOrEmpty(srcKey)) continue;
                if (activeByKey.ContainsKey(srcKey) || archivedByKey.ContainsKey(srcKey)) continue;
                if (data.ChatProjects.ContainsKey(srcKey)) continue;
                (unresolvedLegacyKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(srcKey);
            }
        }

        if (unresolvedLegacyKeys == null || unresolvedLegacyKeys.Count == 0) return;

        // Consult per-store cached legacy quote resolutions (invalidated on any SessionStore mutation).
        var cache = LegacyQuoteCaches.GetOrCreateValue(store);
        var currentStoreVer = store.StoreMutationVersion;
        List<string>? missingFromCache = null;
        var resolvedHits = new Dictionary<string, List<(string SessionId, string LineId)>>(StringComparer.Ordinal);

        lock (cache.Gate)
        {
            if (cache.StoreVersion != currentStoreVer)
            {
                cache.ResolvedByKey.Clear();
                cache.StoreVersion = currentStoreVer;
            }
            foreach (var key in unresolvedLegacyKeys)
            {
                if (cache.ResolvedByKey.TryGetValue(key, out var cachedHits))
                {
                    if (cachedHits.Count > 0) resolvedHits[key] = [.. cachedHits];
                }
                else
                {
                    (missingFromCache ??= []).Add(key);
                }
            }
        }

        if (missingFromCache != null && missingFromCache.Count > 0)
        {
            var missingSet = new HashSet<string>(missingFromCache, StringComparer.Ordinal);
            var newlyFound = new Dictionary<string, List<(string SessionId, string LineId)>>(StringComparer.Ordinal);
            foreach (var key in missingFromCache) newlyFound[key] = [];

            for (var mIdx = 0; mIdx < allMetas.Count; mIdx++)
            {
                var meta = allMetas[mIdx];
                var lines = store.LinesOf(meta.Id);
                if (lines.Count == 0) continue;
                var started = meta.StartedAt.ToLocalTime();
                var maxSec = (DateTime.MaxValue - started).TotalSeconds;
                for (var lIdx = 0; lIdx < lines.Count; lIdx++)
                {
                    var line = lines[lIdx];
                    if (string.IsNullOrWhiteSpace(line.Src)) continue;
                    double? t = line.T is >= 0 and <= int.MaxValue && line.T < maxSec ? line.T : null;
                    var qKey = Evidence.Hash(meta.Id, EvidenceKind.Quote, t <= 31536000 ? t : null, line.Src);
                    if (!missingSet.Contains(qKey)) continue;
                    newlyFound[qKey].Add((meta.Id, line.Id));
                }
            }

            lock (cache.Gate)
            {
                if (cache.StoreVersion == currentStoreVer)
                {
                    foreach (var (k, v) in newlyFound)
                        cache.ResolvedByKey[k] = v;
                }
            }

            foreach (var (k, v) in newlyFound)
                if (v.Count > 0) resolvedHits[k] = v;
        }

        if (resolvedHits.Count == 0) return;

        // Add resolved legacy quotes into the active/archived indexes (only for actually matched sessions/lines).
        foreach (var (srcKey, hits) in resolvedHits)
        {
            for (var h = 0; h < hits.Count; h++)
            {
                var (sid, lineId) = hits[h];
                if (!metaById.TryGetValue(sid, out var meta)) continue;
                var line = store.TryGetLine(sid, lineId);
                if (line == null || string.IsNullOrWhiteSpace(line.Src)) continue;
                var ev = QuoteFromMeta(meta, line);
                var keyIndex = meta.IsArchived ? archivedByKey : activeByKey;
                if (!keyIndex.TryGetValue(srcKey, out var bucket))
                {
                    bucket = [];
                    keyIndex[srcKey] = bucket;
                }
                bucket.Add(new ResolvedMetaEvidence(meta, ev));
            }
        }

        // One-time migration: backfill QuoteLineId on single-source legacy quote commitments in ResearchBook.
        for (var i = 0; i < actions.Length; i++)
        {
            var action = actions[i];
            if (!string.IsNullOrEmpty(action.QuoteLineId) || action.Sources.Length != 1) continue;
            var srcKey = action.Sources[0];
            if (!resolvedHits.TryGetValue(srcKey, out var hits) || hits.Count != 1) continue;
            var lineId = hits[0].LineId;
            if (string.IsNullOrEmpty(lineId)) continue;
            try
            {
                var migrated = book.Confirm(
                    action.Id,
                    action.Title,
                    action.Owner,
                    action.Due,
                    action.State,
                    action.Sources,
                    action.Updated,
                    quoteLineId: lineId,
                    expected: action);
                actions[i] = migrated;
                if (actionsSnapshot != null) actionsSnapshot[migrated.Id] = migrated;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException)
            {
                Log.Debug($"todo-migrate: QuoteLineId backfill skipped for {action.Id} ({ex.GetType().Name})");
            }
        }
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

        var actions = (LinkedAction[])data.Actions.Clone();
        var groupNames = store.Groups.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);
        var neededKeys = new HashSet<string>(StringComparer.Ordinal);
        var neededLineIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in actions)
        {
            actionsSnapshot[action.Id] = action;
            foreach (var key in action.Sources)
                if (!string.IsNullOrEmpty(key)) neededKeys.Add(key);
            if (!string.IsNullOrEmpty(action.QuoteLineId))
                neededLineIds.Add(action.QuoteLineId);
        }

        var allMetas = store.GetTodoMetadataSnapshots(includeArchived: true, includeNoteEvidence: true);
        var metaById = new Dictionary<string, SessionStore.TodoSessionMeta>(allMetas.Count, StringComparer.Ordinal);
        for (var i = 0; i < allMetas.Count; i++) metaById[allMetas[i].Id] = allMetas[i];

        var activeByKey = new Dictionary<string, List<ResolvedMetaEvidence>>(StringComparer.Ordinal);
        var archivedByKey = new Dictionary<string, List<ResolvedMetaEvidence>>(StringComparer.Ordinal);
        var byLineId = new Dictionary<string, List<(SessionStore.TodoSessionMeta Meta, Evidence Evidence, bool IsArchived)>>(StringComparer.Ordinal);

        IndexNotesEvidence(allMetas, neededKeys, activeByKey, archivedByKey);
        ResolveQuoteLineIdsAndLegacy(
            store, book, data, actions, actionsSnapshot, allMetas, metaById,
            neededKeys, neededLineIds, activeByKey, archivedByKey, byLineId,
            onlyNeedArchiveCheck: false);

        var confirmedEntries = new List<TodoEntry>(actions.Length);
        var includedSourceKeys = new HashSet<string>(StringComparer.Ordinal);
        var coveredSessionTexts = new HashSet<string>(StringComparer.Ordinal);

        foreach (var action in actions)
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
                var (meta, ev) = matched.Value;
                sessionId = meta.Id;
                sessionTitle = meta.DisplayTitle;
                startedAt = meta.StartedAt;
                gid = meta.GroupId;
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

    /// Fast pending-todo counter across both tracks using lightweight metadata snapshots + QuoteLineId direct lookup
    /// and one-time legacy migration, keeping MainWindow's todo badge consistent and fast.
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

        var actions = (LinkedAction[])data.Actions.Clone();
        var neededKeys = new HashSet<string>(StringComparer.Ordinal);
        var neededLineIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in actions)
        {
            foreach (var key in action.Sources)
                if (!string.IsNullOrEmpty(key)) neededKeys.Add(key);
            if (!string.IsNullOrEmpty(action.QuoteLineId))
                neededLineIds.Add(action.QuoteLineId);
        }

        var allMetas = store.GetTodoMetadataSnapshots(includeArchived: true, includeNoteEvidence: true);
        var metaById = new Dictionary<string, SessionStore.TodoSessionMeta>(allMetas.Count, StringComparer.Ordinal);
        for (var i = 0; i < allMetas.Count; i++) metaById[allMetas[i].Id] = allMetas[i];

        var activeByKey = new Dictionary<string, List<ResolvedMetaEvidence>>(StringComparer.Ordinal);
        var archivedByKey = new Dictionary<string, List<ResolvedMetaEvidence>>(StringComparer.Ordinal);
        var byLineId = new Dictionary<string, List<(SessionStore.TodoSessionMeta Meta, Evidence Evidence, bool IsArchived)>>(StringComparer.Ordinal);

        IndexNotesEvidence(allMetas, neededKeys, activeByKey, archivedByKey);
        ResolveQuoteLineIdsAndLegacy(
            store, book, data, actions, null, allMetas, metaById,
            neededKeys, neededLineIds, activeByKey, archivedByKey, byLineId,
            onlyNeedArchiveCheck: !includeArchived);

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

        foreach (var action in actions)
        {
            var cleanText = (action.Title ?? "").Trim();
            if (cleanText.Length == 0) continue;

            if (!includeArchived && AreAllActionSourcesArchived(action, activeByKey, archivedByKey, byLineId))
                continue;

            if (action.State != ActionState.Done) pendingCommitments++;

            foreach (var srcKey in action.Sources)
                if (!string.IsNullOrEmpty(srcKey)) includedSourceKeys.Add(srcKey);

            var matched = ResolveActionMeeting(action, includeArchived, activeByKey, archivedByKey, byLineId);
            if (matched.HasValue)
            {
                coveredSessionTexts.Add(SessionTextKey(matched.Value.Meta.Id, cleanText));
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

        var coveredTaskKeys = CollectCoveredTaskKeys(includedSourceKeys, activeByKey, includeArchived ? archivedByKey : null);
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
        Dictionary<string, List<ResolvedMetaEvidence>> activeByKey,
        Dictionary<string, List<ResolvedMetaEvidence>> archivedByKey,
        Dictionary<string, List<(SessionStore.TodoSessionMeta Meta, Evidence Evidence, bool IsArchived)>> byLineId)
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

    private static (SessionStore.TodoSessionMeta Meta, Evidence Evidence)? ResolveActionMeeting(
        LinkedAction action,
        bool includeArchived,
        Dictionary<string, List<ResolvedMetaEvidence>> activeByKey,
        Dictionary<string, List<ResolvedMetaEvidence>> archivedByKey,
        Dictionary<string, List<(SessionStore.TodoSessionMeta Meta, Evidence Evidence, bool IsArchived)>> byLineId)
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
                return (scoped[0].Meta, scoped[0].Evidence);
        }

        return null;
    }

    private static (SessionStore.TodoSessionMeta Meta, Evidence Evidence)? PickBestMeetingCandidate(
        LinkedAction action,
        Dictionary<string, List<ResolvedMetaEvidence>> byKey)
    {
        List<ResolvedMetaEvidence>? candidates = null;
        foreach (var srcKey in action.Sources)
        {
            if (byKey.TryGetValue(srcKey, out var hits))
                (candidates ??= []).AddRange(hits);
        }
        if (candidates == null || candidates.Count == 0) return null;

        if (!string.IsNullOrEmpty(action.QuoteLineId))
        {
            ResolvedMetaEvidence? exactLine = null;
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!string.Equals(c.Evidence.QuoteLineId, action.QuoteLineId, StringComparison.Ordinal)) continue;
                if (exactLine == null || c.Meta.StartedAt > exactLine.Value.Meta.StartedAt)
                    exactLine = c;
            }
            if (exactLine != null) return (exactLine.Value.Meta, exactLine.Value.Evidence);
        }

        var best = candidates[0];
        for (var i = 1; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var bestIsTask = best.Evidence.Kind == EvidenceKind.Task;
            var curIsTask = c.Evidence.Kind == EvidenceKind.Task;
            if ((curIsTask && !bestIsTask) || (curIsTask == bestIsTask && c.Meta.StartedAt > best.Meta.StartedAt))
                best = c;
        }
        return (best.Meta, best.Evidence);
    }

    private static HashSet<string> CollectCoveredTaskKeys(
        HashSet<string> includedSourceKeys,
        Dictionary<string, List<ResolvedMetaEvidence>> activeByKey,
        Dictionary<string, List<ResolvedMetaEvidence>>? archivedByKey)
    {
        var covered = new HashSet<string>(StringComparer.Ordinal);
        void AddFrom(Dictionary<string, List<ResolvedMetaEvidence>> index)
        {
            foreach (var srcKey in includedSourceKeys)
            {
                if (!index.TryGetValue(srcKey, out var hits)) continue;
                for (var i = 0; i < hits.Count; i++)
                {
                    var (meta, ev) = hits[i];
                    if (ev.Kind == EvidenceKind.Task)
                        covered.Add(TaskIdentityKey(meta.Id, ev.Text, ev.Owner, ev.Due));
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

        // Fast zero-regex path for canonical "yyyy-MM-dd".
        if (s.Length == 10 && s[4] == '-' && s[7] == '-'
            && int.TryParse(s.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var fy)
            && int.TryParse(s.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var fm)
            && int.TryParse(s.AsSpan(8, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var fd)
            && TryBuildDate(fy, fm, fd, out var fastIso))
            return fastIso;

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
