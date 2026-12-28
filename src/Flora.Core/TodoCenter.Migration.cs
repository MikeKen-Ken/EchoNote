using System.Runtime.CompilerServices;

namespace Flora;

public static partial class TodoCenter
{
    private sealed class LegacyQuoteCache
    {
        public readonly object Gate = new();
        public long LastStoreVersion = -1;
        public readonly Dictionary<string, long> ScannedSessionVersions = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<(string SessionId, string LineId)>> HitsByKey = new(StringComparer.Ordinal);
        public readonly HashSet<string> CheckedKeys = new(StringComparer.Ordinal);
    }

    private static readonly ConditionalWeakTable<SessionStore, LegacyQuoteCache> LegacyQuoteCaches = new();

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
        // Step 2: Direct lookup by QuoteLineId / QuoteLineIds (zero full-store SHA-256 hashing).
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

        // Step 3: Find unresolved legacy keys on actions lacking QuoteLineId / QuoteLineIds entries.
        if (onlyNeedArchiveCheck)
        {
            var hasArchived = false;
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
                if (action.QuoteLineIds?.ContainsKey(srcKey) == true) continue;
                (unresolvedLegacyKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(srcKey);
            }
        }

        if (unresolvedLegacyKeys == null || unresolvedLegacyKeys.Count == 0) return;

        var resolvedHits = ResolveLegacyHitsIncremental(store, allMetas, unresolvedLegacyKeys);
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

