using Flora;

namespace Flora.Tests;

public class ReleaseCheckTests
{
    [Theory]
    [InlineData("v0.5.0", "0.4.0", true)]
    [InlineData("0.4.1", "0.4.0", true)]
    [InlineData("1.0.0", "0.9.9", true)]
    [InlineData("v0.4.0", "0.4.0", false)]
    [InlineData("0.4", "0.4.0", false)]
    [InlineData("0.3.9", "0.4.0", false)]
    [InlineData("invalid", "0.4.0", false)]
    [InlineData("v0.5.0", "", false)]
    public void IsNewerComparesNormalizedVersions(string candidate, string current, bool expected)
    {
        Assert.Equal(expected, ReleaseCheck.IsNewer(candidate, current));
    }

    [Fact]
    public void PickAndroidApkMatchesDeviceAbiWithoutMixingArchitectures()
    {
        var assets = new[]
        {
            new ReleaseAsset("Flora-Setup.exe", "https://example.com/setup.exe", 50_000_000),
            new ReleaseAsset("Flora-Android-arm64.apk", "https://example.com/arm64.apk", 24_000_000),
            new ReleaseAsset("Flora-Android-x64.apk", "https://example.com/x64.apk", 25_000_000),
        };

        var armHit = ReleaseCheck.PickAndroidApk(assets, ["arm64-v8a", "armeabi-v7a"]);
        Assert.NotNull(armHit);
        Assert.Equal("Flora-Android-arm64.apk", armHit.Name);

        var x64Hit = ReleaseCheck.PickAndroidApk(assets, ["x86_64", "x86"]);
        Assert.NotNull(x64Hit);
        Assert.Equal("Flora-Android-x64.apk", x64Hit.Name);

        // Phone with arm64 must never receive an x64-only APK.
        var x64Only = new[] { assets[0], assets[2] };
        Assert.Null(ReleaseCheck.PickAndroidApk(x64Only, ["arm64-v8a"]));
    }

    [Fact]
    public void ParseLatestReleaseExtractsNotesAndMatchingApk()
    {
        const string json = """
        {
          "tag_name": "v0.5.0",
          "html_url": "https://github.com/MikeKen-Ken/EchoNote/releases/tag/v0.5.0",
          "draft": false,
          "prerelease": false,
          "body": "## 新功能\n\n- **新增安卓端**会议记录与纪要 [查看](https://example.com)\n- 支持应用内版本检查\n\n## 下载\n\n- **Flora-Setup.exe**：Windows 安装包\n\n---\n\n## 完整改动\n- internal commit",
          "assets": [
            { "name": "Flora-Setup.exe", "browser_download_url": "https://example.com/Flora-Setup.exe", "size": 50000000 },
            { "name": "Flora-Android-arm64.apk", "browser_download_url": "https://example.com/Flora-Android-arm64.apk", "size": 24000000 },
            { "name": "Flora-Android-x64.apk", "browser_download_url": "https://example.com/Flora-Android-x64.apk", "size": 25000000 }
          ]
        }
        """;

        var info = ReleaseCheck.ParseLatestRelease(json, "0.4.0", ["arm64-v8a"]);
        Assert.NotNull(info);
        Assert.Equal("0.5.0", info.Version);
        Assert.Equal("v0.5.0", info.Tag);
        Assert.Equal("Flora-Android-arm64.apk", info.ApkAsset?.Name);
        Assert.Equal(["新增安卓端会议记录与纪要", "支持应用内版本检查"], info.Notes);

        // Same version returns null (already up to date).
        Assert.Null(ReleaseCheck.ParseLatestRelease(json, "0.5.0", ["arm64-v8a"]));
    }

    [Fact]
    public void ParseLatestReleaseIgnoresDraftAndPrerelease()
    {
        const string draftJson = """{ "tag_name": "v9.0.0", "draft": true, "prerelease": false }""";
        const string preJson = """{ "tag_name": "v9.0.0", "draft": false, "prerelease": true }""";

        Assert.Null(ReleaseCheck.ParseLatestRelease(draftJson, "0.4.0", ["arm64-v8a"]));
        Assert.Null(ReleaseCheck.ParseLatestRelease(preJson, "0.4.0", ["arm64-v8a"]));
    }

    [Fact]
    public void ParseNotesBulletsStripsInlineCodeBackticks()
    {
        var bullets = ReleaseCheck.ParseNotesBullets("- **支持**按 `Enter` 发送，范围 `35% ~ 100%`。");
        Assert.Equal(["支持按 Enter 发送，范围 35% ~ 100%。"], bullets);
    }

