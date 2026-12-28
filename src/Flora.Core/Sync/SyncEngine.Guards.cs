using System.Security.Cryptography;
using System.Text.Json;

namespace Flora.Sync;

/// Optional internal transport capabilities for backends that ignore strict If-Match (OSS/COS)
/// or omit ETag headers on PUT responses (Nutstore).
internal interface ISyncTransportCapabilities
{
    bool SupportsStrictIfMatch { get; }
    bool PutReturnsETag { get; }
}

public sealed partial class SyncEngine
{
    private sealed record ManifestFetchOutcome(
        SyncManifest Manifest,
        string? RemoteETag,
        bool ForceReencrypt,
        bool ManifestMissing,
        bool AllowPlaintextBlobMigration,
        string InitialPlainSha256);

    private sealed record ManifestCommitResult(bool Committed, string? FinalETag);

    private ManifestFetchOutcome ParseManifestBlob(
        SyncBlobResult manifestBlob,
        byte[]? key,
        DateTime now,
        string fingerprint,
        bool requireEncrypted)
    {
        if (manifestBlob.Status == SyncBlobStatus.NotFound)
        {
            ClearManifestCache();
            return new ManifestFetchOutcome(
                new SyncManifest { Encrypted = key != null, UpdatedAt = now },
                RemoteETag: null,
                ForceReencrypt: false,
                ManifestMissing: true,
                AllowPlaintextBlobMigration: false,
                InitialPlainSha256: "");
        }

        if (manifestBlob.Status == SyncBlobStatus.Ok && manifestBlob.Data is { Length: > 0 })
        {
            var wasEncrypted = SyncCodec.IsEncrypted(manifestBlob.Data);
            var plainManifest = SyncCodec.DecodeWithAad(manifestBlob.Data, key, ManifestPath, requireEncrypted: requireEncrypted);
            var plainSha256 = SyncCodec.Sha256Hex(plainManifest);
            var parsed = Deserialize<SyncManifest>(plainManifest);
            var forceReencrypt = false;
            var allowPlaintextBlobMigration = false;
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

            var remoteETag = manifestBlob.ETag;
            if (!string.IsNullOrEmpty(remoteETag))
                SetManifestCache(fingerprint, remoteETag, parsed, plainSha256);
            else
                ClearManifestCache();

            return new ManifestFetchOutcome(
                parsed,
                remoteETag,
                forceReencrypt,
                ManifestMissing: false,
                allowPlaintextBlobMigration,
                plainSha256);
        }

        ClearManifestCache();
        return new ManifestFetchOutcome(
            new SyncManifest { Encrypted = key != null, UpdatedAt = now },
            RemoteETag: null,
            ForceReencrypt: false,
            ManifestMissing: false,
            AllowPlaintextBlobMigration: false,
            InitialPlainSha256: "");
    }

