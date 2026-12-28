using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flora;

/// One downloadable file attached to a GitHub release.
public sealed record ReleaseAsset(string Name, string DownloadUrl, long Size, string? Sha256 = null);

/// Parsed summary of a newer GitHub release and its matching Android APK, if present.
public sealed record ReleaseInfo(
    string Version,
    string Tag,
    string HtmlUrl,
    List<string> Notes,
    ReleaseAsset? ApkAsset,
    IReadOnlyList<string>? Mirrors = null);

/// Pure parsing, mirror-routing, and version-comparison helpers for checking GitHub Releases.
public static class ReleaseCheck
{
    public const bool MacOnlineUpdatesEnabled = false;

    public static bool IsOnlineUpdatesEnabledFor(
        bool isWindows,
        bool isAndroid,
        bool isMacOs,
        bool macFeedPublished = MacOnlineUpdatesEnabled) =>
        isWindows || isAndroid || (isMacOs && macFeedPublished);

    public static bool OnlineUpdatesEnabled =>
        IsOnlineUpdatesEnabledFor(OperatingSystem.IsWindows(), OperatingSystem.IsAndroid(), OperatingSystem.IsMacOS());

    public const string RepoUrl = "https://github.com/MikeKen-Ken/EchoNote";
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/MikeKen-Ken/EchoNote/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/MikeKen-Ken/EchoNote/releases";

    public const string DownloadFeed = ReleasesPageUrl + "/latest/download/";
    public const string AndroidManifestUrl = DownloadFeed + "latest.json";

    // The public release includes its own manifest, so an anonymous API rate limit
    // cannot block checking. Mirrors may serve bytes but never choose the digest.
    public static IReadOnlyList<string> MetadataUrls() => [AndroidManifestUrl, LatestReleaseApiUrl];

    public static string WindowsPackageFeed(string version, string fileName)
    {
        if (ParseVersion(version)?.ToString(3) != version || fileName != $"Flora.App-{version}-full.nupkg")
            throw new InvalidDataException("Unexpected Windows release package.");
        return $"{ReleasesPageUrl}/download/v{version}/";
    }

    public static string MacPackageFeed(string version, string fileName, string? architecture = null)
    {
        if (ParseVersion(version)?.ToString(3) != version)
            throw new InvalidDataException("Unexpected macOS release package.");

        if (architecture != null)
        {
            var arch = architecture.Trim().ToLowerInvariant();
            if (arch is not ("arm64" or "x64"))
                throw new InvalidDataException("Unexpected macOS release architecture.");
            if (fileName != $"Flora.App-{version}-osx-{arch}-full.nupkg")
                throw new InvalidDataException("Unexpected macOS release package.");
        }
        else if (fileName != $"Flora.App-{version}-osx-arm64-full.nupkg"
                 && fileName != $"Flora.App-{version}-osx-x64-full.nupkg")
        {
            throw new InvalidDataException("Unexpected macOS release package.");
        }

        return $"{ReleasesPageUrl}/download/v{version}/";
    }

    public static string PlatformPackageFeed(string version, string fileName, bool isMacOs, string? architecture = null) =>
        isMacOs ? MacPackageFeed(version, fileName, architecture) : WindowsPackageFeed(version, fileName);

    public static string VersionManifestUrl(string version)
    {
        if (ParseVersion(version)?.ToString(3) != version)
            throw new InvalidDataException("Unexpected release version.");
        return $"{ReleasesPageUrl}/download/v{version}/latest.json";
    }

    public static IReadOnlyList<string> VersionNotesUrls(string version) =>
        [VersionManifestUrl(version), $"https://api.github.com/repos/MikeKen-Ken/EchoNote/releases/tags/v{version}"];

    public static bool ValidAndroidRelease(ReleaseInfo release)
    {
        var asset = release.ApkAsset;
        return release.Tag == "v" + release.Version
            && release.HtmlUrl == ReleasesPageUrl + "/tag/" + release.Tag
            && asset is { Name: "EchoNote-Android-arm64.apk" or "EchoNote-Android-x64.apk", Size: > 0 and <= 536870912, Sha256.Length: 64 }
            && asset.Sha256.All(Uri.IsHexDigit)
            && asset.DownloadUrl == ReleasesPageUrl + "/download/" + release.Tag + "/" + asset.Name;
    }

    /// Built-in GitHub Release acceleration prefixes (remote `mirrors` in latest.json take priority so
    /// dead proxies can be rotated without shipping a new APK).
    public static readonly string[] DefaultChinaMirrors =
    [
        "https://gh-proxy.com/",
        "https://hk.gh-proxy.org/",
        "https://ghfast.top/",
    ];

    /// Validates an HTTPS proxy prefix and normalizes it with a single trailing '/'. Returns null if invalid.
    public static string? NormalizeMirrorPrefix(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (!s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(uri.Host))
            return null;
        return s.EndsWith('/') ? s : s + "/";
    }

