using System.Text;
using System.Text.Json;

namespace Flora.Sync;

public sealed partial class SyncEngine
{
    private readonly record struct MetadataCapture<TPayload>(
        Func<TPayload> GetPayload,
        string Hash,
        HashSet<string> Ids,
        Dictionary<string, DateTime> DeletedIds);

    private void RecordGlossaryDeletesFromEvent()
    {
        List<string>? newlyDeleted = null;
        var deletedAt = DateTime.UtcNow;
        var currentIds = glossary.ExportSnapshot().Terms.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        lock (localChangeGate)
        {
            foreach (var oldId in lastObservedGlossaryIds)
            {
                if (!currentIds.Contains(oldId) && pendingDeletedGlossary.TryAdd(oldId, deletedAt))
                    (newlyDeleted ??= []).Add(oldId);
            }
            foreach (var id in currentIds)
                pendingDeletedGlossary.Remove(id);
            lastObservedGlossaryIds = currentIds;
        }
        if (newlyDeleted != null)
            TryPersistMetadataDeletion(s => s.KnownGlossaryIds, s => s.DeletedGlossaryIds, newlyDeleted, deletedAt);
    }

    private void RecordVoiceDeletesFromEvent()
    {
        if (voices == null) return;
        List<string>? newlyDeleted = null;
        var deletedAt = DateTime.UtcNow;
        var currentIds = voices.ExportSnapshot().Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        lock (localChangeGate)
        {
            foreach (var oldId in lastObservedVoiceIds)
            {
                if (!currentIds.Contains(oldId) && pendingDeletedVoices.TryAdd(oldId, deletedAt))
                    (newlyDeleted ??= []).Add(oldId);
            }
            foreach (var id in currentIds)
                pendingDeletedVoices.Remove(id);
            lastObservedVoiceIds = currentIds;
        }
        if (newlyDeleted != null)
            TryPersistMetadataDeletion(s => s.KnownVoiceIds, s => s.DeletedVoiceIds, newlyDeleted, deletedAt);
    }

    private void TryPersistMetadataDeletion(
        Func<LocalSyncState, HashSet<string>> getKnown,
        Func<LocalSyncState, Dictionary<string, DateTime>> getDeleted,
        List<string> deletedIds,
        DateTime deletedAt)
    {
        lock (stateFileGate)
        {
            if (!File.Exists(statePath)) return;
            var state = LoadStateLocked();
            var known = getKnown(state);
            var deleted = getDeleted(state);
            var changed = false;
            foreach (var id in deletedIds)
            {
                if (!known.Contains(id) || deleted.ContainsKey(id)) continue;
                deleted[id] = deletedAt;
                changed = true;
            }
            if (changed) SaveStateLocked(state);
        }
    }

    private void RefreshObservedMetadataIds(
        HashSet<string> glIds,
        Dictionary<string, DateTime> glDeleted,
        HashSet<string> voiceIds,
        Dictionary<string, DateTime> voiceDeleted)
    {
        lock (localChangeGate)
        {
            lastObservedGlossaryIds = new HashSet<string>(glIds, StringComparer.Ordinal);
            foreach (var delId in glDeleted.Keys)
                pendingDeletedGlossary.Remove(delId);
            if (voices != null)
            {
                lastObservedVoiceIds = new HashSet<string>(voiceIds, StringComparer.Ordinal);
                foreach (var delId in voiceDeleted.Keys)
                    pendingDeletedVoices.Remove(delId);
            }
        }
    }

    private bool HasAnyPendingDelete(Dictionary<string, DateTime> pending, HashSet<string> knownIds)
    {
        lock (localChangeGate)
        {
            foreach (var id in pending.Keys)
                if (knownIds.Contains(id)) return true;
            return false;
        }
    }

    private static DateTime ResolveMetadataDiskTime(IReadOnlyList<PersistedFileStat>? files, DateTime? lastSyncAt, DateTime now)
    {
        long maxTicks = 0;
        if (files != null)
        {
            foreach (var f in files)
                if (f.Exists && f.LastWriteUtcTicks > maxTicks) maxTicks = f.LastWriteUtcTicks;
        }
        if (maxTicks > 0)
        {
            var clamped = Math.Min(maxTicks, now.Ticks);
            return new DateTime(clamped, DateTimeKind.Utc);
        }
        if (lastSyncAt is { } last)
        {
            var utc = last.Kind == DateTimeKind.Utc ? last : last.ToUniversalTime();
            return utc > now ? now : utc;
        }
        return now;
    }

