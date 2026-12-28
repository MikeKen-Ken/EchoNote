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
    public void WindowsDownloadsStayPinnedToTheVersionShown()
    {
        Assert.Equal(ReleaseCheck.ReleasesPageUrl + "/download/v3.7.0/",
            ReleaseCheck.WindowsPackageFeed("3.7.0", "Flora.App-3.7.0-full.nupkg"));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.WindowsPackageFeed("3.7.0", "Flora.App-3.8.0-full.nupkg"));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.WindowsPackageFeed("3.7.0", "../bad.nupkg"));
    }

    [Fact]
    public void VersionNotesPreferStaticManifestAndRejectInvalidVersions()
    {
        var manifest = ReleaseCheck.VersionManifestUrl("4.0.0");
        Assert.Equal(ReleaseCheck.ReleasesPageUrl + "/download/v4.0.0/latest.json", manifest);
        Assert.Equal(
            [manifest, "https://api.github.com/repos/MikeKen-Ken/EchoNote/releases/tags/v4.0.0"],
            ReleaseCheck.VersionNotesUrls("4.0.0"));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.VersionManifestUrl("v4.0.0"));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.VersionManifestUrl("../bad"));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.VersionNotesUrls("4.0"));
    }

    [Fact]
    public void UpdatesUseOnlyOfficialMetadataEvenWhenTheApiIsRateLimited()
    {
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsAndroid(), ReleaseCheck.OnlineUpdatesEnabled);
        Assert.Equal("https://github.com/MikeKen-Ken/EchoNote/releases/latest/download/", ReleaseCheck.DownloadFeed);
        Assert.Equal([ReleaseCheck.DownloadFeed + "latest.json", ReleaseCheck.LatestReleaseApiUrl], ReleaseCheck.MetadataUrls());
    }

    [Theory]
    [InlineData("digest", "sha256:")]
    [InlineData("sha256", "")]
    public void OnlyOfficialVersionedApksWithValidHashesCanBeInstalled(string field, string prefix)
    {
        var hash = new string('a', 64);
        const string tag = "v3.7.0";
        const string file = "EchoNote-Android-arm64.apk";
        var url = ReleaseCheck.ReleasesPageUrl + "/download/" + tag + "/" + file;
        var json = System.Text.Json.JsonSerializer.Serialize(new {
            tag_name = tag, html_url = ReleaseCheck.ReleasesPageUrl + "/tag/" + tag,
            assets = new[] { new Dictionary<string, object> {
                ["name"] = file, ["size"] = 123, ["browser_download_url"] = url, [field] = prefix + hash
            } }
        });
        var found = ReleaseCheck.ParseLatestRelease(json, "3.6.0", ["arm64-v8a"]);
        Assert.NotNull(found);
        Assert.False(ReleaseCheck.TryParseReleasePayload(json, "unknown", ["arm64-v8a"], out _));
        Assert.True(ReleaseCheck.ValidAndroidRelease(found));
        Assert.Null(ReleaseCheck.ParseLatestRelease(json, "3.7.0", ["arm64-v8a"]));
        Assert.False(ReleaseCheck.ValidAndroidRelease(found with { ApkAsset = null }));
        var apk = found.ApkAsset!;
        foreach (var invalid in new[] { apk with { Sha256 = null }, apk with { Sha256 = "bad" },
            apk with { Sha256 = new string('x', 64) }, apk with { Size = 0 },
            apk with { DownloadUrl = "https://example.com/" + file } })
            Assert.False(ReleaseCheck.ValidAndroidRelease(found with { ApkAsset = invalid }));
        Assert.False(ReleaseCheck.ValidAndroidRelease(found with { Tag = "v4.0.0" }));
        Assert.False(ReleaseCheck.ValidAndroidRelease(found with { HtmlUrl = "file:///bad" }));
        Assert.False(ReleaseCheck.TryParseReleasePayload("""{"tag_name":5}""", "3.6.0", [], out _));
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

    [Fact]
    public void MacPackageFeedAndPlatformRoutingValidateArchitectureAndVersion()
    {
        const string expectedFeed = ReleaseCheck.ReleasesPageUrl + "/download/v4.1.0/";
        Assert.Equal(expectedFeed, ReleaseCheck.MacPackageFeed("4.1.0", "Flora.App-4.1.0-osx-arm64-full.nupkg"));
        Assert.Equal(expectedFeed, ReleaseCheck.MacPackageFeed("4.1.0", "Flora.App-4.1.0-osx-x64-full.nupkg"));
        Assert.Equal(expectedFeed, ReleaseCheck.MacPackageFeed("4.1.0", "Flora.App-4.1.0-osx-arm64-full.nupkg", "arm64"));
        Assert.Equal(expectedFeed, ReleaseCheck.MacPackageFeed("4.1.0", "Flora.App-4.1.0-osx-x64-full.nupkg", "X64"));

        // Architecture mismatch, invalid architecture, wrong version, or Windows .nupkg must fail.
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.MacPackageFeed("4.1.0", "Flora.App-4.1.0-osx-arm64-full.nupkg", "x64"));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.MacPackageFeed("4.1.0", "Flora.App-4.1.0-osx-x64-full.nupkg", "arm64"));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.MacPackageFeed("4.1.0", "Flora.App-4.1.0-osx-arm64-full.nupkg", "x86"));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.MacPackageFeed("4.1.0", "Flora.App-4.1.0-osx-arm64-full.nupkg", ""));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.MacPackageFeed("4.1.0", "Flora.App-4.2.0-osx-arm64-full.nupkg", "arm64"));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.MacPackageFeed("v4.1.0", "Flora.App-4.1.0-osx-arm64-full.nupkg", "arm64"));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.MacPackageFeed("4.1.0", "Flora.App-4.1.0-full.nupkg", "arm64"));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.MacPackageFeed("4.1.0", "../bad.nupkg"));

        // PlatformPackageFeed routes cleanly between Windows and macOS.
        Assert.Equal(expectedFeed, ReleaseCheck.PlatformPackageFeed("4.1.0", "Flora.App-4.1.0-full.nupkg", isMacOs: false));
        Assert.Equal(expectedFeed, ReleaseCheck.PlatformPackageFeed("4.1.0", "Flora.App-4.1.0-osx-arm64-full.nupkg", isMacOs: true, architecture: "arm64"));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.PlatformPackageFeed("4.1.0", "Flora.App-4.1.0-osx-arm64-full.nupkg", isMacOs: false));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.PlatformPackageFeed("4.1.0", "Flora.App-4.1.0-full.nupkg", isMacOs: true, architecture: "arm64"));
    }

    [Theory]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, true, false, false, true)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, false, true, true, true)]
    [InlineData(false, false, false, false, false)]
    public void IsOnlineUpdatesEnabledForRespectsPlatformAndMacFeedFlag(
        bool isWindows,
        bool isAndroid,
        bool isMacOs,
        bool macFeedPublished,
        bool expected)
    {
        Assert.False(ReleaseCheck.MacOnlineUpdatesEnabled);
        Assert.Equal(expected, ReleaseCheck.IsOnlineUpdatesEnabledFor(isWindows, isAndroid, isMacOs, macFeedPublished));
    }

    [Fact]
    public void BuildPackageFeedCandidatesValidatesOfficialPrefixOrdersMirrorsAndEnsuresTrailingSlash()
    {
        const string officialNoSlash = ReleaseCheck.ReleasesPageUrl + "/download/v4.1.0";
        const string official = officialNoSlash + "/";

        var china = ReleaseCheck.BuildPackageFeedCandidates(
            officialNoSlash,
            preferChinaMirror: true,
            remoteMirrors: ["https://mirror.example/proxy"]);
        Assert.Equal("https://mirror.example/proxy/" + official, china[0]);
        Assert.Equal(official, china[^1]);
        Assert.All(china, url => Assert.EndsWith("/", url));

        var direct = ReleaseCheck.BuildPackageFeedCandidates(official, preferChinaMirror: false);
        Assert.Equal(official, direct[0]);
        Assert.True(direct.Count > 1);
        Assert.All(direct, url => Assert.EndsWith("/", url));

        Assert.Throws<InvalidDataException>(() => ReleaseCheck.BuildPackageFeedCandidates("https://evil.example/download/v4.1.0/", true));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.BuildPackageFeedCandidates("https://github.com/Other/Repo/releases/download/v4.1.0/", false));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.BuildPackageFeedCandidates("https://github.com/MikeKen-Ken/EchoNote/releases/download/v4.1.0/../../evil", true));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.BuildPackageFeedCandidates("https://github.com/MikeKen-Ken/EchoNote/releases/download/v4.1.0?q=1", false));
        Assert.Throws<InvalidDataException>(() => ReleaseCheck.BuildPackageFeedCandidates("", true));
    }

    [Theory]
    [InlineData("EchoNote-Android-arm64.apk", "arm64-v8a")]
    [InlineData("EchoNote-Android-x64.apk", "x86_64")]
    public void ValidAndroidReleaseAcceptsBothArm64AndX64AndRejectsInvalid(string fileName, string deviceAbi)
    {
        var hash = new string('b', 64);
        const string tag = "v4.1.0";
        var url = $"{ReleaseCheck.ReleasesPageUrl}/download/{tag}/{fileName}";
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            tag_name = tag,
            html_url = $"{ReleaseCheck.ReleasesPageUrl}/tag/{tag}",
            assets = new[]
            {
                new Dictionary<string, object>
                {
                    ["name"] = "EchoNote-Android-arm64.apk",
                    ["size"] = 24_000_000L,
                    ["browser_download_url"] = $"{ReleaseCheck.ReleasesPageUrl}/download/{tag}/EchoNote-Android-arm64.apk",
                    ["sha256"] = hash,
                },
                new Dictionary<string, object>
                {
                    ["name"] = "EchoNote-Android-x64.apk",
                    ["size"] = 25_000_000L,
                    ["browser_download_url"] = $"{ReleaseCheck.ReleasesPageUrl}/download/{tag}/EchoNote-Android-x64.apk",
                    ["sha256"] = hash,
                },
            },
        });

        Assert.True(ReleaseCheck.TryParseReleasePayload(json, "4.0.0", [deviceAbi], out var info));
        Assert.NotNull(info);
        Assert.Equal(fileName, info!.ApkAsset?.Name);
        Assert.True(ReleaseCheck.ValidAndroidRelease(info));

        var apk = info.ApkAsset!;
        Assert.False(ReleaseCheck.ValidAndroidRelease(info with { ApkAsset = apk with { Name = "Flora-Android-arm64.apk" } }));
        Assert.False(ReleaseCheck.ValidAndroidRelease(info with { ApkAsset = apk with { Sha256 = new string('b', 63) } }));
        Assert.False(ReleaseCheck.ValidAndroidRelease(info with { ApkAsset = apk with { Sha256 = new string('z', 64) } }));
        Assert.False(ReleaseCheck.ValidAndroidRelease(info with { ApkAsset = apk with { Size = 536_870_913L } }));
        Assert.False(ReleaseCheck.ValidAndroidRelease(info with { ApkAsset = apk with { DownloadUrl = url.Replace("MikeKen-Ken", "OtherUser") } }));
    }

    [Fact]
    public void VerifyFileSha256IfPresentAndTryDeleteFileHandleRealFilesAndEdgeCases()
    {
        var dir = Directory.CreateTempSubdirectory("flora-rc-hash-");
        try
        {
            var file = Path.Combine(dir.FullName, "pkg.nupkg");
            var payload = "echonote-release-package-bytes"u8.ToArray();
            File.WriteAllBytes(file, payload);
            var expectedLower = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();
            var expectedUpper = expectedLower.ToUpperInvariant();

            Assert.True(ReleaseCheck.VerifyFileSha256IfPresent(file, expectedLower));
            Assert.True(ReleaseCheck.VerifyFileSha256IfPresent(file, expectedUpper));
            Assert.True(ReleaseCheck.VerifyFileSha256IfPresent(file, $"  {expectedUpper}  "));
            Assert.True(ReleaseCheck.VerifyFileSha256IfPresent(Path.Combine(dir.FullName, "nonexistent.nupkg"), null));
            Assert.True(ReleaseCheck.VerifyFileSha256IfPresent(Path.Combine(dir.FullName, "nonexistent.nupkg"), "   "));

            Assert.False(ReleaseCheck.VerifyFileSha256IfPresent(file, new string('0', 64)));
            Assert.False(ReleaseCheck.VerifyFileSha256IfPresent(Path.Combine(dir.FullName, "missing.nupkg"), expectedLower));
            Assert.False(ReleaseCheck.VerifyFileSha256IfPresent("", expectedLower));

            ReleaseCheck.TryDeleteFile(file);
            Assert.False(File.Exists(file));

            // Deleting missing or empty paths must be a safe no-op.
            ReleaseCheck.TryDeleteFile(file);
            ReleaseCheck.TryDeleteFile("");
            ReleaseCheck.TryDeleteFile("   ");
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch { }
        }
    }
}