    /// Builds an ordered list of download URLs (China proxy chain + GitHub direct fallback).
    /// Non-GitHub direct URLs (e.g. a future custom CDN/OSS origin) are returned as-is without proxy wrapping.
    public static IReadOnlyList<string> BuildDownloadCandidates(
        string directUrl,
        bool preferChinaMirror,
        IReadOnlyList<string>? remoteMirrors = null)
    {
        if (string.IsNullOrWhiteSpace(directUrl)) return [];
        var trimmed = directUrl.Trim();
        var isGitHubUrl = trimmed.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase);
        if (!isGitHubUrl) return [trimmed];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mirrored = new List<string>();
        IEnumerable<string> prefixes = remoteMirrors is { Count: > 0 }
            ? remoteMirrors.Concat(DefaultChinaMirrors)
            : DefaultChinaMirrors;

        foreach (var raw in prefixes)
        {
            if (NormalizeMirrorPrefix(raw) is not { } prefix) continue;
            var candidate = prefix + trimmed;
            if (seen.Add(candidate)) mirrored.Add(candidate);
        }

        var result = new List<string>(mirrored.Count + 1);
        if (preferChinaMirror)
        {
            result.AddRange(mirrored);
            result.Add(trimmed);
        }
        else
        {
            result.Add(trimmed);
            result.AddRange(mirrored);
        }
        return result;
    }

    /// Best single download URL to hand to the system browser when the user taps "浏览器下载".
    public static string BuildBrowserDownloadUrl(
        string directUrl,
        bool preferChinaMirror,
        IReadOnlyList<string>? remoteMirrors = null)
    {
        var candidates = BuildDownloadCandidates(directUrl, preferChinaMirror, remoteMirrors);
        return candidates.Count > 0 ? candidates[0] : directUrl;
    }

    /// Validates an official GitHub versioned feed URL and returns ordered feed candidates (mirrors + direct),
    /// each guaranteed to end with '/'.
    public static IReadOnlyList<string> BuildPackageFeedCandidates(
        string officialFeedUrl,
        bool preferChinaMirror,
        IReadOnlyList<string>? remoteMirrors = null)
    {
        const string prefix = ReleasesPageUrl + "/download/v";
        var trimmed = officialFeedUrl?.Trim() ?? "";
        if (!trimmed.StartsWith(prefix, StringComparison.Ordinal)
            || trimmed.Contains('\\')
            || trimmed.Contains("..", StringComparison.Ordinal)
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidDataException("Unexpected release feed URL.");
        }

        var versionPart = trimmed[prefix.Length..];
        if (versionPart.EndsWith('/')) versionPart = versionPart[..^1];
        if (versionPart.Contains('/') || ParseVersion(versionPart)?.ToString(3) != versionPart)
            throw new InvalidDataException("Unexpected release feed URL.");

        var canonicalFeed = prefix + versionPart + "/";
        var candidates = BuildDownloadCandidates(canonicalFeed, preferChinaMirror, remoteMirrors);
        return candidates.Select(u => u.EndsWith('/') ? u : u + "/").ToArray();
    }

    /// Verifies that a downloaded file's SHA-256 matches expectedSha256 (case-insensitively).
    /// Returns true when expectedSha256 is null or empty.
    public static bool VerifyFileSha256IfPresent(string path, string? expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256)) return true;
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (!File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            var actual = Convert.ToHexString(SHA256.HashData(stream));
            return string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// Best-effort deletion of partial or corrupt downloaded update files.
    public static void TryDeleteFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Ignore cleanup failures on locked/missing temporary files.
        }
    }

    /// Parses "v0.4.0", "0.4", or "1.2.3-beta.1" into a normalized 4-part Version; null if invalid.
    public static Version? ParseVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var cut = s.IndexOfAny(['-', '+']);
        if (cut >= 0) s = s[..cut];
        if (!Version.TryParse(s, out var parsed)) return null;
        return new Version(
            parsed.Major,
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
    }

    /// True when candidate parses cleanly and is strictly newer than current.
    public static bool IsNewer(string? candidate, string? current)
    {
        var next = ParseVersion(candidate);
        var now = ParseVersion(current);
        if (next == null || now == null) return false;
        return next > now;
    }

    /// Picks the Android APK asset matching the device's first supported ABI (arm64-v8a or x86_64).
    public static ReleaseAsset? PickAndroidApk(
        IReadOnlyList<ReleaseAsset> assets,
        IReadOnlyList<string> supportedAbis)
    {
        if (assets.Count == 0) return null;
        var apks = assets
            .Where(a => !string.IsNullOrWhiteSpace(a.Name)
                        && !string.IsNullOrWhiteSpace(a.DownloadUrl)
                        && a.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (apks.Count == 0) return null;

        foreach (var abi in supportedAbis)
        {
            if (string.IsNullOrWhiteSpace(abi)) continue;
            var norm = abi.Trim().ToLowerInvariant();
            if (norm.Contains("arm64"))
            {
                var hit = apks.FirstOrDefault(a =>
                    a.Name.Contains("arm64", StringComparison.OrdinalIgnoreCase));
                if (hit != null) return hit;
            }
            else if (norm is "x86_64" or "x64" || norm.Contains("x86_64"))
            {
                var hit = apks.FirstOrDefault(a =>
                    a.Name.Contains("x64", StringComparison.OrdinalIgnoreCase)
                    || a.Name.Contains("x86_64", StringComparison.OrdinalIgnoreCase));
                if (hit != null) return hit;
            }
        }

        // Universal APK (no ABI qualifier in name) if published in the future.
        return apks.FirstOrDefault(a =>
            !a.Name.Contains("arm64", StringComparison.OrdinalIgnoreCase)
            && !a.Name.Contains("x64", StringComparison.OrdinalIgnoreCase)
            && !a.Name.Contains("x86", StringComparison.OrdinalIgnoreCase)
            && !a.Name.Contains("armeabi", StringComparison.OrdinalIgnoreCase));
    }

    /// Extracts short "- ..." bullets from release markdown, skipping the 下载 section and everything after "---".
    public static List<string> ParseNotesBullets(string? markdown)
    {
        var output = new List<string>();
        if (string.IsNullOrWhiteSpace(markdown)) return output;

        var section = "";
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.Trim();
            if (line == "---") break;
            if (line.StartsWith('#'))
            {
                section = line.TrimStart('#').Trim();
            }
            else if (line.StartsWith("- ", StringComparison.Ordinal) && section != "下载")
            {
                var text = Regex.Replace(
                    line[2..],
                    @"\s*\[[^\]]+\]\([^)]+\)(\s*·\s*\[[^\]]+\]\([^)]+\))*\s*$",
                    "");
                text = Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1");
                text = text.Replace("**", "").Replace("`", "").Trim();
                if (text.Length > 0) output.Add(text);
            }
        }

        return output;
    }

    /// Parses a GitHub /releases/latest or static latest.json payload and returns ReleaseInfo only when it is strictly newer.
    public static ReleaseInfo? ParseLatestRelease(
        string json,
        string currentVersion,
        IReadOnlyList<string> supportedAbis)
    {
        TryParseReleasePayload(json, currentVersion, supportedAbis, out var info);
        return info;
    }

    /// Parses a release JSON payload. Returns true if the payload is a valid published release
    /// (with `newer` non-null only when strictly newer than `currentVersion`); returns false when
    /// the JSON is malformed, an error body, draft, or prerelease so callers can try the next source.
    public static bool TryParseReleasePayload(
        string json,
        string currentVersion,
        IReadOnlyList<string> supportedAbis,
        out ReleaseInfo? newer)
    {
        newer = null;
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
                return false;
            if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
                return false;

            var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString()?.Trim() ?? "" : "";
            var parsed = ParseVersion(tag);
            if (parsed == null || ParseVersion(currentVersion) == null) return false;
            if (!IsNewer(tag, currentVersion)) return true; // valid release payload, already up to date

            var displayVersion = parsed.Revision > 0
                ? $"{parsed.Major}.{parsed.Minor}.{parsed.Build}.{parsed.Revision}"
                : $"{parsed.Major}.{parsed.Minor}.{parsed.Build}";
            var htmlUrl = root.TryGetProperty("html_url", out var urlEl) && !string.IsNullOrWhiteSpace(urlEl.GetString())
                ? urlEl.GetString()!.Trim()
                : ReleasesPageUrl;
            var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() : null;

            List<string>? mirrors = null;
            if (root.TryGetProperty("mirrors", out var mirrorsEl) && mirrorsEl.ValueKind == JsonValueKind.Array)
            {
                mirrors = [];
                foreach (var m in mirrorsEl.EnumerateArray())
                {
                    if (m.ValueKind == JsonValueKind.String && NormalizeMirrorPrefix(m.GetString()) is { } norm)
                        mirrors.Add(norm);
                }
                if (mirrors.Count == 0) mirrors = null;
            }

            var assets = new List<ReleaseAsset>();
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in assetsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var url = item.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() ?? "" : "";
                    var size = item.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var sVal) ? sVal : 0L;
                    var sha = item.TryGetProperty("sha256", out var hEl) && hEl.ValueKind == JsonValueKind.String
                        ? hEl.GetString()?.Trim().ToLowerInvariant()
                        : null;
                    if (sha == null && item.TryGetProperty("digest", out var digest)
                        && digest.ValueKind == JsonValueKind.String && digest.GetString() is { } value
                        && value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        sha = value[7..].ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(sha)) sha = null;
                    if (name.Length > 0 && url.Length > 0)
                        assets.Add(new ReleaseAsset(name, url, size, sha));
                }
            }

            newer = new ReleaseInfo(
                Version: displayVersion,
                Tag: tag,
                HtmlUrl: htmlUrl,
                Notes: ParseNotesBullets(body),
                ApkAsset: PickAndroidApk(assets, supportedAbis),
                Mirrors: mirrors);
            return true;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
