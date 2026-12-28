using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Flora.Sync;

/// Zero-dependency S3-compatible object storage transport using AWS Signature Version 4 (AWS4-HMAC-SHA256).
/// Works with Aliyun OSS, Tencent COS, Cloudflare R2, AWS S3, MinIO, RustFS, and Backblaze B2.
public sealed class S3Transport : ISyncTransport, ISyncTransportCapabilities
{
    private const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly Uri endpointUri;
    private readonly string bucket;
    private readonly string region;
    private readonly string prefix;
    private readonly string accessKeyId;
    private readonly string secretAccessKey;
    private readonly bool pathStyle;
    private readonly bool isAliyunOss;
    private readonly bool isTencentCos;

    bool ISyncTransportCapabilities.SupportsStrictIfMatch => !isAliyunOss && !isTencentCos;
    bool ISyncTransportCapabilities.PutReturnsETag => true;

    public S3Transport(
        string endpointUrl,
        string bucket,
        string region,
        string prefix,
        string accessKeyId,
        string secretAccessKey,
        bool pathStyle = false,
        HttpMessageHandler? handler = null)
    {
        endpointUri = new Uri(endpointUrl.Trim().TrimEnd('/'), UriKind.Absolute);
        if (endpointUri.Scheme is not ("http" or "https"))
            throw new SyncTransportException(SyncFailure.NotConfigured, "S3 endpoint must use https:// (or http:// for local LAN).");
        if (endpointUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && !SyncSettings.IsAllowedCleartextHost(endpointUri.Host))
            throw new SyncTransportException(SyncFailure.NotConfigured, "Plaintext HTTP is not allowed for public S3 endpoints.");
        this.bucket = bucket.Trim().Trim('/');
        this.region = string.IsNullOrWhiteSpace(region) ? "us-east-1" : region.Trim();
        this.prefix = (prefix ?? "").Trim().Replace('\\', '/').Trim('/');
        if (this.prefix.Length > 0)
            SyncPathValidator.ValidateRelativePath(this.prefix);
        this.accessKeyId = accessKeyId.Trim();
        this.secretAccessKey = secretAccessKey.Trim();
        this.pathStyle = pathStyle || IPAddress.TryParse(endpointUri.Host, out _) || endpointUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        isAliyunOss = endpointUri.Host.Contains(".aliyuncs.com", StringComparison.OrdinalIgnoreCase);
        isTencentCos = endpointUri.Host.Contains(".myqcloud.com", StringComparison.OrdinalIgnoreCase);

        // Use SocketsHttpHandler so SigV4 signed headers stay intact across Windows and Android.
        http = handler == null
            ? new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            }, disposeHandler: true)
            : new HttpClient(handler, disposeHandler: false);
        ownsHttp = true;
        http.Timeout = TimeSpan.FromSeconds(25);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Flora-Sync/1.0");
    }

    public void Dispose()
    {
        if (ownsHttp) http.Dispose();
    }

    public Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default) =>
        // Object storage uses flat key prefixes; no MKCOL is needed.
        Task.CompletedTask;

    public async Task<SyncTestResult> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            // HEAD Bucket verifies endpoint, bucket existence, region, and SigV4 credentials with zero write side effects.
            using var req = CreateSignedRequest(HttpMethod.Head, objectKey: null, payload: null, contentType: null, extraHeaders: null);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);

            if (resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent)
                return new(true);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new(false, SyncFailure.AuthFailed, $"HTTP {(int)resp.StatusCode}");
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return new(false, SyncFailure.BucketNotFound, "HTTP 404");
            if ((int)resp.StatusCode == 429 || resp.StatusCode == HttpStatusCode.ServiceUnavailable)
                return new(false, SyncFailure.RateLimited, $"HTTP {(int)resp.StatusCode}");
            return new(false, SyncFailure.ServerError, $"HTTP {(int)resp.StatusCode}");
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

    public async Task<SyncBlobResult> GetAsync(string relativePath, string? ifNoneMatch = null, CancellationToken ct = default)
    {
        var extra = string.IsNullOrEmpty(ifNoneMatch)
            ? null
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["If-None-Match"] = ifNoneMatch };

        using var req = CreateSignedRequest(HttpMethod.Get, BuildKey(relativePath), payload: null, contentType: null, extra);
        using var resp = await SendCheckedAsync(req, [HttpStatusCode.OK, HttpStatusCode.NotModified, HttpStatusCode.NotFound], ct).ConfigureAwait(false);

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
        Dictionary<string, string>? extra = null;
        if (!string.IsNullOrEmpty(ifMatch))
            (extra ??= new(StringComparer.OrdinalIgnoreCase))["If-Match"] = ifMatch;
        if (!string.IsNullOrEmpty(ifNoneMatch))
        {
            extra ??= new(StringComparer.OrdinalIgnoreCase);
            extra["If-None-Match"] = ifNoneMatch;
            if (string.Equals(ifNoneMatch, "*", StringComparison.Ordinal))
            {
                if (isAliyunOss) extra["x-oss-forbid-overwrite"] = "true";
                else if (isTencentCos) extra["x-cos-forbid-overwrite"] = "true";
            }
        }

        var isPutIfAbsent = string.Equals(ifNoneMatch, "*", StringComparison.Ordinal);
        HttpStatusCode[] allowed = isPutIfAbsent
            ? [HttpStatusCode.OK, HttpStatusCode.Created, HttpStatusCode.NoContent, HttpStatusCode.PreconditionFailed, HttpStatusCode.Conflict]
            : [HttpStatusCode.OK, HttpStatusCode.Created, HttpStatusCode.NoContent, HttpStatusCode.PreconditionFailed];

        using var req = CreateSignedRequest(HttpMethod.Put, BuildKey(relativePath), data, contentType, extra);
        using var resp = await SendCheckedAsync(req, allowed, ct).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.PreconditionFailed
            || (resp.StatusCode == HttpStatusCode.Conflict && isPutIfAbsent))
            return new(SyncPutStatus.PreconditionFailed);

        return new(SyncPutStatus.Ok, ReadRawETag(resp));
    }

    public async Task DeleteAsync(string relativePath, CancellationToken ct = default)
    {
        using var req = CreateSignedRequest(HttpMethod.Delete, BuildKey(relativePath), payload: null, contentType: null, extraHeaders: null);
        using var resp = await SendCheckedAsync(req, [HttpStatusCode.OK, HttpStatusCode.NoContent, HttpStatusCode.NotFound], ct).ConfigureAwait(false);
    }

    private string BuildKey(string relativePath)
    {
        var clean = SyncPathValidator.ValidateRelativePath(relativePath);
        return string.IsNullOrEmpty(prefix) ? clean : $"{prefix}/{clean}";
    }

    internal (Uri RequestUri, string CanonicalUri, string HostHeader) BuildTarget(string? objectKey)
    {
        var scheme = endpointUri.Scheme;
        var baseHost = endpointUri.Host;
        var hasCustomPort = !endpointUri.IsDefaultPort;
        var portPart = hasCustomPort ? $":{endpointUri.Port}" : "";

        // Avoid double-prepending bucket if user already pasted bucket-prefixed endpoint (e.g. mybucket.oss-cn-hangzhou.aliyuncs.com).
        var hostAlreadyHasBucket = baseHost.StartsWith(bucket + ".", StringComparison.OrdinalIgnoreCase);

        string host;
        string canonicalPath;
        if (pathStyle)
        {
            host = baseHost + portPart;
            canonicalPath = string.IsNullOrEmpty(objectKey)
                ? $"/{UriEncodeSegment(bucket)}"
                : $"/{UriEncodeSegment(bucket)}/{UriEncodePath(objectKey)}";
        }
        else
        {
            host = (hostAlreadyHasBucket ? baseHost : $"{bucket}.{baseHost}") + portPart;
            canonicalPath = string.IsNullOrEmpty(objectKey)
                ? "/"
                : $"/{UriEncodePath(objectKey)}";
        }

        var fullUri = new Uri($"{scheme}://{host}{canonicalPath}", UriKind.Absolute);
        return (fullUri, canonicalPath, host);
    }

    internal HttpRequestMessage CreateSignedRequest(
        HttpMethod method,
        string? objectKey,
        byte[]? payload,
        string? contentType,
        IReadOnlyDictionary<string, string>? extraHeaders,
        DateTime? utcNow = null)
    {
        var now = (utcNow ?? DateTime.UtcNow).ToUniversalTime();
        var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var payloadHash = payload == null || payload.Length == 0 ? EmptySha256 : Sha256Hex(payload);

        var (uri, canonicalUri, hostHeader) = BuildTarget(objectKey);

        // Minimal, strictly standard SigV4 signed headers (avoids unsupported x-amz-* rejection on Aliyun OSS / Tencent COS).
        var headersToSign = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = hostHeader,
            ["x-amz-content-sha256"] = payloadHash,
            ["x-amz-date"] = amzDate,
        };

        var req = new HttpRequestMessage(method, uri);
        req.Headers.Host = hostHeader;
        req.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        req.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);

        if (extraHeaders != null)
        {
            foreach (var (k, v) in extraHeaders)
            {
                req.Headers.TryAddWithoutValidation(k, v);
                if (k.Equals("If-Match", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("If-None-Match", StringComparison.OrdinalIgnoreCase)
                    || k.StartsWith("x-oss-", StringComparison.OrdinalIgnoreCase)
                    || k.StartsWith("x-cos-", StringComparison.OrdinalIgnoreCase))
                {
                    headersToSign[k.ToLowerInvariant()] = v.Trim();
                }
            }
        }

        if (payload != null)
        {
            req.Content = new ByteArrayContent(payload);
            if (!string.IsNullOrEmpty(contentType))
                req.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        var canonicalHeaders = new StringBuilder();
        foreach (var (k, v) in headersToSign)
            canonicalHeaders.Append(k).Append(':').Append(v.Trim()).Append('\n');
        var signedHeaders = string.Join(';', headersToSign.Keys);

        var canonicalRequest = string.Join("\n",
            method.Method,
            canonicalUri,
            "",
            canonicalHeaders.ToString(),
            signedHeaders,
            payloadHash);

        var credentialScope = $"{dateStamp}/{region}/s3/aws4_request";
        var stringToSign = string.Join("\n",
            "AWS4-HMAC-SHA256",
            amzDate,
            credentialScope,
            Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest)));

        var signingKey = DeriveSigningKey(secretAccessKey, dateStamp, region, "s3");
        var signature = Convert.ToHexString(HmacSha256(signingKey, stringToSign)).ToLowerInvariant();

        var auth = $"AWS4-HMAC-SHA256 Credential={accessKeyId}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";
        req.Headers.TryAddWithoutValidation("Authorization", auth);
        return req;
    }

    private async Task<HttpResponseMessage> SendCheckedAsync(HttpRequestMessage req, HttpStatusCode[] allowStatuses, CancellationToken ct)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, ct).ConfigureAwait(false);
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
            throw new SyncTransportException(SyncFailure.AuthFailed, $"S3 auth failed ({code})", code);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw new SyncTransportException(SyncFailure.BucketNotFound, $"S3 bucket not found ({code})", code);
        if (code == 429 || resp.StatusCode == HttpStatusCode.ServiceUnavailable)
            throw new SyncTransportException(SyncFailure.RateLimited, $"S3 rate limited ({code})", code);
        throw new SyncTransportException(SyncFailure.ServerError, $"S3 error ({code})", code);
    }

    private static string? ReadRawETag(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("ETag", out var vals))
        {
            var raw = vals.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(raw)) return raw;
        }
        return response.Headers.ETag?.ToString();
    }

    private static byte[] DeriveSigningKey(string secret, string dateStamp, string region, string service)
    {
        var kDate = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secret), dateStamp);
        var kRegion = HmacSha256(kDate, region);
        var kService = HmacSha256(kRegion, service);
        return HmacSha256(kService, "aws4_request");
    }

    private static byte[] HmacSha256(byte[] key, string data) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string UriEncodePath(string path) =>
        string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(UriEncodeSegment));

    private static string UriEncodeSegment(string segment)
    {
        // RFC 3986 unreserved characters (strict AWS SigV4 URI encoding).
        var sb = new StringBuilder(segment.Length);
        foreach (var b in Encoding.UTF8.GetBytes(segment))
        {
            var c = (char)b;
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '-' or '_' or '.' or '~')
                sb.Append(c);
            else
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
