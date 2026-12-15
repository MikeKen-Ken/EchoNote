namespace Flora.Sync;

public enum SyncFailure
{
    None,
    NotConfigured,
    AuthFailed,
    BucketNotFound,
    NetworkError,
    RateLimited,
    ServerError,
    ConflictRetryExhausted,
    PassphraseRequired,
    WrongPassphrase,
    CorruptData,
}

public enum SyncBlobStatus
{
    Ok,
    NotModified,
    NotFound,
}

public sealed record SyncBlobResult(SyncBlobStatus Status, byte[]? Data = null, string? ETag = null);

public enum SyncPutStatus
{
    Ok,
    PreconditionFailed,
}

public sealed record SyncPutResult(SyncPutStatus Status, string? ETag = null);

public sealed record SyncTestResult(bool Ok, SyncFailure Failure = SyncFailure.None, string? Detail = null);

public sealed class SyncTransportException : Exception
{
    public SyncFailure Failure { get; }
    public int? StatusCode { get; }

    public SyncTransportException(SyncFailure failure, string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        StatusCode = statusCode;
    }
}

/// Pluggable transport abstraction for cloud or LAN sync backends (WebDAV now; LAN / S3 later).
public interface ISyncTransport : IDisposable
{
    Task<SyncTestResult> TestConnectionAsync(CancellationToken ct = default);
    Task<SyncBlobResult> GetAsync(string relativePath, string? ifNoneMatch = null, CancellationToken ct = default);
    Task<SyncPutResult> PutAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", string? ifMatch = null, CancellationToken ct = default);
    Task DeleteAsync(string relativePath, CancellationToken ct = default);
    Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default);
}