        // One-time safe migration backfill for single-source & multi-source/multi-hit legacy quote commitments.
        TryBackfillActionQuotes(book, actions, actionsSnapshot, metaById, resolvedHits);
    }

    private static Dictionary<string, List<(string SessionId, string LineId)>> ResolveLegacyHitsIncremental(
        SessionStore store,
        List<SessionStore.TodoSessionMeta> allMetas,
        HashSet<string> unresolvedLegacyKeys)
    {
        var cache = LegacyQuoteCaches.GetOrCreateValue(store);
        var currentStoreVer = store.StoreMutationVersion;

        HashSet<string> newUncheckedKeys;
        HashSet<string> keysForChanged;
        List<SessionStore.TodoSessionMeta> changedMetas;
        List<SessionStore.TodoSessionMeta> unchangedMetas;

        lock (cache.Gate)
        {
            if (cache.LastStoreVersion != currentStoreVer && cache.ScannedSessionVersions.Count > 0)
            {
                var present = new HashSet<string>(allMetas.Count, StringComparer.Ordinal);
                for (var i = 0; i < allMetas.Count; i++) present.Add(allMetas[i].Id);
                HashSet<string>? deletedIds = null;
                foreach (var sid in cache.ScannedSessionVersions.Keys)
                {
                    if (!present.Contains(sid))
                        (deletedIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(sid);
                }
                if (deletedIds != null)
                {
                    foreach (var sid in deletedIds) cache.ScannedSessionVersions.Remove(sid);
                    PruneHitsBySessions(cache.HitsByKey, deletedIds);
                }
            }

            newUncheckedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in unresolvedLegacyKeys)
                if (!cache.CheckedKeys.Contains(key))
                    newUncheckedKeys.Add(key);

            changedMetas = [];
            unchangedMetas = [];
            for (var i = 0; i < allMetas.Count; i++)
            {
                var meta = allMetas[i];
                if (!cache.ScannedSessionVersions.TryGetValue(meta.Id, out var ver) || ver != meta.EditVersion)
                    changedMetas.Add(meta);
                else if (newUncheckedKeys.Count > 0)
                    unchangedMetas.Add(meta);
            }

            keysForChanged = new HashSet<string>(cache.CheckedKeys, StringComparer.Ordinal);
            keysForChanged.UnionWith(newUncheckedKeys);
        }

        bool changedStale = false, unchangedStale = false;
        Dictionary<string, List<(string SessionId, string LineId)>>? changedHits = null;
        if (changedMetas.Count > 0 && keysForChanged.Count > 0)
            changedHits = ScanMetasForKeys(store, changedMetas, keysForChanged, out changedStale);
        Dictionary<string, List<(string SessionId, string LineId)>>? unchangedHits = null;
        if (unchangedMetas.Count > 0 && newUncheckedKeys.Count > 0)
            unchangedHits = ScanMetasForKeys(store, unchangedMetas, newUncheckedKeys, out unchangedStale);

        var resolvedHits = new Dictionary<string, List<(string SessionId, string LineId)>>(StringComparer.Ordinal);
        lock (cache.Gate)
        {
            if (!changedStale && !unchangedStale && store.StoreMutationVersion == currentStoreVer)
            {
                if (changedMetas.Count > 0)
                {
                    var changedIds = new HashSet<string>(changedMetas.Count, StringComparer.Ordinal);
                    for (var i = 0; i < changedMetas.Count; i++) changedIds.Add(changedMetas[i].Id);
                    PruneHitsBySessions(cache.HitsByKey, changedIds, keysForChanged);
                    if (changedHits != null) MergeHits(cache.HitsByKey, changedHits);
                    for (var i = 0; i < changedMetas.Count; i++)
                        cache.ScannedSessionVersions[changedMetas[i].Id] = changedMetas[i].EditVersion;
                }
                if (unchangedHits != null) MergeHits(cache.HitsByKey, unchangedHits);
                foreach (var k in newUncheckedKeys) cache.CheckedKeys.Add(k);
                cache.LastStoreVersion = currentStoreVer;

                foreach (var key in unresolvedLegacyKeys)
                {
                    if (cache.HitsByKey.TryGetValue(key, out var list) && list.Count > 0)
                        resolvedHits[key] = [.. list];
                }
                return resolvedHits;
            }

            // Concurrent mutation occurred during scan: merge cached + newly observed hits without committing stale versions.
            foreach (var key in unresolvedLegacyKeys)
            {
                List<(string SessionId, string LineId)>? combined = null;
                if (cache.HitsByKey.TryGetValue(key, out var existing) && existing.Count > 0)
                    (combined ??= []).AddRange(existing);
                if (changedHits != null && changedHits.TryGetValue(key, out var ch))
                    (combined ??= []).AddRange(ch);
                if (unchangedHits != null && unchangedHits.TryGetValue(key, out var uch))
                    (combined ??= []).AddRange(uch);
                if (combined != null && combined.Count > 0)
                    resolvedHits[key] = combined;
            }
            return resolvedHits;
        }
    }

    private static Dictionary<string, List<(string SessionId, string LineId)>> ScanMetasForKeys(
        SessionStore store,
        List<SessionStore.TodoSessionMeta> metas,
        HashSet<string> targetKeys,
        out bool anyVersionChanged)
    {
        anyVersionChanged = false;
        var found = new Dictionary<string, List<(string SessionId, string LineId)>>(StringComparer.Ordinal);
        for (var mIdx = 0; mIdx < metas.Count; mIdx++)
        {
            var meta = metas[mIdx];
            if (store.GetEditVersion(meta.Id) != meta.EditVersion) anyVersionChanged = true;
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
                if (!targetKeys.Contains(qKey)) continue;
                if (!found.TryGetValue(qKey, out var bucket))
                {
                    bucket = [];
                    found[qKey] = bucket;
                }
                bucket.Add((meta.Id, line.Id));
            }
        }
        return found;
    }

    private static void PruneHitsBySessions(
        Dictionary<string, List<(string SessionId, string LineId)>> hitsByKey,
        HashSet<string> sessionIds,
        HashSet<string>? targetKeys = null)
    {
        List<string>? emptyKeys = null;
        if (targetKeys != null)
        {
            foreach (var key in targetKeys)
            {
                if (!hitsByKey.TryGetValue(key, out var list)) continue;
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    if (sessionIds.Contains(list[i].SessionId))
                        list.RemoveAt(i);
                }
                if (list.Count == 0) (emptyKeys ??= []).Add(key);
            }
        }
        else
        {
            foreach (var (key, list) in hitsByKey)
            {
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    if (sessionIds.Contains(list[i].SessionId))
                        list.RemoveAt(i);
                }
                if (list.Count == 0) (emptyKeys ??= []).Add(key);
            }
        }
        if (emptyKeys != null)
        {
            for (var i = 0; i < emptyKeys.Count; i++)
                hitsByKey.Remove(emptyKeys[i]);
        }
    }

    private static void MergeHits(
        Dictionary<string, List<(string SessionId, string LineId)>> target,
        Dictionary<string, List<(string SessionId, string LineId)>> source)
    {
        foreach (var (key, items) in source)
        {
            if (items.Count == 0) continue;
            if (!target.TryGetValue(key, out var list))
            {
                target[key] = [.. items];
            }
            else
            {
                for (var i = 0; i < items.Count; i++)
                    if (!list.Contains(items[i]))
                        list.Add(items[i]);
            }
        }
    }

    private static void TryBackfillActionQuotes(
        ResearchBook book,
        LinkedAction[] actions,
        Dictionary<string, LinkedAction>? actionsSnapshot,
        Dictionary<string, SessionStore.TodoSessionMeta> metaById,
        Dictionary<string, List<(string SessionId, string LineId)>> resolvedHits)
    {
        for (var i = 0; i < actions.Length; i++)
        {
            var action = actions[i];
            if (!string.IsNullOrEmpty(action.QuoteLineId)) continue;

            if (action.Sources.Length == 1)
            {
                var srcKey = action.Sources[0];
                if (action.QuoteLineIds?.ContainsKey(srcKey) == true) continue;
                if (!resolvedHits.TryGetValue(srcKey, out var hits) || hits.Count == 0) continue;
                if (hits.Count == 1)
                {
                    var lineId = hits[0].LineId;
                    if (string.IsNullOrEmpty(lineId)) continue;
                    try
                    {
                        var migrated = book.Confirm(
                            action.Id, action.Title, action.Owner, action.Due, action.State,
                            action.Sources, action.Updated, quoteLineId: lineId, expected: action);
                        actions[i] = migrated;
                        if (actionsSnapshot != null) actionsSnapshot[migrated.Id] = migrated;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException)
                    {
                        Log.Debug($"todo-migrate: QuoteLineId backfill skipped for {action.Id} ({ex.GetType().Name})");
                    }
                    continue;
                }
            }

            Dictionary<string, string>? nextMap = null;
            var changed = false;
            foreach (var srcKey in action.Sources)
            {
                if (string.IsNullOrEmpty(srcKey)) continue;
                if (action.QuoteLineIds?.ContainsKey(srcKey) == true) continue;
                if (!resolvedHits.TryGetValue(srcKey, out var hits) || hits.Count == 0) continue;
                var best = PickBestHitForBackfill(hits, metaById);
                if (string.IsNullOrEmpty(best.LineId)) continue;
                nextMap ??= action.QuoteLineIds != null
                    ? new Dictionary<string, string>(action.QuoteLineIds, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);
                nextMap[srcKey] = best.LineId;
                changed = true;
            }
            if (!changed || nextMap == null) continue;
            try
            {
                var migrated = book.Confirm(
                    action.Id, action.Title, action.Owner, action.Due, action.State,
                    action.Sources, action.Updated, quoteLineId: null, expected: action, quoteLineIds: nextMap);
                actions[i] = migrated;
                if (actionsSnapshot != null) actionsSnapshot[migrated.Id] = migrated;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException)
            {
                Log.Debug($"todo-migrate: QuoteLineIds backfill skipped for {action.Id} ({ex.GetType().Name})");
            }
        }
    }

    private static (string SessionId, string LineId) PickBestHitForBackfill(
        List<(string SessionId, string LineId)> hits,
        Dictionary<string, SessionStore.TodoSessionMeta> metaById)
    {
        var best = hits[0];
        metaById.TryGetValue(best.SessionId, out var bestMeta);
        for (var i = 1; i < hits.Count; i++)
        {
            var cur = hits[i];
            metaById.TryGetValue(cur.SessionId, out var curMeta);
            var bestArchived = bestMeta.Id == null || bestMeta.IsArchived;
            var curArchived = curMeta.Id == null || curMeta.IsArchived;
            if (!curArchived && bestArchived) { best = cur; bestMeta = curMeta; continue; }
            if (curArchived != bestArchived) continue;
            if (curMeta.StartedAt > bestMeta.StartedAt) { best = cur; bestMeta = curMeta; continue; }
            if (curMeta.StartedAt == bestMeta.StartedAt && string.CompareOrdinal(cur.LineId, best.LineId) < 0)
            {
                best = cur;
                bestMeta = curMeta;
            }
        }
        return best;
    }

    internal static Task MigrateLegacyQuotesAsync(SessionStore store, ResearchBook book, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            ResearchData data;
            try { data = book.Read(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                return;
            }
            if (data.Actions.Length == 0) return;

            var actions = (LinkedAction[])data.Actions.Clone();
            var neededKeys = new HashSet<string>(StringComparer.Ordinal);
            var neededLineIds = new HashSet<string>(StringComparer.Ordinal);
            CollectActionLookups(actions, null, neededKeys, neededLineIds);
            var allMetas = store.GetTodoMetadataSnapshots(includeArchived: true, includeNoteEvidence: true);
            var metaById = new Dictionary<string, SessionStore.TodoSessionMeta>(allMetas.Count, StringComparer.Ordinal);
            for (var i = 0; i < allMetas.Count; i++) metaById[allMetas[i].Id] = allMetas[i];
            var activeByKey = new Dictionary<string, List<ResolvedMetaEvidence>>(StringComparer.Ordinal);
            var archivedByKey = new Dictionary<string, List<ResolvedMetaEvidence>>(StringComparer.Ordinal);
            var byLineId = new Dictionary<string, List<(SessionStore.TodoSessionMeta Meta, Evidence Evidence, bool IsArchived)>>(StringComparer.Ordinal);
            IndexNotesEvidence(allMetas, neededKeys, activeByKey, archivedByKey);
            ct.ThrowIfCancellationRequested();
            ResolveQuoteLineIdsAndLegacy(
                store, book, data, actions, null, allMetas, metaById,
                neededKeys, neededLineIds, activeByKey, archivedByKey, byLineId,
                onlyNeedArchiveCheck: false);
        }, ct);

    private static void CollectActionLookups(
        LinkedAction[] actions,
        Dictionary<string, LinkedAction>? actionsSnapshot,
        HashSet<string> neededKeys,
        HashSet<string> neededLineIds)
    {
        foreach (var action in actions)
        {
            if (actionsSnapshot != null) actionsSnapshot[action.Id] = action;
            foreach (var key in action.Sources)
                if (!string.IsNullOrEmpty(key)) neededKeys.Add(key);
            if (!string.IsNullOrEmpty(action.QuoteLineId))
                neededLineIds.Add(action.QuoteLineId);
            if (action.QuoteLineIds != null)
                foreach (var lid in action.QuoteLineIds.Values)
                    if (!string.IsNullOrEmpty(lid)) neededLineIds.Add(lid);
        }
    }
}
