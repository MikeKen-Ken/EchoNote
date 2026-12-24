using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Flora.Sync;

/// Zero-dependency WebDAV transport over .NET HttpClient.
/// Handles Nutstore/Nextcloud/NAS quirks: unquoted raw ETag headers, unquoted If-None-Match/If-Match,
/// idempotent MKCOL (201/405), and automatic nested parent directory creation.
public sealed class WebDavTransport : ISyncTransport
{
    private static readonly HttpMethod PropFindMethod = new("PROPFIND");
    private static readonly HttpMethod MkColMethod = new("MKCOL");

    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly Uri serverBaseUri;
    private readonly string rootFolder;
    private readonly HashSet<string> knownDirs = new(StringComparer.Ordinal);
    private readonly object dirGate = new();

    public WebDavTransport(string serverUrl, string remoteFolder, string username, string password, HttpMessageHandler? handler = null)
    {
        var normalized = (serverUrl ?? "").Trim();
        if (!normalized.EndsWith('/')) normalized += "/";
        serverBaseUri = new Uri(normalized, UriKind.Absolute);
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

    public async Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default)
    {
        var clean = SyncPathValidator.ValidateRelativeDirectory(relativeDir);
        var segments = clean.Length == 0
            ? Array.Empty<string>()
            : clean.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // Always create from rootFolder downward so nested MKCOL never hits 409 Conflict.
        await EnsureSingleDirAsync("", ct).ConfigureAwait(false);
        var current = "";
        foreach (var seg in segments)
        {
            current = current.Length == 0 ? seg : $"{current}/{seg}";
            await EnsureSingleDirAsync(current, ct).ConfigureAwait(false);
        }
    }

    private async Task EnsureSingleDirAsync(string relDir, CancellationToken ct)
    {
        lock (dirGate)
        {
            if (knownDirs.Contains(relDir)) return;
        }

        using var req = new HttpRequestMessage(MkColMethod, BuildUri(relDir, isDirectory: true));
        using var resp = await SendCheckedAsync(req, allowStatuses: [
            HttpStatusCode.Created,
            HttpStatusCode.OK,
            HttpStatusCode.NoContent,
            HttpStatusCode.MethodNotAllowed, // Directory already exists on standard WebDAV servers.
            HttpStatusCode.MovedPermanently,
            HttpStatusCode.Found,
        ], ct).ConfigureAwait(false);

        lock (dirGate) knownDirs.Add(relDir);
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
        if (slash > 0)
            await EnsureDirectoryAsync(validated[..slash], ct).ConfigureAwait(false);
        else
            await EnsureDirectoryAsync("", ct).ConfigureAwait(false);

        using var req = new HttpRequestMessage(HttpMethod.Put, BuildUri(validated));
        if (!string.IsNullOrEmpty(ifMatch))
            req.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (!string.IsNullOrEmpty(ifNoneMatch))
            req.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        req.Content = new ByteArrayContent(data);
        req.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);

        using var resp = await SendCheckedAsync(req, allowStatuses: [
            HttpStatusCode.OK,
            HttpStatusCode.Created,
            HttpStatusCode.NoContent,
            HttpStatusCode.PreconditionFailed,
        ], ct).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
            return new(SyncPutStatus.PreconditionFailed);

        return new(SyncPutStatus.Ok, ReadRawETag(resp));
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