    private MetadataCapture<SyncGlossaryPayload> CaptureGlossarySnapshot(
        LocalSyncState state,
        DateTime now,
        Dictionary<string, PersistedMetadataHash> metadataCacheEntries,
        out bool newlyDiscovered)
    {
        newlyDiscovered = false;
        var glDirty = Interlocked.Exchange(ref glossaryMemDirty, 0) != 0;
        var glFiles = !string.IsNullOrEmpty(glossaryFilePath)
            ? new List<PersistedFileStat> { ReadFileStat(glossaryFilePath), ReadFileStat(glossaryScopesPath) }
            : null;
        var glStamp = ComputeTombstoneStamp(state.KnownGlossaryIds, state.DeletedGlossaryIds);
        var glWriteUtc = ResolveMetadataDiskTime(glFiles, state.LastSyncAt, now);

        SyncGlossaryPayload BuildGlossaryPayload(out HashSet<string> ids, out Dictionary<string, DateTime> deleted, out bool discovered)
        {
            discovered = false;
            var (terms, scopes) = glossary.ExportSnapshot();
            ids = terms.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            deleted = new Dictionary<string, DateTime>(state.DeletedGlossaryIds, StringComparer.Ordinal);
            foreach (var oldId in state.KnownGlossaryIds)
            {
                if (!ids.Contains(oldId) && !deleted.ContainsKey(oldId))
                {
                    DateTime delAt;
                    lock (localChangeGate)
                        delAt = pendingDeletedGlossary.TryGetValue(oldId, out var recorded) ? recorded : glWriteUtc;
                    deleted[oldId] = delAt;
                    state.DeletedGlossaryIds[oldId] = delAt;
                    discovered = true;
                }
            }
            foreach (var id in ids)
            {
                deleted.Remove(id);
                if (state.DeletedGlossaryIds.Remove(id))
                    discovered = true;
                lock (localChangeGate) pendingDeletedGlossary.Remove(id);
            }
            return new SyncGlossaryPayload { Terms = terms, Scopes = scopes, DeletedIds = deleted };
        }

        if (!glDirty
            && !HasAnyPendingDelete(pendingDeletedGlossary, state.KnownGlossaryIds)
            && glFiles != null
            && !string.IsNullOrEmpty(state.KnownGlossaryHash)
            && state.MetadataHashCache.TryGetValue("glossary", out var cachedGl)
            && string.Equals(cachedGl.Sha256, state.KnownGlossaryHash, StringComparison.Ordinal)
            && string.Equals(cachedGl.ExtraStamp, glStamp, StringComparison.Ordinal)
            && FileStatListsMatch(cachedGl.Files, glFiles))
        {
            metadataCacheEntries["glossary"] = cachedGl;
            SyncGlossaryPayload? materializedGl = null;
            return new MetadataCapture<SyncGlossaryPayload>(
                () => materializedGl ??= BuildGlossaryPayload(out _, out _, out _),
                cachedGl.Sha256,
                new HashSet<string>(state.KnownGlossaryIds, StringComparer.Ordinal),
                new Dictionary<string, DateTime>(state.DeletedGlossaryIds, StringComparer.Ordinal));
        }

        var glPayload = BuildGlossaryPayload(out var glIds, out var glDeleted, out newlyDiscovered);
        var glHash = SyncCodec.Sha256Hex(SerializeMetadataBytes(glPayload));
        if (glFiles != null)
        {
            metadataCacheEntries["glossary"] = new PersistedMetadataHash
            {
                Files = glFiles,
                Sha256 = glHash,
                ExtraStamp = ComputeTombstoneStamp(glIds, glDeleted),
            };
        }
        return new MetadataCapture<SyncGlossaryPayload>(() => glPayload, glHash, glIds, glDeleted);
    }

