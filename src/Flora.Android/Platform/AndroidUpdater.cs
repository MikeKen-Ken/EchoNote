using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.Content;
using Flora.Localization;
using File = System.IO.File;
using JavaFile = Java.IO.File;

namespace Flora.App.Platform;

public enum ApkInstallResult
{
    Launched,
    NeedsPermission,
    Failed,
}

public enum ApkDownloadStage
{
    Connecting,
    Downloading,
    Verifying,
    Ready,
    Failed,
}

public sealed record ApkDownloadProgress(
    ApkDownloadStage Stage,
    int Percent,
    long DownloadedBytes,
    long TotalBytes,
    double BytesPerSecond,
    string? Error = null,
    string? StageMessage = null);

/// Checks GitHub Releases (with China-friendly jsDelivr static metadata + multi-mirror failover and
/// SHA-256 verification), downloads the matching ABI APK, and hands it to Android's package installer.
public sealed class AndroidUpdater
{
    private readonly Context appContext;
    private readonly Action<Action> ui;
    private readonly Func<bool>? preferChinaMirror;
    private readonly HttpClient http;
    private readonly object gate = new();

    private Func<string> status = () => "";
    private string? downloadedVersion;
    private string? downloadedApkPath;
    private bool checking;
    private bool downloading;

    public event Action? Changed;

    public string CurrentVersion { get; }
    public IReadOnlyList<string> SupportedAbis { get; }
    public bool PreferChinaMirror => preferChinaMirror?.Invoke() ?? true;
    public ReleaseInfo? Available { get; private set; }
    public bool IsChecking => checking;
    public bool IsDownloading => downloading;
    public string Status => status();

    public AndroidUpdater(Context context, Action<Action> uiDispatcher, Func<bool>? preferChinaMirror = null)
    {
        appContext = context.ApplicationContext ?? context;
        ui = uiDispatcher;
        this.preferChinaMirror = preferChinaMirror;
        CurrentVersion = ReadInstalledVersion(appContext);
        SupportedAbis = ReadSupportedAbis();

        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Flora-Android", SanitizeProductVersion(CurrentVersion)));
    }

    private void SetStatus(Func<string> message) => status = L.Capture(message);

    private void NotifyChanged() => ui(() => Changed?.Invoke());

    /// Queries static CDN metadata (when China mirror is preferred) with automatic fallback to GitHub API.
    public async Task<bool> CheckAsync(bool silent = false, CancellationToken ct = default)
    {
        if (!ReleaseCheck.OnlineUpdatesEnabled)
        {
            if (!silent)
            {
                SetStatus(() => L.T("个人版未启用在线更新"));
                NotifyChanged();
            }
            return false;
        }
        lock (gate)
        {
            if (checking) return Available != null;
            checking = true;
        }

        if (!silent)
        {
            SetStatus(() => L.T("正在检查更新…"));
            NotifyChanged();
        }

        try
        {
            var endpoints = ReleaseCheck.MetadataUrls(PreferChinaMirror);
            Exception? lastError = null;
            var sawValidUpToDate = false;
            string? upToDateHost = null;

            foreach (var url in endpoints)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var perUrlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    perUrlCts.CancelAfter(TimeSpan.FromSeconds(10));

                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(
                        url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase)
                            ? "application/vnd.github+json"
                            : "application/json"));

