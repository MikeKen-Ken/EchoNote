using System.Text.RegularExpressions;

namespace Flora.Sync;

public enum SyncBackendKind
{
    WebDav,
    S3,
}

public sealed record SyncPresetInfo(
    string Id,
    string NameKey,
    SyncBackendKind Kind,
    string DefaultEndpoint,
    string DefaultRegion,
    bool DefaultPathStyle,
    string? HelpUrl = null);

public static class SyncPresets
{
    public const string NutstoreId = "nutstore";
    public const string CustomWebDavId = "custom";
    public const string AliyunOssId = "aliyun-oss";
    public const string TencentCosId = "tencent-cos";
    public const string CloudflareR2Id = "cloudflare-r2";
    public const string GenericS3Id = "s3";

    public const string NutstoreUrl = "https://dav.jianguoyun.com/dav/";
    public const string NutstoreHelpUrl = "https://www.jianguoyun.com/";

    public static readonly IReadOnlyList<SyncPresetInfo> All =
    [
        new(NutstoreId, "坚果云（WebDAV · 免费推荐）", SyncBackendKind.WebDav, NutstoreUrl, "", false, NutstoreHelpUrl),
        new(CustomWebDavId, "自定义 WebDAV（NAS / Alist / Nextcloud）", SyncBackendKind.WebDav, "", "", false),
        new(AliyunOssId, "阿里云 OSS", SyncBackendKind.S3, "https://oss-cn-hangzhou.aliyuncs.com", "cn-hangzhou", false, "https://oss.console.aliyun.com/"),
        new(TencentCosId, "腾讯云 COS", SyncBackendKind.S3, "https://cos.ap-shanghai.myqcloud.com", "ap-shanghai", false, "https://console.cloud.tencent.com/cos"),
        new(CloudflareR2Id, "Cloudflare R2（免费 10 GB）", SyncBackendKind.S3, "", "auto", true, "https://dash.cloudflare.com/"),
        new(GenericS3Id, "通用 S3 / MinIO", SyncBackendKind.S3, "https://s3.amazonaws.com", "us-east-1", false),
    ];

    public static SyncPresetInfo Find(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    public static bool IsS3(string? presetId) => Find(presetId).Kind == SyncBackendKind.S3;

    /// Best-effort region inference from well-known Aliyun OSS / Tencent COS / AWS S3 / R2 endpoints.
    public static string InferRegion(string? presetId, string endpoint)
    {
        if (Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri))
        {
            var host = uri.Host.ToLowerInvariant();
            if (host.EndsWith(".r2.cloudflarestorage.com")) return "auto";
            var oss = Regex.Match(host, @"(?:^|\.)oss-([a-z0-9-]+)\.aliyuncs\.com$");
            if (oss.Success) return oss.Groups[1].Value;
            var cos = Regex.Match(host, @"(?:^|\.)cos\.([a-z0-9-]+)\.myqcloud\.com$");
            if (cos.Success) return cos.Groups[1].Value;
            var aws = Regex.Match(host, @"(?:^|\.)s3[.-]([a-z0-9-]+)\.amazonaws\.com$");
            if (aws.Success) return aws.Groups[1].Value;
        }
        return Find(presetId).DefaultRegion is { Length: > 0 } def ? def : "us-east-1";
    }
}

/// Kept as an alias so existing code and tests referencing WebDavPresets keep compiling cleanly.
public static class WebDavPresets
{
    public const string NutstoreId = SyncPresets.NutstoreId;
    public const string CustomId = SyncPresets.CustomWebDavId;
    public const string NutstoreUrl = SyncPresets.NutstoreUrl;
    public const string NutstoreHelpUrl = SyncPresets.NutstoreHelpUrl;
}

