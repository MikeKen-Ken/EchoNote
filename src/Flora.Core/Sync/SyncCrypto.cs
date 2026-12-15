using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Flora.Sync;

/// GZip compression plus optional AES-256-GCM end-to-end encryption for synced payloads.
/// Wire format when encrypted: [4B "HYE1"][12B nonce][16B tag][ciphertext of gzipped bytes].
/// Wire format when unencrypted: raw gzipped bytes (starts with 0x1F 0x8B).
public static class SyncCodec
{
    private static readonly byte[] Magic = "HYE1"u8.ToArray();
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int SaltSize = 16;
    private const int KeySize = 32;
    private const int Pbkdf2Iterations = 200_000;
    private static readonly byte[] CheckPlaintext = "FLORA-E2EE-OK-V1"u8.ToArray();

    public static byte[] GenerateSalt() => RandomNumberGenerator.GetBytes(SaltSize);

    public static byte[] DeriveKey(string passphrase, byte[] salt)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        if (salt.Length < 8) throw new ArgumentException("Salt too short.", nameof(salt));
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            KeySize);
    }

    public static string CreateKeyCheck(byte[] key) => Convert.ToBase64String(EncryptRaw(CheckPlaintext, key));

    public static bool VerifyKeyCheck(string checkBase64, byte[] key)
    {
        try
        {
            var raw = Convert.FromBase64String(checkBase64);
            var plain = DecryptRaw(raw, key);
            return CryptographicOperations.FixedTimeEquals(plain, CheckPlaintext);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsEncrypted(byte[] payload) =>
        payload.Length >= Magic.Length + NonceSize + TagSize
        && payload.AsSpan(0, Magic.Length).SequenceEqual(Magic);

    public static byte[] Encode(byte[] plainBytes, byte[]? key)
    {
        var compressed = Compress(plainBytes);
        return key == null ? compressed : EncryptRaw(compressed, key);
    }

    public static byte[] Decode(byte[] payload, byte[]? key)
    {
        byte[] compressed;
        if (IsEncrypted(payload))
        {
            if (key == null)
                throw new SyncTransportException(SyncFailure.PassphraseRequired, "Remote sync payload is encrypted.");
            try
            {
                compressed = DecryptRaw(payload, key);
            }
            catch (CryptographicException ex)
            {
                throw new SyncTransportException(SyncFailure.WrongPassphrase, "Invalid sync passphrase.", inner: ex);
            }
        }
        else
        {
            compressed = payload;
        }

        try
        {
            return Decompress(compressed);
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

    private static byte[] Decompress(byte[] compressed)
    {
        using var src = new MemoryStream(compressed);
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        gz.CopyTo(dst);
        return dst.ToArray();
    }

    private static byte[] EncryptRaw(byte[] plain, byte[] key)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, cipher, tag);

        var output = new byte[Magic.Length + NonceSize + TagSize + cipher.Length];
        Buffer.BlockCopy(Magic, 0, output, 0, Magic.Length);
        Buffer.BlockCopy(nonce, 0, output, Magic.Length, NonceSize);
        Buffer.BlockCopy(tag, 0, output, Magic.Length + NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, output, Magic.Length + NonceSize + TagSize, cipher.Length);
        return output;
    }

    private static byte[] DecryptRaw(byte[] payload, byte[] key)
    {
        if (!IsEncrypted(payload))
            throw new CryptographicException("Missing encryption header.");

        var nonce = payload.AsSpan(Magic.Length, NonceSize);
        var tag = payload.AsSpan(Magic.Length + NonceSize, TagSize);
        var cipher = payload.AsSpan(Magic.Length + NonceSize + TagSize);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, cipher, tag, plain);
        return plain;
    }
}