    private MetadataCapture<SyncTemplatesPayload> CaptureTemplatesSnapshot(
        LocalSyncState state,
        DateTime now,
        Dictionary<string, PersistedMetadataHash> metadataCacheEntries,
        out bool newlyDiscovered)
    {
        newlyDiscovered = false;
        var customTemplates = getTemplates().Where(t => !t.BuiltIn).ToList();
        var tplFiles = new List<PersistedFileStat> { ReadFileStat(templatesFilePath) };
        var tplStamp = ComputeTemplatesStamp(customTemplates, state.KnownTemplateIds, state.DeletedTemplateIds);
        var tplWriteUtc = ResolveMetadataDiskTime(tplFiles, state.LastSyncAt, now);

        SyncTemplatesPayload BuildTemplatesPayload(out HashSet<string> ids, out Dictionary<string, DateTime> deleted, out bool discovered)
        {
            discovered = false;
            ids = customTemplates.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            deleted = new Dictionary<string, DateTime>(state.DeletedTemplateIds, StringComparer.Ordinal);
            foreach (var oldId in state.KnownTemplateIds)
            {
                if (!ids.Contains(oldId) && !deleted.ContainsKey(oldId))
                {
                    deleted[oldId] = tplWriteUtc;
                    state.DeletedTemplateIds[oldId] = tplWriteUtc;
                    discovered = true;
                }
            }
            foreach (var id in ids)
            {
                deleted.Remove(id);
                if (state.DeletedTemplateIds.Remove(id))
                    discovered = true;
            }
            return new SyncTemplatesPayload { Templates = customTemplates, DeletedIds = deleted };
        }

        if (!string.IsNullOrEmpty(state.KnownTemplatesHash)
            && state.MetadataHashCache.TryGetValue("templates", out var cachedTpl)
            && string.Equals(cachedTpl.Sha256, state.KnownTemplatesHash, StringComparison.Ordinal)
            && string.Equals(cachedTpl.ExtraStamp, tplStamp, StringComparison.Ordinal)
            && FileStatListsMatch(cachedTpl.Files, tplFiles))
        {
            metadataCacheEntries["templates"] = cachedTpl;
            SyncTemplatesPayload? materializedTpl = null;
            return new MetadataCapture<SyncTemplatesPayload>(
                () => materializedTpl ??= BuildTemplatesPayload(out _, out _, out _),
                cachedTpl.Sha256,
                new HashSet<string>(state.KnownTemplateIds, StringComparer.Ordinal),
                new Dictionary<string, DateTime>(state.DeletedTemplateIds, StringComparer.Ordinal));
        }

        var tplPayload = BuildTemplatesPayload(out var tplIds, out var tplDeleted, out newlyDiscovered);
        var tplHash = SyncCodec.Sha256Hex(SerializeMetadataBytes(tplPayload));
        metadataCacheEntries["templates"] = new PersistedMetadataHash
        {
            Files = tplFiles,
            Sha256 = tplHash,
            ExtraStamp = ComputeTemplatesStamp(customTemplates, tplIds, tplDeleted),
        };
        return new MetadataCapture<SyncTemplatesPayload>(() => tplPayload, tplHash, tplIds, tplDeleted);
    }

