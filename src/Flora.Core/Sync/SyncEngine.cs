using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Flora.Sync;

/// Coordinates bidirectional incremental cloud sync for completed sessions, organization, glossary, and templates.
/// UI-free and thread-safe; raises <see cref="Changed"/> on worker threads so AppModel can hop to the UI thread.
public sealed class SyncEngine : IDisposable
{
    private const string ManifestPath = "manifest.dat";
    private const string E2eeHeaderPath = "meta/e2ee.json";
    private const string GlossaryPath = "meta/glossary.dat";
    private const string TemplatesPath = "meta/templates.dat";
    private const string OrgPath = "meta/organization.dat";
    private const string VoicesPath = "meta/voices.dat";
    private const int MaxConflictRetries = 3;
    private static readonly TimeSpan TombstoneRetention = TimeSpan.FromDays(90);

    private readonly Func<SyncSettings> getSettings;
    private readonly SessionStore store;
    private readonly Glossary glossary;
    private readonly Func<List<NoteTemplate>> getTemplates;
    private readonly Action<List<NoteTemplate>> applyTemplates;
    private readonly VoiceLibrary? voices;
    private readonly Func<SyncSettings, ISyncTransport> transportFactory;
    private readonly Func<string?> readPassword;
    private readonly Func<string?> readPassphrase;
    private readonly string statePath;

    private readonly SemaphoreSlim syncGate = new(1, 1);
    private readonly CancellationTokenSource disposeCts = new();
    private readonly object statusGate = new();
    private SyncStatus status = new(SyncState.Idle);
    private Timer? debounceTimer;
    private int gateUsers;
    private bool disposed;

    public event Action? Changed;

    public SyncStatus Status
    {
        get { lock (statusGate) return status; }
    }

    public SyncEngine(
        Func<SyncSettings> getSettings,
        SessionStore store,
        Glossary glossary,
        Func<List<NoteTemplate>> getTemplates,
        Action<List<NoteTemplate>> applyTemplates,
        Func<SyncSettings, ISyncTransport>? transportFactory = null,
        Func<string?>? readPassword = null,
        Func<string?>? readPassphrase = null,
        string? stateFilePath = null,
        VoiceLibrary? voices = null)
    {
        this.getSettings = getSettings;
        this.store = store;
        this.glossary = glossary;
        this.getTemplates = getTemplates;
        this.applyTemplates = applyTemplates;
        this.voices = voices;
        this.readPassword = readPassword ?? SyncSecrets.ReadPassword;
        this.readPassphrase = readPassphrase ?? SyncSecrets.ReadPassphrase;
        this.transportFactory = transportFactory ?? CreateWebDavTransport;
        statePath = stateFilePath ?? Path.Combine(Paths.Roaming, "sync-state.json");

        var initial = LoadState();
        if (initial.LastSyncAt is { } last)
            status = new(SyncState.Idle, LastSyncAt: last);
    }

    private ISyncTransport CreateDefaultTransport(SyncSettings cfg, string secret) =>
        cfg.BackendKind == SyncBackendKind.S3
            ? new S3Transport(
                cfg.NormalizedServerUrl(),
                cfg.Bucket.Trim(),
                cfg.EffectiveRegion(),
                cfg.NormalizedFolder(),
                cfg.Username.Trim(),
                secret,
                cfg.PathStyle)
            : new WebDavTransport(
                cfg.NormalizedServerUrl(),
                cfg.NormalizedFolder(),
                cfg.Username.Trim(),
                secret);

    private ISyncTransport CreateWebDavTransport(SyncSettings cfg) =>
        CreateDefaultTransport(cfg, readPassword() ?? "");

    /// Schedules a debounced background sync if cloud sync and auto-sync are enabled.
    public void RequestAutoSync(int delayMs = 3000)
    {
        if (Status.State == SyncState.Syncing) return;
        lock (statusGate)
        {
            if (disposed) return;
        }
        var cfg = getSettings();
        if (!cfg.Enabled || !cfg.AutoSync) return;
        if (!cfg.Validate(readPassword(), readPassphrase()).Ok) return;

        lock (statusGate)
        {
            if (disposed) return;
            debounceTimer ??= new Timer(_ => _ = RunDebouncedSyncAsync(), null, Timeout.Infinite, Timeout.Infinite);
            debounceTimer.Change(Math.Max(200, delayMs), Timeout.Infinite);
        }
    }

    private async Task RunDebouncedSyncAsync()
    {
        try
        {
            await SyncNowAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Debug($"sync: auto-sync callback failed ({ex.GetType().Name})");
        }
    }

    public async Task<SyncTestResult> TestConnectionAsync(SyncSettings cfg, string? password, string? passphrase, CancellationToken ct = default)
    {
        var validation = cfg.Validate(password, passphrase);
        if (!validation.Ok)
            return new(false, SyncFailure.NotConfigured, validation.Error.ToString());

        using var transport = transportFactory == CreateWebDavTransport
            ? CreateDefaultTransport(cfg, password!)
            : transportFactory(cfg);

        var conn = await transport.TestConnectionAsync(ct).ConfigureAwait(false);
        if (!conn.Ok) return conn;

        // Also validate E2EE compatibility against any existing remote header.
        try
        {
            var e2eeBlob = await transport.GetAsync(E2eeHeaderPath, null, ct).ConfigureAwait(false);
            if (e2eeBlob.Status == SyncBlobStatus.Ok && e2eeBlob.Data is { Length: > 0 })
            {
                var header = JsonSerializer.Deserialize<SyncE2eeHeader>(e2eeBlob.Data, Json.Options);
                if (header != null && !string.IsNullOrEmpty(header.Salt) && !string.IsNullOrEmpty(header.Check))
                {
                    if (!cfg.EncryptEnabled || string.IsNullOrWhiteSpace(passphrase))
                        return new(false, SyncFailure.PassphraseRequired);
                    var key = SyncCodec.DeriveKey(passphrase, Convert.FromBase64String(header.Salt));
                    if (!SyncCodec.VerifyKeyCheck(header.Check, key))
                        return new(false, SyncFailure.WrongPassphrase);
                }
            }
        }
        catch (SyncTransportException ex)
        {
            return new(false, ex.Failure, ex.Message);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return new(false, SyncFailure.CorruptData, ex.GetType().Name);
        }

        return new(true);
    }

