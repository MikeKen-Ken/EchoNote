using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Flora.Sync;

/// GZip compression plus optional AES-256-GCM end-to-end encryption for synced payloads.
/// Wire format v1 (encrypted): [4B "HYE1"][12B nonce][16B tag][ciphertext of gzipped bytes].
/// Wire format v2 (encrypted with AAD): [4B "HYE2"][12B nonce][16B tag][ciphertext of gzipped bytes],
/// authenticated with AAD = "HYE2" || UTF-8(associatedData).
/// Wire format when unencrypted: raw gzipped bytes (starts with 0x1F 0x8B).
public static class SyncCodec
{
    private static readonly byte[] MagicV1 = "HYE1"u8.ToArray();
    private static readonly byte[] MagicV2 = "HYE2"u8.ToArray();
    private const int HeaderSize = 4 + NonceSize + TagSize;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int SaltSize = 16;
    private const int KeySize = 32;
    private const int Pbkdf2Iterations = 200_000;
    private const int MaxDerivedKeyCacheEntries = 16;
    public const int MaxDecompressedBytes = 32 * 1024 * 1024;
    private static readonly byte[] CheckPlaintext = "FLORA-E2EE-OK-V1"u8.ToArray();

    private static readonly object KeyCacheGate = new();
    private static readonly Dictionary<(string PassphraseHash, string SaltBase64, int Iterations), LinkedListNode<((string PassphraseHash, string SaltBase64, int Iterations) Key, byte[] DerivedKey)>> KeyCache = new();
    private static readonly LinkedList<((string PassphraseHash, string SaltBase64, int Iterations) Key, byte[] DerivedKey)> KeyCacheLru = new();

    internal static int KeyCacheCount
    {
        get { lock (KeyCacheGate) return KeyCache.Count; }
    }

    internal static void ClearKeyCacheForTest()
    {
        lock (KeyCacheGate)
        {
            foreach (var entry in KeyCacheLru)
                CryptographicOperations.ZeroMemory(entry.DerivedKey);
            KeyCacheLru.Clear();
            KeyCache.Clear();
        }
    }

    public static byte[] GenerateSalt() => RandomNumberGenerator.GetBytes(SaltSize);

    public static byte[] DeriveKey(string passphrase, byte[] salt)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        ArgumentNullException.ThrowIfNull(salt);
        if (salt.Length < 8) throw new ArgumentException("Salt too short.", nameof(salt));

        var passphraseBytes = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            Span<byte> passDigest = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(passphraseBytes, passDigest);
            var cacheKey = (Convert.ToHexString(passDigest), Convert.ToBase64String(salt), Pbkdf2Iterations);

            lock (KeyCacheGate)
            {
                if (KeyCache.TryGetValue(cacheKey, out var node))
                {
                    KeyCacheLru.Remove(node);
                    KeyCacheLru.AddFirst(node);
                    return (byte[])node.Value.DerivedKey.Clone();
                }
            }

            var derived = Rfc2898DeriveBytes.Pbkdf2(
                passphraseBytes,
                salt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                KeySize);

            lock (KeyCacheGate)
            {
                if (KeyCache.TryGetValue(cacheKey, out var existing))
                {
                    KeyCacheLru.Remove(existing);
                    KeyCacheLru.AddFirst(existing);
                    CryptographicOperations.ZeroMemory(derived);
                    return (byte[])existing.Value.DerivedKey.Clone();
                }

                while (KeyCache.Count >= MaxDerivedKeyCacheEntries && KeyCacheLru.Last is { } oldest)
                {
                    KeyCacheLru.RemoveLast();
                    KeyCache.Remove(oldest.Value.Key);
                    CryptographicOperations.ZeroMemory(oldest.Value.DerivedKey);
                }

                var stored = (byte[])derived.Clone();
                var added = KeyCacheLru.AddFirst((cacheKey, stored));
                KeyCache[cacheKey] = added;
            }

