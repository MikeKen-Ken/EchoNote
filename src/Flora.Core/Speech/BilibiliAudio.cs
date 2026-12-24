using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Flora.Localization;

namespace Flora.Speech;

public sealed class BilibiliAudioException : InvalidOperationException
{
    public BilibiliAudioException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed record BilibiliReference(string? ShortUrl, string? Bvid, long? Aid, int Page = 1);

public sealed record BilibiliDownloadedAudio(string FilePath, string Title, double DurationSeconds);

/// Resolves Bilibili share text / video URLs (b23.tv short links, BV/av links, multi-part ?p=N)
/// and downloads the audio-only DASH (.m4s / audio/mp4) stream via Bilibili's public WBI API
/// without requiring yt-dlp, FFmpeg, or a logged-in account.
public static class BilibiliAudio
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string DefaultReferer = "https://www.bilibili.com/";
    private const int MaxRedirects = 5;
    private const int MaxApiJsonBytes = 4 * 1024 * 1024;
    private const long MaxDownloadBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan WbiKeyTtl = TimeSpan.FromMinutes(30);

    private static readonly int[] MixinKeyEncTab =
    [
        46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35,
        27, 43, 5, 49, 33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13,
        37, 48, 7, 16, 24, 55, 40, 61, 26, 17, 0, 1, 60, 51, 30, 4,
        22, 25, 54, 21, 56, 59, 6, 63, 57, 62, 11, 36, 20, 34, 44, 52
    ];

    private static readonly Regex UrlRegex = new(
        @"https?://[^\s<>""'）)】》\]」』]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BvidRegex = new(
        @"\b(BV1[0-9A-Za-z]{9})\b",
        RegexOptions.Compiled);

    private static readonly Regex UrlBvidRegex = new(
        @"(?:/video/|/)(BV[0-9A-Za-z]{10})\b",
        RegexOptions.Compiled);

    private static readonly Regex AidPathRegex = new(
        @"(?:/video/|/)av(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PageQueryRegex = new(
        @"(?:^|[?&])p=(\d+)(?:&|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HttpClient SharedClient = CreateClient(useProxy: true);
    private static readonly HttpClient DirectClient = CreateClient(useProxy: false);

    private sealed record WbiAuthCache(string Buvid3, string MixinKey, DateTimeOffset ExpiresAt);

    private static readonly SemaphoreSlim AuthGate = new(1, 1);
    private static volatile WbiAuthCache? authCache;

    private static HttpClient CreateClient(bool useProxy)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseCookies = false,
            UseProxy = useProxy,
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
    }

    /// Extracts a Bilibili video reference from arbitrary share text or a pasted URL.
    /// Supports b23.tv short links, www/m.bilibili.com BV/av links (including ?p=N), and bare BV IDs.
    public static bool TryExtractReference(string? input, out BilibiliReference reference)
    {
        reference = default!;
        if (string.IsNullOrWhiteSpace(input)) return false;

        foreach (Match match in UrlRegex.Matches(input))
        {
            var rawUrl = TrimTrailingPunctuation(match.Value);
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)) continue;
            if (uri.Scheme is not ("http" or "https")) continue;
            if (!IsAllowedBilibiliHost(uri.Host)) continue;

            var page = ParsePageNumber(uri.Query);
            if (TryExtractIdFromUri(uri, out var bvid, out var aid))
            {
                reference = new BilibiliReference(null, bvid, aid, page);
                return true;
            }