    private async Task<ManifestFetchOutcome> ResolveRemoteManifestAsync(
        SyncBlobResult manifestBlob,
        string? etagToCheck,
        byte[]? key,
        DateTime now,
        string fingerprint,
        bool requireEncryptedManifest,
        ISyncTransport transport,
        CancellationToken ct)
    {
        if (manifestBlob.Status != SyncBlobStatus.NotModified)
            return ParseManifestBlob(manifestBlob, key, now, fingerprint, requireEncryptedManifest);

        var effectiveEtag = manifestBlob.ETag ?? etagToCheck;
        if (cachedManifest != null
            && string.Equals(cachedManifestFingerprint, fingerprint, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(effectiveEtag)
            && !string.IsNullOrEmpty(cachedManifestPlainSha256)
            && string.Equals(cachedManifestETag, effectiveEtag, StringComparison.Ordinal))
        {
            // Local has edits while remote is unchanged; reuse decoded manifest without a second GET.
            var forceReencrypt = key != null && !cachedManifest.Encrypted;
            return new ManifestFetchOutcome(
                cachedManifest,
                effectiveEtag,
                forceReencrypt,
                ManifestMissing: false,
                AllowPlaintextBlobMigration: false,
                cachedManifestPlainSha256);
        }

        // Cold cache (e.g. after app restart): pull full manifest once so we can merge cleanly.
        var fullBlob = await transport.GetAsync(ManifestPath, null, ct).ConfigureAwait(false);
        return ParseManifestBlob(fullBlob, key, now, fingerprint, requireEncryptedManifest);
    }

    private async Task<(byte[]? Key, bool CreatedHeaderThisSync)> ResolveEncryptionKeyAsync(
        SyncSettings cfg,
        string? passphrase,
        string fingerprint,
        bool e2eeEstablished,
        bool hadPriorPlaintextSyncOnTarget,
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

        // On a brand-new E2EE device with no prior plaintext sync on this target, refuse to create
        // meta/e2ee.json if manifest.dat already exists without a header (blocks server-side downgrade).
        if (!e2eeEstablished && !hadPriorPlaintextSyncOnTarget)
        {
            var manifestProbe = await transport.GetAsync(ManifestPath, null, ct).ConfigureAwait(false);
            if (manifestProbe.Status != SyncBlobStatus.NotFound)
            {
                var recheck = await transport.GetAsync(E2eeHeaderPath, null, ct).ConfigureAwait(false);
                if (recheck.Status == SyncBlobStatus.Ok && recheck.Data is { Length: > 0 })
                {
                    var winnerKey = ResolveExistingE2eeHeader(cfg, passphrase, recheck.Data, out var winnerSalt, out var winnerCheck);
                    if (!string.IsNullOrEmpty(recheck.ETag))
                        SetE2eeCache(fingerprint, recheck.ETag, passphraseHash, winnerSalt, winnerCheck);
                    return (winnerKey, false);
                }
                throw new SyncTransportException(SyncFailure.CorruptData, "Remote manifest exists without E2EE header.");
            }
        }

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

    private async Task<ManifestCommitResult> CommitManifestWithGuardsAsync(
        ISyncTransport transport,
        SyncSettings cfg,
        byte[]? key,
        LocalSyncState state,
        string fingerprint,
        SyncManifest remoteManifest,
        string? remoteManifestETag,
        bool manifestMissing,
        string initialPlainSha256,
        bool requireEncryptedManifest,
        SyncManifest nextManifest,
        bool manifestChanged,
        int attempt,
        CancellationToken ct)
    {
        if (!manifestChanged)
            return new ManifestCommitResult(true, remoteManifestETag);

        var caps = transport as ISyncTransportCapabilities;
        var supportsStrictIfMatch = caps == null || caps.SupportsStrictIfMatch;
        var putReturnsETag = caps == null || caps.PutReturnsETag;

        if (!manifestMissing && (!supportsStrictIfMatch || string.IsNullOrEmpty(remoteManifestETag)))
        {
            var unchanged = await VerifyRemoteManifestUnchangedAsync(
                transport,
                key,
                requireEncryptedManifest,
                remoteManifestETag,
                remoteManifest.Revision,
                initialPlainSha256,
                ct).ConfigureAwait(false);
            if (!unchanged)
            {
                ClearManifestCache();
                Log.Debug($"sync: pre-write manifest check conflict, retrying ({attempt + 1}/{MaxConflictRetries})");
                return new ManifestCommitResult(false, null);
            }
        }

        nextManifest.Revision = remoteManifest.Revision + 1;
        nextManifest.WriterDeviceId = string.IsNullOrWhiteSpace(cfg.DeviceId) ? null : cfg.DeviceId.Trim();
        nextManifest.WriteNonce = Guid.NewGuid().ToString("N")[..12];

        var nextPlainBytes = JsonSerializer.SerializeToUtf8Bytes(nextManifest, Json.Options);
        var nextPlainSha = SyncCodec.Sha256Hex(nextPlainBytes);
        var encodedManifest = SyncCodec.EncodeWithAad(nextPlainBytes, key, ManifestPath);

        var put = manifestMissing
            ? await transport.PutIfAbsentAsync(ManifestPath, encodedManifest, "application/octet-stream", ct).ConfigureAwait(false)
            : await transport.PutAsync(ManifestPath, encodedManifest, "application/octet-stream", remoteManifestETag, ct).ConfigureAwait(false);

        if (put.Status == SyncPutStatus.PreconditionFailed)
        {
            ClearManifestCache();
            Log.Debug($"sync: manifest 412 conflict, retrying ({attempt + 1}/{MaxConflictRetries})");
            return new ManifestCommitResult(false, null);
        }

        if (!string.IsNullOrEmpty(put.ETag) && supportsStrictIfMatch && putReturnsETag)
        {
            SetManifestCache(fingerprint, put.ETag, nextManifest, nextPlainSha);
            return new ManifestCommitResult(true, put.ETag);
        }

        // Weak-CAS backends (OSS/COS/Nutstore) or missing ETag on PUT: read back to confirm our write was not overwritten.
        var (verified, readbackETag, readbackManifest) = await VerifyPostPutManifestAsync(
            transport,
            key,
            key != null || state.E2eeEstablished,
            nextManifest,
            nextPlainSha,
            ct).ConfigureAwait(false);
        if (!verified)
        {
            ClearManifestCache();
            Log.Debug($"sync: post-put manifest verify conflict, retrying ({attempt + 1}/{MaxConflictRetries})");
            return new ManifestCommitResult(false, null);
        }

        if (!string.IsNullOrEmpty(readbackETag) && readbackManifest != null)
            SetManifestCache(fingerprint, readbackETag, readbackManifest, nextPlainSha);
        else
            ClearManifestCache();

        return new ManifestCommitResult(true, readbackETag);
    }

    private static async Task<bool> VerifyRemoteManifestUnchangedAsync(
        ISyncTransport transport,
        byte[]? key,
        bool requireEncryptedManifest,
        string? remoteManifestETag,
        long initialRevision,
        string initialPlainSha256,
        CancellationToken ct)
    {
        var check = await transport.GetAsync(ManifestPath, remoteManifestETag, ct).ConfigureAwait(false);
        if (check.Status == SyncBlobStatus.NotModified)
            return true;
        if (check.Status != SyncBlobStatus.Ok || check.Data is not { Length: > 0 })
            return false;

        var plain = SyncCodec.DecodeWithAad(check.Data, key, ManifestPath, requireEncrypted: requireEncryptedManifest);
        var plainSha = SyncCodec.Sha256Hex(plain);
        var parsed = Deserialize<SyncManifest>(plain);
        return parsed.Revision == initialRevision
            && string.Equals(plainSha, initialPlainSha256, StringComparison.Ordinal);
    }

    private static async Task<(bool Verified, string? ETag, SyncManifest? Manifest)> VerifyPostPutManifestAsync(
        ISyncTransport transport,
        byte[]? key,
        bool requireEncrypted,
        SyncManifest expectedManifest,
        string expectedPlainSha256,
        CancellationToken ct)
    {
        var check = await transport.GetAsync(ManifestPath, null, ct).ConfigureAwait(false);
        if (check.Status != SyncBlobStatus.Ok || check.Data is not { Length: > 0 })
            return (false, null, null);

        var plain = SyncCodec.DecodeWithAad(check.Data, key, ManifestPath, requireEncrypted: requireEncrypted);
        var plainSha = SyncCodec.Sha256Hex(plain);
        var parsed = Deserialize<SyncManifest>(plain);
        var matches = parsed.Revision == expectedManifest.Revision
            && string.Equals(parsed.WriteNonce, expectedManifest.WriteNonce, StringComparison.Ordinal)
            && string.Equals(parsed.WriterDeviceId ?? "", expectedManifest.WriterDeviceId ?? "", StringComparison.Ordinal)
            && string.Equals(plainSha, expectedPlainSha256, StringComparison.Ordinal);
        return matches ? (true, check.ETag, parsed) : (false, null, null);
    }
}