    public async Task<SyncResult> SyncNowAsync(CancellationToken ct = default)
    {
        CancellationTokenSource? linkedCts = null;
        CancellationToken linkedToken;
        lock (statusGate)
        {
            if (disposed) return new(false, SyncFailure.NotConfigured, "Disposed");
            gateUsers++;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
            linkedToken = linkedCts.Token;
        }

        var acquired = false;
        try
        {
            var cfg = getSettings();
            if (!cfg.Enabled)
                return new(false, SyncFailure.NotConfigured);

            var password = readPassword();
            var passphrase = readPassphrase();
            var validation = cfg.Validate(password, passphrase);
            if (!validation.Ok)
            {
                var fail = new SyncResult(false, SyncFailure.NotConfigured, validation.Error.ToString());
                SetStatus(new(SyncState.Failed, Status.LastSyncAt, Status.LastSummary, fail.Failure, fail.Detail));
                return fail;
            }

            if (!await syncGate.WaitAsync(0, linkedToken).ConfigureAwait(false))
            {
                // Another sync is already running; wait for it to finish and return its status.
                await syncGate.WaitAsync(linkedToken).ConfigureAwait(false);
                syncGate.Release();
                var cur = Status;
                return new(cur.State == SyncState.Succeeded, cur.LastFailure, cur.LastDetail, cur.LastSummary);
            }
            acquired = true;

            SetStatus(new(SyncState.Syncing, Status.LastSyncAt, Status.LastSummary));
            store.Flush();

            using var transport = transportFactory(cfg);
            var result = await RunSyncCoreAsync(cfg, passphrase, transport, linkedToken).ConfigureAwait(false);
            if (result.Ok)
            {
                SetStatus(new(SyncState.Succeeded, DateTime.UtcNow, result.Summary, SyncFailure.None, null));
                Log.Debug($"sync: ok (up={result.Summary?.UploadedSessions}, down={result.Summary?.DownloadedSessions}, del={result.Summary?.DeletedSessions}, meta={result.Summary?.UpdatedMetadata}, 304={result.Summary?.SkippedNotModified})");
            }
            else
            {
                SetStatus(new(SyncState.Failed, Status.LastSyncAt, Status.LastSummary, result.Failure, result.Detail));
                Log.Debug($"sync: failed ({result.Failure})");
            }
            return result;
        }
        catch (SyncTransportException ex)
        {
            SetStatus(new(SyncState.Failed, Status.LastSyncAt, Status.LastSummary, ex.Failure, ex.Message));
            Log.Debug($"sync: transport error ({ex.Failure})");
            return new(false, ex.Failure, ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus(new(SyncState.Idle, Status.LastSyncAt, Status.LastSummary));
            throw;
        }
        catch (OperationCanceledException) when (disposeCts.IsCancellationRequested)
        {
            SetStatus(new(SyncState.Idle, Status.LastSyncAt, Status.LastSummary));
            return new(false, SyncFailure.NotConfigured, "Disposed");
        }
        catch (Exception ex)
        {
            SetStatus(new(SyncState.Failed, Status.LastSyncAt, Status.LastSummary, SyncFailure.ServerError, ex.GetType().Name));
            Log.Debug($"sync: unexpected error ({ex.GetType().Name})");
            return new(false, SyncFailure.ServerError, ex.GetType().Name);
        }
        finally
        {
            if (acquired) syncGate.Release();
            linkedCts?.Dispose();
            bool shouldDisposeGate = false;
            lock (statusGate)
            {
                gateUsers--;
                if (disposed && gateUsers == 0) shouldDisposeGate = true;
            }
            if (shouldDisposeGate)
            {
                syncGate.Dispose();
                disposeCts.Dispose();
            }
        }
    }

    private async Task<SyncResult> RunSyncCoreAsync(SyncSettings cfg, string? passphrase, ISyncTransport transport, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var state = LoadState();
        var fingerprint = $"{cfg.Preset}|{cfg.NormalizedServerUrl()}|{cfg.Bucket.Trim()}|{cfg.EffectiveRegion()}|{cfg.NormalizedFolder()}|{cfg.Username.Trim()}|{cfg.EncryptEnabled}";
        if (!string.Equals(state.RemoteFingerprint, fingerprint, StringComparison.Ordinal))
        {
            // Switched remote target or encryption mode: reset ETag/known tracking without deleting any local data.
            state = new LocalSyncState { RemoteFingerprint = fingerprint };
        }

        // 1. Resolve optional E2EE key and check remote encryption header.
        var key = await ResolveEncryptionKeyAsync(cfg, passphrase, transport, ct).ConfigureAwait(false);

        for (var attempt = 0; attempt < MaxConflictRetries; attempt++)
        {
            var local = CaptureLocalSnapshot(state, now);
            var hasLocalDiff = HasLocalChanges(local, state);

            // 2. Fetch remote manifest with conditional If-None-Match on first attempt.
            var etagToCheck = attempt == 0 ? state.LastManifestETag : null;
            var manifestBlob = await transport.GetAsync(ManifestPath, etagToCheck, ct).ConfigureAwait(false);

            if (manifestBlob.Status == SyncBlobStatus.NotModified && !hasLocalDiff)
            {
                state.LastSyncAt = now;
                SaveState(state);
                return new(true, Summary: new(0, 0, 0, false, true));
            }

            SyncManifest remoteManifest;
            string? remoteManifestETag = null;
            bool forceReencrypt = false;

            if (manifestBlob.Status == SyncBlobStatus.NotModified)
            {
                // Local has edits while remote is unchanged; pull full manifest so we can merge cleanly.
                manifestBlob = await transport.GetAsync(ManifestPath, null, ct).ConfigureAwait(false);
            }

            if (manifestBlob.Status == SyncBlobStatus.NotFound)
            {
                remoteManifest = new SyncManifest { Encrypted = key != null, UpdatedAt = now };
            }
            else if (manifestBlob.Status == SyncBlobStatus.Ok && manifestBlob.Data is { Length: > 0 })
            {
                var plainManifest = SyncCodec.Decode(manifestBlob.Data, key);
                remoteManifest = Deserialize<SyncManifest>(plainManifest);
                remoteManifestETag = manifestBlob.ETag;
                if (key != null && !remoteManifest.Encrypted)
                    forceReencrypt = true;
            }
            else
            {
                remoteManifest = new SyncManifest { Encrypted = key != null, UpdatedAt = now };
            }

            var nextManifest = new SyncManifest
            {
                Version = 1,
                UpdatedAt = now,
                Encrypted = key != null,
                Sessions = new(remoteManifest.Sessions, StringComparer.Ordinal),
                Glossary = remoteManifest.Glossary,
                Templates = remoteManifest.Templates,
                Organization = remoteManifest.Organization,
                Voices = remoteManifest.Voices,
            };

            var uploadedSessions = 0;
            var downloadedSessions = 0;
            var deletedSessions = 0;
            var manifestChanged = forceReencrypt || manifestBlob.Status == SyncBlobStatus.NotFound;
            var pendingRemoteDeletes = new List<string>();
            var pendingLocalCommits = new List<Action>();

            // 3. Reconcile completed sessions.
            var allSessionIds = local.Sessions.Keys
                .Concat(local.DeletedSessions.Keys)
                .Concat(remoteManifest.Sessions.Keys)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            foreach (var id in allSessionIds)
            {
                if (id == store.LiveId) continue;

                local.Sessions.TryGetValue(id, out var locItem);
                local.DeletedSessions.TryGetValue(id, out var locDeletedAt);
                var isLocallyDeleted = local.DeletedSessions.ContainsKey(id) && locItem == null;
                remoteManifest.Sessions.TryGetValue(id, out var remEntry);
                state.KnownSessions.TryGetValue(id, out var known);

                var localModified = locItem != null && (known == null || !string.Equals(locItem.Sha256, known.Sha256, StringComparison.Ordinal));
                var remoteExists = remEntry != null && !remEntry.Deleted;
                var remoteDeleted = remEntry != null && remEntry.Deleted;
                var remoteModified = remoteExists && (known == null || !string.Equals(remEntry!.Sha256, known.Sha256, StringComparison.Ordinal));

                if (remoteExists && !string.IsNullOrEmpty(remEntry!.Path))
                    SyncPathValidator.ValidateRelativePath(remEntry.Path);

                if (isLocallyDeleted)
                {
                    if (remoteExists && remEntry!.UpdatedAt <= locDeletedAt.AddSeconds(2))
                    {
                        if (!string.IsNullOrEmpty(remEntry.Path))
                            pendingRemoteDeletes.Add(remEntry.Path);
                        nextManifest.Sessions[id] = new SyncSessionEntry
                        {
                            Id = id,
                            Path = remEntry.Path,
                            UpdatedAt = locDeletedAt,
                            Sha256 = "",
                            Deleted = true,
                        };
                        manifestChanged = true;
                        deletedSessions++;
                    }
                    else if (remoteExists && remEntry!.UpdatedAt > locDeletedAt.AddSeconds(2))
                    {
                        // Remote was modified more recently than local delete: restore remote version.
                        var pulled = await DownloadSessionAsync(transport, remEntry.Path, key, ct).ConfigureAwait(false);
                        if (pulled != null && CanUpsertSynced(pulled))
                        {
                            var pulledMeta = ComputeSessionMeta(pulled, remEntry.UpdatedAt);
                            pendingLocalCommits.Add(() => store.UpsertSynced(pulled));
                            local.DeletedSessions.Remove(id);
                            local.Sessions[id] = pulledMeta;
                            downloadedSessions++;
                        }
                    }
                    else if (remEntry == null)
                    {
                        nextManifest.Sessions[id] = new SyncSessionEntry
                        {
                            Id = id,
                            Path = "",
                            UpdatedAt = locDeletedAt,
                            Sha256 = "",
                            Deleted = true,
                        };
                        manifestChanged = true;
                    }
                    continue;
                }

                if (remoteDeleted)
                {
                    if (locItem != null)
                    {
                        if (localModified && locItem.UpdatedAt > remEntry!.UpdatedAt.AddSeconds(2))
                        {
                            // Local was edited after remote delete: re-upload lazily.
                            var loaded = LoadSerializedSession(id, locItem.UpdatedAt);
                            if (loaded == null) continue;
                            var path = SessionRemotePath(loaded.Session);
                            await UploadBytesAsync(transport, path, loaded.Bytes, key, ct).ConfigureAwait(false);
                            local.Sessions[id] = new LocalSessionMeta(id, loaded.Sha256, loaded.UpdatedAt);
                            nextManifest.Sessions[id] = new SyncSessionEntry
                            {
                                Id = id,
                                Path = path,
                                UpdatedAt = loaded.UpdatedAt,
                                Sha256 = loaded.Sha256,
                                Deleted = false,
                            };
                            manifestChanged = true;
                            uploadedSessions++;
                        }
                        else if (store.LiveId != id && store.Get(id) != null)
                        {
                            var deleteId = id;
                            pendingLocalCommits.Add(() => store.DeleteSynced(deleteId));
                            local.Sessions.Remove(id);
                            local.DeletedSessions[id] = remEntry!.UpdatedAt;
                            deletedSessions++;
                        }
                    }
                    continue;
                }

                if (locItem != null && !remoteExists)
                {
                    // New local session -> upload lazily.
                    var loaded = LoadSerializedSession(id, locItem.UpdatedAt);
                    if (loaded == null) continue;
                    var path = SessionRemotePath(loaded.Session);
                    await UploadBytesAsync(transport, path, loaded.Bytes, key, ct).ConfigureAwait(false);
                    local.Sessions[id] = new LocalSessionMeta(id, loaded.Sha256, loaded.UpdatedAt);
                    nextManifest.Sessions[id] = new SyncSessionEntry
                    {
                        Id = id,
                        Path = path,
                        UpdatedAt = loaded.UpdatedAt,
                        Sha256 = loaded.Sha256,
                        Deleted = false,
                    };
                    manifestChanged = true;
                    uploadedSessions++;
                }
                else if (locItem == null && remoteExists)
                {
                    // New remote session -> download.
                    var pulled = await DownloadSessionAsync(transport, remEntry!.Path, key, ct).ConfigureAwait(false);
                    if (pulled != null && CanUpsertSynced(pulled))
                    {
                        var pulledMeta = ComputeSessionMeta(pulled, remEntry.UpdatedAt);
                        pendingLocalCommits.Add(() => store.UpsertSynced(pulled));
                        local.Sessions[id] = pulledMeta;
                        downloadedSessions++;
                    }
                }
                else if (locItem != null && remoteExists)
                {
                    if (string.Equals(locItem.Sha256, remEntry!.Sha256, StringComparison.Ordinal))
                    {
                        if (forceReencrypt)
                        {
                            var loaded = LoadSerializedSession(id, locItem.UpdatedAt);
                            if (loaded == null) continue;
                            var path = string.IsNullOrEmpty(remEntry.Path) ? SessionRemotePath(loaded.Session) : remEntry.Path;
                            await UploadBytesAsync(transport, path, loaded.Bytes, key, ct).ConfigureAwait(false);
                            local.Sessions[id] = new LocalSessionMeta(id, loaded.Sha256, now);
                            nextManifest.Sessions[id] = new SyncSessionEntry
                            {
                                Id = id,
                                Path = path,
                                UpdatedAt = now,
                                Sha256 = loaded.Sha256,
                                Deleted = false,
                            };
                            manifestChanged = true;
                        }
                        continue;
                    }

                    if (localModified && !remoteModified)
                    {
                        var loaded = LoadSerializedSession(id, locItem.UpdatedAt);
                        if (loaded == null) continue;
                        var path = string.IsNullOrEmpty(remEntry.Path) ? SessionRemotePath(loaded.Session) : remEntry.Path;
                        await UploadBytesAsync(transport, path, loaded.Bytes, key, ct).ConfigureAwait(false);
                        local.Sessions[id] = new LocalSessionMeta(id, loaded.Sha256, now);
                        nextManifest.Sessions[id] = new SyncSessionEntry
                        {
                            Id = id,
                            Path = path,
                            UpdatedAt = now,
                            Sha256 = loaded.Sha256,
                            Deleted = false,
                        };
                        manifestChanged = true;
                        uploadedSessions++;
                    }
                    else
                    {
                        // Merge conflicts, or propagate an explicit local voiceprint deletion even
                        // when a legacy device changed only the remote session.
                        var pulled = await DownloadSessionAsync(transport, remEntry.Path, key, ct).ConfigureAwait(false);
                        if (pulled != null)
                        {
                            Session merged;
                            if (localModified)
                            {
                                var localSnap = store.Snapshot(id);
                                merged = localSnap != null
                                    ? MergeSessions(localSnap, pulled, locItem.UpdatedAt >= remEntry.UpdatedAt)
                                    : pulled;
                            }
                            else
                            {
                                merged = pulled;
                            }
                            if (!CanUpsertSynced(merged)) continue;
                            var restoreDeletion = store.Get(id)?.VoiceVectors is { Count: 0 } &&
                                merged.VoiceVectors is not { Count: 0 };
                            if (restoreDeletion) merged.VoiceVectors = new();
                            if (!localModified && !restoreDeletion)
                            {
                                var pulledMeta = ComputeSessionMeta(merged, remEntry.UpdatedAt);
                                pendingLocalCommits.Add(() => store.UpsertSynced(merged));
                                local.Sessions[id] = pulledMeta;
                                downloadedSessions++;
                                continue;
                            }
                            var mergedItem = SerializeSession(merged, now);
                            pendingLocalCommits.Add(() => store.UpsertSynced(merged));
                            local.Sessions[id] = new LocalSessionMeta(id, mergedItem.Sha256, now);
                            var path = string.IsNullOrEmpty(remEntry.Path) ? SessionRemotePath(merged) : remEntry.Path;
                            await UploadBytesAsync(transport, path, mergedItem.Bytes, key, ct).ConfigureAwait(false);
                            nextManifest.Sessions[id] = new SyncSessionEntry
                            {
                                Id = id,
                                Path = path,
                                UpdatedAt = now,
                                Sha256 = mergedItem.Sha256,
                                Deleted = false,
                            };
                            manifestChanged = true;
                            uploadedSessions++;
                        }
                    }
                }
            }

            // Prune expired tombstones (>90 days).
            foreach (var stale in nextManifest.Sessions.Values.Where(v => v.Deleted && now - v.UpdatedAt > TombstoneRetention).Select(v => v.Id).ToList())
            {
                nextManifest.Sessions.Remove(stale);
                manifestChanged = true;
            }

            // 4. Reconcile glossary, custom templates, and session organization (stage local writes until manifest commit).
            var metaUpdated = false;
            var (glChanged, glRef, glHash, glIds, glDeleted, glApply) = await SyncGlossaryAsync(transport, key, local, remoteManifest.Glossary, state, now, forceReencrypt, ct).ConfigureAwait(false);
            if (glApply != null) pendingLocalCommits.Add(glApply);
            if (glChanged) { nextManifest.Glossary = glRef; manifestChanged = true; metaUpdated = true; }
            else if (glRef != null) nextManifest.Glossary = glRef;

            var (tplChanged, tplRef, tplHash, tplIds, tplDeleted, tplApply) = await SyncTemplatesAsync(transport, key, local, remoteManifest.Templates, state, now, forceReencrypt, ct).ConfigureAwait(false);
            if (tplApply != null) pendingLocalCommits.Add(tplApply);
            if (tplChanged) { nextManifest.Templates = tplRef; manifestChanged = true; metaUpdated = true; }
            else if (tplRef != null) nextManifest.Templates = tplRef;

            var (orgChanged, orgRef, orgHash, orgGroupIds, orgDeletedGroups, orgApply) = await SyncOrganizationAsync(transport, key, local, remoteManifest.Organization, state, now, forceReencrypt, ct).ConfigureAwait(false);
            if (orgApply != null) pendingLocalCommits.Add(orgApply);
            if (orgChanged) { nextManifest.Organization = orgRef; manifestChanged = true; metaUpdated = true; }
            else if (orgRef != null) nextManifest.Organization = orgRef;

            var (voicesChanged, voicesRef, voicesHash, voiceIds, deletedVoiceIds, voicesApply) = voices != null
                ? await SyncVoicesAsync(transport, key, local, remoteManifest.Voices, state, now, forceReencrypt, ct).ConfigureAwait(false)
                : (false, remoteManifest.Voices, state.KnownVoicesHash ?? "", state.KnownVoiceIds, state.DeletedVoiceIds, (Action?)null);
            if (voicesApply != null) pendingLocalCommits.Add(voicesApply);
            if (voicesChanged) { nextManifest.Voices = voicesRef; manifestChanged = true; metaUpdated = true; }
            else if (voicesRef != null) nextManifest.Voices = voicesRef;

            // 5. Commit updated manifest with optimistic lock (If-Match).
            string? finalETag = remoteManifestETag;
            if (manifestChanged)
            {
                var encodedManifest = SyncCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(nextManifest, Json.Options), key);
                var put = await transport.PutAsync(ManifestPath, encodedManifest, "application/octet-stream", remoteManifestETag, ct).ConfigureAwait(false);
                if (put.Status == SyncPutStatus.PreconditionFailed)
                {
                    Log.Debug($"sync: manifest 412 conflict, retrying ({attempt + 1}/{MaxConflictRetries})");
                    continue;
                }
                finalETag = put.ETag;
                if (string.IsNullOrEmpty(finalETag))
                {
                    // Nutstore PUT does not return ETag header; read fresh ETag on next sync or leave null.
                    var check = await transport.GetAsync(ManifestPath, null, ct).ConfigureAwait(false);
                    finalETag = check.ETag;
                }
            }

            // 6. Manifest commit succeeded: apply staged local mutations and execute deferred remote deletes.
            foreach (var commit in pendingLocalCommits)
                commit();

            foreach (var remoteDeletePath in pendingRemoteDeletes)
            {
                try
                {
                    await transport.DeleteAsync(remoteDeletePath, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Debug($"sync: deferred delete failed ({ex.GetType().Name})");
                }
            }

            // 7. Persist updated local sync state.
            state.RemoteFingerprint = fingerprint;
            state.LastManifestETag = finalETag;
            state.LastSyncAt = now;
            state.KnownSessions = local.Sessions.ToDictionary(
                kv => kv.Key,
                kv => new LocalSyncItem { Sha256 = kv.Value.Sha256, UpdatedAt = kv.Value.UpdatedAt },
                StringComparer.Ordinal);
            state.DeletedSessions = PruneTombstones(local.DeletedSessions, now);

            state.KnownGlossaryHash = glHash;
            state.KnownGlossaryIds = glIds;
            state.DeletedGlossaryIds = PruneTombstones(glDeleted, now);

            state.KnownTemplatesHash = tplHash;
            state.KnownTemplateIds = tplIds;
            state.DeletedTemplateIds = PruneTombstones(tplDeleted, now);

            state.KnownOrgHash = orgHash;
            state.KnownGroupIds = orgGroupIds;
            state.DeletedGroupIds = PruneTombstones(orgDeletedGroups, now);

            if (voices != null)
            {
                state.KnownVoicesHash = voicesHash;
                state.KnownVoiceIds = voiceIds;
                state.DeletedVoiceIds = PruneTombstones(deletedVoiceIds, now);
            }

            SaveState(state);
            return new(true, Summary: new(uploadedSessions, downloadedSessions, deletedSessions, metaUpdated, false));
        }

        return new(false, SyncFailure.ConflictRetryExhausted, "Manifest conflict persisted after retries.");
    }

    private static byte[] ResolveExistingE2eeHeader(SyncSettings cfg, string? passphrase, byte[] headerBytes)
    {
        var header = Deserialize<SyncE2eeHeader>(headerBytes);
        if (string.IsNullOrEmpty(header.Salt) || string.IsNullOrEmpty(header.Check))
            throw new SyncTransportException(SyncFailure.CorruptData, "Invalid E2EE header.");
        if (!cfg.EncryptEnabled || string.IsNullOrWhiteSpace(passphrase))
            throw new SyncTransportException(SyncFailure.PassphraseRequired, "Remote sync folder is encrypted.");
        byte[] salt;
        try { salt = Convert.FromBase64String(header.Salt); }
        catch (FormatException ex) { throw new SyncTransportException(SyncFailure.CorruptData, "Invalid E2EE salt encoding.", inner: ex); }
        var key = SyncCodec.DeriveKey(passphrase, salt);
        if (!SyncCodec.VerifyKeyCheck(header.Check, key))
            throw new SyncTransportException(SyncFailure.WrongPassphrase, "Wrong E2EE passphrase.");
        return key;
    }

    private async Task<byte[]?> ResolveEncryptionKeyAsync(SyncSettings cfg, string? passphrase, ISyncTransport transport, CancellationToken ct)
    {
        var headerBlob = await transport.GetAsync(E2eeHeaderPath, null, ct).ConfigureAwait(false);
        if (headerBlob.Status == SyncBlobStatus.Ok && headerBlob.Data is { Length: > 0 })
            return ResolveExistingE2eeHeader(cfg, passphrase, headerBlob.Data);

        if (!cfg.EncryptEnabled) return null;
        if (string.IsNullOrWhiteSpace(passphrase))
            throw new SyncTransportException(SyncFailure.PassphraseRequired, "E2EE passphrase is empty.");

        var newSalt = SyncCodec.GenerateSalt();
        var newKey = SyncCodec.DeriveKey(passphrase, newSalt);
        var newHeader = new SyncE2eeHeader
        {
            Version = 1,
            Salt = Convert.ToBase64String(newSalt),
            Check = SyncCodec.CreateKeyCheck(newKey),
        };
        var headerBytes = JsonSerializer.SerializeToUtf8Bytes(newHeader, Json.Options);
        var put = await transport.PutIfAbsentAsync(E2eeHeaderPath, headerBytes, "application/json", ct).ConfigureAwait(false);
        if (put.Status == SyncPutStatus.PreconditionFailed)
        {
            // Another device initialized E2EE concurrently: re-read and adopt the winning header.
            var winningBlob = await transport.GetAsync(E2eeHeaderPath, null, ct).ConfigureAwait(false);
            if (winningBlob.Status == SyncBlobStatus.Ok && winningBlob.Data is { Length: > 0 })
                return ResolveExistingE2eeHeader(cfg, passphrase, winningBlob.Data);
            throw new SyncTransportException(SyncFailure.ConflictRetryExhausted, "Concurrent E2EE header initialization conflict.");
        }
        return newKey;
    }

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> Ids, Dictionary<string, DateTime> Deleted, Action? ApplyLocal)> SyncGlossaryAsync(
        ISyncTransport transport,
        byte[]? key,
        LocalSnapshot local,
        SyncBlobRef? remoteRef,
        LocalSyncState state,
        DateTime now,
        bool forceReencrypt,
        CancellationToken ct)
    {
        var localModified = !string.Equals(local.GlossaryHash, state.KnownGlossaryHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownGlossaryHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
            return (false, remoteRef, local.GlossaryHash, local.GlossaryIds, local.DeletedGlossaryIds, null);

        SyncGlossaryPayload? remotePayload = null;
        if (remoteExists)
        {
            SyncPathValidator.ValidateRelativePath(remoteRef!.Path);
            var blob = await transport.GetAsync(remoteRef.Path, null, ct).ConfigureAwait(false);
            if (blob.Status == SyncBlobStatus.Ok && blob.Data is { Length: > 0 })
                remotePayload = Deserialize<SyncGlossaryPayload>(SyncCodec.Decode(blob.Data, key));
        }

        var merged = MergeGlossary(local.Glossary, remotePayload, localModified, remoteModified);
        var mergedBytes = JsonSerializer.SerializeToUtf8Bytes(merged, Json.Options);
        var mergedHash = SyncCodec.Sha256Hex(mergedBytes);

        Action? applyLocal = null;
        if (remotePayload != null && !string.Equals(mergedHash, local.GlossaryHash, StringComparison.Ordinal))
            applyLocal = () => glossary.ApplySynced(merged.Terms, merged.Scopes);

        var needsUpload = forceReencrypt || !remoteExists || !string.Equals(mergedHash, remoteRef!.Sha256, StringComparison.Ordinal);
        SyncBlobRef? finalRef = remoteRef;
        if (needsUpload)
        {
            await UploadBytesAsync(transport, GlossaryPath, mergedBytes, key, ct).ConfigureAwait(false);
            finalRef = new SyncBlobRef { Path = GlossaryPath, UpdatedAt = now, Sha256 = mergedHash };
        }

        var finalIds = merged.Terms.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalIds, merged.DeletedIds, applyLocal);
    }