            if (IsShortHost(uri.Host))
            {
                reference = new BilibiliReference(uri.AbsoluteUri, null, null, page);
                return true;
            }
        }

        // Also accept a bare BV ID pasted directly (e.g. "BV1GJ411x7h7").
        var bareBv = BvidRegex.Match(input);
        if (bareBv.Success)
        {
            var page = ParsePageNumber(input);
            reference = new BilibiliReference(null, bareBv.Groups[1].Value, null, page);
            return true;
        }

        return false;
    }

    public static bool IsAllowedBilibiliHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        return host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase)
            || IsShortHost(host);
    }

    private static bool IsShortHost(string host) =>
        host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase)
        || host.Equals("bili2233.cn", StringComparison.OrdinalIgnoreCase);

    internal static string DeriveMixinKey(string imgUrl, string subUrl)
    {
        var imgKey = ExtractKeyStem(imgUrl);
        var subKey = ExtractKeyStem(subUrl);
        var raw = imgKey + subKey;
        if (raw.Length < 64)
            throw new BilibiliAudioException(L.T("B 站视频解析失败，请稍后重试"));

        var chars = new char[32];
        for (var i = 0; i < 32; i++)
            chars[i] = raw[MixinKeyEncTab[i]];
        return new string(chars);
    }

    internal static string SignWbiQuery(IDictionary<string, string> parameters, string mixinKey, long? unixTimestamp = null)
    {
        var wts = (unixTimestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString();
        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in parameters)
            sorted[pair.Key] = FilterWbiValue(pair.Value);
        sorted["wts"] = wts;

        var sb = new StringBuilder();
        var first = true;
        foreach (var pair in sorted)
        {
            if (!first) sb.Append('&');
            first = false;
            sb.Append(Uri.EscapeDataString(pair.Key));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(pair.Value));
        }

        var query = sb.ToString();
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(query + mixinKey));
        var wRid = Convert.ToHexString(hash).ToLowerInvariant();
        return $"{query}&w_rid={wRid}";
    }

    /// Resolves a Bilibili link/share text and downloads its audio-only stream into `outputDirectory`.
    public static Task<BilibiliDownloadedAudio> DownloadAudioAsync(
        string linkOrShareText,
        string outputDirectory,
        IProgress<double>? progress = null,
        CancellationToken token = default) =>
        DownloadAudioInternalAsync(
            linkOrShareText,
            outputDirectory,
            apiBaseUrl: "https://api.bilibili.com",
            clientOverride: null,
            progress,
            token);

    internal static async Task<BilibiliDownloadedAudio> DownloadAudioInternalAsync(
        string linkOrShareText,
        string outputDirectory,
        string apiBaseUrl,
        HttpClient? clientOverride,
        IProgress<double>? progress,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!TryExtractReference(linkOrShareText, out var reference))
            throw new BilibiliAudioException(L.T("未检测到有效的 B 站视频链接"));

        var apiRoot = apiBaseUrl.TrimEnd('/');
        var useDirect = false;

        try
        {
            return await ExecuteDownloadAsync(
                reference, outputDirectory, apiRoot, clientOverride, useDirect, progress, token).ConfigureAwait(false);
        }
        catch (HttpPreconditionFailedException) when (clientOverride == null && !useDirect)
        {
            // Some proxy exits receive HTTP 412 from Bilibili while direct connections succeed.
            Log.Debug("bili: api returned 412 via proxy, retrying direct");
            return await ExecuteDownloadAsync(
                reference, outputDirectory, apiRoot, clientOverride: null, useDirect: true, progress, token).ConfigureAwait(false);
        }
    }

    private static async Task<BilibiliDownloadedAudio> ExecuteDownloadAsync(
        BilibiliReference reference,
        string outputDirectory,
        string apiRoot,
        HttpClient? clientOverride,
        bool useDirect,
        IProgress<double>? progress,
        CancellationToken token)
    {
        var http = clientOverride ?? (useDirect ? DirectClient : SharedClient);

        // 1. Expand b23.tv short link if needed.
        if (reference.ShortUrl != null)
        {
            reference = await ExpandShortLinkAsync(http, reference.ShortUrl, reference.Page, allowLoopback: clientOverride != null, token).ConfigureAwait(false);
        }

        // 2. Obtain buvid3 cookie and WBI signing key.
        var (buvid3, mixinKey) = await EnsureWbiAuthAsync(http, apiRoot, useCache: clientOverride == null, token).ConfigureAwait(false);

        // 3. Fetch video metadata (title, cid, multi-part pages, duration).
        var viewQuery = !string.IsNullOrEmpty(reference.Bvid)
            ? $"bvid={Uri.EscapeDataString(reference.Bvid)}"
            : $"aid={reference.Aid}";
        using var viewDoc = await GetApiJsonAsync(http, $"{apiRoot}/x/web-interface/view?{viewQuery}", buvid3, DefaultReferer, token).ConfigureAwait(false);
        var viewCode = GetInt32(viewDoc.RootElement, "code", -1);
        if (viewCode != 0)
            throw MapApiError(viewCode);

        if (!viewDoc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new BilibiliAudioException(L.T("B 站视频解析失败，请稍后重试"));
        var bvid = GetString(data, "bvid") ?? reference.Bvid ?? "";
        var baseTitle = GetString(data, "title") ?? "Bilibili";
        var cid = GetInt64(data, "cid", 0);
        var duration = GetDouble(data, "duration", 0);
        var resolvedTitle = baseTitle;

        if (data.TryGetProperty("pages", out var pagesEl)
            && pagesEl.ValueKind == JsonValueKind.Array
            && pagesEl.GetArrayLength() > 0)
        {
            var pageCount = pagesEl.GetArrayLength();
            var targetPage = Math.Max(1, reference.Page);
            JsonElement? chosen = null;
            foreach (var p in pagesEl.EnumerateArray())
            {
                if (GetInt32(p, "page", 0) == targetPage)
                {
                    chosen = p;
                    break;
                }
            }
            chosen ??= pagesEl[Math.Min(targetPage - 1, pageCount - 1)];
            var pageCid = GetInt64(chosen.Value, "cid", 0);
            if (pageCid > 0) cid = pageCid;
            var pageDuration = GetDouble(chosen.Value, "duration", 0);
            if (pageDuration > 0) duration = pageDuration;
            if (pageCount > 1)
            {
                var part = GetString(chosen.Value, "part")?.Trim();
                if (!string.IsNullOrEmpty(part) && !string.Equals(part, baseTitle.Trim(), StringComparison.Ordinal))
                    resolvedTitle = $"{baseTitle.Trim()} - P{targetPage} {part}";
                else
                    resolvedTitle = $"{baseTitle.Trim()} - P{targetPage}";
            }
        }

        if (cid <= 0 || string.IsNullOrEmpty(bvid))
            throw new BilibiliAudioException(L.T("找不到该 B 站视频或视频已下架"));

        // 4. Fetch WBI-signed playurl for DASH audio streams.
        var referer = $"https://www.bilibili.com/video/{bvid}/";
        var playParams = new Dictionary<string, string>
        {
            ["bvid"] = bvid,
            ["cid"] = cid.ToString(),
            ["fnval"] = "16",
            ["fnver"] = "0",
            ["fourk"] = "0",
            ["qn"] = "64",
        };
        var signedQuery = SignWbiQuery(playParams, mixinKey);
        using var playDoc = await GetApiJsonAsync(http, $"{apiRoot}/x/player/wbi/playurl?{signedQuery}", buvid3, referer, token).ConfigureAwait(false);
        var playCode = GetInt32(playDoc.RootElement, "code", -1);
        if (playCode != 0)
            throw MapApiError(playCode);

        if (!playDoc.RootElement.TryGetProperty("data", out var playData) || playData.ValueKind != JsonValueKind.Object)
            throw new BilibiliAudioException(L.T("B 站视频解析失败，请稍后重试"));
        var (candidates, extension) = ExtractAudioStreamUrls(playData);
        if (candidates.Count == 0)
            throw new BilibiliAudioException(L.T("该 B 站视频需要登录、大会员或地区限制，暂不支持导入"));

        Log.Debug($"bili: resolved cid={cid} duration={duration:F0}s candidates={candidates.Count} ext={extension}");

        // 5. Stream audio-only file to local cache, trying backup CDN URLs if needed.
        Directory.CreateDirectory(outputDirectory);
        var filePath = Path.Combine(outputDirectory, $"flora-bili-{Guid.NewGuid():N}{extension}");
        Exception? lastError = null;
        foreach (var streamUrl in candidates)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await DownloadStreamToFileAsync(http, streamUrl, referer, filePath, progress, token).ConfigureAwait(false);
                return new BilibiliDownloadedAudio(filePath, resolvedTitle.Trim(), duration);
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(filePath);
                throw;
            }
            catch (Exception ex)
            {
                TryDeleteFile(filePath);
                lastError = ex;
                Log.Debug($"bili: stream candidate failed ({ex.GetType().Name})");
            }
        }

        throw new BilibiliAudioException(L.T("B 站音频下载失败，请检查网络后重试"), lastError);
    }

    private static async Task<BilibiliReference> ExpandShortLinkAsync(
        HttpClient http,
        string shortUrl,
        int fallbackPage,
        bool allowLoopback,
        CancellationToken token)
    {
        var current = new Uri(shortUrl);
        for (var hop = 0; hop < MaxRedirects; hop++)
        {
            token.ThrowIfCancellationRequested();
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
            req.Headers.TryAddWithoutValidation("Referer", DefaultReferer);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location != null)
            {
                var next = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(current, resp.Headers.Location);
                if (!IsAllowedBilibiliHost(next.Host) && !(allowLoopback && next.IsLoopback))
                    throw new BilibiliAudioException(L.T("未检测到有效的 B 站视频链接"));

                if (next.AbsolutePath.Contains("/bangumi/", StringComparison.OrdinalIgnoreCase)
                    || next.AbsolutePath.Contains("/cheese/", StringComparison.OrdinalIgnoreCase))
                {
                    throw new BilibiliAudioException(L.T("暂不支持番剧或付费课程，仅支持公开投稿视频"));
                }

                var page = ParsePageNumber(next.Query);
                if (TryExtractIdFromUri(next, out var bvid, out var aid))
                    return new BilibiliReference(null, bvid, aid, page > 1 ? page : fallbackPage);

                current = next;
                continue;
            }

            if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
                throw new HttpPreconditionFailedException();

            break;
        }

        throw new BilibiliAudioException(L.T("未检测到有效的 B 站视频链接"));
    }

    private static async Task<(string Buvid3, string MixinKey)> EnsureWbiAuthAsync(
        HttpClient http,
        string apiRoot,
        bool useCache,
        CancellationToken token)
    {
        if (useCache)
        {
            var cached = authCache;
            if (cached != null && DateTimeOffset.UtcNow < cached.ExpiresAt)
                return (cached.Buvid3, cached.MixinKey);
        }

        await AuthGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (useCache)
            {
                var cached = authCache;
                if (cached != null && DateTimeOffset.UtcNow < cached.ExpiresAt)
                    return (cached.Buvid3, cached.MixinKey);
            }

            var buvid3 = useCache ? authCache?.Buvid3 : null;
            if (string.IsNullOrEmpty(buvid3))
            {
                try
                {
                    using var spiDoc = await GetApiJsonAsync(http, $"{apiRoot}/x/frontend/finger/spi", buvid3: null, DefaultReferer, token).ConfigureAwait(false);
                    if (spiDoc.RootElement.TryGetProperty("data", out var spiData) && spiData.ValueKind == JsonValueKind.Object)
                        buvid3 = GetString(spiData, "b_3");
                }
                catch (HttpPreconditionFailedException)
                {
                    throw;
                }
                catch
                {
                    // Fall back to a generated guest buvid3 if finger/spi is unavailable.
                }
                if (string.IsNullOrEmpty(buvid3))
                    buvid3 = $"{Guid.NewGuid().ToString().ToUpperInvariant()}infoc";
            }

            using var navDoc = await GetApiJsonAsync(http, $"{apiRoot}/x/web-interface/nav", buvid3, DefaultReferer, token).ConfigureAwait(false);
            if (!navDoc.RootElement.TryGetProperty("data", out var navData)
                || navData.ValueKind != JsonValueKind.Object
                || !navData.TryGetProperty("wbi_img", out var wbiImg)
                || wbiImg.ValueKind != JsonValueKind.Object)
            {
                throw new BilibiliAudioException(L.T("B 站视频解析失败，请稍后重试"));
            }

            var imgUrl = GetString(wbiImg, "img_url") ?? "";
            var subUrl = GetString(wbiImg, "sub_url") ?? "";
            var mixinKey = DeriveMixinKey(imgUrl, subUrl);

            if (useCache)
            {
                authCache = new WbiAuthCache(buvid3, mixinKey, DateTimeOffset.UtcNow + WbiKeyTtl);
            }
            return (buvid3, mixinKey);
        }
        finally
        {
            AuthGate.Release();
        }
    }

    private static async Task<JsonDocument> GetApiJsonAsync(
        HttpClient http,
        string url,
        string? buvid3,
        string referer,
        CancellationToken token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", referer);
        req.Headers.TryAddWithoutValidation("Origin", "https://www.bilibili.com");
        if (!string.IsNullOrEmpty(buvid3))
            req.Headers.TryAddWithoutValidation("Cookie", $"buvid3={buvid3}");

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
            throw new HttpPreconditionFailedException();
        if (!resp.IsSuccessStatusCode)
            throw new BilibiliAudioException(L.F("B 站接口请求失败（HTTP {0}），请稍后重试", (int)resp.StatusCode));

        if (resp.Content.Headers.ContentLength is > MaxApiJsonBytes)
            throw new BilibiliAudioException(L.T("B 站视频解析失败，请稍后重试"));

        await using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > MaxApiJsonBytes)
                throw new BilibiliAudioException(L.T("B 站视频解析失败，请稍后重试"));
            ms.Write(buffer, 0, read);
        }

        try
        {
            return JsonDocument.Parse(ms.GetBuffer().AsMemory(0, (int)ms.Length));
        }
        catch (JsonException ex)
        {
            throw new BilibiliAudioException(L.T("B 站视频解析失败，请稍后重试"), ex);
        }
    }

    private static (List<string> Urls, string Extension) ExtractAudioStreamUrls(JsonElement playData)
    {
        var urls = new List<string>();
        if (playData.TryGetProperty("dash", out var dash)
            && dash.ValueKind == JsonValueKind.Object
            && dash.TryGetProperty("audio", out var audioArr)
            && audioArr.ValueKind == JsonValueKind.Array
            && audioArr.GetArrayLength() > 0)
        {
            var tracks = new List<(int Id, long Bandwidth, bool IsAacLc, List<string> CandidateUrls)>();
            foreach (var item in audioArr.EnumerateArray())
            {
                var trackUrls = CollectTrackUrls(item);
                if (trackUrls.Count == 0) continue;
                var id = GetInt32(item, "id", 0);
                var bw = GetInt64(item, "bandwidth", 0);
                var codecs = GetString(item, "codecs") ?? "";
                var isAacLc = codecs.StartsWith("mp4a.40.2", StringComparison.OrdinalIgnoreCase);
                tracks.Add((id, bw, isAacLc, trackUrls));
            }

            if (tracks.Count > 0)
            {
                // Prefer standard 132 kbps AAC-LC (30232 / mp4a.40.2) for optimal speech clarity & compact size;
                // otherwise pick the smallest valid audio/mp4 stream.
                var chosen = tracks
                    .OrderByDescending(t => t.Id == 30232)
                    .ThenByDescending(t => t.IsAacLc && t.Bandwidth <= 200_000)
                    .ThenBy(t => t.Bandwidth)
                    .First();
                urls.AddRange(chosen.CandidateUrls);
                return (urls, ".m4s");
            }
        }

        if (playData.TryGetProperty("durl", out var durlArr)
            && durlArr.ValueKind == JsonValueKind.Array
            && durlArr.GetArrayLength() > 0)
        {
            var first = durlArr[0];
            var mainUrl = GetString(first, "url");
            if (!string.IsNullOrWhiteSpace(mainUrl)) urls.Add(mainUrl);
            if (first.TryGetProperty("backup_url", out var backups) && backups.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in backups.EnumerateArray())
                {
                    var s = b.GetString();
                    if (!string.IsNullOrWhiteSpace(s) && !urls.Contains(s)) urls.Add(s);
                }
            }
            if (urls.Count > 0) return (urls, ".mp4");
        }

        return (urls, ".m4s");
    }

    private static List<string> CollectTrackUrls(JsonElement item)
    {
        var list = new List<string>();
        foreach (var prop in new[] { "baseUrl", "base_url" })
        {
            var v = GetString(item, prop);
            if (!string.IsNullOrWhiteSpace(v) && !list.Contains(v)) list.Add(v);
        }
        foreach (var prop in new[] { "backupUrl", "backup_url" })
        {
            if (item.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var v = el.GetString();
                    if (!string.IsNullOrWhiteSpace(v) && !list.Contains(v)) list.Add(v);
                }
            }
        }
        return list;
    }

    private static async Task DownloadStreamToFileAsync(
        HttpClient http,
        string url,
        string referer,
        string destinationPath,
        IProgress<double>? progress,
        CancellationToken token)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var currentUri) || currentUri.Scheme is not ("http" or "https"))
            throw new BilibiliAudioException(L.T("B 站音频下载失败，请检查网络后重试"));

        HttpResponseMessage? resp = null;
        try
        {
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                token.ThrowIfCancellationRequested();
                using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
                req.Headers.TryAddWithoutValidation("Referer", referer);
                req.Headers.TryAddWithoutValidation("Origin", "https://www.bilibili.com");

                resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location != null)
                {
                    if (hop == MaxRedirects)
                        throw new BilibiliAudioException(L.T("B 站音频下载失败，请检查网络后重试"));
                    var next = resp.Headers.Location.IsAbsoluteUri
                        ? resp.Headers.Location
                        : new Uri(currentUri, resp.Headers.Location);
                    resp.Dispose();
                    resp = null;
                    if (next.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(next.Host))
                        throw new BilibiliAudioException(L.T("B 站音频下载失败，请检查网络后重试"));
                    currentUri = next;
                    continue;
                }
                break;
            }

            if (resp == null)
                throw new BilibiliAudioException(L.T("B 站音频下载失败，请检查网络后重试"));

            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength;
            if (totalBytes.HasValue && totalBytes.Value > MaxDownloadBytes)
                throw new BilibiliAudioException(L.T("B 站音频文件过大，暂不支持导入"));

            await using var input = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var output = File.Create(destinationPath);
            var buffer = new byte[64 * 1024];
            long downloaded = 0;
            var lastReported = -1.0;

            while (true)
            {
                var read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read <= 0) break;
                downloaded += read;
                if (downloaded > MaxDownloadBytes)
                    throw new BilibiliAudioException(L.T("B 站音频文件过大，暂不支持导入"));
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);

                if (progress != null && totalBytes is > 0)
                {
                    var fraction = Math.Clamp(downloaded / (double)totalBytes.Value, 0.0, 1.0);
                    if (fraction - lastReported >= 0.02 || fraction >= 1.0)
                    {
                        lastReported = fraction;
                        progress.Report(fraction);
                    }
                }
            }

            if (downloaded <= 0)
                throw new IOException("Empty audio stream.");
        }
        finally
        {
            resp?.Dispose();
        }
    }

    private static BilibiliAudioException MapApiError(int code) => code switch
    {
        -404 or 62002 or 62004 => new BilibiliAudioException(L.T("找不到该 B 站视频或视频已下架")),
        -403 or -10403 or 62012 or -101 => new BilibiliAudioException(L.T("该 B 站视频需要登录、大会员或地区限制，暂不支持导入")),
        _ => new BilibiliAudioException(L.T("B 站视频解析失败，请稍后重试")),
    };

    private static bool TryExtractIdFromUri(Uri uri, out string? bvid, out long? aid)
    {
        bvid = null;
        aid = null;

        var bv = UrlBvidRegex.Match(uri.AbsolutePath);
        if (bv.Success)
        {
            bvid = bv.Groups[1].Value;
            return true;
        }

        var av = AidPathRegex.Match(uri.AbsolutePath);
        if (av.Success && long.TryParse(av.Groups[1].Value, out var parsedAid) && parsedAid > 0)
        {
            aid = parsedAid;
            return true;
        }

        return false;
    }

    private static int ParsePageNumber(string text)
    {
        var match = PageQueryRegex.Match(text);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var p) && p > 0)
            return p;
        return 1;
    }

    private static string TrimTrailingPunctuation(string url) =>
        url.TrimEnd('.', ',', ';', '!', '?', ')', ']', '}', '。', '，', '；', '！', '？', '）', '】', '》', '」', '』');

    private static string ExtractKeyStem(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var slash = url.LastIndexOf('/');
        var name = slash >= 0 ? url[(slash + 1)..] : url;
        var dot = name.LastIndexOf('.');
        return dot >= 0 ? name[..dot] : name;
    }

    private static string FilterWbiValue(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch is '!' or '\'' or '(' or ')' or '*') continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int GetInt32(JsonElement obj, string name, int fallback) =>
        obj.TryGetProperty(name, out var el) && el.TryGetInt32(out var v) ? v : fallback;

    private static long GetInt64(JsonElement obj, string name, long fallback) =>
        obj.TryGetProperty(name, out var el) && el.TryGetInt64(out var v) ? v : fallback;

    private static double GetDouble(JsonElement obj, string name, double fallback) =>
        obj.TryGetProperty(name, out var el) && el.TryGetDouble(out var v) ? v : fallback;

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private sealed class HttpPreconditionFailedException : Exception { }
}
