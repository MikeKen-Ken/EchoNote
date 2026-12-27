using System.Globalization;
using System.Reflection;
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
    private readonly object stateFileGate = new();
    private readonly object localChangeGate = new();
    private readonly Dictionary<string, DateTime> pendingLocalDeletions = new(StringComparer.Ordinal);
    private readonly string? storeRootDir;
    private readonly string? glossaryFilePath;
    private readonly string? glossaryScopesPath;
    private readonly string? voicesFilePath;
    private readonly string? templatesFilePath;
    private volatile bool applyingSyncedCommit;
    private int glossaryMemDirty;
    private int orgMemDirty;
    private int voicesMemDirty;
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
    private int metadataSerializeCount;
    private SyncStatus status = new(SyncState.Idle);
    private Timer? debounceTimer;
    private int gateUsers;
    private bool disposed;

    internal int SessionSerializeCountForTest => Volatile.Read(ref sessionSerializeCount);
    internal int MetadataSerializeCountForTest => Volatile.Read(ref metadataSerializeCount);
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

        try { storeRootDir = Path.GetDirectoryName(store.Folder("20260101-000000-0000")); }
        catch { storeRootDir = null; }
        glossaryFilePath = typeof(Glossary).GetField("path", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(glossary) as string;
        if (!string.IsNullOrEmpty(glossaryFilePath))
        {
            var glDir = Path.GetDirectoryName(glossaryFilePath);
            if (!string.IsNullOrEmpty(glDir))
                glossaryScopesPath = Path.Combine(glDir, Path.GetFileNameWithoutExtension(glossaryFilePath) + "-groups.json");
        }
        if (voices != null)
            voicesFilePath = typeof(VoiceLibrary).GetField("path", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(voices) as string;
        var stateDir = Path.GetDirectoryName(statePath);
        templatesFilePath = !string.IsNullOrEmpty(stateDir) ? Path.Combine(stateDir, "templates.json") : null;

        store.SessionDeleted += OnLocalSessionDeleted;
        store.Changed += OnStoreChanged;
        glossary.Changed += OnGlossaryChanged;
        if (voices != null) voices.Changed += OnVoicesChanged;

        var initial = LoadState();
        if (initial.LastSyncAt is { } last)
            status = new(SyncState.Idle, LastSyncAt: last);
    }

    private void OnStoreChanged()
    {
        if (!applyingSyncedCommit)
            Volatile.Write(ref orgMemDirty, 1);
    }

    private void OnGlossaryChanged()
    {
        if (!applyingSyncedCommit)
            Volatile.Write(ref glossaryMemDirty, 1);
    }

    private void OnVoicesChanged()
    {
        if (!applyingSyncedCommit)
            Volatile.Write(ref voicesMemDirty, 1);
    }

    private void OnLocalSessionDeleted(string id)
    {
        if (applyingSyncedCommit || string.IsNullOrEmpty(id)) return;
        lock (statusGate)
        {
            if (disposed) return;
        }
        var deletedAt = DateTime.UtcNow;
        lock (localChangeGate)
            pendingLocalDeletions.TryAdd(id, deletedAt);

        TryPersistLocalDeletion(id, deletedAt);
    }

    private void TryPersistLocalDeletion(string id, DateTime deletedAt)
    {
        lock (stateFileGate)
        {
            if (!File.Exists(statePath)) return;
            var state = LoadStateLocked();
            if (!state.KnownSessions.ContainsKey(id)) return;
            state.DeletedAtUtc ??= new(StringComparer.Ordinal);
            if (state.DeletedAtUtc.ContainsKey(id)) return;
            state.DeletedAtUtc[id] = deletedAt;
            SaveStateLocked(state);
        }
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

    private SyncManifest ParseManifestBlob(
        SyncBlobResult manifestBlob,
        byte[]? key,
        DateTime now,
        string fingerprint,
        bool requireEncrypted,
        out string? remoteManifestETag,
        out bool forceReencrypt,
        out bool manifestMissing,
        out bool allowPlaintextBlobMigration)
    {
        remoteManifestETag = null;
        forceReencrypt = false;
        manifestMissing = false;
        allowPlaintextBlobMigration = false;

        if (manifestBlob.Status == SyncBlobStatus.NotFound)
        {
            ClearManifestCache();
            manifestMissing = true;
            return new SyncManifest { Encrypted = key != null, UpdatedAt = now };
        }
        if (manifestBlob.Status == SyncBlobStatus.Ok && manifestBlob.Data is { Length: > 0 })
        {
            var wasEncrypted = SyncCodec.IsEncrypted(manifestBlob.Data);
            var plainManifest = SyncCodec.DecodeWithAad(manifestBlob.Data, key, ManifestPath, requireEncrypted: requireEncrypted);
            var parsed = Deserialize<SyncManifest>(plainManifest);
            if (key != null && !wasEncrypted)
            {
                if (parsed.Encrypted)
                    throw new SyncTransportException(SyncFailure.CorruptData, "Plaintext remote manifest claims encrypted flag.");
                forceReencrypt = true;
                allowPlaintextBlobMigration = true;
            }
            else if (key != null && !parsed.Encrypted)
            {
                forceReencrypt = true;
            }

            remoteManifestETag = manifestBlob.ETag;
            if (!string.IsNullOrEmpty(remoteManifestETag))
                SetManifestCache(fingerprint, remoteManifestETag, parsed);
            else
                ClearManifestCache();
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
        CachedSessionHash? UpdatedHashCache = null,
        bool CacheableAfterUpsert = false);

    private async Task<SyncResult> RunSyncCoreAsync(SyncSettings cfg, string? passphrase, ISyncTransport transport, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var state = LoadState();
        var remoteTarget = $"{cfg.Preset}|{cfg.NormalizedServerUrl()}|{cfg.Bucket.Trim()}|{cfg.EffectiveRegion()}|{cfg.NormalizedFolder()}|{cfg.Username.Trim()}";
        var fingerprint = $"{remoteTarget}|{cfg.EncryptEnabled}";
        var sameRemoteTarget = !string.IsNullOrEmpty(state.RemoteFingerprint)
            && state.RemoteFingerprint.StartsWith(remoteTarget + "|", StringComparison.Ordinal);
        var previouslyEstablishedE2ee = state.E2eeEstablished && sameRemoteTarget;
        if (!string.Equals(state.RemoteFingerprint, fingerprint, StringComparison.Ordinal))
        {
            // Switched remote target or encryption mode: reset ETag/known tracking without deleting any local data.
            // Preserve E2eeEstablished on the same remote target to permanently prevent plaintext downgrade,
            // and keep disk-backed SessionHashCache since local session hashes do not depend on remote config.
            state = new LocalSyncState
            {
                RemoteFingerprint = fingerprint,
                E2eeEstablished = previouslyEstablishedE2ee,
                SessionHashCache = state.SessionHashCache ?? new(StringComparer.Ordinal),
            };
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

        if (state.E2eeEstablished && !cfg.EncryptEnabled)
            throw new SyncTransportException(SyncFailure.PassphraseRequired, "E2EE was previously established for this remote target; plaintext downgrade is prohibited.");

        // 1. Resolve optional E2EE key and check remote encryption header.
        var (key, createdE2eeHeaderThisSync) = await ResolveEncryptionKeyAsync(cfg, passphrase, fingerprint, state.E2eeEstablished, transport, ct).ConfigureAwait(false);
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
                        if (key != null) state.E2eeEstablished = true;
                        UpdatePersistedSessionHashCache(state, local.Sessions, cacheableUpsertIds: null);
                        UpdatePersistedMetadataHashCache(state, local.MetadataCacheEntries);
                        SaveState(state);
                        return new(true, Summary: new(0, 0, 0, false, true));
                    }

                    SyncManifest remoteManifest;
                    string? remoteManifestETag = null;
                    bool forceReencrypt = false;
                    bool manifestMissing = false;
                    bool allowPlaintextBlobMigration = false;
                    var requireEncryptedManifest = state.E2eeEstablished || (key != null && !createdE2eeHeaderThisSync);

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
                            remoteManifest = ParseManifestBlob(manifestBlob, key, now, fingerprint, requireEncryptedManifest, out remoteManifestETag, out forceReencrypt, out manifestMissing, out allowPlaintextBlobMigration);
                        }
                    }
                    else
                    {
                        remoteManifest = ParseManifestBlob(manifestBlob, key, now, fingerprint, requireEncryptedManifest, out remoteManifestETag, out forceReencrypt, out manifestMissing, out allowPlaintextBlobMigration);
                    }

                    var requireEncryptedBlobs = state.E2eeEstablished || (key != null && !allowPlaintextBlobMigration);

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
                                    var pulled = await DownloadSessionAsync(transport, remoteEntry.Path, remoteEntry.Sha256, key, requireEncryptedBlobs, batchToken).ConfigureAwait(false);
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
                                        Downloaded: true,
                                        CacheableAfterUpsert: HasOnlyValidSnapshots(pulled));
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
                                var pulled = await DownloadSessionAsync(transport, remoteEntry.Path, remoteEntry.Sha256, key, requireEncryptedBlobs, batchToken).ConfigureAwait(false);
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
                                    Downloaded: true,
                                    CacheableAfterUpsert: HasOnlyValidSnapshots(pulled));
                            });
                        }
                        else if (locItem != null && remoteExists)
                        {
                            if (string.Equals(locItem.Sha256, remEntry!.Sha256, StringComparison.Ordinal))
                            {
                                if (forceReencrypt)
                                {
                                    var sessionId = id;
                                    var preservedUpdatedAt = remEntry.UpdatedAt;
                                    var oldRemotePath = remEntry.Path;
                                    local.PendingUploadPayloads.TryGetValue(sessionId, out var stagedPayload);
                                    ioWork.Add(async batchToken =>
                                    {
                                        var loaded = LoadSerializedUpload(sessionId, preservedUpdatedAt, stagedPayload);
                                        if (loaded == null) return null;
                                        var path = SessionRemotePath(loaded.Id, loaded.StartedAtUtc, loaded.Sha256, key != null);
                                        await UploadBytesAsync(transport, path, loaded.Bytes, key, batchToken).ConfigureAwait(false);
                                        RecordUpload(path);
                                        var stalePath = !string.IsNullOrEmpty(oldRemotePath) && !string.Equals(oldRemotePath, path, StringComparison.Ordinal)
                                            ? oldRemotePath
                                            : null;
                                        return new SessionReconcileOutcome(
                                            sessionId,
                                            SetLocalSession: new LocalSessionMeta(sessionId, loaded.Sha256, preservedUpdatedAt),
                                            NextManifestEntry: new SyncSessionEntry
                                            {
                                                Id = sessionId,
                                                Path = path,
                                                UpdatedAt = preservedUpdatedAt,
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
                                        SetLocalSession: new LocalSessionMeta(sessionId, loaded.Sha256, loaded.UpdatedAt),
                                        NextManifestEntry: new SyncSessionEntry
                                        {
                                            Id = sessionId,
                                            Path = path,
                                            UpdatedAt = loaded.UpdatedAt,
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
                                    var pulled = await DownloadSessionAsync(transport, remoteEntry.Path, remoteEntry.Sha256, key, requireEncryptedBlobs, batchToken).ConfigureAwait(false);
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
                                            Downloaded: true,
                                            CacheableAfterUpsert: HasOnlyValidSnapshots(merged));
                                    }
                                    var mergedUpdatedAt = now > localUpdatedAt && now > remoteEntry.UpdatedAt
                                        ? now
                                        : (localUpdatedAt >= remoteEntry.UpdatedAt ? localUpdatedAt : remoteEntry.UpdatedAt);
                                    var mergedItem = SerializeSession(merged, mergedUpdatedAt);
                                    var path = SessionRemotePath(merged.Id, merged.StartedAt, mergedItem.Sha256, key != null);
                                    await UploadBytesAsync(transport, path, mergedItem.Bytes, key, batchToken).ConfigureAwait(false);
                                    RecordUpload(path);
                                    var stalePath = !string.IsNullOrEmpty(remoteEntry.Path) && !string.Equals(remoteEntry.Path, path, StringComparison.Ordinal)
                                        ? remoteEntry.Path
                                        : null;
                                    return new SessionReconcileOutcome(
                                        sessionId,
                                        SetLocalSession: new LocalSessionMeta(sessionId, mergedItem.Sha256, mergedUpdatedAt),
                                        NextManifestEntry: new SyncSessionEntry
                                        {
                                            Id = sessionId,
                                            Path = path,
                                            UpdatedAt = mergedUpdatedAt,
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
                                        ManifestChanged: true,
                                        CacheableAfterUpsert: HasOnlyValidSnapshots(merged));
                                });
                            }
                        }
                    }

                    // Release per-sync staged payloads after capturing any needed references for this batch.
                    local.PendingUploadPayloads.Clear();

                    var cacheableUpsertIds = new HashSet<string>(StringComparer.Ordinal);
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
                            if (outcome.CacheableAfterUpsert)
                                cacheableUpsertIds.Add(outcome.Id);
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
                    var (glChanged, glRef, glHash, glIds, glDeleted, glApply, glOldPath) = await SyncGlossaryAsync(transport, key, requireEncryptedBlobs, local, remoteManifest.Glossary, state, now, forceReencrypt, RecordUpload, ct).ConfigureAwait(false);
                    if (glApply != null) pendingLocalCommits.Add(glApply);
                    if (glOldPath != null) pendingRemoteDeletes.Add(glOldPath);
                    if (glChanged) { nextManifest.Glossary = glRef; manifestChanged = true; metaUpdated = true; }
                    else if (glRef != null) nextManifest.Glossary = glRef;

                    var (tplChanged, tplRef, tplHash, tplIds, tplDeleted, tplApply, tplOldPath) = await SyncTemplatesAsync(transport, key, requireEncryptedBlobs, local, remoteManifest.Templates, state, now, forceReencrypt, RecordUpload, ct).ConfigureAwait(false);
                    if (tplApply != null) pendingLocalCommits.Add(tplApply);
                    if (tplOldPath != null) pendingRemoteDeletes.Add(tplOldPath);
                    if (tplChanged) { nextManifest.Templates = tplRef; manifestChanged = true; metaUpdated = true; }
                    else if (tplRef != null) nextManifest.Templates = tplRef;

                    var (orgChanged, orgRef, orgHash, orgGroupIds, orgDeletedGroups, orgSessions, orgClearedSessions, orgApply, orgOldPath) = await SyncOrganizationAsync(transport, key, requireEncryptedBlobs, local, remoteManifest.Organization, state, now, forceReencrypt, RecordUpload, ct).ConfigureAwait(false);
                    if (orgApply != null) pendingLocalCommits.Add(orgApply);
                    if (orgOldPath != null) pendingRemoteDeletes.Add(orgOldPath);
                    if (orgChanged) { nextManifest.Organization = orgRef; manifestChanged = true; metaUpdated = true; }
                    else if (orgRef != null) nextManifest.Organization = orgRef;

                    var (voicesChanged, voicesRef, voicesHash, voiceIds, deletedVoiceIds, voicesApply, voicesOldPath) = voices != null
                        ? await SyncVoicesAsync(transport, key, requireEncryptedBlobs, local, remoteManifest.Voices, state, now, forceReencrypt, RecordUpload, ct).ConfigureAwait(false)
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
                                    var fresh = Deserialize<SyncManifest>(SyncCodec.DecodeWithAad(check.Data, key, ManifestPath, requireEncrypted: key != null || state.E2eeEstablished));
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
                    applyingSyncedCommit = true;
                    try
                    {
                        foreach (var commit in pendingLocalCommits)
                            commit();
                    }
                    finally
                    {
                        applyingSyncedCommit = false;
                    }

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
                    if (key != null) state.E2eeEstablished = true;
                    state.LastManifestETag = finalETag;
                    state.LastSyncAt = now;
                    state.KnownSessions = local.Sessions.ToDictionary(
                        kv => kv.Key,
                        kv => new LocalSyncItem { Sha256 = kv.Value.Sha256, UpdatedAt = kv.Value.UpdatedAt },
                        StringComparer.Ordinal);
                    var prunedDeleted = PruneTombstones(local.DeletedSessions, now);
                    state.DeletedSessions = prunedDeleted;
                    state.DeletedAtUtc = new Dictionary<string, DateTime>(prunedDeleted, StringComparer.Ordinal);
                    lock (localChangeGate)
                    {
                        foreach (var delId in prunedDeleted.Keys)
                            pendingLocalDeletions.Remove(delId);
                    }

                    state.KnownGlossaryHash = glHash;
                    state.KnownGlossaryIds = glIds;
                    state.DeletedGlossaryIds = PruneTombstones(glDeleted, now);

                    state.KnownTemplatesHash = tplHash;
                    state.KnownTemplateIds = tplIds;
                    state.DeletedTemplateIds = PruneTombstones(tplDeleted, now);

                    state.KnownOrgHash = orgHash;
                    state.KnownGroupIds = orgGroupIds;
                    state.DeletedGroupIds = PruneTombstones(orgDeletedGroups, now);
                    state.KnownOrgSessions = orgSessions;
                    state.ClearedOrgSessions = PruneTombstones(orgClearedSessions, now);

                    if (voices != null)
                    {
                        state.KnownVoicesHash = voicesHash;
                        state.KnownVoiceIds = voiceIds;
                        state.DeletedVoiceIds = PruneTombstones(deletedVoiceIds, now);
                    }

                    UpdatePersistedSessionHashCache(state, local.Sessions, cacheableUpsertIds);
                    RefreshPostCommitMetadataHashCache(state, local, glHash, tplHash, orgHash, voicesHash);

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

    private async Task<(byte[]? Key, bool CreatedHeaderThisSync)> ResolveEncryptionKeyAsync(
        SyncSettings cfg,
        string? passphrase,
        string fingerprint,
        bool e2eeEstablished,
        ISyncTransport transport,
        CancellationToken ct)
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
                return (SyncCodec.DeriveKey(passphrase!, cachedE2eeSalt), false);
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
            return (key, false);
        }

        ClearE2eeCache();
        if (e2eeEstablished)
        {
            if (!cfg.EncryptEnabled || string.IsNullOrWhiteSpace(passphrase))
                throw new SyncTransportException(SyncFailure.PassphraseRequired, "E2EE was previously established for this sync folder.");

            // If meta/e2ee.json vanished while manifest.dat still exists, refuse silent downgrade or re-keying.
            var manifestProbe = await transport.GetAsync(ManifestPath, null, ct).ConfigureAwait(false);
            if (manifestProbe.Status != SyncBlobStatus.NotFound)
                throw new SyncTransportException(SyncFailure.CorruptData, "Remote E2EE header missing while manifest still exists.");
        }

        if (!cfg.EncryptEnabled) return (null, false);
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
                return (winnerKey, false);
            }
            throw new SyncTransportException(SyncFailure.ConflictRetryExhausted, "Concurrent E2EE header initialization conflict.");
        }
        if (!string.IsNullOrEmpty(put.ETag))
            SetE2eeCache(fingerprint, put.ETag, passphraseHash, newSalt, newHeader.Check);
        return (newKey, !e2eeEstablished);
    }

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> Ids, Dictionary<string, DateTime> Deleted, Action? ApplyLocal, string? OldPath)> SyncGlossaryAsync(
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
        var localModified = !string.Equals(local.GlossaryHash, state.KnownGlossaryHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownGlossaryHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
            return (false, remoteRef, local.GlossaryHash, local.GlossaryIds, local.DeletedGlossaryIds, null, null);

        SyncGlossaryPayload? remotePayload = null;
        if (remoteExists)
        {
            var plain = await DownloadBlobPlainAsync(transport, remoteRef!.Path, remoteRef.Sha256, key, requireEncrypted, ct).ConfigureAwait(false);
            if (plain is { Length: > 0 })
                remotePayload = Deserialize<SyncGlossaryPayload>(plain);
        }

        var localGlossary = local.GetGlossary();
        var merged = MergeGlossary(localGlossary, remotePayload, localModified, remoteModified);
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

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> GroupIds, Dictionary<string, DateTime> DeletedGroups, Dictionary<string, SyncOrganizationEntry> Sessions, Dictionary<string, DateTime> ClearedSessions, Action? ApplyLocal, string? OldPath)> SyncOrganizationAsync(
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
        var localModified = !string.Equals(local.OrgHash, state.KnownOrgHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownOrgHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
        {
            var existingCleared = state.ClearedOrgSessions ?? new Dictionary<string, DateTime>(StringComparer.Ordinal);
            return (false, remoteRef, local.OrgHash, local.GroupIds, local.DeletedGroupIds, state.KnownOrgSessions, existingCleared, null, null);
        }

        SyncOrganizationPayload? remotePayload = null;
        if (remoteExists)
        {
            var plain = await DownloadBlobPlainAsync(transport, remoteRef!.Path, remoteRef.Sha256, key, requireEncrypted, ct).ConfigureAwait(false);
            if (plain is { Length: > 0 })
                remotePayload = Deserialize<SyncOrganizationPayload>(plain);
        }

        var localOrg = local.GetOrganization();
        var merged = MergeOrganization(localOrg, remotePayload, localModified, remoteModified, state.KnownOrgSessions);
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
        var finalCleared = merged.ClearedSessions ?? new Dictionary<string, DateTime>(StringComparer.Ordinal);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalGroupIds, merged.DeletedGroupIds, merged.Sessions, finalCleared, applyLocal, oldPath);
    }

    internal static SyncOrganizationPayload MergeOrganization(
        SyncOrganizationPayload local,
        SyncOrganizationPayload? remote,
        bool localModified,
        bool remoteModified,
        IReadOnlyDictionary<string, SyncOrganizationEntry>? knownSessions = null)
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
        string? MapGroup(string? gid) =>
            gid != null && idToCanonicalId.TryGetValue(gid, out var cid) && validGroupIds.Contains(cid)
                ? cid
                : null;

        var clearedSessions = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        if (local.ClearedSessions != null)
            foreach (var (sid, at) in local.ClearedSessions)
                clearedSessions[sid] = at;
        if (remote.ClearedSessions != null)
            foreach (var (sid, at) in remote.ClearedSessions)
                if (!clearedSessions.TryGetValue(sid, out var existing) || at > existing)
                    clearedSessions[sid] = at;

        static DateTime? MaxTime(DateTime? a, DateTime? b) =>
            a == null ? b : b == null ? a : (a >= b ? a : b);

        var allSessionIds = local.Sessions.Keys
            .Concat(remote.Sessions.Keys)
            .Concat(clearedSessions.Keys)
            .Distinct(StringComparer.Ordinal);

        var sessions = new Dictionary<string, SyncOrganizationEntry>(StringComparer.Ordinal);
        foreach (var sid in allSessionIds)
        {
            var hasL = local.Sessions.TryGetValue(sid, out var l);
            var hasR = remote.Sessions.TryGetValue(sid, out var r);
            SyncOrganizationEntry? k = null;
            var hasK = knownSessions != null && knownSessions.TryGetValue(sid, out k);
            var hasCleared = clearedSessions.TryGetValue(sid, out var clearedAt);
            var lGroup = MapGroup(l?.GroupId);
            var rGroup = MapGroup(r?.GroupId);
            var kGroup = MapGroup(k?.GroupId);

            SyncOrganizationEntry? chosen = null;

            if (localModified && !remoteModified)
            {
                if (hasL)
                {
                    chosen = new SyncOrganizationEntry
                    {
                        GroupId = lGroup,
                        Archived = l!.Archived,
                        UpdatedAt = l.UpdatedAt,
                        ArchivedAt = l.ArchivedAt,
                    };
                }
                else if (hasR && !hasK && !hasCleared)
                {
                    // Remote entry unknown to local (e.g. first sync).
                    chosen = new SyncOrganizationEntry
                    {
                        GroupId = rGroup,
                        Archived = r!.Archived,
                        UpdatedAt = r.UpdatedAt,
                        ArchivedAt = r.ArchivedAt,
                    };
                }
            }
            else if (!localModified && remoteModified)
            {
                if (hasR)
                {
                    chosen = new SyncOrganizationEntry
                    {
                        GroupId = rGroup,
                        Archived = r!.Archived,
                        UpdatedAt = r.UpdatedAt,
                        ArchivedAt = r.ArchivedAt,
                    };
                }
                else if (hasL && !hasK && !hasCleared)
                {
                    chosen = new SyncOrganizationEntry
                    {
                        GroupId = lGroup,
                        Archived = l!.Archived,
                        UpdatedAt = l.UpdatedAt,
                        ArchivedAt = l.ArchivedAt,
                    };
                }
            }
            else
            {
                // Both sides modified (or first-time merge): 3-way + per-session timestamp resolution.
                if (hasL && !hasR)
                {
                    var localChanged = !hasK || !string.Equals(lGroup, kGroup, StringComparison.Ordinal) || l!.Archived != k!.Archived;
                    var remoteCleared = hasCleared || hasK;
                    if (!remoteCleared || (localChanged && l!.UpdatedAt is { } lu && (!hasCleared || lu > clearedAt)))
                    {
                        chosen = new SyncOrganizationEntry
                        {
                            GroupId = lGroup,
                            Archived = l!.Archived,
                            UpdatedAt = l.UpdatedAt,
                            ArchivedAt = l.ArchivedAt,
                        };
                    }
                }
                else if (!hasL && hasR)
                {
                    var remoteChanged = !hasK || !string.Equals(rGroup, kGroup, StringComparison.Ordinal) || r!.Archived != k!.Archived;
                    var localCleared = hasCleared || hasK;
                    if (!localCleared || (remoteChanged && r!.UpdatedAt is { } ru && (!hasCleared || ru > clearedAt)))
                    {
                        chosen = new SyncOrganizationEntry
                        {
                            GroupId = rGroup,
                            Archived = r!.Archived,
                            UpdatedAt = r.UpdatedAt,
                            ArchivedAt = r.ArchivedAt,
                        };
                    }
                }
                else if (hasL && hasR)
                {
                    var lGroupChanged = !hasK || !string.Equals(lGroup, kGroup, StringComparison.Ordinal);
                    var rGroupChanged = !hasK || !string.Equals(rGroup, kGroup, StringComparison.Ordinal);
                    string? finalGroup;
                    if (lGroupChanged && !rGroupChanged) finalGroup = lGroup;
                    else if (rGroupChanged && !lGroupChanged) finalGroup = rGroup;
                    else if (l!.UpdatedAt is { } lu && r!.UpdatedAt is { } ru && lu != ru) finalGroup = lu > ru ? lGroup : rGroup;
                    else finalGroup = rGroup ?? lGroup;

                    var lArchChanged = !hasK || l!.Archived != k!.Archived;
                    var rArchChanged = !hasK || r!.Archived != k!.Archived;
                    bool finalArchived;
                    if (lArchChanged && !rArchChanged) finalArchived = l!.Archived;
                    else if (rArchChanged && !lArchChanged) finalArchived = r!.Archived;
                    else
                    {
                        var lArchAt = l!.ArchivedAt ?? l.UpdatedAt;
                        var rArchAt = r!.ArchivedAt ?? r.UpdatedAt;
                        if (lArchAt is { } la && rArchAt is { } ra && la != ra)
                            finalArchived = la > ra ? l.Archived : r.Archived;
                        else if (lArchAt != null && rArchAt == null)
                            finalArchived = l.Archived;
                        else if (rArchAt != null && lArchAt == null)
                            finalArchived = r.Archived;
                        else
                            finalArchived = r.Archived;
                    }

                    chosen = new SyncOrganizationEntry
                    {
                        GroupId = finalGroup,
                        Archived = finalArchived,
                        UpdatedAt = MaxTime(l!.UpdatedAt, r!.UpdatedAt),
                        ArchivedAt = MaxTime(l.ArchivedAt ?? l.UpdatedAt, r.ArchivedAt ?? r.UpdatedAt),
                    };
                }
            }

            if (chosen != null && (chosen.GroupId != null || chosen.Archived))
            {
                sessions[sid] = chosen;
                if (hasCleared && chosen.UpdatedAt is { } cu && cu > clearedAt)
                    clearedSessions.Remove(sid);
            }
        }

        return new SyncOrganizationPayload
        {
            Groups = groups,
            Sessions = sessions,
            DeletedGroupIds = deletedGroups,
            ClearedSessions = clearedSessions.Count > 0 ? clearedSessions : null,
        };
    }

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> Ids, Dictionary<string, DateTime> Deleted, Action? ApplyLocal, string? OldPath)> SyncVoicesAsync(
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
        var localModified = !string.Equals(local.VoicesHash, state.KnownVoicesHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownVoicesHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
            return (false, remoteRef, local.VoicesHash, local.VoiceIds, local.DeletedVoiceIds, null, null);

        SyncVoicesPayload? remotePayload = null;
        if (remoteExists)
        {
            var plain = await DownloadBlobPlainAsync(transport, remoteRef!.Path, remoteRef.Sha256, key, requireEncrypted, ct).ConfigureAwait(false);
            if (plain is { Length: > 0 })
                remotePayload = Deserialize<SyncVoicesPayload>(plain);
        }

        var localVoices = local.GetVoices();
        var merged = MergeVoices(localVoices, remotePayload, localModified, remoteModified);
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

    internal const string UserNotesConflictSeparator = "\n\n--- [同步冲突 · 另一端笔记] ---\n";

    private static TranscriptLine CloneLine(TranscriptLine src) => new()
    {
        Id = src.Id,
        T = src.T,
        Speaker = src.Speaker,
        ManualSpeaker = src.ManualSpeaker,
        ManualText = src.ManualText,
        ManualSpeakerAt = src.ManualSpeakerAt,
        ManualTextAt = src.ManualTextAt,
        ViaMicrophone = src.ViaMicrophone,
        Src = src.Src,
        Dst = src.Dst,
        SrcLang = src.SrcLang,
        DstLang = src.DstLang,
        Voice = src.Voice,
        End = src.End,
        Fixes = src.Fixes?.Select(f => new LineFix { From = f.From, To = f.To }).ToList(),
        Starred = src.Starred,
    };

    private static NoteItem CloneNoteItem(NoteItem src) => new()
    {
        Text = src.Text,
        Owner = src.Owner,
        Due = src.Due,
        Support = src.Support,
        T = src.T,
        Done = src.Done,
        Sources = [.. src.Sources],
    };

    private static NoteTopic CloneNoteTopic(NoteTopic src) => new()
    {
        Start = src.Start,
        Title = src.Title,
        Summary = src.Summary,
        Points = [.. src.Points],
        PointTimes = src.PointTimes == null ? null : [.. src.PointTimes],
        PointSources = src.PointSources.Select(s => new HashSet<int>(s)).ToList(),
        Fishbone = src.Fishbone == null ? null : new Fishbone
        {
            Question = src.Fishbone.Question,
            Branches = src.Fishbone.Branches.Select(b => new FishboneBranch
            {
                Label = b.Label,
                Detail = b.Detail,
                T = b.T,
                Support = b.Support,
            }).ToList(),
        },
    };

    private static NoteTerm CloneNoteTerm(NoteTerm src) => new()
    {
        Name = src.Name,
        Note = src.Note,
        Heard = [.. src.Heard],
    };

    private static Session CloneSessionStructure(Session src) => new()
    {
        Id = src.Id,
        Title = src.Title,
        StartedAt = src.StartedAt,
        EndedAt = src.EndedAt,
        HasAudio = src.HasAudio,
        AudioStart = src.AudioStart,
        AutomaticNotesDisabled = src.AutomaticNotesDisabled,
        Notes = src.Notes?.DeepClone(),
        Renamed = src.Renamed,
        TemplateId = src.TemplateId,
        VoiceNames = src.VoiceNames == null ? null : new Dictionary<string, string>(src.VoiceNames, StringComparer.Ordinal),
        VoiceGuesses = src.VoiceGuesses == null ? null : new Dictionary<string, VoiceGuess>(src.VoiceGuesses, StringComparer.Ordinal),
        SpeakerDisplay = src.SpeakerDisplay,
        UserNotes = src.UserNotes,
        VoiceVectors = src.VoiceVectors == null
            ? null
            : src.VoiceVectors.ToDictionary(kv => kv.Key, kv => (float[])kv.Value.Clone(), StringComparer.Ordinal),
        Snapshots = src.Snapshots?.Select(x => new MeetingSnapshot
        {
            Id = x.Id,
            T = x.T,
            FileName = x.FileName,
            Caption = x.Caption,
            CreatedAt = x.CreatedAt,
        }).ToList(),
    };

    private static string? MergeUserNotesConservative(string? primaryNotes, string? secondaryNotes)
    {
        var p = primaryNotes?.Trim();
        var s = secondaryNotes?.Trim();
        if (string.IsNullOrEmpty(p)) return string.IsNullOrEmpty(s) ? primaryNotes : secondaryNotes;
        if (string.IsNullOrEmpty(s)) return primaryNotes;
        if (string.Equals(p, s, StringComparison.Ordinal)) return primaryNotes;
        if (p.Contains(s, StringComparison.Ordinal)) return primaryNotes;
        if (s.Contains(p, StringComparison.Ordinal)) return secondaryNotes;
        return p + UserNotesConflictSeparator + s;
    }

    private static void MergeNoteItemsConservative(List<NoteItem> target, List<NoteItem> source, bool isTodo)
    {
        if (source.Count == 0) return;
        var byText = new Dictionary<string, NoteItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in target)
        {
            var key = item.Text?.Trim();
            if (!string.IsNullOrEmpty(key))
                byText.TryAdd(key, item);
        }
        foreach (var item in source)
        {
            var key = item.Text?.Trim();
            if (string.IsNullOrEmpty(key)) continue;
            if (byText.TryGetValue(key, out var existing))
            {
                if (isTodo && item.Done == true) existing.Done = true;
                if (string.IsNullOrWhiteSpace(existing.Owner) && !string.IsNullOrWhiteSpace(item.Owner))
                    existing.Owner = item.Owner;
                if (string.IsNullOrWhiteSpace(existing.Due) && !string.IsNullOrWhiteSpace(item.Due))
                    existing.Due = item.Due;
                existing.T ??= item.T;
            }
            else
            {
                var cloned = CloneNoteItem(item);
                target.Add(cloned);
                byText[key] = cloned;
            }
        }
    }

    private static void MergeMeetingNotesConservative(MeetingNotes primary, MeetingNotes secondary)
    {
        if (string.IsNullOrWhiteSpace(primary.Title) && !string.IsNullOrWhiteSpace(secondary.Title))
            primary.Title = secondary.Title;
        if (string.IsNullOrWhiteSpace(primary.Summary) && !string.IsNullOrWhiteSpace(secondary.Summary))
            primary.Summary = secondary.Summary;
        primary.TemplateId ??= secondary.TemplateId;
        primary.Final |= secondary.Final;
        primary.Covered = Math.Max(primary.Covered, secondary.Covered);
        if (secondary.UpdatedAt is { } secUpd && (primary.UpdatedAt is not { } priUpd || secUpd > priUpd))
            primary.UpdatedAt = secUpd;

        // Topics: preserve primary topics, fill missing fields on title match, append distinct topics in time order.
        if (primary.Topics.Count == 0 && secondary.Topics.Count > 0)
        {
            foreach (var t in secondary.Topics) primary.Topics.Add(CloneNoteTopic(t));
        }
        else if (secondary.Topics.Count > 0)
        {
            var topicByTitle = new Dictionary<string, NoteTopic>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in primary.Topics)
            {
                var k = t.Title?.Trim();
                if (!string.IsNullOrEmpty(k)) topicByTitle.TryAdd(k, t);
            }
            var appended = false;
            foreach (var st in secondary.Topics)
            {
                var k = st.Title?.Trim();
                if (!string.IsNullOrEmpty(k) && topicByTitle.TryGetValue(k, out var existing))
                {
                    if (string.IsNullOrWhiteSpace(existing.Summary) && !string.IsNullOrWhiteSpace(st.Summary))
                        existing.Summary = st.Summary;
                    if (existing.Points.Count == 0 && st.Points.Count > 0)
                    {
                        existing.Points.AddRange(st.Points);
                        if (st.PointTimes != null) existing.PointTimes = [.. st.PointTimes];
                    }
                    if (existing.Fishbone == null && st.Fishbone != null)
                        existing.Fishbone = CloneNoteTopic(st).Fishbone;
                }
                else if (!string.IsNullOrEmpty(k))
                {
                    var cloned = CloneNoteTopic(st);
                    primary.Topics.Add(cloned);
                    topicByTitle[k] = cloned;
                    appended = true;
                }
            }
            if (appended)
                primary.Topics = primary.Topics.OrderBy(t => t.Start).ToList();
        }

        // Terms: union distinct terms by Name and enrich missing Note / Heard spellings.
        if (secondary.Terms.Count > 0)
        {
            var termByName = new Dictionary<string, NoteTerm>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in primary.Terms)
            {
                var k = t.Name?.Trim();
                if (!string.IsNullOrEmpty(k)) termByName.TryAdd(k, t);
            }
            foreach (var st in secondary.Terms)
            {
                var k = st.Name?.Trim();
                if (string.IsNullOrEmpty(k)) continue;
                if (termByName.TryGetValue(k, out var existing))
                {
                    if (string.IsNullOrWhiteSpace(existing.Note) && !string.IsNullOrWhiteSpace(st.Note))
                        existing.Note = st.Note;
                    if (st.Heard.Count > 0)
                        existing.Heard = existing.Heard.Concat(st.Heard).Distinct(StringComparer.Ordinal).ToList();
                }
                else
                {
                    var cloned = CloneNoteTerm(st);
                    primary.Terms.Add(cloned);
                    termByName[k] = cloned;
                }
            }
        }

        // Preserve completed todo checkmarks from either side (exact key match across Todos + todo Sections).
        static string TodoKey(NoteItem x) => $"{x.Text?.Trim()}|{x.Owner?.Trim()}|{x.Due?.Trim()}";
        var doneKeys = secondary.Todos.Where(t => t.Done == true).Select(TodoKey).ToHashSet(StringComparer.Ordinal);
        if (secondary.Sections != null)
        {
            foreach (var sec in secondary.Sections.Where(TodoCenter.IsTodoSection))
                foreach (var t in sec.Items.Where(t => t.Done == true))
                    doneKeys.Add(TodoKey(t));
        }
        if (doneKeys.Count > 0)
        {
            foreach (var t in primary.Todos)
                if (doneKeys.Contains(TodoKey(t))) t.Done = true;
            if (primary.Sections != null)
                foreach (var sec in primary.Sections.Where(TodoCenter.IsTodoSection))
                    foreach (var t in sec.Items)
                        if (doneKeys.Contains(TodoKey(t))) t.Done = true;
        }

        // Conservatively merge Conclusions, Todos, and template Sections without dropping distinct items.
        if (primary.Sections != null)
        {
            if (secondary.Sections != null)
            {
                var byKey = new Dictionary<string, NoteSection>(StringComparer.OrdinalIgnoreCase);
                foreach (var sec in primary.Sections)
                    if (!string.IsNullOrEmpty(sec.Key)) byKey.TryAdd(sec.Key, sec);

                foreach (var sec in secondary.Sections)
                {
                    if (!string.IsNullOrEmpty(sec.Key) && byKey.TryGetValue(sec.Key, out var targetSec))
                    {
                        MergeNoteItemsConservative(targetSec.Items, sec.Items, TodoCenter.IsTodoSection(targetSec) || TodoCenter.IsTodoSection(sec));
                    }
                    else if (sec.Items.Count > 0)
                    {
                        var clonedSec = new NoteSection
                        {
                            Key = sec.Key,
                            Title = sec.Title,
                            Style = sec.Style,
                            Items = sec.Items.Select(CloneNoteItem).ToList(),
                        };
                        primary.Sections.Add(clonedSec);
                        if (!string.IsNullOrEmpty(clonedSec.Key)) byKey[clonedSec.Key] = clonedSec;
                    }
                }
            }
            MergeNoteItemsConservative(primary.Conclusions, secondary.Conclusions, isTodo: false);
            MergeNoteItemsConservative(primary.Todos, secondary.Todos, isTodo: true);
        }
        else
        {
            MergeNoteItemsConservative(primary.Conclusions, secondary.Conclusions, isTodo: false);
            MergeNoteItemsConservative(primary.Todos, secondary.Todos, isTodo: true);
            if (secondary.Sections != null)
            {
                List<NoteSection>? extraSections = null;
                foreach (var sec in secondary.Sections)
                {
                    if (string.Equals(sec.Key, "conclusions", StringComparison.OrdinalIgnoreCase))
                        MergeNoteItemsConservative(primary.Conclusions, sec.Items, isTodo: false);
                    else if (TodoCenter.IsTodoSection(sec))
                        MergeNoteItemsConservative(primary.Todos, sec.Items, isTodo: true);
                    else if (sec.Items.Count > 0)
                    {
                        extraSections ??= [];
                        extraSections.Add(new NoteSection
                        {
                            Key = sec.Key,
                            Title = sec.Title,
                            Style = sec.Style,
                            Items = sec.Items.Select(CloneNoteItem).ToList(),
                        });
                    }
                }
                if (extraSections != null)
                {
                    primary.Sections =
                    [
                        new() { Key = "conclusions", Title = "已经定下的", Style = "check", Items = primary.Conclusions },
                        new() { Key = "todos", Title = "待办事项", Style = "todo", Items = primary.Todos },
                        .. extraSections,
                    ];
                }
            }
        }
    }

    internal static Session MergeSessions(Session local, Session remote, bool preferLocal)
    {
        var primary = preferLocal ? local : remote;
        var secondary = preferLocal ? remote : local;
        var copy = CloneSessionStructure(primary);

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
            copy.Notes = secondary.Notes.DeepClone();
        else if (copy.Notes is { IsEmpty: false } && secondary.Notes is { IsEmpty: false })
            MergeMeetingNotesConservative(copy.Notes, secondary.Notes);

        if (copy.Renamed != true && secondary.Renamed == true)
        {
            copy.Title = secondary.Title;
            copy.Renamed = true;
        }

        copy.EndedAt ??= secondary.EndedAt;
        copy.TemplateId ??= secondary.TemplateId;
        copy.SpeakerDisplay ??= secondary.SpeakerDisplay;
        copy.AutomaticNotesDisabled |= secondary.AutomaticNotesDisabled;
        copy.UserNotes = MergeUserNotesConservative(copy.UserNotes, secondary.UserNotes);

        // Merge transcript lines by ID using shallow clones + O(N + M) two-pointer merge (zero List.Insert shifts, zero JSON roundtrip).
        var secondaryById = new Dictionary<string, TranscriptLine>(secondary.Lines.Count, StringComparer.Ordinal);
        foreach (var secLine in secondary.Lines)
        {
            if (!string.IsNullOrEmpty(secLine.Id))
                secondaryById.TryAdd(secLine.Id, secLine);
        }

        static bool ShouldTakeManual(bool currentManual, DateTime? currentAt, bool otherManual, DateTime? otherAt)
        {
            if (!otherManual) return false;
            if (!currentManual) return true;
            return otherAt is { } oa && (currentAt is not { } ca || oa > ca);
        }

        var primaryMerged = new List<TranscriptLine>(primary.Lines.Count);
        var seenIds = new HashSet<string>(primary.Lines.Count + secondary.Lines.Count, StringComparer.Ordinal);
        foreach (var orig in primary.Lines)
        {
            if (!string.IsNullOrEmpty(orig.Id) && deletedLines.ContainsKey(orig.Id))
                continue;
            if (!string.IsNullOrEmpty(orig.Id))
                seenIds.Add(orig.Id);

            var l = CloneLine(orig);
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
            primaryMerged.Add(l);
        }

        // Collect non-deleted lines present only on the secondary side.
        var secondaryOnly = new List<TranscriptLine>();
        var secondarySorted = true;
        var lastSecT = double.NegativeInfinity;
        foreach (var secLine in secondary.Lines)
        {
            if (string.IsNullOrEmpty(secLine.Id) || deletedLines.ContainsKey(secLine.Id) || !seenIds.Add(secLine.Id))
                continue;
            var added = CloneLine(secLine);
            if (added.T < lastSecT) secondarySorted = false;
            lastSecT = added.T;
            secondaryOnly.Add(added);
        }

        if (secondaryOnly.Count == 0)
        {
            copy.Lines = primaryMerged;
        }
        else
        {
            if (!secondarySorted)
                secondaryOnly = secondaryOnly.OrderBy(x => x.T).ToList();

            var mergedLines = new List<TranscriptLine>(primaryMerged.Count + secondaryOnly.Count);
            int pi = 0, si = 0;
            while (pi < primaryMerged.Count && si < secondaryOnly.Count)
            {
                if (primaryMerged[pi].T <= secondaryOnly[si].T)
                    mergedLines.Add(primaryMerged[pi++]);
                else
                    mergedLines.Add(secondaryOnly[si++]);
            }
            while (pi < primaryMerged.Count) mergedLines.Add(primaryMerged[pi++]);
            while (si < secondaryOnly.Count) mergedLines.Add(secondaryOnly[si++]);
            copy.Lines = mergedLines;
        }

        if (secondary.VoiceNames != null)
        {
            copy.VoiceNames ??= new(StringComparer.Ordinal);
            foreach (var (k, v) in secondary.VoiceNames)
                copy.VoiceNames.TryAdd(k, v);
        }
        if (secondary.VoiceGuesses != null)
        {
            copy.VoiceGuesses ??= new(StringComparer.Ordinal);
            foreach (var (k, v) in secondary.VoiceGuesses)
                copy.VoiceGuesses.TryAdd(k, v);
        }
        // Empty is an explicit deletion and wins in both directions. Null is legacy absence.
        if (copy.VoiceVectors is { Count: 0 } || secondary.VoiceVectors is { Count: 0 })
            copy.VoiceVectors = new(StringComparer.Ordinal);
        else if (secondary.VoiceVectors != null)
        {
            copy.VoiceVectors ??= new(StringComparer.Ordinal);
            foreach (var (k, v) in secondary.VoiceVectors)
                copy.VoiceVectors.TryAdd(k, (float[])v.Clone());
        }
        return copy;
    }

    private readonly record struct SessionDiskTrio(
        bool SessionExists,
        long SessionLength,
        long SessionWriteUtcTicks,
        bool TagsExists,
        long TagsLength,
        long TagsWriteUtcTicks,
        bool DeletedLinesExists,
        long DeletedLinesLength,
        long DeletedLinesWriteUtcTicks,
        bool WalExists,
        long WalWriteUtcTicks)
    {
        public DateTime? LatestWriteUtc
        {
            get
            {
                long maxTicks = 0;
                if (SessionExists && SessionWriteUtcTicks > maxTicks) maxTicks = SessionWriteUtcTicks;
                if (TagsExists && TagsWriteUtcTicks > maxTicks) maxTicks = TagsWriteUtcTicks;
                if (DeletedLinesExists && DeletedLinesWriteUtcTicks > maxTicks) maxTicks = DeletedLinesWriteUtcTicks;
                if (WalExists && WalWriteUtcTicks > maxTicks) maxTicks = WalWriteUtcTicks;
                return maxTicks > 0 ? new DateTime(maxTicks, DateTimeKind.Utc) : null;
            }
        }

        public bool Matches(PersistedSessionHash persisted) =>
            SessionExists
            && !WalExists
            && SessionLength == persisted.SessionLength
            && SessionWriteUtcTicks == persisted.SessionWriteUtcTicks
            && TagsExists == persisted.TagsExists
            && TagsLength == persisted.TagsLength
            && TagsWriteUtcTicks == persisted.TagsWriteUtcTicks
            && DeletedLinesExists == persisted.DeletedLinesExists
            && DeletedLinesLength == persisted.DeletedLinesLength
            && DeletedLinesWriteUtcTicks == persisted.DeletedLinesWriteUtcTicks;

        public PersistedSessionHash ToPersisted(int lineCount, long endedAtUnixSeconds, long startedAtUnixSeconds, string sha256) => new()
        {
            SessionLength = SessionLength,
            SessionWriteUtcTicks = SessionWriteUtcTicks,
            TagsExists = TagsExists,
            TagsLength = TagsLength,
            TagsWriteUtcTicks = TagsWriteUtcTicks,
            DeletedLinesExists = DeletedLinesExists,
            DeletedLinesLength = DeletedLinesLength,
            DeletedLinesWriteUtcTicks = DeletedLinesWriteUtcTicks,
            LineCount = lineCount,
            EndedAtTicks = endedAtUnixSeconds,
            StartedAtUtcTicks = startedAtUnixSeconds,
            Sha256 = sha256,
        };
    }

    private sealed record CachedSessionHash(
        long EditVersion,
        long NotesVersion,
        int LineCount,
        long EndedAtUtcTicks,
        DateTime StartedAtUtc,
        SessionDiskTrio DiskTrio,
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
        public Dictionary<string, PersistedMetadataHash> MetadataCacheEntries { get; init; } = new(StringComparer.Ordinal);
        public Func<SyncGlossaryPayload> GetGlossary { get; init; } = static () => new();
        public string GlossaryHash { get; init; } = "";
        public HashSet<string> GlossaryIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedGlossaryIds { get; init; } = new(StringComparer.Ordinal);
        public Func<SyncTemplatesPayload> GetTemplates { get; init; } = static () => new();
        public string TemplatesHash { get; init; } = "";
        public HashSet<string> TemplateIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedTemplateIds { get; init; } = new(StringComparer.Ordinal);
        public Func<SyncOrganizationPayload> GetOrganization { get; init; } = static () => new();
        public string OrgHash { get; init; } = "";
        public HashSet<string> GroupIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedGroupIds { get; init; } = new(StringComparer.Ordinal);
        public Func<SyncVoicesPayload> GetVoices { get; init; } = static () => new();
        public string VoicesHash { get; init; } = "";
        public HashSet<string> VoiceIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedVoiceIds { get; init; } = new(StringComparer.Ordinal);
    }

    private static PersistedFileStat ReadFileStat(string? path)
    {
        if (string.IsNullOrEmpty(path)) return new PersistedFileStat();
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return new PersistedFileStat();
            return new PersistedFileStat
            {
                Exists = true,
                Length = info.Length,
                LastWriteUtcTicks = info.LastWriteTimeUtc.Ticks,
            };
        }
        catch
        {
            return new PersistedFileStat();
        }
    }

    private static bool FileStatListsMatch(IReadOnlyList<PersistedFileStat> a, IReadOnlyList<PersistedFileStat> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!a[i].Matches(b[i])) return false;
        return true;
    }

    private SessionDiskTrio ReadSessionDiskTrio(string sessionId)
    {
        try
        {
            var folder = store.SessionFolder(sessionId);
            var s = ReadFileStat(Path.Combine(folder, "session.json"));
            var t = ReadFileStat(Path.Combine(folder, "line-tags.json"));
            var d = ReadFileStat(Path.Combine(folder, "deleted-lines.json"));
            var w = ReadFileStat(Path.Combine(folder, "lines.wal.jsonl"));
            return new SessionDiskTrio(
                s.Exists, s.Length, s.LastWriteUtcTicks,
                t.Exists, t.Length, t.LastWriteUtcTicks,
                d.Exists, d.Length, d.LastWriteUtcTicks,
                w.Exists, w.LastWriteUtcTicks);
        }
        catch
        {
            return default;
        }
    }

    private static string ComputeTombstoneStamp(HashSet<string> knownIds, Dictionary<string, DateTime> deletedIds)
    {
        var sb = new StringBuilder(64);
        sb.Append(knownIds.Count).Append('|').Append(deletedIds.Count);
        foreach (var id in knownIds.OrderBy(x => x, StringComparer.Ordinal))
            sb.Append(';').Append(id);
        sb.Append('#');
        foreach (var kv in deletedIds.OrderBy(x => x.Key, StringComparer.Ordinal))
            sb.Append(kv.Key).Append('=').Append(kv.Value.ToUniversalTime().Ticks).Append(',');
        return SyncCodec.Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static string ComputeTemplatesStamp(List<NoteTemplate> customTemplates, HashSet<string> knownIds, Dictionary<string, DateTime> deletedIds)
    {
        var sb = new StringBuilder(128);
        sb.Append(customTemplates.Count).Append('|');
        foreach (var t in customTemplates)
        {
            sb.Append(t.Id).Append('\u001F')
              .Append(t.Name).Append('\u001F')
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
            sb.Append('\u001C');
        }
        sb.Append('|').Append(ComputeTombstoneStamp(knownIds, deletedIds));
        return SyncCodec.Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static string ComputeOrgExtraStamp(
        HashSet<string> knownGroupIds,
        Dictionary<string, DateTime> deletedGroupIds,
        Dictionary<string, SyncOrganizationEntry> knownOrgSessions,
        Dictionary<string, DateTime>? clearedOrgSessions)
    {
        var sb = new StringBuilder(128);
        sb.Append(ComputeTombstoneStamp(knownGroupIds, deletedGroupIds)).Append('|');
        foreach (var kv in knownOrgSessions.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            sb.Append(kv.Key).Append('=')
              .Append(kv.Value.GroupId ?? "").Append(':')
              .Append(kv.Value.Archived ? '1' : '0').Append(':')
              .Append(kv.Value.UpdatedAt?.ToUniversalTime().Ticks ?? 0).Append(':')
              .Append(kv.Value.ArchivedAt?.ToUniversalTime().Ticks ?? 0).Append(';');
        }
        sb.Append('#');
        if (clearedOrgSessions != null)
        {
            foreach (var kv in clearedOrgSessions.OrderBy(x => x.Key, StringComparer.Ordinal))
                sb.Append(kv.Key).Append('=').Append(kv.Value.ToUniversalTime().Ticks).Append(',');
        }
        return SyncCodec.Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private byte[] SerializeMetadataBytes<T>(T payload)
    {
        Interlocked.Increment(ref metadataSerializeCount);
        return JsonSerializer.SerializeToUtf8Bytes(payload, Json.Options);
    }

    private static bool HasOnlyValidSnapshots(Session s) =>
        s.Snapshots == null || s.Snapshots.All(x => x != null && MeetingSnapshot.IsValidFileName(x.FileName));

    private void UpdatePersistedSessionHashCache(
        LocalSyncState state,
        Dictionary<string, LocalSessionMeta> currentSessions,
        HashSet<string>? cacheableUpsertIds)
    {
        var next = new Dictionary<string, PersistedSessionHash>(currentSessions.Count, StringComparer.Ordinal);
        foreach (var (id, meta) in currentSessions)
        {
            if (sessionHashCache.TryGetValue(id, out var cached)
                && cached.DiskTrio.SessionExists
                && !cached.DiskTrio.WalExists
                && string.Equals(cached.Sha256, meta.Sha256, StringComparison.Ordinal))
            {
                next[id] = cached.DiskTrio.ToPersisted(
                    cached.LineCount,
                    cached.EndedAtUtcTicks / TimeSpan.TicksPerSecond,
                    cached.StartedAtUtc.Ticks / TimeSpan.TicksPerSecond,
                    cached.Sha256);
            }
            else if (cacheableUpsertIds != null
                && cacheableUpsertIds.Contains(id)
                && store.TryGetSyncFingerprint(id, out var editVer, out var notesVer, out var lineCount, out var endedAt, out var startedAt)
                && endedAt != null
                && lineCount > 0)
            {
                var trio = ReadSessionDiskTrio(id);
                if (trio.SessionExists)
                {
                    var startedAtUtc = startedAt.ToUniversalTime();
                    var endedAtUtcTicks = endedAt.Value.ToUniversalTime().Ticks;
                    sessionHashCache[id] = new CachedSessionHash(editVer, notesVer, lineCount, endedAtUtcTicks, startedAtUtc, trio, meta.Sha256);
                    next[id] = trio.ToPersisted(
                        lineCount,
                        endedAtUtcTicks / TimeSpan.TicksPerSecond,
                        startedAtUtc.Ticks / TimeSpan.TicksPerSecond,
                        meta.Sha256);
                }
            }
            else if (state.SessionHashCache != null && state.SessionHashCache.TryGetValue(id, out var existing)
                && string.Equals(existing.Sha256, meta.Sha256, StringComparison.Ordinal))
            {
                next[id] = existing;
            }
        }
        state.SessionHashCache = next;
    }

    private static void UpdatePersistedMetadataHashCache(LocalSyncState state, Dictionary<string, PersistedMetadataHash> entries)
    {
        state.MetadataHashCache ??= new(StringComparer.Ordinal);
        foreach (var (k, v) in entries)
            state.MetadataHashCache[k] = v;
    }

    private void RefreshPostCommitMetadataHashCache(
        LocalSyncState state,
        LocalSnapshot local,
        string glHash,
        string tplHash,
        string orgHash,
        string voicesHash)
    {
        state.MetadataHashCache ??= new(StringComparer.Ordinal);

        if (!string.IsNullOrEmpty(glossaryFilePath))
        {
            state.MetadataHashCache["glossary"] = new PersistedMetadataHash
            {
                Files = [ReadFileStat(glossaryFilePath), ReadFileStat(glossaryScopesPath)],
                Sha256 = glHash,
                ExtraStamp = ComputeTombstoneStamp(state.KnownGlossaryIds, state.DeletedGlossaryIds),
            };
        }

        var customTemplates = getTemplates().Where(t => !t.BuiltIn).ToList();
        state.MetadataHashCache["templates"] = new PersistedMetadataHash
        {
            Files = [ReadFileStat(templatesFilePath)],
            Sha256 = tplHash,
            ExtraStamp = ComputeTemplatesStamp(customTemplates, state.KnownTemplateIds, state.DeletedTemplateIds),
        };

        if (!string.IsNullOrEmpty(storeRootDir))
        {
            state.MetadataHashCache["organization"] = new PersistedMetadataHash
            {
                Files = [ReadFileStat(Path.Combine(storeRootDir, "organization.json"))],
                Sha256 = orgHash,
                ExtraStamp = ComputeOrgExtraStamp(state.KnownGroupIds, state.DeletedGroupIds, state.KnownOrgSessions, state.ClearedOrgSessions),
            };
        }

        if (voices != null && !string.IsNullOrEmpty(voicesFilePath))
        {
            state.MetadataHashCache["voices"] = new PersistedMetadataHash
            {
                Files = [ReadFileStat(voicesFilePath)],
                Sha256 = voicesHash,
                ExtraStamp = ComputeTombstoneStamp(state.KnownVoiceIds, state.DeletedVoiceIds),
            };
        }
    }

    private LocalSnapshot CaptureLocalSnapshot(LocalSyncState state, DateTime now)
    {
        var liveId = store.LiveId;
        var sessions = new Dictionary<string, LocalSessionMeta>(StringComparer.Ordinal);
        var pendingUploadPayloads = new Dictionary<string, StagedSessionPayload>(StringComparer.Ordinal);
        state.SessionHashCache ??= new(StringComparer.Ordinal);
        state.MetadataHashCache ??= new(StringComparer.Ordinal);
        state.KnownOrgSessions ??= new(StringComparer.Ordinal);
        state.DeletedAtUtc ??= new(StringComparer.Ordinal);

        foreach (var s in store.All)
        {
            if (s.Id == liveId) continue;
            if (!store.TryGetSyncFingerprint(s.Id, out var editVer, out var notesVer, out var lineCount, out var endedAt, out var startedAt))
                continue;
            if (endedAt == null || lineCount == 0) continue;

            var startedAtUtc = startedAt.ToUniversalTime();
            var endedAtUtcTicks = endedAt.Value.ToUniversalTime().Ticks;
            var startedAtUnixSec = startedAtUtc.Ticks / TimeSpan.TicksPerSecond;
            var endedAtUnixSec = endedAtUtcTicks / TimeSpan.TicksPerSecond;
            var diskTrio = ReadSessionDiskTrio(s.Id);
            string sha;

            if (sessionHashCache.TryGetValue(s.Id, out var cached)
                && cached.EditVersion == editVer
                && cached.NotesVersion == notesVer
                && cached.LineCount == lineCount
                && cached.EndedAtUtcTicks == endedAtUtcTicks
                && cached.StartedAtUtc == startedAtUtc
                && cached.DiskTrio == diskTrio)
            {
                sha = cached.Sha256;
            }
            else if (!sessionHashCache.ContainsKey(s.Id)
                && diskTrio.SessionExists
                && state.SessionHashCache.TryGetValue(s.Id, out var persisted)
                && !string.IsNullOrEmpty(persisted.Sha256)
                && persisted.LineCount == lineCount
                && persisted.EndedAtTicks == endedAtUnixSec
                && persisted.StartedAtUtcTicks == startedAtUnixSec
                && diskTrio.Matches(persisted))
            {
                sha = persisted.Sha256;
                sessionHashCache[s.Id] = new CachedSessionHash(editVer, notesVer, lineCount, endedAtUtcTicks, startedAtUtc, diskTrio, sha);
            }
            else
            {
                var snapWithVer = store.SnapshotWithVersion(s.Id);
                if (snapWithVer is not { } swv || swv.Snapshot.EndedAt == null || swv.Snapshot.Lines.Count == 0)
                    continue;
                var snap = swv.Snapshot;
                var bytes = SerializeSessionBytes(snap);
                sha = SyncCodec.Sha256Hex(bytes);
                if (!diskTrio.SessionExists)
                    diskTrio = ReadSessionDiskTrio(s.Id);
                var hashEntry = new CachedSessionHash(
                    swv.EditVersion,
                    swv.NotesVersion,
                    snap.Lines.Count,
                    snap.EndedAt.Value.ToUniversalTime().Ticks,
                    snap.StartedAt.ToUniversalTime(),
                    diskTrio,
                    sha);
                sessionHashCache[s.Id] = hashEntry;

                // Retain serialized bytes strictly within this single sync attempt and only when upload is likely needed.
                if (!state.KnownSessions.TryGetValue(s.Id, out var prevKnown)
                    || !string.Equals(prevKnown.Sha256, sha, StringComparison.Ordinal))
                {
                    pendingUploadPayloads[s.Id] = new StagedSessionPayload(hashEntry, bytes);
                }
            }

            DateTime localUpdatedAt;
            if (state.KnownSessions.TryGetValue(s.Id, out var known) && string.Equals(known.Sha256, sha, StringComparison.Ordinal))
            {
                localUpdatedAt = known.UpdatedAt;
            }
            else
            {
                // Use real on-disk modification time across session trio (fallback to notes/session timestamps, only `now` if all missing).
                localUpdatedAt = diskTrio.LatestWriteUtc
                    ?? s.Notes?.UpdatedAt?.ToUniversalTime()
                    ?? endedAt.Value.ToUniversalTime();
                if (localUpdatedAt == default) localUpdatedAt = now;
            }
            sessions[s.Id] = new LocalSessionMeta(s.Id, sha, localUpdatedAt);
        }

        if (sessionHashCache.Count > sessions.Count)
        {
            foreach (var cachedId in sessionHashCache.Keys.ToArray())
                if (!sessions.ContainsKey(cachedId))
                    sessionHashCache.Remove(cachedId);
        }

        var deletedSessions = new Dictionary<string, DateTime>(state.DeletedSessions, StringComparer.Ordinal);
        foreach (var (id, at) in state.DeletedAtUtc)
            deletedSessions[id] = at;

        var newlyDiscoveredDeletions = false;
        foreach (var knownId in state.KnownSessions.Keys)
        {
            if (knownId != liveId && !sessions.ContainsKey(knownId) && !deletedSessions.ContainsKey(knownId))
            {
                DateTime deletedAt;
                lock (localChangeGate)
                    deletedAt = pendingLocalDeletions.TryGetValue(knownId, out var recorded) ? recorded : now;
                deletedSessions[knownId] = deletedAt;
                state.DeletedAtUtc[knownId] = deletedAt;
                newlyDiscoveredDeletions = true;
            }
        }
        foreach (var activeId in sessions.Keys)
        {
            deletedSessions.Remove(activeId);
            if (state.DeletedAtUtc.Remove(activeId))
                newlyDiscoveredDeletions = true;
            lock (localChangeGate) pendingLocalDeletions.Remove(activeId);
        }
        if (newlyDiscoveredDeletions)
            SaveState(state);

        var metadataCacheEntries = new Dictionary<string, PersistedMetadataHash>(StringComparer.Ordinal);

        // 1. Glossary (file-fingerprint cached across restarts).
        var glDirty = Interlocked.Exchange(ref glossaryMemDirty, 0) != 0;
        var glFiles = !string.IsNullOrEmpty(glossaryFilePath)
            ? new List<PersistedFileStat> { ReadFileStat(glossaryFilePath), ReadFileStat(glossaryScopesPath) }
            : null;
        var glStamp = ComputeTombstoneStamp(state.KnownGlossaryIds, state.DeletedGlossaryIds);
        string glHash;
        HashSet<string> glIds;
        Dictionary<string, DateTime> glDeleted;
        Func<SyncGlossaryPayload> getGlossaryPayload;

        SyncGlossaryPayload BuildGlossaryPayload(out HashSet<string> ids, out Dictionary<string, DateTime> deleted)
        {
            var (terms, scopes) = glossary.ExportSnapshot();
            ids = terms.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            deleted = new Dictionary<string, DateTime>(state.DeletedGlossaryIds, StringComparer.Ordinal);
            foreach (var oldId in state.KnownGlossaryIds)
                if (!ids.Contains(oldId) && !deleted.ContainsKey(oldId)) deleted[oldId] = now;
            foreach (var id in ids) deleted.Remove(id);
            return new SyncGlossaryPayload { Terms = terms, Scopes = scopes, DeletedIds = deleted };
        }

        if (!glDirty
            && glFiles != null
            && !string.IsNullOrEmpty(state.KnownGlossaryHash)
            && state.MetadataHashCache.TryGetValue("glossary", out var cachedGl)
            && string.Equals(cachedGl.Sha256, state.KnownGlossaryHash, StringComparison.Ordinal)
            && string.Equals(cachedGl.ExtraStamp, glStamp, StringComparison.Ordinal)
            && FileStatListsMatch(cachedGl.Files, glFiles))
        {
            glHash = cachedGl.Sha256;
            glIds = new HashSet<string>(state.KnownGlossaryIds, StringComparer.Ordinal);
            glDeleted = new Dictionary<string, DateTime>(state.DeletedGlossaryIds, StringComparer.Ordinal);
            metadataCacheEntries["glossary"] = cachedGl;
            SyncGlossaryPayload? materializedGl = null;
            getGlossaryPayload = () => materializedGl ??= BuildGlossaryPayload(out _, out _);
        }
        else
        {
            var glPayload = BuildGlossaryPayload(out glIds, out glDeleted);
            glHash = SyncCodec.Sha256Hex(SerializeMetadataBytes(glPayload));
            getGlossaryPayload = () => glPayload;
            if (glFiles != null)
            {
                metadataCacheEntries["glossary"] = new PersistedMetadataHash
                {
                    Files = glFiles,
                    Sha256 = glHash,
                    ExtraStamp = ComputeTombstoneStamp(glIds, glDeleted),
                };
            }
        }

        // 2. Custom Templates (file-fingerprint + lightweight content stamp cached across restarts).
        var customTemplates = getTemplates().Where(t => !t.BuiltIn).ToList();
        var tplFiles = new List<PersistedFileStat> { ReadFileStat(templatesFilePath) };
        var tplStamp = ComputeTemplatesStamp(customTemplates, state.KnownTemplateIds, state.DeletedTemplateIds);
        string tplHash;
        HashSet<string> tplIds;
        Dictionary<string, DateTime> tplDeleted;
        Func<SyncTemplatesPayload> getTemplatesPayload;

        SyncTemplatesPayload BuildTemplatesPayload(out HashSet<string> ids, out Dictionary<string, DateTime> deleted)
        {
            ids = customTemplates.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            deleted = new Dictionary<string, DateTime>(state.DeletedTemplateIds, StringComparer.Ordinal);
            foreach (var oldId in state.KnownTemplateIds)
                if (!ids.Contains(oldId) && !deleted.ContainsKey(oldId)) deleted[oldId] = now;
            foreach (var id in ids) deleted.Remove(id);
            return new SyncTemplatesPayload { Templates = customTemplates, DeletedIds = deleted };
        }

        if (!string.IsNullOrEmpty(state.KnownTemplatesHash)
            && state.MetadataHashCache.TryGetValue("templates", out var cachedTpl)
            && string.Equals(cachedTpl.Sha256, state.KnownTemplatesHash, StringComparison.Ordinal)
            && string.Equals(cachedTpl.ExtraStamp, tplStamp, StringComparison.Ordinal)
            && FileStatListsMatch(cachedTpl.Files, tplFiles))
        {
            tplHash = cachedTpl.Sha256;
            tplIds = new HashSet<string>(state.KnownTemplateIds, StringComparer.Ordinal);
            tplDeleted = new Dictionary<string, DateTime>(state.DeletedTemplateIds, StringComparer.Ordinal);
            metadataCacheEntries["templates"] = cachedTpl;
            SyncTemplatesPayload? materializedTpl = null;
            getTemplatesPayload = () => materializedTpl ??= BuildTemplatesPayload(out _, out _);
        }
        else
        {
            var tplPayload = BuildTemplatesPayload(out tplIds, out tplDeleted);
            tplHash = SyncCodec.Sha256Hex(SerializeMetadataBytes(tplPayload));
            getTemplatesPayload = () => tplPayload;
            metadataCacheEntries["templates"] = new PersistedMetadataHash
            {
                Files = tplFiles,
                Sha256 = tplHash,
                ExtraStamp = ComputeTemplatesStamp(customTemplates, tplIds, tplDeleted),
            };
        }

        // 3. Organization (file-fingerprint cached across restarts, tracks per-session archive/unarchive timestamps).
        var orgDirty = Interlocked.Exchange(ref orgMemDirty, 0) != 0;
        var orgFiles = !string.IsNullOrEmpty(storeRootDir)
            ? new List<PersistedFileStat> { ReadFileStat(Path.Combine(storeRootDir, "organization.json")) }
            : null;
        var orgStamp = ComputeOrgExtraStamp(state.KnownGroupIds, state.DeletedGroupIds, state.KnownOrgSessions, state.ClearedOrgSessions);
        string orgHash;
        HashSet<string> groupIds;
        Dictionary<string, DateTime> groupDeleted;
        Func<SyncOrganizationPayload> getOrgPayload;

        SyncOrganizationPayload BuildOrgPayload(
            out HashSet<string> gIds,
            out Dictionary<string, DateTime> gDeleted,
            out Dictionary<string, SyncOrganizationEntry> orgSessionsOut,
            out Dictionary<string, DateTime> orgClearedOut)
        {
            var (groups, orgEntries) = store.ExportOrganizationSnapshot();
            gIds = groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
            gDeleted = new Dictionary<string, DateTime>(state.DeletedGroupIds, StringComparer.Ordinal);
            foreach (var oldId in state.KnownGroupIds)
                if (!gIds.Contains(oldId) && !gDeleted.ContainsKey(oldId)) gDeleted[oldId] = now;
            foreach (var id in gIds) gDeleted.Remove(id);

            var orgFileWriteUtc = orgFiles != null && orgFiles[0].Exists && orgFiles[0].LastWriteUtcTicks > 0
                ? new DateTime(orgFiles[0].LastWriteUtcTicks, DateTimeKind.Utc)
                : now;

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
            orgHash = cachedOrg.Sha256;
            groupIds = new HashSet<string>(state.KnownGroupIds, StringComparer.Ordinal);
            groupDeleted = new Dictionary<string, DateTime>(state.DeletedGroupIds, StringComparer.Ordinal);
            metadataCacheEntries["organization"] = cachedOrg;
            SyncOrganizationPayload? materializedOrg = null;
            getOrgPayload = () => materializedOrg ??= BuildOrgPayload(out _, out _, out _, out _);
        }
        else
        {
            var orgPayload = BuildOrgPayload(out groupIds, out groupDeleted, out var builtOrgSessions, out var builtOrgCleared);
            orgHash = SyncCodec.Sha256Hex(SerializeMetadataBytes(orgPayload));
            getOrgPayload = () => orgPayload;
            if (orgFiles != null)
            {
                metadataCacheEntries["organization"] = new PersistedMetadataHash
                {
                    Files = orgFiles,
                    Sha256 = orgHash,
                    ExtraStamp = ComputeOrgExtraStamp(groupIds, groupDeleted, builtOrgSessions, builtOrgCleared),
                };
            }
        }

        // 4. Voices (file-fingerprint cached across restarts).
        var voicesDirty = Interlocked.Exchange(ref voicesMemDirty, 0) != 0;
        var voicesFiles = voices != null && !string.IsNullOrEmpty(voicesFilePath)
            ? new List<PersistedFileStat> { ReadFileStat(voicesFilePath) }
            : null;
        var voicesStamp = ComputeTombstoneStamp(state.KnownVoiceIds, state.DeletedVoiceIds);
        string voicesHash;
        HashSet<string> voiceIds;
        Dictionary<string, DateTime> voiceDeleted;
        Func<SyncVoicesPayload> getVoicesPayload;

        SyncVoicesPayload BuildVoicesPayload(out HashSet<string> ids, out Dictionary<string, DateTime> deleted)
        {
            var voiceProfiles = voices?.ExportSnapshot() ?? [];
            ids = voiceProfiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            deleted = new Dictionary<string, DateTime>(state.DeletedVoiceIds, StringComparer.Ordinal);
            foreach (var oldId in state.KnownVoiceIds)
                if (!ids.Contains(oldId) && !deleted.ContainsKey(oldId)) deleted[oldId] = now;
            foreach (var id in ids) deleted.Remove(id);
            return new SyncVoicesPayload
            {
                Profiles = voiceProfiles.OrderBy(p => p.Id, StringComparer.Ordinal).ToList(),
                DeletedIds = deleted,
            };
        }

        if (voices == null)
        {
            voicesHash = state.KnownVoicesHash ?? "";
            voiceIds = new HashSet<string>(state.KnownVoiceIds, StringComparer.Ordinal);
            voiceDeleted = new Dictionary<string, DateTime>(state.DeletedVoiceIds, StringComparer.Ordinal);
            getVoicesPayload = static () => new SyncVoicesPayload();
        }
        else if (!voicesDirty
            && voicesFiles != null
            && !string.IsNullOrEmpty(state.KnownVoicesHash)
            && state.MetadataHashCache.TryGetValue("voices", out var cachedVoices)
            && string.Equals(cachedVoices.Sha256, state.KnownVoicesHash, StringComparison.Ordinal)
            && string.Equals(cachedVoices.ExtraStamp, voicesStamp, StringComparison.Ordinal)
            && FileStatListsMatch(cachedVoices.Files, voicesFiles))
        {
            voicesHash = cachedVoices.Sha256;
            voiceIds = new HashSet<string>(state.KnownVoiceIds, StringComparer.Ordinal);
            voiceDeleted = new Dictionary<string, DateTime>(state.DeletedVoiceIds, StringComparer.Ordinal);
            metadataCacheEntries["voices"] = cachedVoices;
            SyncVoicesPayload? materializedVoices = null;
            getVoicesPayload = () => materializedVoices ??= BuildVoicesPayload(out _, out _);
        }
        else
        {
            var voicesPayload = BuildVoicesPayload(out voiceIds, out voiceDeleted);
            voicesHash = SyncCodec.Sha256Hex(SerializeMetadataBytes(voicesPayload));
            getVoicesPayload = () => voicesPayload;
            if (voicesFiles != null)
            {
                metadataCacheEntries["voices"] = new PersistedMetadataHash
                {
                    Files = voicesFiles,
                    Sha256 = voicesHash,
                    ExtraStamp = ComputeTombstoneStamp(voiceIds, voiceDeleted),
                };
            }
        }

        return new LocalSnapshot
        {
            Sessions = sessions,
            DeletedSessions = deletedSessions,
            PendingUploadPayloads = pendingUploadPayloads,
            MetadataCacheEntries = metadataCacheEntries,
            GetGlossary = getGlossaryPayload,
            GlossaryHash = glHash,
            GlossaryIds = glIds,
            DeletedGlossaryIds = glDeleted,
            GetTemplates = getTemplatesPayload,
            TemplatesHash = tplHash,
            TemplateIds = tplIds,
            DeletedTemplateIds = tplDeleted,
            GetOrganization = getOrgPayload,
            OrgHash = orgHash,
            GroupIds = groupIds,
            DeletedGroupIds = groupDeleted,
            GetVoices = getVoicesPayload,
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
        foreach (var knownId in state.KnownSessions.Keys)
            if (knownId != store.LiveId && !local.Sessions.ContainsKey(knownId))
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
            && staged.Fingerprint.EndedAtUtcTicks == endedAt.Value.ToUniversalTime().Ticks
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
        var diskTrio = ReadSessionDiskTrio(id);
        var freshHashCache = new CachedSessionHash(
            swv.EditVersion,
            swv.NotesVersion,
            snap.Lines.Count,
            snap.EndedAt.Value.ToUniversalTime().Ticks,
            startedAtUtc,
            diskTrio,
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

    private static async Task<byte[]?> DownloadBlobPlainAsync(ISyncTransport transport, string path, string? expectedSha256, byte[]? key, bool requireEncrypted, CancellationToken ct)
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
        var mustEncrypt = requireEncrypted || (key != null && path.EndsWith(".e2.dat", StringComparison.OrdinalIgnoreCase));
        var plain = SyncCodec.DecodeWithAad(blob.Data, key, path, requireEncrypted: mustEncrypt);
        if (!string.IsNullOrEmpty(expectedSha256)
            && !string.Equals(SyncCodec.Sha256Hex(plain), expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StaleRemoteBlobException(isHashMismatch: true, $"Remote blob SHA-256 mismatch: {path}");
        }
        return plain;
    }

    private static async Task<Session?> DownloadSessionAsync(ISyncTransport transport, string path, string? expectedSha256, byte[]? key, bool requireEncrypted, CancellationToken ct)
    {
        var plain = await DownloadBlobPlainAsync(transport, path, expectedSha256, key, requireEncrypted, ct).ConfigureAwait(false);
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
        lock (stateFileGate)
            return LoadStateLocked();
    }

    private LocalSyncState LoadStateLocked()
    {
        try
        {
            if (File.Exists(statePath))
            {
                using var fs = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                var loaded = JsonSerializer.Deserialize<LocalSyncState>(fs, Json.Options) ?? new();
                loaded.KnownSessions ??= new(StringComparer.Ordinal);
                loaded.DeletedSessions ??= new(StringComparer.Ordinal);
                loaded.DeletedAtUtc ??= new(StringComparer.Ordinal);
                loaded.SessionHashCache ??= new(StringComparer.Ordinal);
                loaded.MetadataHashCache ??= new(StringComparer.Ordinal);
                loaded.KnownGlossaryIds ??= new(StringComparer.Ordinal);
                loaded.DeletedGlossaryIds ??= new(StringComparer.Ordinal);
                loaded.KnownTemplateIds ??= new(StringComparer.Ordinal);
                loaded.DeletedTemplateIds ??= new(StringComparer.Ordinal);
                loaded.KnownGroupIds ??= new(StringComparer.Ordinal);
                loaded.DeletedGroupIds ??= new(StringComparer.Ordinal);
                loaded.KnownOrgSessions ??= new(StringComparer.Ordinal);
                loaded.ClearedOrgSessions ??= new(StringComparer.Ordinal);
                loaded.KnownVoiceIds ??= new(StringComparer.Ordinal);
                loaded.DeletedVoiceIds ??= new(StringComparer.Ordinal);
                return loaded;
            }
        }
        catch (Exception e)
        {
            Log.Debug($"sync: state unreadable ({e.GetType().Name}), starting fresh");
        }
        return new();
    }

    private void SaveState(LocalSyncState state)
    {
        lock (stateFileGate)
            SaveStateLocked(state);
    }

    private void SaveStateLocked(LocalSyncState state)
    {
        var tmp = statePath + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(statePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                JsonSerializer.Serialize(fs, state, Json.Options);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, statePath, overwrite: true);
        }
        catch (Exception e)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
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
        store.SessionDeleted -= OnLocalSessionDeleted;
        store.Changed -= OnStoreChanged;
        glossary.Changed -= OnGlossaryChanged;
        if (voices != null) voices.Changed -= OnVoicesChanged;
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