    private MetadataCapture<SyncOrganizationPayload> CaptureOrganizationSnapshot(
        LocalSyncState state,
        DateTime now,
        Dictionary<string, PersistedMetadataHash> metadataCacheEntries)
    {
        var orgDirty = Interlocked.Exchange(ref orgMemDirty, 0) != 0;
        var orgFiles = !string.IsNullOrEmpty(storeRootDir)
            ? new List<PersistedFileStat> { ReadFileStat(Path.Combine(storeRootDir, "organization.json")) }
            : null;
        var orgStamp = ComputeOrgExtraStamp(state.KnownGroupIds, state.DeletedGroupIds, state.KnownOrgSessions, state.ClearedOrgSessions);

        SyncOrganizationPayload BuildOrgPayload(
            out HashSet<string> gIds,
            out Dictionary<string, DateTime> gDeleted,
            out Dictionary<string, SyncOrganizationEntry> orgSessionsOut,
            out Dictionary<string, DateTime> orgClearedOut)
        {
            var (groups, orgEntries) = store.ExportOrganizationSnapshot();
            gIds = groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
            gDeleted = new Dictionary<string, DateTime>(state.DeletedGroupIds, StringComparer.Ordinal);
            var orgFileWriteUtc = ResolveMetadataDiskTime(orgFiles, state.LastSyncAt, now);
            foreach (var oldId in state.KnownGroupIds)
                if (!gIds.Contains(oldId) && !gDeleted.ContainsKey(oldId)) gDeleted[oldId] = orgFileWriteUtc;
            foreach (var id in gIds) gDeleted.Remove(id);

            orgSessionsOut = new Dictionary<string, SyncOrganizationEntry>(orgEntries.Count, StringComparer.Ordinal);
            foreach (var (sid, val) in orgEntries)
            {
                state.KnownOrgSessions.TryGetValue(sid, out var prev);
                var groupChanged = prev == null || !string.Equals(prev.GroupId, val.GroupId, StringComparison.Ordinal);
                var archiveChanged = prev == null || prev.Archived != val.Archived;
                var updatedAt = (groupChanged || archiveChanged) ? orgFileWriteUtc : (prev!.UpdatedAt ?? orgFileWriteUtc);
                var archivedAt = archiveChanged ? orgFileWriteUtc : (prev!.ArchivedAt ?? prev.UpdatedAt ?? orgFileWriteUtc);
                orgSessionsOut[sid] = new SyncOrganizationEntry
                {
                    GroupId = val.GroupId,
                    Archived = val.Archived,
                    UpdatedAt = updatedAt,
                    ArchivedAt = archivedAt,
                };
            }

            orgClearedOut = state.ClearedOrgSessions != null
                ? new Dictionary<string, DateTime>(state.ClearedOrgSessions, StringComparer.Ordinal)
                : new Dictionary<string, DateTime>(StringComparer.Ordinal);
            foreach (var knownSid in state.KnownOrgSessions.Keys)
            {
                if (!orgSessionsOut.ContainsKey(knownSid) && !orgClearedOut.ContainsKey(knownSid))
                    orgClearedOut[knownSid] = orgFileWriteUtc;
            }
            foreach (var (activeSid, entry) in orgSessionsOut)
            {
                if (orgClearedOut.TryGetValue(activeSid, out var clearedAt) && entry.UpdatedAt is { } u && u > clearedAt)
                    orgClearedOut.Remove(activeSid);
            }

            return new SyncOrganizationPayload
            {
                Groups = groups,
                Sessions = orgSessionsOut,
                DeletedGroupIds = gDeleted,
                ClearedSessions = orgClearedOut.Count > 0 ? orgClearedOut : null,
            };
        }

        if (!orgDirty
            && orgFiles != null
            && !string.IsNullOrEmpty(state.KnownOrgHash)
            && state.MetadataHashCache.TryGetValue("organization", out var cachedOrg)
            && string.Equals(cachedOrg.Sha256, state.KnownOrgHash, StringComparison.Ordinal)
            && string.Equals(cachedOrg.ExtraStamp, orgStamp, StringComparison.Ordinal)
            && FileStatListsMatch(cachedOrg.Files, orgFiles))
        {
            metadataCacheEntries["organization"] = cachedOrg;
            SyncOrganizationPayload? materializedOrg = null;
            return new MetadataCapture<SyncOrganizationPayload>(
                () => materializedOrg ??= BuildOrgPayload(out _, out _, out _, out _),
                cachedOrg.Sha256,
                new HashSet<string>(state.KnownGroupIds, StringComparer.Ordinal),
                new Dictionary<string, DateTime>(state.DeletedGroupIds, StringComparer.Ordinal));
        }

        var orgPayload = BuildOrgPayload(out var groupIds, out var groupDeleted, out var builtOrgSessions, out var builtOrgCleared);
        var orgHash = SyncCodec.Sha256Hex(SerializeMetadataBytes(orgPayload));
        if (orgFiles != null)
        {
            metadataCacheEntries["organization"] = new PersistedMetadataHash
            {
                Files = orgFiles,
                Sha256 = orgHash,
                ExtraStamp = ComputeOrgExtraStamp(groupIds, groupDeleted, builtOrgSessions, builtOrgCleared),
            };
        }
        return new MetadataCapture<SyncOrganizationPayload>(() => orgPayload, orgHash, groupIds, groupDeleted);
    }

