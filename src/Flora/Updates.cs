using Flora.Localization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Velopack;
using Velopack.Sources;

namespace Flora.App;

/// New versions come from the GitHub repository's releases. Checked a little after start and every
/// six hours; nothing is downloaded until the user says 立即更新 in the 发现新版本 box. Only an
/// installed copy (Setup.exe or the portable zip on Windows, the app from the dmg on a Mac) updates
/// itself: a dev build just says so. Shared by the Windows and Mac apps.
public sealed class Updates
{
    public const string Repo = ReleaseCheck.RepoUrl;

    private readonly UpdateManager? manager;
    private UpdateInfo? available;
    private UpdateInfo? ready;
    private bool checking;
    private bool downloading;

    public Func<bool>? PreferChinaMirror { get; set; }

    public event Action? Changed;

    public Updates()
    {
        // FLORA_UPDATE_FEED=<folder> (developers): a local folder of packed releases instead of GitHub,
        // to try an update end to end before publishing.
        try
        {
            var feed = Environment.GetEnvironmentVariable("FLORA_UPDATE_FEED");
            if (!ReleaseCheck.OnlineUpdatesEnabled && string.IsNullOrWhiteSpace(feed)) return;
            var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            IUpdateSource source = !string.IsNullOrWhiteSpace(feed)
                ? new SimpleFileSource(new System.IO.DirectoryInfo(feed))
                : new ReleaseSource(() => PreferChinaMirror?.Invoke() ?? true, OperatingSystem.IsMacOS(), arch);
            manager = new UpdateManager(source);
        }
        catch (Exception e) { Log.Debug($"updates: unavailable {e.GetType().Name}"); }
    }

    // "latest" can move between showing the prompt and the user approving it.
    // Download only the version shown, even if another release has since shipped.
    private sealed class ReleaseSource(
        Func<bool> preferChinaMirror,
        bool isMacOs,
        string architecture) : SimpleWebSource(ReleaseCheck.DownloadFeed)
    {
        public override async Task DownloadReleaseEntry(Velopack.Logging.IVelopackLogger logger, VelopackAsset asset,
            string localFile, Action<int> progress, CancellationToken cancelToken)
        {
            var officialFeed = ReleaseCheck.PlatformPackageFeed(
                asset.Version.ToString(),
                asset.FileName,
                isMacOs,
                architecture);
            var candidates = ReleaseCheck.BuildPackageFeedCandidates(officialFeed, preferChinaMirror());
            Exception? lastError = null;
            foreach (var feedUrl in candidates)
            {
                cancelToken.ThrowIfCancellationRequested();
                try
                {
                    var source = new SimpleWebSource(feedUrl);
                    await source.DownloadReleaseEntry(logger, asset, localFile, progress, cancelToken);
                    if (ReleaseCheck.VerifyFileSha256IfPresent(localFile, asset.SHA256))
                        return;
                    ReleaseCheck.TryDeleteFile(localFile);
                    lastError = new System.IO.InvalidDataException($"Downloaded package SHA-256 mismatch from {feedUrl}.");
                }
                catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
                {
                    ReleaseCheck.TryDeleteFile(localFile);
                    throw;
                }
                catch (Exception e)
                {
                    ReleaseCheck.TryDeleteFile(localFile);
                    lastError = e;
                    Log.Debug($"updates: candidate failed {feedUrl} ({e.GetType().Name})");
                }
            }
            throw lastError ?? new InvalidOperationException("All update download candidates failed.");
        }
    }

    public bool Installed => manager?.IsInstalled == true;

    public string Version => manager?.CurrentVersion?.ToString()
                             ?? typeof(Updates).Assembly.GetName().Version?.ToString(3) ?? "?";

    /// A newer version on GitHub, found by the last check (not downloaded yet, perhaps).
    public string? AvailableVersion => available?.TargetFullRelease.Version.ToString();

    /// Downloaded and waiting to be applied.
    public string? ReadyVersion => ready?.TargetFullRelease.Version.ToString();

    private Func<string> status = () => "";
    public string Status => status();
    private void SetStatus(Func<string> message) => status = L.Capture(message);

