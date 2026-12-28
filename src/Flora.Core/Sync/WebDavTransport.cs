using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Flora.Sync;

/// Zero-dependency WebDAV transport over .NET HttpClient.
/// Handles Nutstore/Nextcloud/NAS quirks: unquoted raw ETag headers, unquoted If-None-Match/If-Match,
/// idempotent MKCOL (201/405), and automatic nested parent directory creation.
public sealed class WebDavTransport : ISyncTransport, ISyncTransportCapabilities
{
    private static readonly HttpMethod PropFindMethod = new("PROPFIND");
    private static readonly HttpMethod MkColMethod = new("MKCOL");

    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly Uri serverBaseUri;
    private readonly string rootFolder;
    private readonly bool isNutstore;
    private readonly HashSet<string> knownDirs = new(StringComparer.Ordinal);
    private readonly object dirGate = new();
    private readonly SemaphoreSlim mkcolGate = new(1, 1);

    bool ISyncTransportCapabilities.SupportsStrictIfMatch => !isNutstore;
    bool ISyncTransportCapabilities.PutReturnsETag => !isNutstore;

    public WebDavTransport(string serverUrl, string remoteFolder, string username, string password, HttpMessageHandler? handler = null)
    {
        var normalized = (serverUrl ?? "").Trim();
        if (!normalized.EndsWith('/')) normalized += "/";
        serverBaseUri = new Uri(normalized, UriKind.Absolute);
        isNutstore = serverBaseUri.Host.Contains("jianguoyun.com", StringComparison.OrdinalIgnoreCase);
        rootFolder = (remoteFolder ?? "FloraSync").Trim().Replace('\\', '/').Trim('/');
        if (rootFolder.Length == 0) rootFolder = "FloraSync";
        SyncPathValidator.ValidateRelativePath(rootFolder);

        // Use SocketsHttpHandler directly so WebDAV verbs (PROPFIND/MKCOL) work on Android, where
        // AndroidMessageHandler (Java HttpURLConnection) rejects non-standard HTTP methods.
        http = handler == null
            ? new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            }, disposeHandler: true)
            : new HttpClient(handler, disposeHandler: false);
        ownsHttp = true;
        http.Timeout = TimeSpan.FromSeconds(25);
        var creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", creds);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Flora-Sync/1.0");
    }

    public void Dispose()
    {
        if (ownsHttp) http.Dispose();
        mkcolGate.Dispose();
    }

    private Uri BuildUri(string relativePath, bool isDirectory = false)
    {
        var validated = isDirectory
            ? SyncPathValidator.ValidateRelativeDirectory(relativePath)
            : SyncPathValidator.ValidateRelativePath(relativePath);
        var combined = string.IsNullOrEmpty(validated)
            ? rootFolder
            : $"{rootFolder}/{validated}";
        var encoded = string.Join('/', combined.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        if (isDirectory && !encoded.EndsWith('/')) encoded += "/";
        return new Uri(serverBaseUri, encoded);
    }

    private static string? ReadRawETag(HttpResponseMessage response)
    {
        // Nutstore returns unquoted ETag headers which HttpResponseHeaders.ETag drops as null.
        if (response.Headers.TryGetValues("ETag", out var vals))
        {
            var raw = vals.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(raw)) return raw;
        }
        return response.Headers.ETag?.ToString();
    }

    public async Task<SyncTestResult> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(PropFindMethod, serverBaseUri);
            req.Headers.TryAddWithoutValidation("Depth", "0");
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new(false, SyncFailure.AuthFailed, $"HTTP {(int)resp.StatusCode}");
            if ((int)resp.StatusCode == 429 || resp.StatusCode == HttpStatusCode.ServiceUnavailable)
                return new(false, SyncFailure.RateLimited, $"HTTP {(int)resp.StatusCode}");
            if ((int)resp.StatusCode >= 400 && resp.StatusCode != HttpStatusCode.MethodNotAllowed)
                return new(false, SyncFailure.ServerError, $"HTTP {(int)resp.StatusCode}");

            await EnsureDirectoryAsync("", ct).ConfigureAwait(false);
            return new(true);
        }
        catch (SyncTransportException ex)
        {
            return new(false, ex.Failure, ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or WebException)
        {
            return new(false, SyncFailure.NetworkError, ex.GetType().Name);
        }
    }

    public Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default) =>
        EnsureDirectoryInternalAsync(relativeDir, allowRebuildOnConflict: true, ct);

    private async Task EnsureDirectoryInternalAsync(string relativeDir, bool allowRebuildOnConflict, CancellationToken ct)
    {
        var clean = SyncPathValidator.ValidateRelativeDirectory(relativeDir);
        var segments = clean.Length == 0
            ? Array.Empty<string>()
            : clean.Split('/', StringSplitOptions.RemoveEmptyEntries);

        bool hadCachedDirs;
        lock (dirGate) hadCachedDirs = knownDirs.Count > 0;

        // Always create from rootFolder downward so nested MKCOL never hits 409 Conflict.
        await EnsureSingleDirAsync("", allowConflict: false, ct).ConfigureAwait(false);
        var current = "";
        foreach (var seg in segments)
        {
            current = current.Length == 0 ? seg : $"{current}/{seg}";
            var created = await EnsureSingleDirAsync(current, allowConflict: allowRebuildOnConflict && hadCachedDirs, ct).ConfigureAwait(false);
            if (!created)
            {
                // A cached parent directory was removed externally on a reused transport; clear cache and rebuild from root once.
                lock (dirGate) knownDirs.Clear();
                await EnsureDirectoryInternalAsync(clean, allowRebuildOnConflict: false, ct).ConfigureAwait(false);
                return;
            }
        }
    }

    private async Task<bool> EnsureSingleDirAsync(string relDir, bool allowConflict, CancellationToken ct)
    {
        lock (dirGate)
        {
            if (knownDirs.Contains(relDir)) return true;
        }

        await mkcolGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (dirGate)
            {
                if (knownDirs.Contains(relDir)) return true;
            }

            HttpStatusCode[] allowed = allowConflict
                ? [
                    HttpStatusCode.Created,
                    HttpStatusCode.OK,
                    HttpStatusCode.NoContent,
                    HttpStatusCode.MethodNotAllowed, // Directory already exists on standard WebDAV servers.
                    HttpStatusCode.MovedPermanently,
                    HttpStatusCode.Found,
                    HttpStatusCode.Conflict,
                ]
                : [
                    HttpStatusCode.Created,
                    HttpStatusCode.OK,
                    HttpStatusCode.NoContent,
                    HttpStatusCode.MethodNotAllowed, // Directory already exists on standard WebDAV servers.
                    HttpStatusCode.MovedPermanently,
                    HttpStatusCode.Found,
                ];

            using var req = new HttpRequestMessage(MkColMethod, BuildUri(relDir, isDirectory: true));
            using var resp = await SendCheckedAsync(req, allowStatuses: allowed, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Conflict)
                return false;

            lock (dirGate) knownDirs.Add(relDir);
            return true;
        }
        finally
        {
            mkcolGate.Release();
        }
    }

    public async Task<SyncBlobResult> GetAsync(string relativePath, string? ifNoneMatch = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, BuildUri(relativePath));
        if (!string.IsNullOrEmpty(ifNoneMatch))
            req.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);

        using var resp = await SendCheckedAsync(req, allowStatuses: [
            HttpStatusCode.OK,
            HttpStatusCode.NotModified,
            HttpStatusCode.NotFound,
        ], ct).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.NotFound)
            return new(SyncBlobStatus.NotFound);
        if (resp.StatusCode == HttpStatusCode.NotModified)
            return new(SyncBlobStatus.NotModified, ETag: ReadRawETag(resp) ?? ifNoneMatch);

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return new(SyncBlobStatus.Ok, bytes, ReadRawETag(resp));
    }

    public Task<SyncPutResult> PutAsync(
        string relativePath,
        byte[] data,
        string contentType = "application/octet-stream",
        string? ifMatch = null,
        CancellationToken ct = default) =>
        PutInternalAsync(relativePath, data, contentType, ifMatch, ifNoneMatch: null, ct);

    public Task<SyncPutResult> PutIfAbsentAsync(
        string relativePath,
        byte[] data,
        string contentType = "application/octet-stream",
        CancellationToken ct = default) =>
        PutInternalAsync(relativePath, data, contentType, ifMatch: null, ifNoneMatch: "*", ct);

    private async Task<SyncPutResult> PutInternalAsync(
        string relativePath,
        byte[] data,
        string contentType,
        string? ifMatch,
        string? ifNoneMatch,
        CancellationToken ct)
    {
        var validated = SyncPathValidator.ValidateRelativePath(relativePath);
        var slash = validated.LastIndexOf('/');
        var parentDir = slash > 0 ? validated[..slash] : "";

        for (var attempt = 0; attempt < 2; attempt++)
        {
            bool hadCachedDir;
            lock (dirGate) hadCachedDir = knownDirs.Contains(parentDir);

            await EnsureDirectoryAsync(parentDir, ct).ConfigureAwait(false);

            using var req = new HttpRequestMessage(HttpMethod.Put, BuildUri(validated));
            if (!string.IsNullOrEmpty(ifMatch))
                req.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            if (!string.IsNullOrEmpty(ifNoneMatch))
                req.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            req.Content = new ByteArrayContent(data);
            req.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);

            HttpStatusCode[] allowed = attempt == 0 && hadCachedDir
                ? [HttpStatusCode.OK, HttpStatusCode.Created, HttpStatusCode.NoContent, HttpStatusCode.PreconditionFailed, HttpStatusCode.Conflict, HttpStatusCode.NotFound]
                : [HttpStatusCode.OK, HttpStatusCode.Created, HttpStatusCode.NoContent, HttpStatusCode.PreconditionFailed];

            using var resp = await SendCheckedAsync(req, allowStatuses: allowed, ct).ConfigureAwait(false);

            if ((resp.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound) && attempt == 0 && hadCachedDir)
            {
                // A cached remote directory was removed externally on a reused transport; rebuild directories and retry once.
                lock (dirGate) knownDirs.Clear();
                continue;
            }

            if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
                return new(SyncPutStatus.PreconditionFailed);

            return new(SyncPutStatus.Ok, ReadRawETag(resp));
        }

        throw new SyncTransportException(SyncFailure.ServerError, "WebDAV error (409)", 409);
    }

    public async Task DeleteAsync(string relativePath, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, BuildUri(relativePath));
        using var resp = await SendCheckedAsync(req, allowStatuses: [
            HttpStatusCode.OK,
            HttpStatusCode.NoContent,
            HttpStatusCode.NotFound,
        ], ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendCheckedAsync(HttpRequestMessage request, HttpStatusCode[] allowStatuses, CancellationToken ct)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or WebException)
        {
            throw new SyncTransportException(SyncFailure.NetworkError, ex.GetType().Name, inner: ex);
        }

        if (allowStatuses.Contains(resp.StatusCode)) return resp;

        var code = (int)resp.StatusCode;
        resp.Dispose();
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new SyncTransportException(SyncFailure.AuthFailed, $"WebDAV auth failed ({code})", code);
        if (code == 429 || resp.StatusCode == HttpStatusCode.ServiceUnavailable)
            throw new SyncTransportException(SyncFailure.RateLimited, $"WebDAV rate limited ({code})", code);
        throw new SyncTransportException(SyncFailure.ServerError, $"WebDAV error ({code})", code);
    }
}