    private static SyncGlossaryPayload MergeGlossary(
        SyncGlossaryPayload local,
        SyncGlossaryPayload? remote,
        bool localModified,
        bool remoteModified)
    {
        if (remote == null) return local;

        var deleted = new Dictionary<string, DateTime>(local.DeletedIds, StringComparer.Ordinal);
        foreach (var (id, at) in remote.DeletedIds)
            if (!deleted.TryGetValue(id, out var existing) || at > existing) deleted[id] = at;

        var byId = new Dictionary<string, GlossaryTerm>(StringComparer.Ordinal);
        var localMap = local.Terms.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var remoteMap = remote.Terms.ToDictionary(t => t.Id, StringComparer.Ordinal);

        foreach (var id in localMap.Keys.Concat(remoteMap.Keys).Distinct(StringComparer.Ordinal))
        {
            if (deleted.ContainsKey(id)) continue;
            var hasL = localMap.TryGetValue(id, out var l);
            var hasR = remoteMap.TryGetValue(id, out var r);
            if (hasL && !hasR) byId[id] = l!.Clone();
            else if (!hasL && hasR) byId[id] = r!.Clone();
            else if (hasL && hasR)
            {
                var winner = (localModified && !remoteModified ? l! : r!).Clone();
                var other = localModified && !remoteModified ? r! : l!;
                winner.Misheard = winner.Misheard.Concat(other.Misheard).Distinct(StringComparer.Ordinal).ToList();
                foreach (var (lang, tr) in other.Translations)
                    winner.Translations.TryAdd(lang, tr);
                if (string.IsNullOrEmpty(winner.Note)) winner.Note = other.Note;
                byId[id] = winner;
            }
        }

        // Deduplicate terms created independently on two devices with identical Text.
        var deduped = new List<GlossaryTerm>();
        var byText = new Dictionary<string, GlossaryTerm>(StringComparer.Ordinal);
        foreach (var term in byId.Values.OrderBy(t => t.Id, StringComparer.Ordinal))
        {
            if (byText.TryGetValue(term.Text, out var existing))
            {
                existing.Misheard = existing.Misheard.Concat(term.Misheard).Distinct(StringComparer.Ordinal).ToList();
                foreach (var (lang, tr) in term.Translations) existing.Translations.TryAdd(lang, tr);
                if (string.IsNullOrEmpty(existing.Note)) existing.Note = term.Note;
            }
            else
            {
                byText[term.Text] = term;
                deduped.Add(term);
            }
        }

        var mergedScopes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (g, list) in remote.Scopes) mergedScopes[g] = list.Distinct(StringComparer.Ordinal).ToList();
        foreach (var (g, list) in local.Scopes)
        {
            if (mergedScopes.TryGetValue(g, out var existing))
                mergedScopes[g] = existing.Concat(list).Distinct(StringComparer.Ordinal).ToList();
            else
                mergedScopes[g] = list.Distinct(StringComparer.Ordinal).ToList();
        }
        var activeGroups = deduped.Select(t => t.Group).ToHashSet(StringComparer.Ordinal);
        foreach (var g in mergedScopes.Keys.Where(g => !activeGroups.Contains(g)).ToList())
            mergedScopes.Remove(g);

