using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Flora.Sync;

/// Coordinates bidirectional incremental cloud sync for completed sessions, organization, glossary, and templates.
/// UI-free and thread-safe; raises <see cref="Changed"/> on worker threads so AppModel can hop to the UI thread.
public sealed class SyncEngine : IDisposable
{
    private const string ManifestPath = "manifest.dat";
    private const string E2eeHeaderPath = "meta/e2ee.json";
    private const int MaxConflictRetries = 3;
    private const int MaxSessionConcurrency = 4;
    private static readonly TimeSpan TombstoneRetention = TimeSpan.FromDays(90);

    private sealed class StaleRemoteBlobException(bool isHashMismatch, string message) : Exception(message)
    {
        public bool IsHashMismatch { get; } = isHashMismatch;
    }

    private readonly Func<SyncSettings> getSettings;
    private readonly SessionStore store;
    private readonly Glossary glossary;
    private readonly Func<List<NoteTemplate>> getTemplates;
    private readonly Action<List<NoteTemplate>> applyTemplates;
    private readonly VoiceLibrary? voices;
    private readonly bool usesDefaultTransport;
    private readonly Func<SyncSettings, ISyncTransport> transportFactory;
    private readonly Func<string?> readPassword;
    private readonly Func<string?> readPassphrase;
    private readonly string statePath;

    private readonly SemaphoreSlim syncGate = new(1, 1);
    private readonly CancellationTokenSource disposeCts = new();
    private readonly object statusGate = new();
    private readonly object transportGate = new();
    private ISyncTransport? reusableTransport;
    private string? reusableTransportKey;
    private string? cachedManifestFingerprint;
    private string? cachedManifestETag;
    private SyncManifest? cachedManifest;
    private string? cachedE2eeFingerprint;
    private string? cachedE2eeETag;
    private string? cachedE2eePassphraseHash;
    private byte[]? cachedE2eeSalt;
    private string? cachedE2eeCheck;
    // Lightweight metadata+SHA256 cache only (never retains byte[] payloads across syncs).
    private readonly Dictionary<string, CachedSessionHash> sessionHashCache = new(StringComparer.Ordinal);
    private int sessionSerializeCount;
    private SyncStatus status = new(SyncState.Idle);
    private Timer? debounceTimer;
    private int gateUsers;
    private bool disposed;

    internal int SessionSerializeCountForTest => Volatile.Read(ref sessionSerializeCount);
    internal int CachedHashCountForTest => sessionHashCache.Count;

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
        this.usesDefaultTransport = transportFactory == null;
        this.transportFactory = transportFactory ?? CreateWebDavTransport;
        statePath = stateFilePath ?? Path.Combine(Paths.Roaming, "sync-state.json");