    private MetadataCapture<SyncVoicesPayload> CaptureVoicesSnapshot(
        LocalSyncState state,
        DateTime now,
        Dictionary<string, PersistedMetadataHash> metadataCacheEntries,
        out bool newlyDiscovered)
    {
        newlyDiscovered = false;
        if (voices == null)
        {
            return new MetadataCapture<SyncVoicesPayload>(
                static () => new SyncVoicesPayload(),
                state.KnownVoicesHash ?? "",
                new HashSet<string>(state.KnownVoiceIds, StringComparer.Ordinal),
                new Dictionary<string, DateTime>(state.DeletedVoiceIds, StringComparer.Ordinal));
        }

        var voicesDirty = Interlocked.Exchange(ref voicesMemDirty, 0) != 0;
        var voicesFiles = !string.IsNullOrEmpty(voicesFilePath)
            ? new List<PersistedFileStat> { ReadFileStat(voicesFilePath) }
            : null;
        var voicesStamp = ComputeTombstoneStamp(state.KnownVoiceIds, state.DeletedVoiceIds);
        var voicesWriteUtc = ResolveMetadataDiskTime(voicesFiles, state.LastSyncAt, now);

        SyncVoicesPayload BuildVoicesPayload(out HashSet<string> ids, out Dictionary<string, DateTime> deleted, out bool discovered)
        {
            discovered = false;
            var voiceProfiles = voices.ExportSnapshot();
            ids = voiceProfiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            deleted = new Dictionary<string, DateTime>(state.DeletedVoiceIds, StringComparer.Ordinal);
            foreach (var oldId in state.KnownVoiceIds)
            {
                if (!ids.Contains(oldId) && !deleted.ContainsKey(oldId))
                {
                    DateTime delAt;
                    lock (localChangeGate)
                        delAt = pendingDeletedVoices.TryGetValue(oldId, out var recorded) ? recorded : voicesWriteUtc;
                    deleted[oldId] = delAt;
                    state.DeletedVoiceIds[oldId] = delAt;
                    discovered = true;
                }
            }
            foreach (var id in ids)
            {
                deleted.Remove(id);
                if (state.DeletedVoiceIds.Remove(id))
                    discovered = true;
                lock (localChangeGate) pendingDeletedVoices.Remove(id);
            }
            return new SyncVoicesPayload
            {
                Profiles = voiceProfiles.OrderBy(p => p.Id, StringComparer.Ordinal).ToList(),
                DeletedIds = deleted,
            };
        }

        if (!voicesDirty
            && !HasAnyPendingDelete(pendingDeletedVoices, state.KnownVoiceIds)
            && voicesFiles != null
            && !string.IsNullOrEmpty(state.KnownVoicesHash)
            && state.MetadataHashCache.TryGetValue("voices", out var cachedVoices)
            && string.Equals(cachedVoices.Sha256, state.KnownVoicesHash, StringComparison.Ordinal)
            && string.Equals(cachedVoices.ExtraStamp, voicesStamp, StringComparison.Ordinal)
            && FileStatListsMatch(cachedVoices.Files, voicesFiles))
        {
            metadataCacheEntries["voices"] = cachedVoices;
            SyncVoicesPayload? materializedVoices = null;
            return new MetadataCapture<SyncVoicesPayload>(
                () => materializedVoices ??= BuildVoicesPayload(out _, out _, out _),
                cachedVoices.Sha256,
                new HashSet<string>(state.KnownVoiceIds, StringComparer.Ordinal),
                new Dictionary<string, DateTime>(state.DeletedVoiceIds, StringComparer.Ordinal));
        }

        var voicesPayload = BuildVoicesPayload(out var voiceIds, out var voiceDeleted, out newlyDiscovered);
        var voicesHash = SyncCodec.Sha256Hex(SerializeMetadataBytes(voicesPayload));
        if (voicesFiles != null)
        {
            metadataCacheEntries["voices"] = new PersistedMetadataHash
            {
                Files = voicesFiles,
                Sha256 = voicesHash,
                ExtraStamp = ComputeTombstoneStamp(voiceIds, voiceDeleted),
            };
        }
        return new MetadataCapture<SyncVoicesPayload>(() => voicesPayload, voicesHash, voiceIds, voiceDeleted);
    }

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> Ids, Dictionary<string, DateTime> Deleted, Action? ApplyLocal, string? OldPath)> SyncTemplatesAsync(
        ISyncTransport transport,
        byte[]? key,
        bool requireEncrypted,
        LocalSnapshot local,
        SyncBlobRef? remoteRef,
        LocalSyncState state,
        DateTime now,
        bool forceReencrypt,
        Action<string> recordUpload,
        CancellationToken ct)
    {
        var localModified = !string.Equals(local.TemplatesHash, state.KnownTemplatesHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownTemplatesHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
            return (false, remoteRef, local.TemplatesHash, local.TemplateIds, local.DeletedTemplateIds, null, null);

        SyncTemplatesPayload? remotePayload = null;
        if (remoteExists)
        {
            var plain = await DownloadBlobPlainAsync(transport, remoteRef!.Path, remoteRef.Sha256, key, requireEncrypted, ct).ConfigureAwait(false);
            if (plain is { Length: > 0 })
                remotePayload = Deserialize<SyncTemplatesPayload>(plain);
        }

        var localTemplates = local.GetTemplates();
        var merged = MergeTemplates(localTemplates, remotePayload, localModified, remoteModified);
        var mergedBytes = JsonSerializer.SerializeToUtf8Bytes(merged, Json.Options);
        var mergedHash = SyncCodec.Sha256Hex(mergedBytes);

        Action? applyLocal = null;
        if (remotePayload != null && !string.Equals(mergedHash, local.TemplatesHash, StringComparison.Ordinal))
            applyLocal = () => applyTemplates(merged.Templates);

        var needsUpload = forceReencrypt || !remoteExists || !string.Equals(mergedHash, remoteRef!.Sha256, StringComparison.Ordinal);
        SyncBlobRef? finalRef = remoteRef;
        string? oldPath = null;
        if (needsUpload)
        {
            var path = MetaRemotePath("templates", mergedHash, key != null);
            await UploadBytesAsync(transport, path, mergedBytes, key, ct).ConfigureAwait(false);
            recordUpload(path);
            if (remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path) && !string.Equals(remoteRef.Path, path, StringComparison.Ordinal))
                oldPath = remoteRef.Path;
            finalRef = new SyncBlobRef { Path = path, UpdatedAt = now, Sha256 = mergedHash };
        }

        var finalIds = merged.Templates.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalIds, merged.DeletedIds, applyLocal, oldPath);
    }

    internal static SyncTemplatesPayload MergeTemplates(
        SyncTemplatesPayload local,
        SyncTemplatesPayload? remote,
        bool localModified,
        bool remoteModified)
    {
        if (remote == null) return local;

        var deleted = new Dictionary<string, DateTime>(local.DeletedIds, StringComparer.Ordinal);
        foreach (var (id, at) in remote.DeletedIds)
            if (!deleted.TryGetValue(id, out var existing) || at > existing) deleted[id] = at;

        var localMap = local.Templates.Where(t => !t.BuiltIn).ToDictionary(t => t.Id, StringComparer.Ordinal);
        var remoteMap = remote.Templates.Where(t => !t.BuiltIn).ToDictionary(t => t.Id, StringComparer.Ordinal);
        var merged = new List<NoteTemplate>();
        var mergedIds = new HashSet<string>(StringComparer.Ordinal);

        void AddUnique(NoteTemplate template)
        {
            if (mergedIds.Add(template.Id))
                merged.Add(template);
        }

        foreach (var id in localMap.Keys.Concat(remoteMap.Keys).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            if (deleted.ContainsKey(id)) continue;
            var hasL = localMap.TryGetValue(id, out var l);
            var hasR = remoteMap.TryGetValue(id, out var r);
            if (hasL && !hasR)
            {
                AddUnique(l!);
            }
            else if (!hasL && hasR)
            {
                AddUnique(r!);
            }
            else if (hasL && hasR)
            {
                if (TemplatesEqual(l!, r!))
                    AddUnique(r!);
                else if (localModified && !remoteModified)
                    AddUnique(l!);
                else if (!localModified && remoteModified)
                    AddUnique(r!);
                else
                {
                    AddUnique(r!);
                    var conflictId = $"conflict-{id}-{ShortTemplateHash(l!)}";
                    if (!deleted.ContainsKey(conflictId)
                        && !localMap.ContainsKey(conflictId)
                        && !remoteMap.ContainsKey(conflictId)
                        && !mergedIds.Contains(conflictId))
                    {
                        AddUnique(CloneTemplateAsConflictCopy(l!, conflictId));
                    }
                }
            }
        }

        merged.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return new SyncTemplatesPayload { Templates = merged, DeletedIds = deleted };
    }

    private static bool TemplatesEqual(NoteTemplate a, NoteTemplate b)
    {
        if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal)
            || !string.Equals(a.Category, b.Category, StringComparison.Ordinal)
            || !string.Equals(a.Description, b.Description, StringComparison.Ordinal)
            || !string.Equals(a.Focus, b.Focus, StringComparison.Ordinal)
            || a.Topics != b.Topics
            || a.Fishbone != b.Fishbone
            || a.Terms != b.Terms)
            return false;

        var sa = a.Sections ?? [];
        var sb = b.Sections ?? [];
        if (sa.Count != sb.Count) return false;
        for (var i = 0; i < sa.Count; i++)
        {
            var x = sa[i];
            var y = sb[i];
            if (!string.Equals(x.Key, y.Key, StringComparison.Ordinal)
                || !string.Equals(x.Title, y.Title, StringComparison.Ordinal)
                || !string.Equals(x.Instruction, y.Instruction, StringComparison.Ordinal)
                || !string.Equals(x.Style, y.Style, StringComparison.Ordinal)
                || x.Owner != y.Owner
                || x.Due != y.Due)
                return false;
        }
        return true;
    }

    private static string ShortTemplateHash(NoteTemplate t)
    {
        var sb = new StringBuilder(128);
        sb.Append(t.Name).Append('\u001F')
          .Append(t.Category).Append('\u001F')
          .Append(t.Description).Append('\u001F')
          .Append(t.Focus).Append('\u001F')
          .Append(t.Topics ? '1' : '0')
          .Append(t.Fishbone ? '1' : '0')
          .Append(t.Terms ? '1' : '0')
          .Append('\u001F');
        if (t.Sections != null)
        {
            foreach (var sec in t.Sections)
            {
                sb.Append(sec.Key).Append('\u001E')
                  .Append(sec.Title).Append('\u001E')
                  .Append(sec.Instruction).Append('\u001E')
                  .Append(sec.Style).Append('\u001E')
                  .Append(sec.Owner ? '1' : '0')
                  .Append(sec.Due ? '1' : '0')
                  .Append('\u001D');
            }
        }
        return SyncCodec.Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()))[..12];
    }

    private static NoteTemplate CloneTemplateAsConflictCopy(NoteTemplate src, string conflictId) => new()
    {
        Id = conflictId,
        Name = src.Name.EndsWith(" (冲突副本)", StringComparison.Ordinal) ? src.Name : $"{src.Name} (冲突副本)",
        Category = src.Category,
        Description = src.Description,
        Focus = src.Focus,
        Topics = src.Topics,
        Fishbone = src.Fishbone,
        Terms = src.Terms,
        Sections = (src.Sections ?? []).Select(s => s.Clone()).ToList(),
        BuiltIn = false,
    };

    internal static SyncVoicesPayload MergeVoices(
        SyncVoicesPayload local,
        SyncVoicesPayload? remote,
        bool localModified,
        bool remoteModified)
    {
        if (remote == null) return local;

        var deleted = new Dictionary<string, DateTime>(local.DeletedIds, StringComparer.Ordinal);
        foreach (var (id, at) in remote.DeletedIds)
            if (!deleted.TryGetValue(id, out var existing) || at > existing) deleted[id] = at;

        var localMap = local.Profiles.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var remoteMap = remote.Profiles.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var byId = new List<VoiceProfile>();

        foreach (var id in localMap.Keys.Concat(remoteMap.Keys).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            var hasDel = deleted.TryGetValue(id, out var delAt);
            var hasL = localMap.TryGetValue(id, out var l) && (!hasDel || l.UpdatedAt > delAt);
            var hasR = remoteMap.TryGetValue(id, out var r) && (!hasDel || r.UpdatedAt > delAt);
            if (!hasL && !hasR) continue;
            if (hasDel) deleted.Remove(id);

            if (hasL && !hasR) byId.Add(l!);
            else if (!hasL && hasR) byId.Add(r!);
            else if (hasL && hasR)
            {
                if (l!.UpdatedAt > r!.UpdatedAt) byId.Add(l);
                else if (r.UpdatedAt > l.UpdatedAt) byId.Add(r);
                else byId.Add(localModified && !remoteModified ? l : r);
            }
        }

        // Deduplicate profiles sharing the same name across devices, keeping the newer / more-sampled one.
        var deduped = new Dictionary<string, VoiceProfile>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var p in byId)
        {
            var key = p.Name.Trim();
            if (!deduped.TryGetValue(key, out var existing)
                || p.UpdatedAt > existing.UpdatedAt
                || (p.UpdatedAt == existing.UpdatedAt && p.Samples > existing.Samples))
            {
                deduped[key] = p;
            }
        }

        return new SyncVoicesPayload
        {
            Profiles = deduped.Values.OrderBy(p => p.Id, StringComparer.Ordinal).ToList(),
            DeletedIds = deleted,
        };
    }
}