        return new SyncGlossaryPayload { Terms = deduped, Scopes = mergedScopes, DeletedIds = deleted };
    }

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> Ids, Dictionary<string, DateTime> Deleted, Action? ApplyLocal)> SyncTemplatesAsync(
        ISyncTransport transport,
        byte[]? key,
        LocalSnapshot local,
        SyncBlobRef? remoteRef,
        LocalSyncState state,
        DateTime now,
        bool forceReencrypt,
        CancellationToken ct)
    {
        var localModified = !string.Equals(local.TemplatesHash, state.KnownTemplatesHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownTemplatesHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
            return (false, remoteRef, local.TemplatesHash, local.TemplateIds, local.DeletedTemplateIds, null);

        SyncTemplatesPayload? remotePayload = null;
        if (remoteExists)
        {
            SyncPathValidator.ValidateRelativePath(remoteRef!.Path);
            var blob = await transport.GetAsync(remoteRef.Path, null, ct).ConfigureAwait(false);
            if (blob.Status == SyncBlobStatus.Ok && blob.Data is { Length: > 0 })
                remotePayload = Deserialize<SyncTemplatesPayload>(SyncCodec.Decode(blob.Data, key));
        }

        var merged = MergeTemplates(local.Templates, remotePayload, localModified, remoteModified);
        var mergedBytes = JsonSerializer.SerializeToUtf8Bytes(merged, Json.Options);
        var mergedHash = SyncCodec.Sha256Hex(mergedBytes);

        Action? applyLocal = null;
        if (remotePayload != null && !string.Equals(mergedHash, local.TemplatesHash, StringComparison.Ordinal))
            applyLocal = () => applyTemplates(merged.Templates);

        var needsUpload = forceReencrypt || !remoteExists || !string.Equals(mergedHash, remoteRef!.Sha256, StringComparison.Ordinal);
        SyncBlobRef? finalRef = remoteRef;
        if (needsUpload)
        {
            await UploadBytesAsync(transport, TemplatesPath, mergedBytes, key, ct).ConfigureAwait(false);
            finalRef = new SyncBlobRef { Path = TemplatesPath, UpdatedAt = now, Sha256 = mergedHash };
        }

        var finalIds = merged.Templates.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalIds, merged.DeletedIds, applyLocal);
    }

    private static SyncTemplatesPayload MergeTemplates(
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

        foreach (var id in localMap.Keys.Concat(remoteMap.Keys).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            if (deleted.ContainsKey(id)) continue;
            var hasL = localMap.TryGetValue(id, out var l);
            var hasR = remoteMap.TryGetValue(id, out var r);
            if (hasL && !hasR) merged.Add(l!);
            else if (!hasL && hasR) merged.Add(r!);
            else if (hasL && hasR) merged.Add(localModified && !remoteModified ? l! : r!);
        }

        return new SyncTemplatesPayload { Templates = merged, DeletedIds = deleted };
    }

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> GroupIds, Dictionary<string, DateTime> DeletedGroups, Action? ApplyLocal)> SyncOrganizationAsync(
        ISyncTransport transport,
        byte[]? key,
        LocalSnapshot local,
        SyncBlobRef? remoteRef,
        LocalSyncState state,
        DateTime now,
        bool forceReencrypt,
        CancellationToken ct)
    {
        var localModified = !string.Equals(local.OrgHash, state.KnownOrgHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownOrgHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
            return (false, remoteRef, local.OrgHash, local.GroupIds, local.DeletedGroupIds, null);

        SyncOrganizationPayload? remotePayload = null;
        if (remoteExists)
        {
            SyncPathValidator.ValidateRelativePath(remoteRef!.Path);
            var blob = await transport.GetAsync(remoteRef.Path, null, ct).ConfigureAwait(false);
            if (blob.Status == SyncBlobStatus.Ok && blob.Data is { Length: > 0 })
                remotePayload = Deserialize<SyncOrganizationPayload>(SyncCodec.Decode(blob.Data, key));
        }

        var merged = MergeOrganization(local.Organization, remotePayload, localModified, remoteModified);
        var mergedBytes = JsonSerializer.SerializeToUtf8Bytes(merged, Json.Options);
        var mergedHash = SyncCodec.Sha256Hex(mergedBytes);

        Action? applyLocal = null;
        if (remotePayload != null && !string.Equals(mergedHash, local.OrgHash, StringComparison.Ordinal))
        {
            var entries = merged.Sessions.ToDictionary(
                kv => kv.Key,
                kv => (kv.Value.GroupId, kv.Value.Archived),
                StringComparer.Ordinal);
            applyLocal = () => store.ApplyOrganizationSnapshot(merged.Groups, entries);
        }

        var needsUpload = forceReencrypt || !remoteExists || !string.Equals(mergedHash, remoteRef!.Sha256, StringComparison.Ordinal);
        SyncBlobRef? finalRef = remoteRef;
        if (needsUpload)
        {
            await UploadBytesAsync(transport, OrgPath, mergedBytes, key, ct).ConfigureAwait(false);
            finalRef = new SyncBlobRef { Path = OrgPath, UpdatedAt = now, Sha256 = mergedHash };
        }

        var finalGroupIds = merged.Groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalGroupIds, merged.DeletedGroupIds, applyLocal);
    }

    private static SyncOrganizationPayload MergeOrganization(
        SyncOrganizationPayload local,
        SyncOrganizationPayload? remote,
        bool localModified,
        bool remoteModified)
    {
        if (remote == null) return local;

        var deletedGroups = new Dictionary<string, DateTime>(local.DeletedGroupIds, StringComparer.Ordinal);
        foreach (var (id, at) in remote.DeletedGroupIds)
            if (!deletedGroups.TryGetValue(id, out var existing) || at > existing) deletedGroups[id] = at;

        var groups = new List<SessionGroup>();
        var idToCanonicalId = new Dictionary<string, string>(StringComparer.Ordinal);
        var nameToId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var orderedSources = localModified && !remoteModified
            ? local.Groups.Concat(remote.Groups)
            : remote.Groups.Concat(local.Groups);

        foreach (var g in orderedSources)
        {
            if (deletedGroups.ContainsKey(g.Id)) continue;
            if (idToCanonicalId.ContainsKey(g.Id)) continue;
            if (nameToId.TryGetValue(g.Name, out var existingId))
            {
                idToCanonicalId[g.Id] = existingId;
                continue;
            }
            idToCanonicalId[g.Id] = g.Id;
            nameToId[g.Name] = g.Id;
            groups.Add(g);
        }

        var validGroupIds = groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        var sessions = new Dictionary<string, SyncOrganizationEntry>(StringComparer.Ordinal);
        var first = localModified && !remoteModified ? remote.Sessions : local.Sessions;
        var second = localModified && !remoteModified ? local.Sessions : remote.Sessions;

        foreach (var src in new[] { first, second })
        {
            foreach (var (sid, entry) in src)
            {
                var mappedGroup = entry.GroupId != null && idToCanonicalId.TryGetValue(entry.GroupId, out var cid) && validGroupIds.Contains(cid)
                    ? cid
                    : null;
                if (mappedGroup == null && !entry.Archived)
                {
                    sessions.Remove(sid);
                    continue;
                }
                sessions[sid] = new SyncOrganizationEntry { GroupId = mappedGroup, Archived = entry.Archived };
            }
        }

        return new SyncOrganizationPayload
        {
            Groups = groups,
            Sessions = sessions,
            DeletedGroupIds = deletedGroups,
        };
    }

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> Ids, Dictionary<string, DateTime> Deleted, Action? ApplyLocal)> SyncVoicesAsync(
        ISyncTransport transport,
        byte[]? key,
        LocalSnapshot local,
        SyncBlobRef? remoteRef,
        LocalSyncState state,
        DateTime now,
        bool forceReencrypt,
        CancellationToken ct)
    {
        var localModified = !string.Equals(local.VoicesHash, state.KnownVoicesHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownVoicesHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
            return (false, remoteRef, local.VoicesHash, local.VoiceIds, local.DeletedVoiceIds, null);

        SyncVoicesPayload? remotePayload = null;
        if (remoteExists)
        {
            SyncPathValidator.ValidateRelativePath(remoteRef!.Path);
            var blob = await transport.GetAsync(remoteRef.Path, null, ct).ConfigureAwait(false);
            if (blob.Status == SyncBlobStatus.Ok && blob.Data is { Length: > 0 })
                remotePayload = Deserialize<SyncVoicesPayload>(SyncCodec.Decode(blob.Data, key));
        }

        var merged = MergeVoices(local.Voices, remotePayload, localModified, remoteModified);
        var mergedBytes = JsonSerializer.SerializeToUtf8Bytes(merged, Json.Options);
        var mergedHash = SyncCodec.Sha256Hex(mergedBytes);

        Action? applyLocal = null;
        if (remotePayload != null && !string.Equals(mergedHash, local.VoicesHash, StringComparison.Ordinal))
            applyLocal = () => voices!.ApplySynced(merged.Profiles);

        var needsUpload = forceReencrypt || !remoteExists || !string.Equals(mergedHash, remoteRef!.Sha256, StringComparison.Ordinal);
        SyncBlobRef? finalRef = remoteRef;
        if (needsUpload)
        {
            await UploadBytesAsync(transport, VoicesPath, mergedBytes, key, ct).ConfigureAwait(false);
            finalRef = new SyncBlobRef { Path = VoicesPath, UpdatedAt = now, Sha256 = mergedHash };
        }

        var finalIds = merged.Profiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalIds, merged.DeletedIds, applyLocal);
    }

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
            if (deleted.ContainsKey(id)) continue;
            var hasL = localMap.TryGetValue(id, out var l);
            var hasR = remoteMap.TryGetValue(id, out var r);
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

    internal static Session MergeSessions(Session local, Session remote, bool preferLocal)
    {
        var primary = preferLocal ? local : remote;
        var secondary = preferLocal ? remote : local;
        var copy = JsonSerializer.Deserialize<Session>(JsonSerializer.Serialize(primary, Json.Options), Json.Options)!;

        // Keep the fuller transcript if one side has more lines.
        if (secondary.Lines.Count > copy.Lines.Count)
            copy.Lines = JsonSerializer.Deserialize<List<TranscriptLine>>(JsonSerializer.Serialize(secondary.Lines, Json.Options), Json.Options)!;

        if (copy.Notes is null or { IsEmpty: true } && secondary.Notes is { IsEmpty: false })
            copy.Notes = secondary.Notes;

        if (copy.Renamed != true && secondary.Renamed == true)
        {
            copy.Title = secondary.Title;
            copy.Renamed = true;
        }

        copy.TemplateId ??= secondary.TemplateId;
        copy.SpeakerDisplay ??= secondary.SpeakerDisplay;
        copy.AutomaticNotesDisabled |= secondary.AutomaticNotesDisabled;
        if (string.IsNullOrWhiteSpace(copy.UserNotes) && !string.IsNullOrWhiteSpace(secondary.UserNotes))
            copy.UserNotes = secondary.UserNotes;
        // Preserve starred highlights from either side.
        var secondaryStarred = secondary.Lines.Where(l => l.Starred == true).Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        if (secondaryStarred.Count > 0)
        {
            foreach (var l in copy.Lines)
                if (secondaryStarred.Contains(l.Id)) l.Starred = true;
        }
        // Preserve completed todo checkmarks from either side.
        if (copy.Notes != null && secondary.Notes != null)
        {
            static string TodoKey(NoteItem x) => $"{x.Text?.Trim()}|{x.Owner?.Trim()}|{x.Due?.Trim()}";
            var doneKeys = secondary.Notes.Todos.Where(t => t.Done == true).Select(TodoKey).ToHashSet(StringComparer.Ordinal);
            if (secondary.Notes.Sections != null)
            {
                foreach (var sec in secondary.Notes.Sections.Where(TodoCenter.IsTodoSection))
                    foreach (var t in sec.Items.Where(t => t.Done == true))
                        doneKeys.Add(TodoKey(t));
            }
            if (doneKeys.Count > 0)
            {
                foreach (var t in copy.Notes.Todos)
                    if (doneKeys.Contains(TodoKey(t))) t.Done = true;
                if (copy.Notes.Sections != null)
                    foreach (var sec in copy.Notes.Sections.Where(TodoCenter.IsTodoSection))
                        foreach (var t in sec.Items)
                            if (doneKeys.Contains(TodoKey(t))) t.Done = true;
            }
        }

        if (secondary.VoiceNames != null)
        {
            copy.VoiceNames ??= new();
            foreach (var (k, v) in secondary.VoiceNames)
                copy.VoiceNames.TryAdd(k, v);
        }
        if (secondary.VoiceGuesses != null)
        {
            copy.VoiceGuesses ??= new();
            foreach (var (k, v) in secondary.VoiceGuesses)
                copy.VoiceGuesses.TryAdd(k, v);
        }
        // Empty is an explicit deletion and wins in both directions. Null is legacy absence.
        if (copy.VoiceVectors is { Count: 0 } || secondary.VoiceVectors is { Count: 0 })
            copy.VoiceVectors = new();
        else if (secondary.VoiceVectors != null)
        {
            copy.VoiceVectors ??= new();
            foreach (var (k, v) in secondary.VoiceVectors)
                copy.VoiceVectors.TryAdd(k, (float[])v.Clone());
        }
        return copy;
    }

    private sealed record LocalSessionMeta(string Id, string Sha256, DateTime UpdatedAt);
    private sealed record SerializedSession(Session Session, byte[] Bytes, string Sha256, DateTime UpdatedAt);

    private sealed class LocalSnapshot
    {
        public Dictionary<string, LocalSessionMeta> Sessions { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedSessions { get; init; } = new(StringComparer.Ordinal);
        public SyncGlossaryPayload Glossary { get; init; } = new();
        public string GlossaryHash { get; init; } = "";
        public HashSet<string> GlossaryIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedGlossaryIds { get; init; } = new(StringComparer.Ordinal);
        public SyncTemplatesPayload Templates { get; init; } = new();
        public string TemplatesHash { get; init; } = "";
        public HashSet<string> TemplateIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedTemplateIds { get; init; } = new(StringComparer.Ordinal);
        public SyncOrganizationPayload Organization { get; init; } = new();
        public string OrgHash { get; init; } = "";
        public HashSet<string> GroupIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedGroupIds { get; init; } = new(StringComparer.Ordinal);
        public SyncVoicesPayload Voices { get; init; } = new();
        public string VoicesHash { get; init; } = "";
        public HashSet<string> VoiceIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedVoiceIds { get; init; } = new(StringComparer.Ordinal);
    }

    private LocalSnapshot CaptureLocalSnapshot(LocalSyncState state, DateTime now)
    {
        var liveId = store.LiveId;
        var sessions = new Dictionary<string, LocalSessionMeta>(StringComparer.Ordinal);
        foreach (var s in store.All)
        {
            if (s.Id == liveId || s.EndedAt == null || s.Lines.Count == 0) continue;
            var snap = store.Snapshot(s.Id);
            if (snap == null || snap.EndedAt == null || snap.Lines.Count == 0) continue;
            // Compute hash without retaining cloned Session objects or serialized byte[] across the library.
            var meta = ComputeSessionMeta(snap, now);
            if (state.KnownSessions.TryGetValue(s.Id, out var known) && string.Equals(known.Sha256, meta.Sha256, StringComparison.Ordinal))
                meta = meta with { UpdatedAt = known.UpdatedAt };
            sessions[s.Id] = meta;
        }

        var deletedSessions = new Dictionary<string, DateTime>(state.DeletedSessions, StringComparer.Ordinal);
        foreach (var knownId in state.KnownSessions.Keys)
        {
            if (knownId != liveId && !sessions.ContainsKey(knownId) && !deletedSessions.ContainsKey(knownId))
                deletedSessions[knownId] = now;
        }
        foreach (var activeId in sessions.Keys)
            deletedSessions.Remove(activeId);

        var (terms, scopes) = glossary.ExportSnapshot();
        var glIds = terms.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var glDeleted = new Dictionary<string, DateTime>(state.DeletedGlossaryIds, StringComparer.Ordinal);
        foreach (var oldId in state.KnownGlossaryIds)
            if (!glIds.Contains(oldId) && !glDeleted.ContainsKey(oldId)) glDeleted[oldId] = now;
        foreach (var id in glIds) glDeleted.Remove(id);
        var glPayload = new SyncGlossaryPayload { Terms = terms, Scopes = scopes, DeletedIds = glDeleted };
        var glHash = SyncCodec.Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(glPayload, Json.Options));

        var customTemplates = getTemplates().Where(t => !t.BuiltIn).ToList();
        var tplIds = customTemplates.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var tplDeleted = new Dictionary<string, DateTime>(state.DeletedTemplateIds, StringComparer.Ordinal);
        foreach (var oldId in state.KnownTemplateIds)
            if (!tplIds.Contains(oldId) && !tplDeleted.ContainsKey(oldId)) tplDeleted[oldId] = now;
        foreach (var id in tplIds) tplDeleted.Remove(id);
        var tplPayload = new SyncTemplatesPayload { Templates = customTemplates, DeletedIds = tplDeleted };
        var tplHash = SyncCodec.Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(tplPayload, Json.Options));

        var (groups, orgEntries) = store.ExportOrganizationSnapshot();
        var groupIds = groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        var groupDeleted = new Dictionary<string, DateTime>(state.DeletedGroupIds, StringComparer.Ordinal);
        foreach (var oldId in state.KnownGroupIds)
            if (!groupIds.Contains(oldId) && !groupDeleted.ContainsKey(oldId)) groupDeleted[oldId] = now;
        foreach (var id in groupIds) groupDeleted.Remove(id);
        var orgPayload = new SyncOrganizationPayload
        {
            Groups = groups,
            Sessions = orgEntries.ToDictionary(kv => kv.Key, kv => new SyncOrganizationEntry { GroupId = kv.Value.GroupId, Archived = kv.Value.Archived }, StringComparer.Ordinal),
            DeletedGroupIds = groupDeleted,
        };
        var orgHash = SyncCodec.Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(orgPayload, Json.Options));

        var voiceProfiles = voices?.ExportSnapshot() ?? [];
        var voiceIds = voiceProfiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var voiceDeleted = new Dictionary<string, DateTime>(state.DeletedVoiceIds, StringComparer.Ordinal);
        foreach (var oldId in state.KnownVoiceIds)
            if (!voiceIds.Contains(oldId) && !voiceDeleted.ContainsKey(oldId)) voiceDeleted[oldId] = now;
        foreach (var id in voiceIds) voiceDeleted.Remove(id);
        var voicesPayload = new SyncVoicesPayload
        {
            Profiles = voiceProfiles.OrderBy(p => p.Id, StringComparer.Ordinal).ToList(),
            DeletedIds = voiceDeleted,
        };
        var voicesHash = voices != null
            ? SyncCodec.Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(voicesPayload, Json.Options))
            : (state.KnownVoicesHash ?? "");

        return new LocalSnapshot
        {
            Sessions = sessions,
            DeletedSessions = deletedSessions,
            Glossary = glPayload,
            GlossaryHash = glHash,
            GlossaryIds = glIds,
            DeletedGlossaryIds = glDeleted,
            Templates = tplPayload,
            TemplatesHash = tplHash,
            TemplateIds = tplIds,
            DeletedTemplateIds = tplDeleted,
            Organization = orgPayload,
            OrgHash = orgHash,
            GroupIds = groupIds,
            DeletedGroupIds = groupDeleted,
            Voices = voicesPayload,
            VoicesHash = voicesHash,
            VoiceIds = voiceIds,
            DeletedVoiceIds = voiceDeleted,
        };
    }

    private bool HasLocalChanges(LocalSnapshot local, LocalSyncState state)
    {
        if (local.Sessions.Count != state.KnownSessions.Count) return true;
        foreach (var (id, item) in local.Sessions)
            if (!state.KnownSessions.TryGetValue(id, out var known) || !string.Equals(known.Sha256, item.Sha256, StringComparison.Ordinal))
                return true;
        if (!string.Equals(local.GlossaryHash, state.KnownGlossaryHash, StringComparison.Ordinal)) return true;
        if (!string.Equals(local.TemplatesHash, state.KnownTemplatesHash, StringComparison.Ordinal)) return true;
        if (!string.Equals(local.OrgHash, state.KnownOrgHash, StringComparison.Ordinal)) return true;
        if (voices != null && !string.Equals(local.VoicesHash, state.KnownVoicesHash, StringComparison.Ordinal)) return true;
        return false;
    }

    private bool CanUpsertSynced(Session session) =>
        !string.IsNullOrWhiteSpace(session.Id)
        && session.Id != store.LiveId
        && session.EndedAt != null
        && session.Lines.Count > 0
        && session.Id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && !session.Id.Contains('/')
        && !session.Id.Contains('\\');

    private SerializedSession? LoadSerializedSession(string id, DateTime updatedAt)
    {
        var snap = store.Snapshot(id);
        if (snap == null || snap.EndedAt == null || snap.Lines.Count == 0) return null;
        return SerializeSession(snap, updatedAt);
    }

    private static LocalSessionMeta ComputeSessionMeta(Session s, DateTime updatedAt)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(s, Json.Options);
        return new(s.Id, SyncCodec.Sha256Hex(bytes), updatedAt);
    }

    private static SerializedSession SerializeSession(Session s, DateTime updatedAt)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(s, Json.Options);
        return new(s, bytes, SyncCodec.Sha256Hex(bytes), updatedAt);
    }

    private static string SessionRemotePath(Session s)
    {
        var bucket = s.StartedAt.ToUniversalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);
        return SyncPathValidator.ValidateRelativePath($"sessions/{bucket}/{s.Id}.dat");
    }

    private static async Task UploadBytesAsync(ISyncTransport transport, string path, byte[] plainBytes, byte[]? key, CancellationToken ct)
    {
        SyncPathValidator.ValidateRelativePath(path);
        var encoded = SyncCodec.Encode(plainBytes, key);
        await transport.PutAsync(path, encoded, "application/octet-stream", null, ct).ConfigureAwait(false);
    }

    private static async Task<Session?> DownloadSessionAsync(ISyncTransport transport, string path, byte[]? key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        SyncPathValidator.ValidateRelativePath(path);
        var blob = await transport.GetAsync(path, null, ct).ConfigureAwait(false);
        if (blob.Status != SyncBlobStatus.Ok || blob.Data is not { Length: > 0 }) return null;
        var plain = SyncCodec.Decode(blob.Data, key);
        var session = Deserialize<Session>(plain);
        return session.EndedAt == null || session.Lines.Count == 0 ? null : session;
    }

    private static T Deserialize<T>(byte[] utf8Json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(utf8Json, Json.Options)
                ?? throw new SyncTransportException(SyncFailure.CorruptData, $"Null payload for {typeof(T).Name}");
        }
        catch (JsonException ex)
        {
            throw new SyncTransportException(SyncFailure.CorruptData, $"Invalid JSON for {typeof(T).Name}", inner: ex);
        }
    }

    private static Dictionary<string, DateTime> PruneTombstones(Dictionary<string, DateTime> source, DateTime now) =>
        source.Where(kv => now - kv.Value <= TombstoneRetention).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

    private LocalSyncState LoadState()
    {
        try
        {
            if (File.Exists(statePath))
                return JsonSerializer.Deserialize<LocalSyncState>(File.ReadAllText(statePath, Encoding.UTF8), Json.Options) ?? new();
        }
        catch (Exception e)
        {
            Log.Debug($"sync: state unreadable ({e.GetType().Name}), starting fresh");
        }
        return new();
    }

    private void SaveState(LocalSyncState state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
            var tmp = statePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json.Options), Encoding.UTF8);
            File.Move(tmp, statePath, overwrite: true);
        }
        catch (Exception e)
        {
            Log.Debug($"sync: state save failed ({e.GetType().Name})");
        }
    }

    private void SetStatus(SyncStatus next)
    {
        lock (statusGate) status = next;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        Timer? timer;
        bool shouldDisposeGate;
        lock (statusGate)
        {
            if (disposed) return;
            disposed = true;
            timer = debounceTimer;
            debounceTimer = null;
            shouldDisposeGate = gateUsers == 0;
        }
        timer?.Dispose();
        try { disposeCts.Cancel(); } catch { }
        if (shouldDisposeGate)
        {
            syncGate.Dispose();
            disposeCts.Dispose();
        }
    }
}