            return derived;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passphraseBytes);
        }
    }

    public static string CreateKeyCheck(byte[] key) => Convert.ToBase64String(EncryptRawV1(CheckPlaintext, key));

    public static bool VerifyKeyCheck(string checkBase64, byte[] key)
    {
        try
        {
            var raw = Convert.FromBase64String(checkBase64);
            var plain = DecryptRaw(raw, key, associatedData: null);
            return CryptographicOperations.FixedTimeEquals(plain, CheckPlaintext);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsEncrypted(byte[] payload) =>
        payload.Length >= HeaderSize
        && (payload.AsSpan(0, MagicV1.Length).SequenceEqual(MagicV1)
            || payload.AsSpan(0, MagicV2.Length).SequenceEqual(MagicV2));

    private static bool IsEncryptedV2(byte[] payload) =>
        payload.Length >= HeaderSize
        && payload.AsSpan(0, MagicV2.Length).SequenceEqual(MagicV2);

    /// Encodes using the v1 wire format (100% compatible with existing encrypted user clouds).
    public static byte[] Encode(byte[] plainBytes, byte[]? key)
    {
        var compressed = Compress(plainBytes);
        return key == null ? compressed : EncryptRawV1(compressed, key);
    }

    /// Additive v2 encoder binding the header version and caller-supplied context (e.g. object path) via AES-GCM AAD.
    public static byte[] EncodeWithAad(byte[] plainBytes, byte[]? key, string associatedData)
    {
        ArgumentException.ThrowIfNullOrEmpty(associatedData);
        var compressed = Compress(plainBytes);
        return key == null ? compressed : EncryptRawV2(compressed, key, associatedData);
    }

    public static byte[] Decode(byte[] payload, byte[]? key) =>
        DecodeWithAad(payload, key, associatedData: null, maxDecompressedBytes: MaxDecompressedBytes, requireEncrypted: false);

    public static byte[] DecodeWithAad(
        byte[] payload,
        byte[]? key,
        string? associatedData = null,
        int maxDecompressedBytes = MaxDecompressedBytes,
        bool requireEncrypted = false)
    {
        ArgumentNullException.ThrowIfNull(payload);
        byte[] compressed;
        if (IsEncrypted(payload))
        {
            if (key == null)
                throw new SyncTransportException(SyncFailure.PassphraseRequired, "Remote sync payload is encrypted.");
            if (key.Length != KeySize)
                throw new SyncTransportException(SyncFailure.WrongPassphrase, "Invalid sync key length.");
            try
            {
                compressed = DecryptRaw(payload, key, associatedData);
            }
            catch (CryptographicException ex)
            {
                throw new SyncTransportException(SyncFailure.WrongPassphrase, "Invalid sync passphrase or authenticated metadata.", inner: ex);
            }
        }
        else
        {
            if (requireEncrypted)
            {
                if (key == null)
                    throw new SyncTransportException(SyncFailure.PassphraseRequired, "Encrypted sync payload is required.");
                throw new SyncTransportException(SyncFailure.CorruptData, "Plaintext sync payload rejected while E2EE is required.");
            }
            compressed = payload;
        }

        try
        {
            return Decompress(compressed, maxDecompressedBytes);
        }
        catch (InvalidDataException ex)
        {
            throw new SyncTransportException(SyncFailure.CorruptData, "Corrupt compressed sync payload.", inner: ex);
        }
    }

    public static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static byte[] Compress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    internal static byte[] Decompress(byte[] compressed, int maxBytes = MaxDecompressedBytes)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using var src = new MemoryStream(compressed, writable: false);
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            var read = gz.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes)
                throw new SyncTransportException(SyncFailure.CorruptData, $"Decompressed sync payload exceeded limit ({maxBytes} bytes).");
            dst.Write(buffer, 0, read);
        }
        return dst.ToArray();
    }

    private static byte[] EncryptRawV1(byte[] plain, byte[] key)
    {
        if (key.Length != KeySize) throw new ArgumentException("Key must be 32 bytes.", nameof(key));
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, cipher, tag);

        var output = new byte[HeaderSize + cipher.Length];
        Buffer.BlockCopy(MagicV1, 0, output, 0, MagicV1.Length);
        Buffer.BlockCopy(nonce, 0, output, MagicV1.Length, NonceSize);
        Buffer.BlockCopy(tag, 0, output, MagicV1.Length + NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, output, HeaderSize, cipher.Length);
        return output;
    }

    private static byte[] EncryptRawV2(byte[] plain, byte[] key, string associatedData)
    {
        if (key.Length != KeySize) throw new ArgumentException("Key must be 32 bytes.", nameof(key));
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        var aad = BuildAadV2(associatedData);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, cipher, tag, aad);

        var output = new byte[HeaderSize + cipher.Length];
        Buffer.BlockCopy(MagicV2, 0, output, 0, MagicV2.Length);
        Buffer.BlockCopy(nonce, 0, output, MagicV2.Length, NonceSize);
        Buffer.BlockCopy(tag, 0, output, MagicV2.Length + NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, output, HeaderSize, cipher.Length);
        return output;
    }

    private static byte[] DecryptRaw(byte[] payload, byte[] key, string? associatedData)
    {
        if (!IsEncrypted(payload))
            throw new CryptographicException("Missing encryption header.");

        var nonce = payload.AsSpan(MagicV1.Length, NonceSize);
        var tag = payload.AsSpan(MagicV1.Length + NonceSize, TagSize);
        var cipher = payload.AsSpan(HeaderSize);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, TagSize);
        if (IsEncryptedV2(payload))
        {
            var aad = BuildAadV2(associatedData ?? "");
            aes.Decrypt(nonce, cipher, tag, plain, aad);
        }
        else
        {
            aes.Decrypt(nonce, cipher, tag, plain);
        }
        return plain;
    }

    private static byte[] BuildAadV2(string associatedData)
    {
        var contextBytes = Encoding.UTF8.GetBytes(associatedData);
        var aad = new byte[MagicV2.Length + 1 + contextBytes.Length];
        Buffer.BlockCopy(MagicV2, 0, aad, 0, MagicV2.Length);
        aad[MagicV2.Length] = (byte)':';
        Buffer.BlockCopy(contextBytes, 0, aad, MagicV2.Length + 1, contextBytes.Length);
        return aad;
    }
}
