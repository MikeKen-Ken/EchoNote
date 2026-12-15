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
    public PairingSyncData? Sync { get; set; }
    public PairingAiData? Ai { get; set; }
}

/// Local-only encrypted QR & code pairing for transferring cloud sync + AI provider settings from PC to phone.
/// Wire format: "HYP1:" + Base64Url([16B salt][12B nonce][16B tag][AES-256-GCM(GZip(JSON))]).
/// Key is derived from the user's PIN via PBKDF2-SHA256. No server is ever involved.
public static class ConfigPairing
{
    public const string Prefix = "HYP1:";
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Pbkdf2Iterations = 100_000;

    /// Generates a cryptographically random 6-digit numeric PIN.
    public static string GeneratePin() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public static bool LooksLikePairingCode(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Trim().StartsWith(Prefix, StringComparison.Ordinal);

    /// Builds a pairing payload from the current device's settings and OS-protected secrets (AIKey / SyncSecrets).
    public static PairingPayload BuildPayload(AppSettings settings, bool includeSync, bool includeAi)
    {
        var payload = new PairingPayload { Version = 1 };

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
    public static string Encode(PairingPayload payload, string pin)
    {
        var cleanPin = (pin ?? "").Trim();
        if (cleanPin.Length < 4) throw new ArgumentException("PIN must be at least 4 characters.", nameof(pin));

        var json = JsonSerializer.SerializeToUtf8Bytes(payload, Json.Options);
        var compressed = Compress(json);
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = DeriveKey(cleanPin, salt);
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

    /// Decrypts a "HYP1:..." code with `pin`. Returns null on invalid code, tampering, or wrong PIN.
    public static PairingPayload? Decode(string? code, string? pin)
    {
        var cleanCode = (code ?? "").Trim();
        var cleanPin = (pin ?? "").Trim();
        if (!cleanCode.StartsWith(Prefix, StringComparison.Ordinal) || cleanPin.Length < 4) return null;

        try
        {
            var raw = FromBase64Url(cleanCode[Prefix.Length..]);
            if (raw.Length <= SaltSize + NonceSize + TagSize) return null;

            var salt = raw.AsSpan(0, SaltSize).ToArray();
            var nonce = raw.AsSpan(SaltSize, NonceSize);
            var tag = raw.AsSpan(SaltSize + NonceSize, TagSize);
            var cipher = raw.AsSpan(SaltSize + NonceSize + TagSize);

            var key = DeriveKey(cleanPin, salt);
            var compressed = new byte[cipher.Length];
            using (var aes = new AesGcm(key, TagSize))
                aes.Decrypt(nonce, cipher, tag, compressed);

            var json = Decompress(compressed);
            var payload = JsonSerializer.Deserialize<PairingPayload>(json, Json.Options);
            if (payload == null || payload.Version != 1 || (payload.Sync == null && payload.Ai == null)) return null;
            return payload;
        }
        catch
        {
            // Never log payload or PIN details on failure.
            return null;
        }
    }

    /// Applies a decrypted pairing payload into settings and OS-protected secret storage (`AIKey` / `SyncSecrets`).
    public static (bool SyncApplied, bool AiApplied) Apply(PairingPayload payload, AppSettings settings, AiClient ai, bool persist = true)
    {
        var syncApplied = false;
        var aiApplied = false;

        if (payload.Sync is { } sync && !string.IsNullOrWhiteSpace(sync.ServerUrl) && !string.IsNullOrWhiteSpace(sync.Username))
        {
            settings.Sync.Preset = sync.Preset;
            settings.Sync.ServerUrl = sync.ServerUrl;
            settings.Sync.RemoteFolder = sync.RemoteFolder;
            settings.Sync.Username = sync.Username;
            settings.Sync.Bucket = sync.Bucket;
            settings.Sync.Region = sync.Region;
            settings.Sync.PathStyle = sync.PathStyle;
            settings.Sync.AutoSync = sync.AutoSync;
            settings.Sync.EncryptEnabled = sync.EncryptEnabled;
            settings.Sync.Enabled = true;
            settings.Sync.EnsureDeviceId();

            if (!string.IsNullOrWhiteSpace(sync.Password))
                SyncSecrets.SavePassword(sync.Password);
            if (sync.EncryptEnabled && !string.IsNullOrWhiteSpace(sync.Passphrase))
                SyncSecrets.SavePassphrase(sync.Passphrase);
            syncApplied = true;
        }

        if (payload.Ai is { } aiData && !string.IsNullOrWhiteSpace(aiData.BaseUrl) && !string.IsNullOrWhiteSpace(aiData.Model))
        {
            var existing = settings.Providers.FirstOrDefault(p =>
                string.Equals(p.Preset, aiData.Preset, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.BaseUrl.TrimEnd('/'), aiData.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Model, aiData.Model, StringComparison.OrdinalIgnoreCase));

            if (existing == null)
            {
                existing = new AiProvider
                {
                    Preset = aiData.Preset,
                    Name = string.IsNullOrWhiteSpace(aiData.Name) ? ProviderPreset.Find(aiData.Preset).Name : aiData.Name,
                    BaseUrl = aiData.BaseUrl,
                    Model = aiData.Model,
                };
                settings.Providers.Add(existing);
            }
            else if (!string.IsNullOrWhiteSpace(aiData.Name))
            {
                existing.Name = aiData.Name;
            }

            if (!string.IsNullOrWhiteSpace(aiData.ApiKey))
                AIKey.Save(existing.Id, aiData.ApiKey);

            settings.ActiveProviderId = existing.Id;
            aiApplied = true;
        }

        if (syncApplied || aiApplied)
        {
            if (persist) settings.Save();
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

    private static byte[] Decompress(byte[] compressed)
    {
        using var src = new MemoryStream(compressed);
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        gz.CopyTo(dst);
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