    [Fact]
    public void MetadataUrlsPrioritizeFreshProxyBeforeCdnInChinaModeAndGitHubApiOtherwise()
    {
        var china = ReleaseCheck.MetadataUrls(preferChinaMirror: true);
        Assert.Equal(ReleaseCheck.MetaRawFallbackUrl, china[0]);
        Assert.Equal(ReleaseCheck.MetaHkRawUrl, china[1]);
        Assert.Equal(ReleaseCheck.MetaFastlyJsDelivrUrl, china[2]);
        Assert.Equal(ReleaseCheck.LatestReleaseApiUrl, china[^1]);

        var direct = ReleaseCheck.MetadataUrls(preferChinaMirror: false);
        Assert.Equal(ReleaseCheck.LatestReleaseApiUrl, direct[0]);
        Assert.Contains(ReleaseCheck.MetaRawFallbackUrl, direct);
        Assert.Contains(ReleaseCheck.MetaCdnJsDelivrUrl, direct);
    }

    [Fact]
    public void IsPotentiallyStaleMetadataEndpointFlagsJsDelivrOnly()
    {
        Assert.True(ReleaseCheck.IsPotentiallyStaleMetadataEndpoint(ReleaseCheck.MetaFastlyJsDelivrUrl));
        Assert.True(ReleaseCheck.IsPotentiallyStaleMetadataEndpoint(ReleaseCheck.MetaCdnJsDelivrUrl));
        Assert.False(ReleaseCheck.IsPotentiallyStaleMetadataEndpoint(ReleaseCheck.MetaRawFallbackUrl));
        Assert.False(ReleaseCheck.IsPotentiallyStaleMetadataEndpoint(ReleaseCheck.MetaHkRawUrl));
        Assert.False(ReleaseCheck.IsPotentiallyStaleMetadataEndpoint(ReleaseCheck.LatestReleaseApiUrl));
    }

    [Fact]
    public void BuildDownloadCandidatesAppliesRemoteMirrorsDeduplicatesAndValidatesHttps()
    {
        const string apk = "https://github.com/MikeKen-Ken/EchoNote/releases/download/v0.6.4/Flora-Android-arm64.apk";
        var china = ReleaseCheck.BuildDownloadCandidates(
            apk,
            preferChinaMirror: true,
            remoteMirrors: ["https://custom-mirror.example", "http://insecure.example/", "https://gh-proxy.com/"]);

        // Remote HTTPS mirror comes first, insecure http:// dropped, duplicates removed, GitHub direct last.
        Assert.Equal("https://custom-mirror.example/" + apk, china[0]);
        Assert.Equal(apk, china[^1]);
        Assert.DoesNotContain(china, u => u.Contains("insecure.example"));
        Assert.Equal(china.Count, china.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Direct mode puts GitHub first and keeps mirrors as fallback.
        var direct = ReleaseCheck.BuildDownloadCandidates(apk, preferChinaMirror: false);
        Assert.Equal(apk, direct[0]);
        Assert.True(direct.Count > 1);

        // Non-GitHub custom CDN URLs are never wrapped with gh-proxy.
        const string ownCdn = "https://dl.example.com/flora/Flora-Android-arm64.apk";
        Assert.Equal([ownCdn], ReleaseCheck.BuildDownloadCandidates(ownCdn, preferChinaMirror: true));
    }

    [Fact]
    public void TryParseReleasePayloadExtractsSha256MirrorsAndDistinguishesUpToDateFromInvalid()
    {
        const string json = """
        {
          "tag_name": "v0.6.5",
          "html_url": "https://github.com/MikeKen-Ken/EchoNote/releases/tag/v0.6.5",
          "draft": false,
          "prerelease": false,
          "body": "- 加速更新",
          "mirrors": ["https://mirror1.example/", "http://bad.example/"],
          "assets": [
            {
              "name": "Flora-Android-arm64.apk",
              "browser_download_url": "https://github.com/MikeKen-Ken/EchoNote/releases/download/v0.6.5/Flora-Android-arm64.apk",
              "size": 26000000,
              "sha256": "ABCDEF0123456789"
            }
          ]
        }
        """;

        Assert.True(ReleaseCheck.TryParseReleasePayload(json, "0.6.4", ["arm64-v8a"], out var newer));
        Assert.NotNull(newer);
        Assert.Equal("abcdef0123456789", newer!.ApkAsset?.Sha256);
        Assert.Equal(["https://mirror1.example/"], newer.Mirrors);

        // Valid payload when already up to date returns true with newer == null (do not fall back to GitHub API).
        Assert.True(ReleaseCheck.TryParseReleasePayload(json, "0.6.5", ["arm64-v8a"], out var same));
        Assert.Null(same);

        // Rate-limit / HTML error body returns false so updater falls back to the next metadata endpoint.
        Assert.False(ReleaseCheck.TryParseReleasePayload("""{"message":"API rate limit exceeded"}""", "0.6.4", ["arm64-v8a"], out _));
        Assert.False(ReleaseCheck.TryParseReleasePayload("<html>502 Bad Gateway</html>", "0.6.4", ["arm64-v8a"], out _));
    }
}
