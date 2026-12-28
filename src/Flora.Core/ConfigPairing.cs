using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flora.Sync;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace Flora;

/// Cloud sync settings and credentials packaged inside an encrypted pairing payload (never stored on disk unencrypted).
public sealed class PairingSyncData
{
    public string Preset { get; set; } = SyncPresets.NutstoreId;
    public string ServerUrl { get; set; } = "";
    public string RemoteFolder { get; set; } = "FloraSync";
    public string Username { get; set; } = "";
    public string Bucket { get; set; } = "";
    public string Region { get; set; } = "";
    public bool PathStyle { get; set; }
    public bool AutoSync { get; set; } = true;
    public bool EncryptEnabled { get; set; }
    public string? Password { get; set; }
    public string? Passphrase { get; set; }
}

/// Active AI service settings and API key packaged inside an encrypted pairing payload.
public sealed class PairingAiData
{
    public string Preset { get; set; } = "custom";
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string? ApiKey { get; set; }
}

/// Encrypted cross-device configuration bundle (Desktop -> Android) protected by a one-time local PIN.
public sealed class PairingPayload
{
    public int Version { get; set; } = 1;
    /// UTC timestamp when the pairing bundle was exported (used for expiration window checks).
    public DateTime? ExportedAtUtc { get; set; }
    public PairingSyncData? Sync { get; set; }
    public PairingAiData? Ai { get; set; }
}

/// Local-only encrypted QR & code pairing for transferring cloud sync + AI provider settings from PC to phone.
/// Wire format: "HYP1:" + Base64Url([16B salt][12B nonce][16B tag][AES-256-GCM(GZip(JSON))]).
/// Key is derived from the user's PIN via PBKDF2-SHA256. No server is ever involved.
public static class ConfigPairing
{
    public const string Prefix = "HYP1:";
    public const int MaxDecompressedBytes = 2 * 1024 * 1024;
    public const int DefaultStrongPinLength = 12;
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaxFutureSkew = TimeSpan.FromMinutes(5);
    private const string StrongPinAlphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Pbkdf2Iterations = 100_000;

    /// Generates a cryptographically random 6-digit numeric PIN (compatible with legacy numeric-only mobile inputs).
    public static string GeneratePin() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    /// Generates a high-entropy alphanumeric pairing code (default 12 chars over a 32-char unambiguous alphabet = 60 bits).
    public static string GenerateStrongPin(int length = DefaultStrongPinLength)
    {
        if (length < 8) throw new ArgumentOutOfRangeException(nameof(length), "Strong PIN must be at least 8 characters.");
        Span<char> chars = length <= 64 ? stackalloc char[length] : new char[length];
        for (var i = 0; i < length; i++)
            chars[i] = StrongPinAlphabet[RandomNumberGenerator.GetInt32(StrongPinAlphabet.Length)];
        return new string(chars);
    }

    /// Formats a pairing PIN for display (`XXXX-XXXX-XXXX` for 12-char strong PINs, `XXX XXX` for legacy 6-digit PINs).
    public static string FormatPin(string? pin)
    {
        if (string.IsNullOrWhiteSpace(pin)) return "";
        var trimmed = pin.Trim();
        var stripped = StripSeparators(trimmed);
        if (IsStrongPinCore(stripped))
        {
            var upper = stripped.ToUpperInvariant();
            var sb = new StringBuilder(upper.Length + upper.Length / 4);
            for (var i = 0; i < upper.Length; i++)
            {
                if (i > 0 && i % 4 == 0) sb.Append('-');
                sb.Append(upper[i]);
            }
            return sb.ToString();
        }
        if (stripped.Length == 6 && IsAllAsciiDigits(stripped))
            return $"{stripped[..3]} {stripped[3..]}";
        return trimmed;
    }

    /// Normalizes strong Base32 PINs (>= 8 chars in StrongPinAlphabet) by stripping whitespace/hyphens and uppercasing,
    /// and strips whitespace/hyphens from 6-digit numeric PINs, while leaving custom passphrases untouched.
    public static string NormalizePin(string? pin)
    {
        if (string.IsNullOrWhiteSpace(pin)) return "";
        var trimmed = pin.Trim();
        var stripped = StripSeparators(trimmed);
        if (IsStrongPinCore(stripped))
            return stripped.ToUpperInvariant();
        if (stripped.Length == 6 && IsAllAsciiDigits(stripped))
            return stripped;
        return trimmed;
    }

