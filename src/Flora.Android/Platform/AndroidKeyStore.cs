using System.Text;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace Flora.App.Platform;

/// Hardware-backed API key store using AndroidKeyStore (AES/GCM/NoPadding, random 12-byte IV per
/// save). Encrypted payloads are written as [12B IV][ciphertext+tag] under Paths.Roaming/keys/.
public sealed class AndroidKeyStore : IKeyStore
{
    private const string KeyStoreProvider = "AndroidKeyStore";
    private const string KeyAlias = "flora_ai_key_v1";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int IvLength = 12;
    private const int TagBits = 128;
    private const int TagBytes = TagBits / 8;
    private const int KeyBits = 256;

    private readonly object gate = new();

    private static string Folder => Path.Combine(Paths.Roaming, "keys");

    private static string FileOf(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId) ||
            providerId is "." or ".." ||
            providerId.Contains('/') ||
            providerId.Contains('\\') ||
            providerId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("Invalid provider id.", nameof(providerId));
        }

        return Path.Combine(Folder, providerId + ".key");
    }

    public string? Read(string providerId)
    {
        lock (gate)
        {
            try
            {
                var path = FileOf(providerId);
                if (!File.Exists(path)) return null;

                var payload = File.ReadAllBytes(path);
                if (payload.Length <= IvLength + TagBytes) return null;

                using var secretKey = GetOrCreateSecretKey();
                using var cipher = Cipher.GetInstance(Transformation)
                    ?? throw new InvalidOperationException("AES/GCM cipher unavailable.");
                using var gcmSpec = new GCMParameterSpec(TagBits, payload, 0, IvLength);
                cipher.Init(Javax.Crypto.CipherMode.DecryptMode, secretKey, gcmSpec);
                var plainBytes = cipher.DoFinal(payload, IvLength, payload.Length - IvLength);
                if (plainBytes == null || plainBytes.Length == 0) return null;

                var key = Encoding.UTF8.GetString(plainBytes).Trim();
                return key.Length == 0 ? null : key;
            }
            catch (Exception e)
            {
                Log.Debug($"keystore: read failed ({e.GetType().Name})");
                return null;
            }
        }
    }

    public bool Save(string providerId, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        lock (gate)
        {
            try
            {
                var path = FileOf(providerId);
                Directory.CreateDirectory(Folder);

                using var secretKey = GetOrCreateSecretKey();
                using var cipher = Cipher.GetInstance(Transformation)
                    ?? throw new InvalidOperationException("AES/GCM cipher unavailable.");
                cipher.Init(Javax.Crypto.CipherMode.EncryptMode, secretKey);

                var iv = cipher.GetIV();
                if (iv is not { Length: IvLength })
                    throw new InvalidOperationException("Unexpected GCM IV length.");

                var plainBytes = Encoding.UTF8.GetBytes(key);
                var cipherBytes = cipher.DoFinal(plainBytes)
                    ?? throw new InvalidOperationException("GCM encryption returned null.");

                var output = new byte[IvLength + cipherBytes.Length];
                Buffer.BlockCopy(iv, 0, output, 0, IvLength);
                Buffer.BlockCopy(cipherBytes, 0, output, IvLength, cipherBytes.Length);

                var tempPath = path + ".tmp";
                File.WriteAllBytes(tempPath, output);
                File.Move(tempPath, path, overwrite: true);
                return true;
            }
            catch (Exception e)
            {
                Log.Debug($"keystore: save failed ({e.GetType().Name})");
                return false;
            }
        }
    }

    public void Remove(string providerId)
    {
        lock (gate)
        {
            try
            {
                var path = FileOf(providerId);
                if (File.Exists(path)) File.Delete(path);
                var tempPath = path + ".tmp";
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (Exception e)
            {
                Log.Debug($"keystore: remove failed ({e.GetType().Name})");
            }
        }
    }

    /// Side-effect-free startup round-trip verification: ensures hardware/OS keystore encryption
    /// and decryption work without touching any user provider slot or logging any key material.
    public bool RunSelfTest()
    {
        const string probeProviderId = "__flora_keystore_selftest__";
        var probeValue = "probe-" + Guid.NewGuid().ToString("N");
        try
        {
            if (!Save(probeProviderId, probeValue))
            {
                Log.Debug("keystore: self-test save failed");
                return false;
            }

            var path = FileOf(probeProviderId);
            var raw = File.ReadAllBytes(path);
            var plainBytes = Encoding.UTF8.GetBytes(probeValue);
            if (raw.Length < IvLength + plainBytes.Length + TagBytes ||
                raw.AsSpan().IndexOf(plainBytes) >= 0)
            {
                Log.Debug("keystore: self-test payload check failed");
                return false;
            }

            var decoded = Read(probeProviderId);
            var ok = string.Equals(decoded, probeValue, StringComparison.Ordinal);
            Log.Debug(ok ? "keystore: self-test ok" : "keystore: self-test mismatch");
            return ok;
        }
        catch (Exception e)
        {
            Log.Debug($"keystore: self-test failed ({e.GetType().Name})");
            return false;
        }
        finally
        {
            Remove(probeProviderId);
        }
    }

    private static IKey GetOrCreateSecretKey()
    {
        using var keyStore = KeyStore.GetInstance(KeyStoreProvider)
            ?? throw new InvalidOperationException("AndroidKeyStore provider unavailable.");
        keyStore.Load(null);

        if (keyStore.ContainsAlias(KeyAlias) && keyStore.GetKey(KeyAlias, null) is { } existing)
            return existing;

        using var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes!, KeyStoreProvider)
            ?? throw new InvalidOperationException("AES KeyGenerator unavailable.");
        using var builder = new KeyGenParameterSpec.Builder(
                KeyAlias,
                KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm!)!
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone!)!
            .SetKeySize(KeyBits)
            .SetRandomizedEncryptionRequired(true);
        using var spec = builder.Build();
        generator.Init(spec);
        return generator.GenerateKey()
            ?? throw new InvalidOperationException("Failed to generate AndroidKeyStore AES key.");
    }
}