    /// Asks GitHub whether there is a newer version. Downloads nothing. True when there is one.
    public async Task<bool> Check()
    {
        if (manager == null || !Installed)
        {
            SetStatus(() => L.T(ReleaseCheck.OnlineUpdatesEnabled ? "当前不是安装版（开发版），不能自动更新" : "个人版未启用在线更新"));
            Changed?.Invoke();
            return false;
        }
        if (checking || downloading || ready != null) return false;
        checking = true;
        SetStatus(() => L.T("正在检查更新…"));
        Changed?.Invoke();
        try
        {
            var info = await manager.CheckForUpdatesAsync();
            available = info;
            SetStatus(() => info != null ? L.F("发现新版本 {0}", AvailableVersion) : L.T("已是最新版本"));
            if (info != null) Log.Debug($"updates: {AvailableVersion} available");
            return available != null;
        }
        catch (Exception e)
        {
            Log.Debug($"updates: check failed {e.GetType().Name}");
            SetStatus(() => L.T("检查更新失败，请检查网络后再试"));
            return false;
        }
        finally
        {
            checking = false;
            Changed?.Invoke();
        }
    }

    /// Downloads the available version, reporting 0–100. True when it's ready to apply.
    public async Task<bool> Download(Action<int> progress)
    {
        if (manager == null || available == null || downloading || checking) return false;
        if (ready?.TargetFullRelease.Version == available.TargetFullRelease.Version) return true;
        downloading = true;
        try
        {
            var shown = -1;
            await manager.DownloadUpdatesAsync(available, percent =>
            {
                // Velopack reports often; pass on only whole-percent moves.
                if (percent == shown) return;
                shown = percent;
                progress(percent);
            });
            ready = available;
            SetStatus(() => L.F("新版本 {0} 已下载", ReadyVersion));
            Log.Debug($"updates: {ReadyVersion} downloaded");
            return true;
        }
        catch (Exception e)
        {
            Log.Debug($"updates: download failed {e.GetType().Name}");
            SetStatus(() => L.T("下载失败，请检查网络后再试"));
            return false;
        }
        finally
        {
            downloading = false;
            Changed?.Invoke();
        }
    }

    /// What's new in the available version, as short lines: from the package's notes (written by the
    /// release workflow), else from the GitHub release page.
    public async Task<List<string>> Notes()
    {
        if (available == null) return [];
        var lines = Bullets(available.TargetFullRelease.NotesMarkdown);
        if (lines.Count > 0 || !ReleaseCheck.OnlineUpdatesEnabled || string.IsNullOrWhiteSpace(AvailableVersion)) return lines;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Flora-Updater");
            foreach (var url in ReleaseCheck.VersionNotesUrls(AvailableVersion))
            {
                try
                {
                    var json = await http.GetStringAsync(url);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String)
                    {
                        var parsed = Bullets(body.GetString());
                        if (parsed.Count > 0) return parsed;
                    }
                }
                catch (Exception e) { Log.Debug($"updates: notes source unavailable {e.GetType().Name}"); }
            }
            return [];
        }
        catch (Exception e)
        {
            Log.Debug($"updates: notes unavailable {e.GetType().Name}");
            return [];
        }
    }

    /// The "- …" lines of the notes, leaving out the download section and what follows "---" (the
    /// release page's full commit list); the links at a line's end go, other links keep their text.
    internal static List<string> Bullets(string? markdown)
    {
        var outp = new List<string>();
        if (string.IsNullOrWhiteSpace(markdown)) return outp;
        var section = "";
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.Trim();
            if (line == "---") break;
            if (line.StartsWith("#")) section = line.TrimStart('#').Trim();
            else if (line.StartsWith("- ") && section != "下载")
            {
                var text = System.Text.RegularExpressions.Regex.Replace(line[2..],
                    @"\s*\[[^\]]+\]\([^)]+\)(\s*·\s*\[[^\]]+\]\([^)]+\))*\s*$", "");
                text = System.Text.RegularExpressions.Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1");
                outp.Add(text.Replace("**", ""));
            }
        }
        return outp;
    }

    /// Applies the downloaded version and starts it. The caller has already stopped the meeting.
    public void ApplyAndRestart()
    {
        if (manager == null || ready == null) return;
        manager.ApplyUpdatesAndRestart(ready.TargetFullRelease);
    }

    /// On quit: apply a version the user already downloaded, once we have exited.
    public void ApplyOnExit()
    {
        if (manager == null || ready == null) return;
        try { manager.WaitExitThenApplyUpdates(ready.TargetFullRelease, silent: true, restart: false); }
        catch (Exception e) { Log.Debug($"updates: apply on exit failed {e.GetType().Name}"); }
    }
}