        var initial = LoadState();
        if (initial.LastSyncAt is { } last)
            status = new(SyncState.Idle, LastSyncAt: last);
    }

    private static string ComputeSecretHash(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(bytes, digest);
            return Convert.ToHexString(digest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string BuildTransportKey(SyncSettings cfg, string? password) =>
        $"{cfg.BackendKind}|{cfg.Preset}|{cfg.NormalizedServerUrl()}|{cfg.Bucket.Trim()}|{cfg.EffectiveRegion()}|{cfg.NormalizedFolder()}|{cfg.Username.Trim()}|{cfg.PathStyle}|{ComputeSecretHash(password)}";

    private ISyncTransport GetOrCreateReusableTransport(SyncSettings cfg, string password)
    {
        var key = BuildTransportKey(cfg, password);
        ISyncTransport? obsolete = null;
        ISyncTransport active;
        lock (transportGate)
        {
            if (reusableTransport != null && string.Equals(reusableTransportKey, key, StringComparison.Ordinal))
                return reusableTransport;
            obsolete = reusableTransport;
            active = CreateDefaultTransport(cfg, password);
            reusableTransport = active;
            reusableTransportKey = key;
        }
        obsolete?.Dispose();
        return active;
    }

    private void ClearManifestCache()
    {
        cachedManifestFingerprint = null;
        cachedManifestETag = null;
        cachedManifest = null;
    }

    private void SetManifestCache(string fingerprint, string etag, SyncManifest manifest)
    {
        cachedManifestFingerprint = fingerprint;
        cachedManifestETag = etag;
        cachedManifest = manifest;
    }

    private void ClearE2eeCache()
    {
        if (cachedE2eeSalt != null)
        {
            CryptographicOperations.ZeroMemory(cachedE2eeSalt);
            cachedE2eeSalt = null;
        }
        cachedE2eeFingerprint = null;
        cachedE2eeETag = null;
        cachedE2eePassphraseHash = null;
        cachedE2eeCheck = null;
    }

    private void SetE2eeCache(string fingerprint, string etag, string passphraseHash, byte[] salt, string check)
    {
        if (cachedE2eeSalt != null)
            CryptographicOperations.ZeroMemory(cachedE2eeSalt);
        cachedE2eeFingerprint = fingerprint;
        cachedE2eeETag = etag;
        cachedE2eePassphraseHash = passphraseHash;
        cachedE2eeSalt = (byte[])salt.Clone();
        cachedE2eeCheck = check;
    }

    private void DisposeReusableResources()
    {
        ISyncTransport? transportToDispose;
        lock (transportGate)
        {
            transportToDispose = reusableTransport;
            reusableTransport = null;
            reusableTransportKey = null;
        }
        transportToDispose?.Dispose();
        ClearManifestCache();
        ClearE2eeCache();
        sessionHashCache.Clear();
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

        using var transport = usesDefaultTransport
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
                    try
                    {
                        if (!SyncCodec.VerifyKeyCheck(header.Check, key))
                            return new(false, SyncFailure.WrongPassphrase);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(key);
                    }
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

            SyncResult result;
            if (usesDefaultTransport)
            {
                var transport = GetOrCreateReusableTransport(cfg, password!);
                result = await RunSyncCoreAsync(cfg, passphrase, transport, linkedToken).ConfigureAwait(false);
            }
            else
            {
                using var transport = transportFactory(cfg);
                result = await RunSyncCoreAsync(cfg, passphrase, transport, linkedToken).ConfigureAwait(false);
            }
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
                DisposeReusableResources();
                syncGate.Dispose();
                disposeCts.Dispose();
            }
        }
    }

    private SyncManifest ParseManifestBlob(SyncBlobResult manifestBlob, byte[]? key, DateTime now, string fingerprint, out string? remoteManifestETag, out bool forceReencrypt, out bool manifestMissing)
    {
        remoteManifestETag = null;
        forceReencrypt = false;
        manifestMissing = false;

        if (manifestBlob.Status == SyncBlobStatus.NotFound)
        {
            ClearManifestCache();
            manifestMissing = true;
            return new SyncManifest { Encrypted = key != null, UpdatedAt = now };
        }
        if (manifestBlob.Status == SyncBlobStatus.Ok && manifestBlob.Data is { Length: > 0 })
        {
            var plainManifest = SyncCodec.DecodeWithAad(manifestBlob.Data, key, ManifestPath);
            var parsed = Deserialize<SyncManifest>(plainManifest);
            remoteManifestETag = manifestBlob.ETag;
            if (!string.IsNullOrEmpty(remoteManifestETag))
                SetManifestCache(fingerprint, remoteManifestETag, parsed);
            else
                ClearManifestCache();
            if (key != null && !parsed.Encrypted)
                forceReencrypt = true;
            return parsed;
        }

        ClearManifestCache();
        return new SyncManifest { Encrypted = key != null, UpdatedAt = now };
    }

    private sealed record SessionReconcileOutcome(
        string Id,
        LocalSessionMeta? SetLocalSession = null,
        bool RemoveLocalSession = false,
        DateTime? SetLocalDeletedAt = null,
        bool RemoveLocalDeleted = false,
        SyncSessionEntry? NextManifestEntry = null,
        string? PendingRemoteDelete = null,
        Action? PendingLocalCommit = null,
        bool Uploaded = false,
        bool Downloaded = false,
        bool Deleted = false,
        bool ManifestChanged = false,
        CachedSessionHash? UpdatedHashCache = null);

    private async Task<SyncResult> RunSyncCoreAsync(SyncSettings cfg, string? passphrase, ISyncTransport transport, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var state = LoadState();
        var fingerprint = $"{cfg.Preset}|{cfg.NormalizedServerUrl()}|{cfg.Bucket.Trim()}|{cfg.EffectiveRegion()}|{cfg.NormalizedFolder()}|{cfg.Username.Trim()}|{cfg.EncryptEnabled}";
        if (!string.Equals(state.RemoteFingerprint, fingerprint, StringComparison.Ordinal))
        {
            // Switched remote target or encryption mode: reset ETag/known tracking without deleting any local data.
            state = new LocalSyncState { RemoteFingerprint = fingerprint };
            ClearManifestCache();
            ClearE2eeCache();
        }
        else
        {
            if (!string.Equals(cachedManifestFingerprint, fingerprint, StringComparison.Ordinal))
                ClearManifestCache();
            if (!string.Equals(cachedE2eeFingerprint, fingerprint, StringComparison.Ordinal))
                ClearE2eeCache();
        }

        // 1. Resolve optional E2EE key and check remote encryption header.
        var key = await ResolveEncryptionKeyAsync(cfg, passphrase, fingerprint, transport, ct).ConfigureAwait(false);
        var tentativeUploads = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            for (var attempt = 0; attempt < MaxConflictRetries; attempt++)
            {
                try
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
                    bool manifestMissing = false;

                    if (manifestBlob.Status == SyncBlobStatus.NotModified)
                    {
                        var effectiveEtag = manifestBlob.ETag ?? etagToCheck;
                        if (cachedManifest != null
                            && string.Equals(cachedManifestFingerprint, fingerprint, StringComparison.Ordinal)
                            && !string.IsNullOrEmpty(effectiveEtag)
                            && string.Equals(cachedManifestETag, effectiveEtag, StringComparison.Ordinal))
                        {
                            // Local has edits while remote is unchanged; reuse decoded manifest without a second GET.
                            remoteManifest = cachedManifest;
                            remoteManifestETag = effectiveEtag;
                            if (key != null && !remoteManifest.Encrypted)
                                forceReencrypt = true;
                        }
                        else
                        {
                            // Cold cache (e.g. after app restart): pull full manifest once so we can merge cleanly.
                            manifestBlob = await transport.GetAsync(ManifestPath, null, ct).ConfigureAwait(false);
                            remoteManifest = ParseManifestBlob(manifestBlob, key, now, fingerprint, out remoteManifestETag, out forceReencrypt, out manifestMissing);
                        }
                    }
                    else
                    {
                        remoteManifest = ParseManifestBlob(manifestBlob, key, now, fingerprint, out remoteManifestETag, out forceReencrypt, out manifestMissing);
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
                    var manifestChanged = forceReencrypt || manifestMissing;
                    var pendingRemoteDeletes = new List<string>();
                    var pendingLocalCommits = new List<Action>();
                    var roundUploads = new List<string>();
                    var roundUploadsGate = new object();
                    void RecordUpload(string uploadedPath)
                    {
                        lock (roundUploadsGate)
                        {
                            roundUploads.Add(uploadedPath);
                            tentativeUploads.Add(uploadedPath);
                        }
                    }

                    // 3. Reconcile completed sessions (validate all remote paths up front, handle in-memory branches synchronously,
                    // and run independent session uploads/downloads with bounded concurrency).
                    var allSessionIds = local.Sessions.Keys
                        .Concat(local.DeletedSessions.Keys)
                        .Concat(remoteManifest.Sessions.Keys)
                        .Distinct(StringComparer.Ordinal)
                        .ToList();

                    foreach (var id in allSessionIds)
                    {
                        if (id == store.LiveId) continue;
                        if (remoteManifest.Sessions.TryGetValue(id, out var rem) && !rem.Deleted && !string.IsNullOrEmpty(rem.Path))
                            SyncPathValidator.ValidateRelativePath(rem.Path);
                    }

                    var ioWork = new List<Func<CancellationToken, Task<SessionReconcileOutcome?>>>();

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
                                var sessionId = id;
                                var remoteEntry = remEntry;
                                ioWork.Add(async batchToken =>
                                {
                                    var pulled = await DownloadSessionAsync(transport, remoteEntry.Path, remoteEntry.Sha256, key, batchToken).ConfigureAwait(false);
                                    if (pulled == null || !CanUpsertSynced(pulled)) return null;
                                    var pulledMeta = ComputeSessionMeta(pulled, remoteEntry.UpdatedAt);
                                    return new SessionReconcileOutcome(
                                        sessionId,
                                        SetLocalSession: pulledMeta,
                                        RemoveLocalDeleted: true,
                                        PendingLocalCommit: () =>
                                        {
                                            store.UpsertSynced(pulled);
                                            sessionHashCache.Remove(sessionId);
                                        },
                                        Downloaded: true);
                                });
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
                                    // Local was edited after remote delete: re-upload lazily to an immutable content-addressed path.
                                    var sessionId = id;
                                    var localUpdatedAt = locItem.UpdatedAt;
                                    local.PendingUploadPayloads.TryGetValue(sessionId, out var stagedPayload);
                                    ioWork.Add(async batchToken =>
                                    {
                                        var loaded = LoadSerializedUpload(sessionId, localUpdatedAt, stagedPayload);
                                        if (loaded == null) return null;
                                        var path = SessionRemotePath(loaded.Id, loaded.StartedAtUtc, loaded.Sha256, key != null);
                                        await UploadBytesAsync(transport, path, loaded.Bytes, key, batchToken).ConfigureAwait(false);
                                        RecordUpload(path);
                                        return new SessionReconcileOutcome(
                                            sessionId,
                                            SetLocalSession: new LocalSessionMeta(sessionId, loaded.Sha256, loaded.UpdatedAt),
                                            NextManifestEntry: new SyncSessionEntry
                                            {
                                                Id = sessionId,
                                                Path = path,
                                                UpdatedAt = loaded.UpdatedAt,
                                                Sha256 = loaded.Sha256,
                                                Deleted = false,
                                            },
                                            Uploaded: true,
                                            ManifestChanged: true,
                                            UpdatedHashCache: loaded.NewHashCache);
                                    });
                                }
                                else if (store.LiveId != id && store.HasSession(id))
                                {
                                    var deleteId = id;
                                    pendingLocalCommits.Add(() =>
                                    {
                                        store.DeleteSynced(deleteId);
                                        sessionHashCache.Remove(deleteId);
                                    });
                                    local.Sessions.Remove(id);
                                    local.DeletedSessions[id] = remEntry!.UpdatedAt;
                                    deletedSessions++;
                                }
                            }
                            continue;
                        }

                        if (locItem != null && !remoteExists)
                        {
                            // New local session -> upload lazily to an immutable content-addressed path.
                            var sessionId = id;
                            var localUpdatedAt = locItem.UpdatedAt;
                            local.PendingUploadPayloads.TryGetValue(sessionId, out var stagedPayload);
                            ioWork.Add(async batchToken =>
                            {
                                var loaded = LoadSerializedUpload(sessionId, localUpdatedAt, stagedPayload);
                                if (loaded == null) return null;
                                var path = SessionRemotePath(loaded.Id, loaded.StartedAtUtc, loaded.Sha256, key != null);
                                await UploadBytesAsync(transport, path, loaded.Bytes, key, batchToken).ConfigureAwait(false);
                                RecordUpload(path);
                                return new SessionReconcileOutcome(
                                    sessionId,
                                    SetLocalSession: new LocalSessionMeta(sessionId, loaded.Sha256, loaded.UpdatedAt),
                                    NextManifestEntry: new SyncSessionEntry
                                    {
                                        Id = sessionId,
                                        Path = path,
                                        UpdatedAt = loaded.UpdatedAt,
                                        Sha256 = loaded.Sha256,
                                        Deleted = false,
                                    },
                                    Uploaded: true,
                                    ManifestChanged: true,
                                    UpdatedHashCache: loaded.NewHashCache);
                            });
                        }
                        else if (locItem == null && remoteExists)
                        {
                            // New remote session -> download with SHA-256 verification.
                            var sessionId = id;
                            var remoteEntry = remEntry!;
                            ioWork.Add(async batchToken =>
                            {
                                var pulled = await DownloadSessionAsync(transport, remoteEntry.Path, remoteEntry.Sha256, key, batchToken).ConfigureAwait(false);
                                if (pulled == null || !CanUpsertSynced(pulled)) return null;
                                var pulledMeta = ComputeSessionMeta(pulled, remoteEntry.UpdatedAt);
                                return new SessionReconcileOutcome(
                                    sessionId,
                                    SetLocalSession: pulledMeta,
                                    PendingLocalCommit: () =>
                                    {
                                        store.UpsertSynced(pulled);
                                        sessionHashCache.Remove(sessionId);
                                    },
                                    Downloaded: true);
                            });
                        }
                        else if (locItem != null && remoteExists)
                        {
                            if (string.Equals(locItem.Sha256, remEntry!.Sha256, StringComparison.Ordinal))
                            {
                                if (forceReencrypt)
                                {
                                    var sessionId = id;
                                    var localUpdatedAt = locItem.UpdatedAt;
                                    var oldRemotePath = remEntry.Path;
                                    local.PendingUploadPayloads.TryGetValue(sessionId, out var stagedPayload);
                                    ioWork.Add(async batchToken =>
                                    {
                                        var loaded = LoadSerializedUpload(sessionId, localUpdatedAt, stagedPayload);
                                        if (loaded == null) return null;
                                        var path = SessionRemotePath(loaded.Id, loaded.StartedAtUtc, loaded.Sha256, key != null);
                                        await UploadBytesAsync(transport, path, loaded.Bytes, key, batchToken).ConfigureAwait(false);
                                        RecordUpload(path);
                                        var stalePath = !string.IsNullOrEmpty(oldRemotePath) && !string.Equals(oldRemotePath, path, StringComparison.Ordinal)
                                            ? oldRemotePath
                                            : null;
                                        return new SessionReconcileOutcome(
                                            sessionId,
                                            SetLocalSession: new LocalSessionMeta(sessionId, loaded.Sha256, now),
                                            NextManifestEntry: new SyncSessionEntry
                                            {
                                                Id = sessionId,
                                                Path = path,
                                                UpdatedAt = now,
                                                Sha256 = loaded.Sha256,
                                                Deleted = false,
                                            },
                                            PendingRemoteDelete: stalePath,
                                            ManifestChanged: true,
                                            UpdatedHashCache: loaded.NewHashCache);
                                    });
                                }
                                continue;
                            }

                            if (localModified && !remoteModified)
                            {
                                var sessionId = id;
                                var localUpdatedAt = locItem.UpdatedAt;
                                var oldRemotePath = remEntry.Path;
                                local.PendingUploadPayloads.TryGetValue(sessionId, out var stagedPayload);
                                ioWork.Add(async batchToken =>
                                {
                                    var loaded = LoadSerializedUpload(sessionId, localUpdatedAt, stagedPayload);
                                    if (loaded == null) return null;
                                    var path = SessionRemotePath(loaded.Id, loaded.StartedAtUtc, loaded.Sha256, key != null);
                                    await UploadBytesAsync(transport, path, loaded.Bytes, key, batchToken).ConfigureAwait(false);
                                    RecordUpload(path);
                                    var stalePath = !string.IsNullOrEmpty(oldRemotePath) && !string.Equals(oldRemotePath, path, StringComparison.Ordinal)
                                        ? oldRemotePath
                                        : null;
                                    return new SessionReconcileOutcome(
                                        sessionId,
                                        SetLocalSession: new LocalSessionMeta(sessionId, loaded.Sha256, now),
                                        NextManifestEntry: new SyncSessionEntry
                                        {
                                            Id = sessionId,
                                            Path = path,
                                            UpdatedAt = now,
                                            Sha256 = loaded.Sha256,
                                            Deleted = false,
                                        },
                                        PendingRemoteDelete: stalePath,
                                        Uploaded: true,
                                        ManifestChanged: true,
                                        UpdatedHashCache: loaded.NewHashCache);
                                });
                            }
                            else
                            {
                                // Merge conflicts, or propagate an explicit local voiceprint deletion even
                                // when a legacy device changed only the remote session.
                                var sessionId = id;
                                var localUpdatedAt = locItem.UpdatedAt;
                                var wasLocalModified = localModified;
                                var remoteEntry = remEntry;
                                ioWork.Add(async batchToken =>
                                {
                                    var pulled = await DownloadSessionAsync(transport, remoteEntry.Path, remoteEntry.Sha256, key, batchToken).ConfigureAwait(false);
                                    if (pulled == null) return null;

                                    Session merged;
                                    if (wasLocalModified)
                                    {
                                        var localSnap = store.Snapshot(sessionId, freezeLines: true);
                                        merged = localSnap != null
                                            ? MergeSessions(localSnap, pulled, localUpdatedAt >= remoteEntry.UpdatedAt)
                                            : pulled;
                                    }
                                    else
                                    {
                                        merged = pulled;
                                    }
                                    if (!CanUpsertSynced(merged)) return null;
                                    var restoreDeletion = store.Get(sessionId)?.VoiceVectors is { Count: 0 } &&
                                        merged.VoiceVectors is not { Count: 0 };
                                    if (restoreDeletion) merged.VoiceVectors = new();
                                    if (!wasLocalModified && !restoreDeletion)
                                    {
                                        var pulledMeta = ComputeSessionMeta(merged, remoteEntry.UpdatedAt);
                                        return new SessionReconcileOutcome(
                                            sessionId,
                                            SetLocalSession: pulledMeta,
                                            PendingLocalCommit: () =>
                                            {
                                                store.UpsertSynced(merged);
                                                sessionHashCache.Remove(sessionId);
                                            },
                                            Downloaded: true);
                                    }
                                    var mergedItem = SerializeSession(merged, now);
                                    var path = SessionRemotePath(merged.Id, merged.StartedAt, mergedItem.Sha256, key != null);
                                    await UploadBytesAsync(transport, path, mergedItem.Bytes, key, batchToken).ConfigureAwait(false);
                                    RecordUpload(path);
                                    var stalePath = !string.IsNullOrEmpty(remoteEntry.Path) && !string.Equals(remoteEntry.Path, path, StringComparison.Ordinal)
                                        ? remoteEntry.Path
                                        : null;
                                    return new SessionReconcileOutcome(
                                        sessionId,
                                        SetLocalSession: new LocalSessionMeta(sessionId, mergedItem.Sha256, now),
                                        NextManifestEntry: new SyncSessionEntry
                                        {
                                            Id = sessionId,
                                            Path = path,
                                            UpdatedAt = now,
                                            Sha256 = mergedItem.Sha256,
                                            Deleted = false,
                                        },
                                        PendingRemoteDelete: stalePath,
                                        PendingLocalCommit: () =>
                                        {
                                            store.UpsertSynced(merged);
                                            sessionHashCache.Remove(sessionId);
                                        },
                                        Uploaded: true,
                                        ManifestChanged: true);
                                });
                            }
                        }
                    }

                    // Release per-sync staged payloads after capturing any needed references for this batch.
                    local.PendingUploadPayloads.Clear();

                    if (ioWork.Count > 0)
                    {
                        using var ioLimiter = new SemaphoreSlim(MaxSessionConcurrency, MaxSessionConcurrency);
                        using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        Exception? firstFailure = null;
                        var ioTasks = ioWork.Select(work => RunBoundedSessionIoAsync(
                            ioLimiter,
                            work,
                            batchCts,
                            ct,
                            ex => Interlocked.CompareExchange(ref firstFailure, ex, null))).ToArray();
                        SessionReconcileOutcome?[] outcomes;
                        try
                        {
                            outcomes = await Task.WhenAll(ioTasks).ConfigureAwait(false);
                        }
                        catch
                        {
                            if (Volatile.Read(ref firstFailure) is { } rootCause)
                                ExceptionDispatchInfo.Capture(rootCause).Throw();
                            throw;
                        }
                        foreach (var outcome in outcomes)
                        {
                            if (outcome == null) continue;
                            if (outcome.UpdatedHashCache != null)
                                sessionHashCache[outcome.Id] = outcome.UpdatedHashCache;
                            if (outcome.RemoveLocalSession)
                                local.Sessions.Remove(outcome.Id);
                            if (outcome.SetLocalSession != null)
                                local.Sessions[outcome.Id] = outcome.SetLocalSession;
                            if (outcome.RemoveLocalDeleted)
                                local.DeletedSessions.Remove(outcome.Id);
                            if (outcome.SetLocalDeletedAt is { } deletedAt)
                                local.DeletedSessions[outcome.Id] = deletedAt;
                            if (outcome.NextManifestEntry != null)
                                nextManifest.Sessions[outcome.Id] = outcome.NextManifestEntry;
                            if (outcome.PendingRemoteDelete != null)
                                pendingRemoteDeletes.Add(outcome.PendingRemoteDelete);
                            if (outcome.PendingLocalCommit != null)
                                pendingLocalCommits.Add(outcome.PendingLocalCommit);
                            if (outcome.Uploaded) uploadedSessions++;
                            if (outcome.Downloaded) downloadedSessions++;
                            if (outcome.Deleted) deletedSessions++;
                            if (outcome.ManifestChanged) manifestChanged = true;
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
                    var (glChanged, glRef, glHash, glIds, glDeleted, glApply, glOldPath) = await SyncGlossaryAsync(transport, key, local, remoteManifest.Glossary, state, now, forceReencrypt, RecordUpload, ct).ConfigureAwait(false);
                    if (glApply != null) pendingLocalCommits.Add(glApply);
                    if (glOldPath != null) pendingRemoteDeletes.Add(glOldPath);
                    if (glChanged) { nextManifest.Glossary = glRef; manifestChanged = true; metaUpdated = true; }
                    else if (glRef != null) nextManifest.Glossary = glRef;

                    var (tplChanged, tplRef, tplHash, tplIds, tplDeleted, tplApply, tplOldPath) = await SyncTemplatesAsync(transport, key, local, remoteManifest.Templates, state, now, forceReencrypt, RecordUpload, ct).ConfigureAwait(false);
                    if (tplApply != null) pendingLocalCommits.Add(tplApply);
                    if (tplOldPath != null) pendingRemoteDeletes.Add(tplOldPath);
                    if (tplChanged) { nextManifest.Templates = tplRef; manifestChanged = true; metaUpdated = true; }
                    else if (tplRef != null) nextManifest.Templates = tplRef;

                    var (orgChanged, orgRef, orgHash, orgGroupIds, orgDeletedGroups, orgApply, orgOldPath) = await SyncOrganizationAsync(transport, key, local, remoteManifest.Organization, state, now, forceReencrypt, RecordUpload, ct).ConfigureAwait(false);
                    if (orgApply != null) pendingLocalCommits.Add(orgApply);
                    if (orgOldPath != null) pendingRemoteDeletes.Add(orgOldPath);
                    if (orgChanged) { nextManifest.Organization = orgRef; manifestChanged = true; metaUpdated = true; }
                    else if (orgRef != null) nextManifest.Organization = orgRef;

                    var (voicesChanged, voicesRef, voicesHash, voiceIds, deletedVoiceIds, voicesApply, voicesOldPath) = voices != null
                        ? await SyncVoicesAsync(transport, key, local, remoteManifest.Voices, state, now, forceReencrypt, RecordUpload, ct).ConfigureAwait(false)
                        : (false, remoteManifest.Voices, state.KnownVoicesHash ?? "", state.KnownVoiceIds, state.DeletedVoiceIds, (Action?)null, (string?)null);
                    if (voicesApply != null) pendingLocalCommits.Add(voicesApply);
                    if (voicesOldPath != null) pendingRemoteDeletes.Add(voicesOldPath);
                    if (voicesChanged) { nextManifest.Voices = voicesRef; manifestChanged = true; metaUpdated = true; }
                    else if (voicesRef != null) nextManifest.Voices = voicesRef;

                    // 5. Commit updated manifest with optimistic lock (If-Match).
                    string? finalETag = remoteManifestETag;
                    if (manifestChanged)
                    {
                        var encodedManifest = SyncCodec.EncodeWithAad(JsonSerializer.SerializeToUtf8Bytes(nextManifest, Json.Options), key, ManifestPath);
                        var put = await transport.PutAsync(ManifestPath, encodedManifest, "application/octet-stream", remoteManifestETag, ct).ConfigureAwait(false);
                        if (put.Status == SyncPutStatus.PreconditionFailed)
                        {
                            ClearManifestCache();
                            Log.Debug($"sync: manifest 412 conflict, retrying ({attempt + 1}/{MaxConflictRetries})");
                            continue;
                        }
                        finalETag = put.ETag;
                        if (!string.IsNullOrEmpty(finalETag))
                        {
                            SetManifestCache(fingerprint, finalETag, nextManifest);
                        }
                        else
                        {
                            // Nutstore PUT does not return ETag header; read fresh ETag on next sync or cache fresh copy.
                            var check = await transport.GetAsync(ManifestPath, null, ct).ConfigureAwait(false);
                            finalETag = check.ETag;
                            if (!string.IsNullOrEmpty(finalETag) && check.Status == SyncBlobStatus.Ok && check.Data is { Length: > 0 })
                            {
                                try
                                {
                                    var fresh = Deserialize<SyncManifest>(SyncCodec.DecodeWithAad(check.Data, key, ManifestPath));
                                    SetManifestCache(fingerprint, finalETag, fresh);
                                }
                                catch
                                {
                                    ClearManifestCache();
                                }
                            }
                            else
                            {
                                ClearManifestCache();
                            }
                        }
                    }

                    // 6. Manifest commit succeeded: apply staged local mutations and clean up obsolete/superseded blobs.
                    foreach (var commit in pendingLocalCommits)
                        commit();

                    var referencedPaths = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var entry in nextManifest.Sessions.Values)
                        if (!entry.Deleted && !string.IsNullOrEmpty(entry.Path)) referencedPaths.Add(entry.Path);
                    if (!string.IsNullOrEmpty(nextManifest.Glossary?.Path)) referencedPaths.Add(nextManifest.Glossary.Path);
                    if (!string.IsNullOrEmpty(nextManifest.Templates?.Path)) referencedPaths.Add(nextManifest.Templates.Path);
                    if (!string.IsNullOrEmpty(nextManifest.Organization?.Path)) referencedPaths.Add(nextManifest.Organization.Path);
                    if (!string.IsNullOrEmpty(nextManifest.Voices?.Path)) referencedPaths.Add(nextManifest.Voices.Path);

                    var toDelete = new HashSet<string>(pendingRemoteDeletes, StringComparer.Ordinal);
                    toDelete.UnionWith(tentativeUploads);
                    toDelete.ExceptWith(referencedPaths);

                    foreach (var remoteDeletePath in toDelete)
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
                catch (StaleRemoteBlobException staleEx)
                {
                    ClearManifestCache();
                    if (attempt < MaxConflictRetries - 1)
                    {
                        Log.Debug($"sync: stale remote blob, refreshing manifest ({attempt + 1}/{MaxConflictRetries})");
                        continue;
                    }
                    if (staleEx.IsHashMismatch)
                        throw new SyncTransportException(SyncFailure.CorruptData, staleEx.Message, inner: staleEx);
                    return new(false, SyncFailure.ConflictRetryExhausted, staleEx.Message);
                }
            }

            return new(false, SyncFailure.ConflictRetryExhausted, "Manifest conflict persisted after retries.");
        }
        finally
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
        }
    }

    private static async Task<SessionReconcileOutcome?> RunBoundedSessionIoAsync(
        SemaphoreSlim limiter,
        Func<CancellationToken, Task<SessionReconcileOutcome?>> work,
        CancellationTokenSource batchCts,
        CancellationToken outerCt,
        Action<Exception> recordFirstFailure)
    {
        var batchToken = batchCts.Token;
        await limiter.WaitAsync(batchToken).ConfigureAwait(false);
        try
        {
            return await work(batchToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!(ex is OperationCanceledException && batchCts.IsCancellationRequested && !outerCt.IsCancellationRequested))
                recordFirstFailure(ex);
            try { batchCts.Cancel(); } catch { }
            throw;
        }
        finally
        {
            limiter.Release();
        }
    }

    private static byte[] ResolveExistingE2eeHeader(SyncSettings cfg, string? passphrase, byte[] headerBytes, out byte[] salt, out string check)
    {
        var header = Deserialize<SyncE2eeHeader>(headerBytes);
        if (string.IsNullOrEmpty(header.Salt) || string.IsNullOrEmpty(header.Check))
            throw new SyncTransportException(SyncFailure.CorruptData, "Invalid E2EE header.");
        if (!cfg.EncryptEnabled || string.IsNullOrWhiteSpace(passphrase))
            throw new SyncTransportException(SyncFailure.PassphraseRequired, "Remote sync folder is encrypted.");
        try { salt = Convert.FromBase64String(header.Salt); }
        catch (FormatException ex) { throw new SyncTransportException(SyncFailure.CorruptData, "Invalid E2EE salt encoding.", inner: ex); }
        var key = SyncCodec.DeriveKey(passphrase, salt);
        if (!SyncCodec.VerifyKeyCheck(header.Check, key))
        {
            CryptographicOperations.ZeroMemory(key);
            throw new SyncTransportException(SyncFailure.WrongPassphrase, "Wrong E2EE passphrase.");
        }
        check = header.Check;
        return key;
    }

    private async Task<byte[]?> ResolveEncryptionKeyAsync(SyncSettings cfg, string? passphrase, string fingerprint, ISyncTransport transport, CancellationToken ct)
    {
        var passphraseHash = ComputeSecretHash(passphrase);
        var canUseCached =
            cachedE2eeSalt != null
            && !string.IsNullOrEmpty(cachedE2eeETag)
            && !string.IsNullOrEmpty(cachedE2eeCheck)
            && string.Equals(cachedE2eeFingerprint, fingerprint, StringComparison.Ordinal)
            && string.Equals(cachedE2eePassphraseHash, passphraseHash, StringComparison.Ordinal)
            && cfg.EncryptEnabled
            && !string.IsNullOrWhiteSpace(passphrase);

        if (!canUseCached)
            ClearE2eeCache();

        var headerBlob = await transport.GetAsync(E2eeHeaderPath, canUseCached ? cachedE2eeETag : null, ct).ConfigureAwait(false);
        if (headerBlob.Status == SyncBlobStatus.NotModified)
        {
            if (canUseCached && cachedE2eeSalt != null)
            {
                if (!string.IsNullOrEmpty(headerBlob.ETag))
                    cachedE2eeETag = headerBlob.ETag;
                return SyncCodec.DeriveKey(passphrase!, cachedE2eeSalt);
            }
            headerBlob = await transport.GetAsync(E2eeHeaderPath, null, ct).ConfigureAwait(false);
        }

        if (headerBlob.Status == SyncBlobStatus.Ok && headerBlob.Data is { Length: > 0 })
        {
            var key = ResolveExistingE2eeHeader(cfg, passphrase, headerBlob.Data, out var salt, out var check);
            if (!string.IsNullOrEmpty(headerBlob.ETag))
                SetE2eeCache(fingerprint, headerBlob.ETag, passphraseHash, salt, check);
            else
                ClearE2eeCache();
            return key;
        }

        ClearE2eeCache();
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
            CryptographicOperations.ZeroMemory(newKey);
            // Another device initialized E2EE concurrently: re-read and adopt the winning header.
            var winningBlob = await transport.GetAsync(E2eeHeaderPath, null, ct).ConfigureAwait(false);
            if (winningBlob.Status == SyncBlobStatus.Ok && winningBlob.Data is { Length: > 0 })
            {
                var winnerKey = ResolveExistingE2eeHeader(cfg, passphrase, winningBlob.Data, out var winnerSalt, out var winnerCheck);
                if (!string.IsNullOrEmpty(winningBlob.ETag))
                    SetE2eeCache(fingerprint, winningBlob.ETag, passphraseHash, winnerSalt, winnerCheck);
                return winnerKey;
            }
            throw new SyncTransportException(SyncFailure.ConflictRetryExhausted, "Concurrent E2EE header initialization conflict.");
        }
        if (!string.IsNullOrEmpty(put.ETag))
            SetE2eeCache(fingerprint, put.ETag, passphraseHash, newSalt, newHeader.Check);
        return newKey;
    }

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> Ids, Dictionary<string, DateTime> Deleted, Action? ApplyLocal, string? OldPath)> SyncGlossaryAsync(
        ISyncTransport transport,
        byte[]? key,
        LocalSnapshot local,
        SyncBlobRef? remoteRef,
        LocalSyncState state,
        DateTime now,
        bool forceReencrypt,
        Action<string> recordUpload,
        CancellationToken ct)
    {
        var localModified = !string.Equals(local.GlossaryHash, state.KnownGlossaryHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownGlossaryHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
            return (false, remoteRef, local.GlossaryHash, local.GlossaryIds, local.DeletedGlossaryIds, null, null);

        SyncGlossaryPayload? remotePayload = null;
        if (remoteExists)
        {
            var plain = await DownloadBlobPlainAsync(transport, remoteRef!.Path, remoteRef.Sha256, key, ct).ConfigureAwait(false);
            if (plain is { Length: > 0 })
                remotePayload = Deserialize<SyncGlossaryPayload>(plain);
        }

        var merged = MergeGlossary(local.Glossary, remotePayload, localModified, remoteModified);
        var mergedBytes = JsonSerializer.SerializeToUtf8Bytes(merged, Json.Options);
        var mergedHash = SyncCodec.Sha256Hex(mergedBytes);

        Action? applyLocal = null;
        if (remotePayload != null && !string.Equals(mergedHash, local.GlossaryHash, StringComparison.Ordinal))
            applyLocal = () => glossary.ApplySynced(merged.Terms, merged.Scopes);

        var needsUpload = forceReencrypt || !remoteExists || !string.Equals(mergedHash, remoteRef!.Sha256, StringComparison.Ordinal);
        SyncBlobRef? finalRef = remoteRef;
        string? oldPath = null;
        if (needsUpload)
        {
            var path = MetaRemotePath("glossary", mergedHash, key != null);
            await UploadBytesAsync(transport, path, mergedBytes, key, ct).ConfigureAwait(false);
            recordUpload(path);
            if (remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path) && !string.Equals(remoteRef.Path, path, StringComparison.Ordinal))
                oldPath = remoteRef.Path;
            finalRef = new SyncBlobRef { Path = path, UpdatedAt = now, Sha256 = mergedHash };
        }

        var finalIds = merged.Terms.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalIds, merged.DeletedIds, applyLocal, oldPath);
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

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> Ids, Dictionary<string, DateTime> Deleted, Action? ApplyLocal, string? OldPath)> SyncTemplatesAsync(
        ISyncTransport transport,
        byte[]? key,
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
            var plain = await DownloadBlobPlainAsync(transport, remoteRef!.Path, remoteRef.Sha256, key, ct).ConfigureAwait(false);
            if (plain is { Length: > 0 })
                remotePayload = Deserialize<SyncTemplatesPayload>(plain);
        }

        var merged = MergeTemplates(local.Templates, remotePayload, localModified, remoteModified);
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

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> GroupIds, Dictionary<string, DateTime> DeletedGroups, Action? ApplyLocal, string? OldPath)> SyncOrganizationAsync(
        ISyncTransport transport,
        byte[]? key,
        LocalSnapshot local,
        SyncBlobRef? remoteRef,
        LocalSyncState state,
        DateTime now,
        bool forceReencrypt,
        Action<string> recordUpload,
        CancellationToken ct)
    {
        var localModified = !string.Equals(local.OrgHash, state.KnownOrgHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownOrgHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
            return (false, remoteRef, local.OrgHash, local.GroupIds, local.DeletedGroupIds, null, null);

        SyncOrganizationPayload? remotePayload = null;
        if (remoteExists)
        {
            var plain = await DownloadBlobPlainAsync(transport, remoteRef!.Path, remoteRef.Sha256, key, ct).ConfigureAwait(false);
            if (plain is { Length: > 0 })
                remotePayload = Deserialize<SyncOrganizationPayload>(plain);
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
        string? oldPath = null;
        if (needsUpload)
        {
            var path = MetaRemotePath("organization", mergedHash, key != null);
            await UploadBytesAsync(transport, path, mergedBytes, key, ct).ConfigureAwait(false);
            recordUpload(path);
            if (remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path) && !string.Equals(remoteRef.Path, path, StringComparison.Ordinal))
                oldPath = remoteRef.Path;
            finalRef = new SyncBlobRef { Path = path, UpdatedAt = now, Sha256 = mergedHash };
        }

        var finalGroupIds = merged.Groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalGroupIds, merged.DeletedGroupIds, applyLocal, oldPath);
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

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> Ids, Dictionary<string, DateTime> Deleted, Action? ApplyLocal, string? OldPath)> SyncVoicesAsync(
        ISyncTransport transport,
        byte[]? key,
        LocalSnapshot local,
        SyncBlobRef? remoteRef,
        LocalSyncState state,
        DateTime now,
        bool forceReencrypt,
        Action<string> recordUpload,
        CancellationToken ct)
    {
        var localModified = !string.Equals(local.VoicesHash, state.KnownVoicesHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownVoicesHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
            return (false, remoteRef, local.VoicesHash, local.VoiceIds, local.DeletedVoiceIds, null, null);

        SyncVoicesPayload? remotePayload = null;
        if (remoteExists)
        {
            var plain = await DownloadBlobPlainAsync(transport, remoteRef!.Path, remoteRef.Sha256, key, ct).ConfigureAwait(false);
            if (plain is { Length: > 0 })
                remotePayload = Deserialize<SyncVoicesPayload>(plain);
        }

        var merged = MergeVoices(local.Voices, remotePayload, localModified, remoteModified);
        var mergedBytes = JsonSerializer.SerializeToUtf8Bytes(merged, Json.Options);
        var mergedHash = SyncCodec.Sha256Hex(mergedBytes);

        Action? applyLocal = null;
        if (remotePayload != null && !string.Equals(mergedHash, local.VoicesHash, StringComparison.Ordinal))
            applyLocal = () => voices!.ApplySynced(merged.Profiles);

        var needsUpload = forceReencrypt || !remoteExists || !string.Equals(mergedHash, remoteRef!.Sha256, StringComparison.Ordinal);
        SyncBlobRef? finalRef = remoteRef;
        string? oldPath = null;
        if (needsUpload)
        {
            var path = MetaRemotePath("voices", mergedHash, key != null);
            await UploadBytesAsync(transport, path, mergedBytes, key, ct).ConfigureAwait(false);
            recordUpload(path);
            if (remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path) && !string.Equals(remoteRef.Path, path, StringComparison.Ordinal))
                oldPath = remoteRef.Path;
            finalRef = new SyncBlobRef { Path = path, UpdatedAt = now, Sha256 = mergedHash };
        }

        var finalIds = merged.Profiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalIds, merged.DeletedIds, applyLocal, oldPath);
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

        // Union per-line deletion tombstones from both sides (keep latest timestamp per line id, prune expired).
        var cutoff = DateTime.UtcNow - TombstoneRetention;
        var deletedLines = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        if (primary.DeletedLines != null)
            foreach (var (id, at) in primary.DeletedLines)
                if (!string.IsNullOrEmpty(id) && at >= cutoff) deletedLines[id] = at;
        if (secondary.DeletedLines != null)
            foreach (var (id, at) in secondary.DeletedLines)
                if (!string.IsNullOrEmpty(id) && at >= cutoff && (!deletedLines.TryGetValue(id, out var existing) || at > existing))
                    deletedLines[id] = at;
        copy.DeletedLines = deletedLines.Count > 0 ? deletedLines : null;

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

        // Merge transcript lines by ID with tombstone filtering instead of replacing the whole list by Count.
        static TranscriptLine CloneLine(TranscriptLine src) =>
            JsonSerializer.Deserialize<TranscriptLine>(JsonSerializer.Serialize(src, Json.Options), Json.Options)!;

        var primaryById = primary.Lines
            .Where(l => !string.IsNullOrEmpty(l.Id))
            .GroupBy(l => l.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var secondaryById = secondary.Lines
            .Where(l => !string.IsNullOrEmpty(l.Id))
            .GroupBy(l => l.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        static bool ShouldTakeManual(bool currentManual, DateTime? currentAt, bool otherManual, DateTime? otherAt)
        {
            if (!otherManual) return false;
            if (!currentManual) return true;
            return otherAt is { } oa && (currentAt is not { } ca || oa > ca);
        }

        var mergedLines = new List<TranscriptLine>(copy.Lines.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var l in copy.Lines)
        {
            if (!string.IsNullOrEmpty(l.Id) && deletedLines.ContainsKey(l.Id))
                continue;
            if (!string.IsNullOrEmpty(l.Id))
                seenIds.Add(l.Id);
            if (!string.IsNullOrEmpty(l.Id) && primaryById.TryGetValue(l.Id, out var orig))
            {
                l.ManualText = orig.ManualText;
                l.ManualSpeaker = orig.ManualSpeaker;
                l.ManualTextAt = orig.ManualTextAt;
                l.ManualSpeakerAt = orig.ManualSpeakerAt;
                l.ViaMicrophone = orig.ViaMicrophone;
            }
            if (!string.IsNullOrEmpty(l.Id) && secondaryById.TryGetValue(l.Id, out var other))
            {
                if (other.Starred == true) l.Starred = true;
                if (ShouldTakeManual(l.ManualText, l.ManualTextAt, other.ManualText, other.ManualTextAt))
                {
                    l.Src = other.Src;
                    l.Dst = other.Dst;
                    l.SrcLang = other.SrcLang;
                    l.DstLang = other.DstLang;
                    l.Fixes = other.Fixes?.Select(f => new LineFix { From = f.From, To = f.To }).ToList();
                    l.ManualText = true;
                    l.ManualTextAt = other.ManualTextAt;
                }
                if (ShouldTakeManual(l.ManualSpeaker, l.ManualSpeakerAt, other.ManualSpeaker, other.ManualSpeakerAt))
                {
                    l.Speaker = other.Speaker;
                    l.Voice = other.Voice;
                    l.ManualSpeaker = true;
                    l.ManualSpeakerAt = other.ManualSpeakerAt;
                }
            }
            mergedLines.Add(l);
        }

        // Insert non-deleted lines present only on the secondary side in timestamp order while preserving primary relative order.
        foreach (var secLine in secondary.Lines)
        {
            if (string.IsNullOrEmpty(secLine.Id) || deletedLines.ContainsKey(secLine.Id) || !seenIds.Add(secLine.Id))
                continue;
            var added = CloneLine(secLine);
            added.ManualText = secLine.ManualText;
            added.ManualSpeaker = secLine.ManualSpeaker;
            added.ManualTextAt = secLine.ManualTextAt;
            added.ManualSpeakerAt = secLine.ManualSpeakerAt;
            added.ViaMicrophone = secLine.ViaMicrophone;
            var insertAt = mergedLines.Count;
            for (var i = 0; i < mergedLines.Count; i++)
            {
                if (mergedLines[i].T > added.T)
                {
                    insertAt = i;
                    break;
                }
            }
            mergedLines.Insert(insertAt, added);
        }
        copy.Lines = mergedLines;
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

    private sealed record CachedSessionHash(
        long EditVersion,
        long NotesVersion,
        int LineCount,
        long EndedAtTicks,
        DateTime StartedAtUtc,
        string Sha256);

    private sealed record StagedSessionPayload(
        CachedSessionHash Fingerprint,
        byte[] Bytes);

    private sealed record LocalSessionMeta(string Id, string Sha256, DateTime UpdatedAt);
    private sealed record SerializedSession(Session Session, byte[] Bytes, string Sha256, DateTime UpdatedAt);
    private sealed record SerializedUpload(string Id, DateTime StartedAtUtc, byte[] Bytes, string Sha256, DateTime UpdatedAt, CachedSessionHash? NewHashCache);

    private sealed class LocalSnapshot
    {
        public Dictionary<string, LocalSessionMeta> Sessions { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedSessions { get; init; } = new(StringComparer.Ordinal);
        // Ephemeral per-sync serialized payloads only for modified/new sessions about to upload; never persisted across syncs.
        public Dictionary<string, StagedSessionPayload> PendingUploadPayloads { get; init; } = new(StringComparer.Ordinal);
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
        var pendingUploadPayloads = new Dictionary<string, StagedSessionPayload>(StringComparer.Ordinal);
        foreach (var s in store.All)
        {
            if (s.Id == liveId) continue;
            if (!store.TryGetSyncFingerprint(s.Id, out var editVer, out var notesVer, out var lineCount, out var endedAt, out var startedAt))
                continue;
            if (endedAt == null || lineCount == 0) continue;

            var startedAtUtc = startedAt.ToUniversalTime();
            var endedAtTicks = endedAt.Value.Ticks;
            string sha;
            if (sessionHashCache.TryGetValue(s.Id, out var cached)
                && cached.EditVersion == editVer
                && cached.NotesVersion == notesVer
                && cached.LineCount == lineCount
                && cached.EndedAtTicks == endedAtTicks
                && cached.StartedAtUtc == startedAtUtc)
            {
                sha = cached.Sha256;
            }
            else
            {
                var snapWithVer = store.SnapshotWithVersion(s.Id);
                if (snapWithVer is not { } swv || swv.Snapshot.EndedAt == null || swv.Snapshot.Lines.Count == 0)
                    continue;
                var snap = swv.Snapshot;
                var bytes = SerializeSessionBytes(snap);
                sha = SyncCodec.Sha256Hex(bytes);
                var hashEntry = new CachedSessionHash(
                    swv.EditVersion,
                    swv.NotesVersion,
                    snap.Lines.Count,
                    snap.EndedAt.Value.Ticks,
                    snap.StartedAt.ToUniversalTime(),
                    sha);
                sessionHashCache[s.Id] = hashEntry;

                // Retain serialized bytes strictly within this single sync attempt and only when upload is likely needed.
                if (!state.KnownSessions.TryGetValue(s.Id, out var prevKnown)
                    || !string.Equals(prevKnown.Sha256, sha, StringComparison.Ordinal))
                {
                    pendingUploadPayloads[s.Id] = new StagedSessionPayload(hashEntry, bytes);
                }
            }

            var meta = new LocalSessionMeta(s.Id, sha, now);
            if (state.KnownSessions.TryGetValue(s.Id, out var known) && string.Equals(known.Sha256, meta.Sha256, StringComparison.Ordinal))
                meta = meta with { UpdatedAt = known.UpdatedAt };
            sessions[s.Id] = meta;
        }

        if (sessionHashCache.Count > sessions.Count)
        {
            foreach (var cachedId in sessionHashCache.Keys.ToArray())
                if (!sessions.ContainsKey(cachedId))
                    sessionHashCache.Remove(cachedId);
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
            PendingUploadPayloads = pendingUploadPayloads,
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
        MeetingAccess.Valid(session.Id)
        && session.Id != store.LiveId
        && session.EndedAt != null
        && session.Lines.Count > 0;

    private static byte[] SerializeSessionPayloadBytes(Session s)
    {
        Dictionary<string, SyncLineMeta>? lineMeta = null;
        foreach (var l in s.Lines)
        {
            if ((!l.ManualText && !l.ManualSpeaker) || string.IsNullOrEmpty(l.Id)) continue;
            lineMeta ??= new(StringComparer.Ordinal);
            lineMeta[l.Id] = new SyncLineMeta
            {
                ManualText = l.ManualText,
                ManualSpeaker = l.ManualSpeaker,
                ManualTextAt = l.ManualTextAt,
                ManualSpeakerAt = l.ManualSpeakerAt,
            };
        }
        if (lineMeta != null)
            lineMeta = lineMeta.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        Dictionary<string, DateTime>? deletedLines = null;
        if (s.DeletedLines is { Count: > 0 })
        {
            var cutoff = DateTime.UtcNow - TombstoneRetention;
            var active = s.DeletedLines
                .Where(kv => !string.IsNullOrEmpty(kv.Key) && kv.Value >= cutoff)
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            if (active.Count > 0) deletedLines = active;
        }

        // Preserve bare Session JSON (and identical SHA-256) when there is no manual edit or deletion metadata.
        if (lineMeta == null && deletedLines == null)
            return JsonSerializer.SerializeToUtf8Bytes(s, Json.Options);

        var payload = new SyncSessionPayload
        {
            SyncVersion = 2,
            Session = s,
            LineMeta = lineMeta,
            DeletedLines = deletedLines,
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload, Json.Options);
    }

    private byte[] SerializeSessionBytes(Session s)
    {
        Interlocked.Increment(ref sessionSerializeCount);
        return SerializeSessionPayloadBytes(s);
    }

    private static Session DeserializeSyncedSession(byte[] utf8Json)
    {
        bool isEnvelope;
        try
        {
            using var doc = JsonDocument.Parse(utf8Json);
            isEnvelope = doc.RootElement.ValueKind == JsonValueKind.Object
                && (doc.RootElement.TryGetProperty("syncVersion", out _) || doc.RootElement.TryGetProperty("SyncVersion", out _))
                && (doc.RootElement.TryGetProperty("session", out _) || doc.RootElement.TryGetProperty("Session", out _));
        }
        catch (JsonException ex)
        {
            throw new SyncTransportException(SyncFailure.CorruptData, "Invalid JSON for SyncSessionPayload", inner: ex);
        }

        if (!isEnvelope)
            return Deserialize<Session>(utf8Json);

        var payload = Deserialize<SyncSessionPayload>(utf8Json);
        var session = payload.Session ?? throw new SyncTransportException(SyncFailure.CorruptData, "Missing session in SyncSessionPayload");
        if (payload.LineMeta is { Count: > 0 })
        {
            foreach (var l in session.Lines)
            {
                if (!string.IsNullOrEmpty(l.Id) && payload.LineMeta.TryGetValue(l.Id, out var meta) && meta != null)
                {
                    l.ManualText = meta.ManualText;
                    l.ManualSpeaker = meta.ManualSpeaker;
                    l.ManualTextAt = meta.ManualTextAt;
                    l.ManualSpeakerAt = meta.ManualSpeakerAt;
                }
            }
        }
        if (payload.DeletedLines is { Count: > 0 })
            session.DeletedLines = new Dictionary<string, DateTime>(payload.DeletedLines, StringComparer.Ordinal);
        return session;
    }

    private SerializedUpload? LoadSerializedUpload(string id, DateTime updatedAt, StagedSessionPayload? staged)
    {
        if (staged != null
            && store.TryGetSyncFingerprint(id, out var editVer, out var notesVer, out var lineCount, out var endedAt, out var startedAt)
            && endedAt != null
            && lineCount > 0
            && staged.Fingerprint.EditVersion == editVer
            && staged.Fingerprint.NotesVersion == notesVer
            && staged.Fingerprint.LineCount == lineCount
            && staged.Fingerprint.EndedAtTicks == endedAt.Value.Ticks
            && staged.Fingerprint.StartedAtUtc == startedAt.ToUniversalTime())
        {
            return new SerializedUpload(id, staged.Fingerprint.StartedAtUtc, staged.Bytes, staged.Fingerprint.Sha256, updatedAt, NewHashCache: null);
        }

        var snapWithVer = store.SnapshotWithVersion(id);
        if (snapWithVer is not { } swv || swv.Snapshot.EndedAt == null || swv.Snapshot.Lines.Count == 0)
            return null;
        var snap = swv.Snapshot;
        var bytes = SerializeSessionBytes(snap);
        var sha = SyncCodec.Sha256Hex(bytes);
        var startedAtUtc = snap.StartedAt.ToUniversalTime();
        var freshHashCache = new CachedSessionHash(
            swv.EditVersion,
            swv.NotesVersion,
            snap.Lines.Count,
            snap.EndedAt.Value.Ticks,
            startedAtUtc,
            sha);
        return new SerializedUpload(id, startedAtUtc, bytes, sha, updatedAt, freshHashCache);
    }

    private static LocalSessionMeta ComputeSessionMeta(Session s, DateTime updatedAt)
    {
        var bytes = SerializeSessionPayloadBytes(s);
        return new(s.Id, SyncCodec.Sha256Hex(bytes), updatedAt);
    }

    private SerializedSession SerializeSession(Session s, DateTime updatedAt)
    {
        var bytes = SerializeSessionBytes(s);
        return new(s, bytes, SyncCodec.Sha256Hex(bytes), updatedAt);
    }

    private static string SessionRemotePath(string id, DateTime startedAt, string sha256, bool encrypted)
    {
        var bucket = startedAt.ToUniversalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var tag = sha256.Length >= 16 ? sha256[..16] : sha256;
        var suffix = encrypted ? ".e2" : "";
        return SyncPathValidator.ValidateRelativePath($"sessions/{bucket}/{id}.{tag}{suffix}.dat");
    }

    private static string MetaRemotePath(string baseName, string sha256, bool encrypted)
    {
        var tag = sha256.Length >= 16 ? sha256[..16] : sha256;
        var suffix = encrypted ? ".e2" : "";
        return SyncPathValidator.ValidateRelativePath($"meta/{baseName}.{tag}{suffix}.dat");
    }

    private static async Task UploadBytesAsync(ISyncTransport transport, string path, byte[] plainBytes, byte[]? key, CancellationToken ct)
    {
        SyncPathValidator.ValidateRelativePath(path);
        var encoded = SyncCodec.EncodeWithAad(plainBytes, key, path);
        await transport.PutAsync(path, encoded, "application/octet-stream", null, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]?> DownloadBlobPlainAsync(ISyncTransport transport, string path, string? expectedSha256, byte[]? key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        SyncPathValidator.ValidateRelativePath(path);
        var blob = await transport.GetAsync(path, null, ct).ConfigureAwait(false);
        if (blob.Status == SyncBlobStatus.NotFound)
        {
            if (!string.IsNullOrEmpty(expectedSha256))
                throw new StaleRemoteBlobException(isHashMismatch: false, $"Remote blob missing: {path}");
            return null;
        }
        if (blob.Status != SyncBlobStatus.Ok || blob.Data is not { Length: > 0 }) return null;
        var plain = SyncCodec.DecodeWithAad(blob.Data, key, path);
        if (!string.IsNullOrEmpty(expectedSha256)
            && !string.Equals(SyncCodec.Sha256Hex(plain), expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StaleRemoteBlobException(isHashMismatch: true, $"Remote blob SHA-256 mismatch: {path}");
        }
        return plain;
    }

    private static async Task<Session?> DownloadSessionAsync(ISyncTransport transport, string path, string? expectedSha256, byte[]? key, CancellationToken ct)
    {
        var plain = await DownloadBlobPlainAsync(transport, path, expectedSha256, key, ct).ConfigureAwait(false);
        if (plain is not { Length: > 0 }) return null;
        var session = DeserializeSyncedSession(plain);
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
            DisposeReusableResources();
            syncGate.Dispose();
            disposeCts.Dispose();
        }
    }
}