/// Persisted cloud sync configuration (saved in settings.json). Never holds passwords, SecretKey, or passphrases.
public sealed class SyncSettings
{
    public bool Enabled { get; set; }
    /// Preset id from <see cref="SyncPresets"/> ("nutstore", "custom", "aliyun-oss", "tencent-cos", "cloudflare-r2", "s3").
    public string Preset { get; set; } = SyncPresets.NutstoreId;
    /// WebDAV base URL or S3-compatible Endpoint URL.
    public string ServerUrl { get; set; } = SyncPresets.NutstoreUrl;
    /// Remote subfolder / S3 key prefix (default "FloraSync").
    public string RemoteFolder { get; set; } = "FloraSync";
    /// WebDAV username or S3 Access Key ID / Tencent SecretId.
    public string Username { get; set; } = "";
    /// S3 Bucket name (required for OSS / COS / R2 / S3; ignored for WebDAV).
    public string Bucket { get; set; } = "";
    /// S3 Region (e.g. "cn-hangzhou", "ap-shanghai", "auto", "us-east-1"; auto-inferred when blank).
    public string Region { get; set; } = "";
    /// S3 Path-Style URL mode (false = Virtual-Hosted-Style required by Aliyun OSS & Tencent COS; true = MinIO / R2).
    public bool PathStyle { get; set; }
    /// Automatically sync on startup and after a meeting ends.
    public bool AutoSync { get; set; } = true;
    /// Optional end-to-end encryption (passphrase lives only in AIKey).
    public bool EncryptEnabled { get; set; }
    public string DeviceId { get; set; } = "";

    public SyncBackendKind BackendKind => SyncPresets.Find(Preset).Kind;

    public string EnsureDeviceId()
    {
        if (string.IsNullOrWhiteSpace(DeviceId))
            DeviceId = Guid.NewGuid().ToString("N")[..12];
        return DeviceId;
    }

    public string NormalizedServerUrl()
    {
        var raw = (ServerUrl ?? "").Trim();
        if (raw.Length == 0) return "";
        return BackendKind == SyncBackendKind.WebDav
            ? (raw.EndsWith('/') ? raw : raw + "/")
            : raw.TrimEnd('/');
    }

    public string NormalizedFolder()
    {
        var raw = (RemoteFolder ?? "").Trim().Replace('\\', '/').Trim('/');
        if (raw.Length == 0) return "FloraSync";
        var parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p is not "." and not "..")
            .ToArray();
        return parts.Length == 0 ? "FloraSync" : string.Join('/', parts);
    }

    public string EffectiveRegion()
    {
        var r = (Region ?? "").Trim();
        return r.Length > 0 ? r : SyncPresets.InferRegion(Preset, ServerUrl);
    }

    /// Validates whether required sync fields (including stored secrets) are ready.
    public SyncValidation Validate(string? secret, string? passphrase)
    {
        var url = NormalizedServerUrl();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return new(false, SyncValidationError.InvalidServerUrl);
        if (BackendKind == SyncBackendKind.S3 && string.IsNullOrWhiteSpace(Bucket))
            return new(false, SyncValidationError.MissingBucket);
        if (string.IsNullOrWhiteSpace(Username))
            return new(false, SyncValidationError.MissingUsername);
        if (string.IsNullOrWhiteSpace(secret))
            return new(false, SyncValidationError.MissingPassword);
        if (EncryptEnabled && string.IsNullOrWhiteSpace(passphrase))
            return new(false, SyncValidationError.MissingPassphrase);
        return new(true, SyncValidationError.None);
    }
}

public enum SyncValidationError
{
    None,
    InvalidServerUrl,
    MissingBucket,
    MissingUsername,
    MissingPassword,
    MissingPassphrase,
}

public readonly record struct SyncValidation(bool Ok, SyncValidationError Error);

/// Encrypted credential accessors backed by platform AIKey (DPAPI on Windows, AndroidKeyStore on Android).
public static class SyncSecrets
{
    public const string PasswordKeyId = "sync-webdav-password";
    public const string PassphraseKeyId = "sync-e2ee-passphrase";

    public static string? ReadPassword() => AIKey.Read(PasswordKeyId);
    public static bool SavePassword(string password) => AIKey.Save(PasswordKeyId, password);
    public static void RemovePassword() => AIKey.Remove(PasswordKeyId);

    public static string? ReadPassphrase() => AIKey.Read(PassphraseKeyId);
    public static bool SavePassphrase(string passphrase) => AIKey.Save(PassphraseKeyId, passphrase);
    public static void RemovePassphrase() => AIKey.Remove(PassphraseKeyId);
}