                    using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, perUrlCts.Token);
                    if (!resp.IsSuccessStatusCode)
                    {
                        Log.Debug($"updates: meta {HostOf(url)} HTTP {(int)resp.StatusCode}");
                        continue;
                    }

                    var json = await resp.Content.ReadAsStringAsync(perUrlCts.Token);
                    if (!ReleaseCheck.TryParseReleasePayload(json, CurrentVersion, SupportedAbis, out var found))
                    {
                        Log.Debug($"updates: meta {HostOf(url)} invalid payload");
                        continue;
                    }

                    if (found != null)
                    {
                        lock (gate) Available = found;
                        SetStatus(() => L.F("发现新版本 {0}", found.Version));
                        Log.Debug($"updates: {found.Version} available via {HostOf(url)} (apk={found.ApkAsset?.Name ?? "none"}, sha={(found.ApkAsset?.Sha256 != null ? "yes" : "no")})");
                        return true;
                    }

                    // A long-TTL CDN edge (jsDelivr) may still serve the previous tag for hours after a
                    // release; keep probing fresher endpoints before concluding we are already up to date.
                    sawValidUpToDate = true;
                    upToDateHost ??= HostOf(url);
                    if (ReleaseCheck.IsPotentiallyStaleMetadataEndpoint(url))
                    {
                        Log.Debug($"updates: meta {HostOf(url)} returned same/older tag, verifying against fresher source");
                        continue;
                    }

                    lock (gate) Available = null;
                    if (!silent)
                    {
                        SetStatus(() => L.T("已是最新版本"));
                    }
                    Log.Debug($"updates: up to date ({CurrentVersion}) via {HostOf(url)}");
                    return false;
                }
                catch (System.OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    lastError = e;
                    Log.Debug($"updates: meta {HostOf(url)} failed ({e.GetType().Name})");
                }
            }

            if (sawValidUpToDate)
            {
                lock (gate) Available = null;
                if (!silent)
                {
                    SetStatus(() => L.T("已是最新版本"));
                }
                Log.Debug($"updates: up to date ({CurrentVersion}) via cached {upToDateHost}");
                return false;
            }

            if (lastError != null) Log.Debug($"updates: all meta endpoints failed (last={lastError.GetType().Name})");
            if (!silent)
            {
                SetStatus(() => L.T("检查更新失败，请检查网络后再试"));
            }
            return false;
        }
        catch (System.OperationCanceledException)
        {
            return Available != null;
        }
        finally
        {
            lock (gate) checking = false;
            NotifyChanged();
        }
    }

    /// Downloads the release's matching ABI APK into cache/updates/ using the ordered mirror chain
    /// with automatic failover, APK ZIP header check, and SHA-256 verification.
    public async Task<string?> DownloadApkAsync(
        ReleaseInfo release,
        Action<ApkDownloadProgress>? onProgress = null,
        CancellationToken ct = default)
    {
        var asset = release.ApkAsset;
        if (asset == null) return null;

        lock (gate)
        {
            if (downloadedVersion == release.Version
                && !string.IsNullOrEmpty(downloadedApkPath)
                && File.Exists(downloadedApkPath)
                && (asset.Size <= 0 || new FileInfo(downloadedApkPath).Length == asset.Size))
            {
                var cachedSize = new FileInfo(downloadedApkPath).Length;
                onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Ready, 100, cachedSize, cachedSize, 0));
                return downloadedApkPath;
            }
            if (downloading) return null;
            downloading = true;
        }

        NotifyChanged();
        var updatesDir = Path.Combine(appContext.CacheDir?.AbsolutePath ?? Paths.Local, "updates");
        Directory.CreateDirectory(updatesDir);
        var safeName = Path.GetFileName(asset.Name);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = $"Flora-Android-{release.Version}.apk";
        var targetPath = Path.Combine(updatesDir, safeName);
        var partPath = targetPath + ".part";

        try
        {
            CleanOldApks(updatesDir, safeName);
            var candidates = ReleaseCheck.BuildDownloadCandidates(asset.DownloadUrl, PreferChinaMirror, release.Mirrors);
            if (candidates.Count == 0) return null;

            using var dlHandler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };
            using var dlHttp = new HttpClient(dlHandler) { Timeout = Timeout.InfiniteTimeSpan };
            dlHttp.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Flora-Android", SanitizeProductVersion(CurrentVersion)));

            for (var idx = 0; idx < candidates.Count; idx++)
            {
                ct.ThrowIfCancellationRequested();
                var candidateUrl = candidates[idx];
                var host = HostOf(candidateUrl);
                var isLast = idx == candidates.Count - 1;
                var stageMsg = candidates.Count > 1
                    ? L.F("正在连接下载线路（{0}/{1}）…", idx + 1, candidates.Count)
                    : L.T("正在连接下载服务器…");

                onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Connecting, 0, 0, asset.Size, 0, StageMessage: stageMsg));
                TryDelete(partPath);

                try
                {
                    HttpResponseMessage resp;
                    using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        connectCts.CancelAfter(TimeSpan.FromSeconds(isLast ? 15 : 10));
                        resp = await dlHttp.GetAsync(candidateUrl, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);
                    }

                    using (resp)
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            Log.Debug($"updates: dl {host} HTTP {(int)resp.StatusCode}");
                            continue;
                        }

                        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
                        if (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Debug($"updates: dl {host} returned non-binary ({mediaType}), skipping");
                            continue;
                        }

                        var totalBytes = resp.Content.Headers.ContentLength ?? asset.Size;
                        var watch = Stopwatch.StartNew();
                        var lastEmitMs = -1000L;
                        var lastPercent = -1;
                        onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Downloading, 0, 0, totalBytes, 0));

                        await using (var input = await resp.Content.ReadAsStreamAsync(ct))
                        await using (var output = File.Create(partPath))
                        {
                            var buffer = new byte[64 * 1024];
                            long downloaded = 0;
                            while (true)
                            {
                                int read;
                                using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                                {
                                    idleCts.CancelAfter(TimeSpan.FromSeconds(18));
                                    read = await input.ReadAsync(buffer, idleCts.Token);
                                }
                                if (read <= 0) break;

                                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                                downloaded += read;
                                var pct = totalBytes > 0 ? (int)Math.Clamp(downloaded * 100L / totalBytes, 0, 100) : 0;
                                var nowMs = watch.ElapsedMilliseconds;
                                if (pct != lastPercent || nowMs - lastEmitMs >= 250)
                                {
                                    lastPercent = pct;
                                    lastEmitMs = nowMs;
                                    var speed = nowMs > 0 ? downloaded / (nowMs / 1000.0) : 0;
                                    onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Downloading, pct, downloaded, totalBytes, speed));
                                }
                            }
                        }
                    }

                    onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Verifying, 100, asset.Size, asset.Size, 0));
                    var verifyErr = await VerifyDownloadedApkAsync(partPath, asset.Size, asset.Sha256, ct);
                    if (verifyErr != null)
                    {
                        Log.Debug($"updates: dl {host} verify failed ({verifyErr}), trying next mirror");
                        TryDelete(partPath);
                        continue;
                    }

                    if (File.Exists(targetPath)) File.Delete(targetPath);
                    File.Move(partPath, targetPath);

                    var finalSize = new FileInfo(targetPath).Length;
                    lock (gate)
                    {
                        downloadedVersion = release.Version;
                        downloadedApkPath = targetPath;
                    }
                    SetStatus(() => L.F("新版本 {0} 已下载", release.Version));
                    Log.Debug($"updates: downloaded {safeName} ({finalSize} B) via {host}");
                    onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Ready, 100, finalSize, finalSize, 0));
                    return targetPath;
                }
                catch (System.OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    Log.Debug($"updates: dl {host} failed ({e.GetType().Name})");
                    TryDelete(partPath);
                }
            }

            var failMsg = L.T("全部下载线路均超时或失败，请检查网络或点「浏览器下载」");
            SetStatus(() => failMsg);
            onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Failed, 0, 0, asset.Size, 0, failMsg));
            return null;
        }
        catch (System.OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(partPath);
            throw;
        }
        finally
        {
            lock (gate) downloading = false;
            NotifyChanged();
        }
    }

    private static async Task<string?> VerifyDownloadedApkAsync(string path, long expectedSize, string? expectedSha256, CancellationToken ct)
    {
        if (!File.Exists(path)) return "missing";
        var length = new FileInfo(path).Length;
        if (length < 1024) return $"too-small({length})";
        if (expectedSize > 0 && length != expectedSize) return $"size-mismatch({length}!={expectedSize})";

        // Every APK is a ZIP archive starting with PK\x03\x04.
        await using var fs = File.OpenRead(path);
        var magic = new byte[4];
        if (await fs.ReadAsync(magic, ct) < 4 || magic[0] != 0x50 || magic[1] != 0x4B || magic[2] != 0x03 || magic[3] != 0x04)
            return "not-apk-zip";

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            fs.Position = 0;
            var hash = await SHA256.HashDataAsync(fs, ct);
            var actual = Convert.ToHexString(hash).ToLowerInvariant();
            if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                return "sha256-mismatch";
        }

        return null;
    }

    private static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

    /// Launches Android's package installer for a downloaded APK, or opens unknown-source permission settings if needed.
    public ApkInstallResult InstallApk(Context activityContext, string apkPath)
    {
        if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath))
            return ApkInstallResult.Failed;

        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                var pm = activityContext.PackageManager;
                if (pm != null && !pm.CanRequestPackageInstalls())
                {
                    var permIntent = new Intent(
                        global::Android.Provider.Settings.ActionManageUnknownAppSources,
                        global::Android.Net.Uri.Parse($"package:{activityContext.PackageName}"));
                    permIntent.AddFlags(ActivityFlags.NewTask);
                    activityContext.StartActivity(permIntent);
                    return ApkInstallResult.NeedsPermission;
                }
            }

            var authority = $"{activityContext.PackageName}.fileprovider";
            var contentUri = FileProvider.GetUriForFile(activityContext, authority, new JavaFile(apkPath));
            var installIntent = new Intent(Intent.ActionView);
            installIntent.SetDataAndType(contentUri, "application/vnd.android.package-archive");
            installIntent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
            activityContext.StartActivity(installIntent);
            return ApkInstallResult.Launched;
        }
        catch (Exception e)
        {
            Log.Debug($"updates: install launch failed ({e.GetType().Name})");
            return ApkInstallResult.Failed;
        }
    }

    public static void OpenReleasePage(Context context, string url)
    {
        try
        {
            var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url));
            intent.AddFlags(ActivityFlags.NewTask);
            context.StartActivity(intent);
        }
        catch (Exception e)
        {
            Log.Debug($"updates: open release page failed ({e.GetType().Name})");
        }
    }

    private static string ReadInstalledVersion(Context ctx)
    {
        try
        {
            var pm = ctx.PackageManager;
            var pkg = ctx.PackageName;
            if (pm != null && !string.IsNullOrEmpty(pkg))
            {
                PackageInfo? info = OperatingSystem.IsAndroidVersionAtLeast(33)
                    ? pm.GetPackageInfo(pkg, PackageManager.PackageInfoFlags.Of(0L))
                    : pm.GetPackageInfo(pkg, 0);
                if (!string.IsNullOrWhiteSpace(info?.VersionName))
                    return info.VersionName.Trim();
            }
        }
        catch { }
        return "0.4.0";
    }

    private static IReadOnlyList<string> ReadSupportedAbis()
    {
        try
        {
            var abis = Build.SupportedAbis;
            if (abis != null && abis.Count > 0)
                return abis.Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
        }
        catch { }
        return ["arm64-v8a"];
    }

    private static string SanitizeProductVersion(string v)
    {
        var clean = new string(v.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        return clean.Length > 0 ? clean : "0.4.0";
    }

    private static void CleanOldApks(string dir, string keepFileName)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(file);
                if (!string.Equals(name, keepFileName, StringComparison.OrdinalIgnoreCase))
                    TryDelete(file);
            }
        }
        catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