    private static string StripSeparators(string s)
    {
        Span<char> buf = s.Length <= 128 ? stackalloc char[s.Length] : new char[s.Length];
        var len = 0;
        foreach (var c in s)
        {
            if (!char.IsWhiteSpace(c) && c != '-') buf[len++] = c;
        }
        return new string(buf[..len]);
    }

    private static bool IsStrongPinCore(string stripped)
    {
        if (stripped.Length < 8) return false;
        foreach (var c in stripped)
        {
            if (StrongPinAlphabet.IndexOf(char.ToUpperInvariant(c)) < 0) return false;
        }
        return true;
    }

    private static bool IsAllAsciiDigits(string s)
    {
        foreach (var c in s)
        {
            if (!char.IsAsciiDigit(c)) return false;
        }
        return s.Length > 0;
    }

    public static bool LooksLikePairingCode(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Trim().StartsWith(Prefix, StringComparison.Ordinal);

    /// Builds a pairing payload from the current device's settings and OS-protected secrets (AIKey / SyncSecrets).
    public static PairingPayload BuildPayload(AppSettings settings, bool includeSync, bool includeAi)
    {
        var payload = new PairingPayload { Version = 1, ExportedAtUtc = DateTime.UtcNow };

        if (includeSync)
        {
            var s = settings.Sync;
            var pwd = SyncSecrets.ReadPassword();
            var pass = s.EncryptEnabled ? SyncSecrets.ReadPassphrase() : null;
            if (!string.IsNullOrWhiteSpace(s.ServerUrl) && !string.IsNullOrWhiteSpace(s.Username) && !string.IsNullOrWhiteSpace(pwd))
            {
                payload.Sync = new PairingSyncData
                {
                    Preset = s.Preset,
                    ServerUrl = s.ServerUrl,
                    RemoteFolder = s.RemoteFolder,
                    Username = s.Username,
                    Bucket = s.Bucket,
                    Region = s.Region,
                    PathStyle = s.PathStyle,
                    AutoSync = s.AutoSync,
                    EncryptEnabled = s.EncryptEnabled,
                    Password = pwd,
                    Passphrase = pass,
                };
            }
        }

        if (includeAi && settings.ActiveProvider() is { } p && !string.IsNullOrWhiteSpace(p.BaseUrl) && !string.IsNullOrWhiteSpace(p.Model))
        {
            var key = AIKey.Read(p.Id);
            if (p.Info.KeyOptional || !string.IsNullOrWhiteSpace(key))
            {
                payload.Ai = new PairingAiData
                {
                    Preset = p.Preset,
                    Name = p.Name,
                    BaseUrl = p.BaseUrl,
                    Model = p.Model,
                    ApiKey = key,
                };
            }
        }

        return payload;
    }

    /// Encrypts `payload` with `pin` (minimum 4 chars) into a compact "HYP1:..." string suitable for QR or copy-paste.
    /// Automatically stamps <see cref="PairingPayload.ExportedAtUtc"/> if not already provided.
    public static string Encode(PairingPayload payload, string pin) =>
        EncodeInternal(payload, pin, stampTimestampIfMissing: true);

    internal static string EncodeInternal(PairingPayload payload, string pin, bool stampTimestampIfMissing)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var cleanPin = (pin ?? "").Trim();
        if (cleanPin.Length < 4) throw new ArgumentException("PIN must be at least 4 characters.", nameof(pin));

        var toSerialize = payload;
        if (stampTimestampIfMissing && payload.ExportedAtUtc == null)
        {
            toSerialize = new PairingPayload
            {
                Version = payload.Version,
                ExportedAtUtc = DateTime.UtcNow,
                Sync = payload.Sync,
                Ai = payload.Ai,
            };
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(toSerialize, Json.Options);
        var compressed = Compress(json);
        return EncryptCompressed(compressed, cleanPin);
    }

    internal static string EncryptCompressed(byte[] compressed, string cleanPin)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = DeriveKey(cleanPin, salt);
        try
        {
            var cipher = new byte[compressed.Length];
            var tag = new byte[TagSize];

            using (var aes = new AesGcm(key, TagSize))
                aes.Encrypt(nonce, compressed, cipher, tag);

            var raw = new byte[SaltSize + NonceSize + TagSize + cipher.Length];
            Buffer.BlockCopy(salt, 0, raw, 0, SaltSize);
            Buffer.BlockCopy(nonce, 0, raw, SaltSize, NonceSize);
            Buffer.BlockCopy(tag, 0, raw, SaltSize + NonceSize, TagSize);
            Buffer.BlockCopy(cipher, 0, raw, SaltSize + NonceSize + TagSize, cipher.Length);
            return Prefix + ToBase64Url(raw);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// Decrypts a "HYP1:..." code with `pin` enforcing the default 15-minute expiry window
    /// (allowing legacy payloads without <see cref="PairingPayload.ExportedAtUtc"/> for backward compatibility).
    /// Returns null on invalid code, tampering, expiry, oversized decompression, or wrong PIN.
    public static PairingPayload? Decode(string? code, string? pin) =>
        Decode(code, pin, maxAge: DefaultMaxAge, allowMissingTimestamp: true, utcNow: null);

    /// Strict decryption requiring <see cref="PairingPayload.ExportedAtUtc"/> (`allowMissingTimestamp: false`)
    /// and enforcing <paramref name="maxAge"/> (defaults to <see cref="DefaultMaxAge"/>) + future skew checks.
    public static PairingPayload? DecodeStrict(
        string? code,
        string? pin,
        TimeSpan? maxAge = null,
        DateTime? utcNow = null) =>
        Decode(code, pin, maxAge: maxAge ?? DefaultMaxAge, allowMissingTimestamp: false, utcNow: utcNow);

    /// Decrypts a "HYP1:..." code with explicit expiry policy controls.
    public static PairingPayload? Decode(
        string? code,
        string? pin,
        TimeSpan? maxAge,
        bool allowMissingTimestamp = true,
        DateTime? utcNow = null)
    {
        var cleanCode = (code ?? "").Trim();
        var cleanPin = (pin ?? "").Trim();
        var normalizedPin = NormalizePin(pin);
        if (!cleanCode.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        if (cleanPin.Length < 4 && normalizedPin.Length < 4) return null;

        try
        {
            var raw = FromBase64Url(cleanCode[Prefix.Length..]);
            if (raw.Length <= SaltSize + NonceSize + TagSize) return null;

            var salt = raw.AsSpan(0, SaltSize).ToArray();
            var nonce = raw.AsSpan(SaltSize, NonceSize);
            var tag = raw.AsSpan(SaltSize + NonceSize, TagSize);
            var cipher = raw.AsSpan(SaltSize + NonceSize + TagSize);

            byte[]? compressed = null;
            if (cleanPin.Length >= 4)
                compressed = TryDecryptWithPin(cleanPin, salt, nonce, cipher, tag);
            if (compressed == null && normalizedPin.Length >= 4 && !string.Equals(normalizedPin, cleanPin, StringComparison.Ordinal))
                compressed = TryDecryptWithPin(normalizedPin, salt, nonce, cipher, tag);
            if (compressed == null) return null;

            var json = Decompress(compressed, MaxDecompressedBytes);
            var payload = JsonSerializer.Deserialize<PairingPayload>(json, Json.Options);
            if (payload == null || payload.Version != 1 || (payload.Sync == null && payload.Ai == null)) return null;

            if (payload.ExportedAtUtc is { } exportedAt)
            {
                if (maxAge is { } window)
                {
                    var nowRaw = utcNow ?? DateTime.UtcNow;
                    var now = nowRaw.Kind == DateTimeKind.Unspecified
                        ? DateTime.SpecifyKind(nowRaw, DateTimeKind.Utc)
                        : nowRaw.ToUniversalTime();
                    var expUtc = exportedAt.Kind == DateTimeKind.Unspecified
                        ? DateTime.SpecifyKind(exportedAt, DateTimeKind.Utc)
                        : exportedAt.ToUniversalTime();
                    if (now - expUtc > window || expUtc - now > MaxFutureSkew)
                        return null;
                }
            }
            else if (!allowMissingTimestamp)
            {
                return null;
            }

            return payload;
        }
        catch
        {
            // Never log payload or PIN details on failure.
            return null;
        }
    }

    private static byte[]? TryDecryptWithPin(
        string pin,
        byte[] salt,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> cipher,
        ReadOnlySpan<byte> tag)
    {
        byte[]? key = null;
        try
        {
            key = DeriveKey(pin, salt);
            var compressed = new byte[cipher.Length];
            using (var aes = new AesGcm(key, TagSize))
                aes.Decrypt(nonce, cipher, tag, compressed);
            return compressed;
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
        }
    }

    /// Applies a decrypted pairing payload into settings and OS-protected secret storage (`AIKey` / `SyncSecrets`).
    /// Verifies secret storage and settings persistence return values and throws <see cref="IOException"/> on failure.
    public static (bool SyncApplied, bool AiApplied) Apply(PairingPayload payload, AppSettings settings, AiClient ai, bool persist = true)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(ai);

        var syncCandidate = payload.Sync is { } s && !string.IsNullOrWhiteSpace(s.ServerUrl) && !string.IsNullOrWhiteSpace(s.Username)
            ? s
            : null;
        var aiCandidate = payload.Ai is { } a && !string.IsNullOrWhiteSpace(a.BaseUrl) && !string.IsNullOrWhiteSpace(a.Model)
            ? a
            : null;

        // Validate and persist OS-protected secrets before mutating in-memory settings.
        if (syncCandidate != null)
        {
            if (!string.IsNullOrWhiteSpace(syncCandidate.Password) && !SyncSecrets.SavePassword(syncCandidate.Password))
                throw new IOException("Failed to save cloud sync password to secure storage.");
            if (syncCandidate.EncryptEnabled && !string.IsNullOrWhiteSpace(syncCandidate.Passphrase) && !SyncSecrets.SavePassphrase(syncCandidate.Passphrase))
                throw new IOException("Failed to save cloud sync passphrase to secure storage.");
        }

        AiProvider? existingProvider = null;
        AiProvider? newProvider = null;
        if (aiCandidate != null)
        {
            existingProvider = settings.Providers.FirstOrDefault(p =>
                string.Equals(p.Preset, aiCandidate.Preset, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.BaseUrl.TrimEnd('/'), aiCandidate.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Model, aiCandidate.Model, StringComparison.OrdinalIgnoreCase));

            var targetId = existingProvider?.Id;
            if (existingProvider == null)
            {
                newProvider = new AiProvider
                {
                    Preset = aiCandidate.Preset,
                    Name = string.IsNullOrWhiteSpace(aiCandidate.Name) ? ProviderPreset.Find(aiCandidate.Preset).Name : aiCandidate.Name,
                    BaseUrl = aiCandidate.BaseUrl,
                    Model = aiCandidate.Model,
                };
                targetId = newProvider.Id;
            }

            if (!string.IsNullOrWhiteSpace(aiCandidate.ApiKey) && !AIKey.Save(targetId!, aiCandidate.ApiKey))
                throw new IOException("Failed to save AI API key to secure storage.");
        }

        var syncApplied = false;
        var aiApplied = false;

        if (syncCandidate != null)
        {
            settings.Sync.Preset = syncCandidate.Preset;
            settings.Sync.ServerUrl = syncCandidate.ServerUrl;
            settings.Sync.RemoteFolder = syncCandidate.RemoteFolder;
            settings.Sync.Username = syncCandidate.Username;
            settings.Sync.Bucket = syncCandidate.Bucket;
            settings.Sync.Region = syncCandidate.Region;
            settings.Sync.PathStyle = syncCandidate.PathStyle;
            settings.Sync.AutoSync = syncCandidate.AutoSync;
            settings.Sync.EncryptEnabled = syncCandidate.EncryptEnabled;
            settings.Sync.Enabled = true;
            settings.Sync.EnsureDeviceId();
            syncApplied = true;
        }

        if (aiCandidate != null)
        {
            if (newProvider != null)
            {
                settings.Providers.Add(newProvider);
                settings.ActiveProviderId = newProvider.Id;
            }
            else if (existingProvider != null)
            {
                if (!string.IsNullOrWhiteSpace(aiCandidate.Name))
                    existingProvider.Name = aiCandidate.Name;
                settings.ActiveProviderId = existingProvider.Id;
            }
            aiApplied = true;
        }

        if (syncApplied || aiApplied)
        {
            if (persist && !settings.TrySave())
                throw new IOException("Failed to save updated settings.");
            if (aiApplied) ai.Refresh();
        }
        return (syncApplied, aiApplied);
    }

    /// Encodes `text` into a QR code boolean matrix (true = dark module) including a quiet zone margin.
    public static bool[,] EncodeQrMatrix(string text, int quietZone = 2)
    {
        var hints = new Dictionary<EncodeHintType, object>
        {
            [EncodeHintType.ERROR_CORRECTION] = ErrorCorrectionLevel.M,
            [EncodeHintType.CHARACTER_SET] = "UTF-8",
            [EncodeHintType.MARGIN] = 0,
        };
        var matrix = new QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, 0, 0, hints);
        var w = matrix.Width;
        var h = matrix.Height;
        var q = Math.Max(0, quietZone);
        var result = new bool[h + q * 2, w + q * 2];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                result[y + q, x + q] = matrix[x, y];
        return result;
    }

    /// Decodes a QR code from ARGB 32-bit pixels (as returned by Android Bitmap.GetPixels).
    public static string? DecodeQrArgb(int[] argbPixels, int width, int height)
    {
        if (argbPixels == null || width <= 0 || height <= 0 || argbPixels.Length < width * height) return null;
        var lum = new byte[width * height];
        for (var i = 0; i < lum.Length; i++)
        {
            var px = argbPixels[i];
            var r = (px >> 16) & 0xFF;
            var g = (px >> 8) & 0xFF;
            var b = px & 0xFF;
            lum[i] = (byte)((306 * r + 601 * g + 117 * b) >> 10);
        }
        return DecodeQrLuminance(lum, width, height);
    }

    /// Decodes a QR code from 8-bit grayscale luminance bytes.
    public static string? DecodeQrLuminance(byte[] luminance, int width, int height)
    {
        if (luminance == null || width <= 0 || height <= 0 || luminance.Length < width * height) return null;
        var reader = new QRCodeReader();
        var hints = new Dictionary<DecodeHintType, object>
        {
            [DecodeHintType.TRY_HARDER] = true,
            [DecodeHintType.CHARACTER_SET] = "UTF-8",
        };
        var source = new ByteLuminanceSource(luminance, width, height);
        try
        {
            var r1 = reader.decode(new BinaryBitmap(new HybridBinarizer(source)), hints);
            if (!string.IsNullOrEmpty(r1?.Text)) return r1.Text;
        }
        catch { }

        try
        {
            reader.reset();
            var r2 = reader.decode(new BinaryBitmap(new GlobalHistogramBinarizer(source)), hints);
            if (!string.IsNullOrEmpty(r2?.Text)) return r2.Text;
        }
        catch { }

        try
        {
            reader.reset();
            hints[DecodeHintType.PURE_BARCODE] = true;
            var r3 = reader.decode(new BinaryBitmap(new GlobalHistogramBinarizer(source)), hints);
            if (!string.IsNullOrEmpty(r3?.Text)) return r3.Text;
        }
        catch { }

        return null;
    }

    private sealed class ByteLuminanceSource : BaseLuminanceSource
    {
        public ByteLuminanceSource(byte[] luminance, int width, int height) : base(width, height)
        {
            luminances = luminance;
        }

        protected override LuminanceSource CreateLuminanceSource(byte[] newLuminances, int width, int height) =>
            new ByteLuminanceSource(newLuminances, width, height);
    }

    private static byte[] DeriveKey(string pin, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeySize);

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
                throw new InvalidDataException($"Decompressed pairing payload exceeded limit ({maxBytes} bytes).");
            dst.Write(buffer, 0, read);
        }
        return dst.ToArray();
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static byte[] FromBase64Url(string s)
    {
        var b64 = s.Replace('-', '+').Replace('_', '/');
        switch (b64.Length % 4)
        {
            case 2: b64 += "=="; break;
            case 3: b64 += "="; break;
        }
        return Convert.FromBase64String(b64);
    }
}
