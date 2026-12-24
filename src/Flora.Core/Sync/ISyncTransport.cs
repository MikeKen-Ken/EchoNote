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

/// Strict relative path validator for sync transports and remote manifest entries.
public static class SyncPathValidator
{
    /// Validates a non-empty relative file path (rejecting empty, rooted, backslashes, control chars, `.`, `..`, or empty segments).
    public static string ValidateRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new SyncTransportException(SyncFailure.CorruptData, "Sync path cannot be empty.");

        if (relativePath.Contains('\\') || relativePath.Contains(':'))
            throw new SyncTransportException(SyncFailure.CorruptData, "Sync path contains disallowed characters.");

        if (relativePath.StartsWith('/') || relativePath.EndsWith('/') || Path.IsPathRooted(relativePath))
            throw new SyncTransportException(SyncFailure.CorruptData, "Sync path must be relative.");

        foreach (var ch in relativePath)
        {
            if (char.IsControl(ch))
                throw new SyncTransportException(SyncFailure.CorruptData, "Sync path contains control characters.");
        }

        var segments = relativePath.Split('/');
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg is "." or "..")
                throw new SyncTransportException(SyncFailure.CorruptData, "Sync path contains invalid traversal segment.");
        }
        return relativePath;
    }

    /// Validates a relative directory path (empty string allowed for sync root; otherwise same rules as file path).
    public static string ValidateRelativeDirectory(string? relativeDir)
    {
        var trimmed = (relativeDir ?? "").Trim();
        if (trimmed.Length == 0) return "";
        return ValidateRelativePath(trimmed);
    }
}

/// Pluggable transport abstraction for cloud or LAN sync backends (WebDAV now; LAN / S3 later).
public interface ISyncTransport : IDisposable
{
    Task<SyncTestResult> TestConnectionAsync(CancellationToken ct = default);
    Task<SyncBlobResult> GetAsync(string relativePath, string? ifNoneMatch = null, CancellationToken ct = default);
    Task<SyncPutResult> PutAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", string? ifMatch = null, CancellationToken ct = default);

    /// Conditional create (`If-None-Match: *`) that fails with <see cref="SyncPutStatus.PreconditionFailed"/>
    /// if the object already exists. Default falls back to unconditional <see cref="PutAsync"/> for legacy mocks.
    Task<SyncPutResult> PutIfAbsentAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", CancellationToken ct = default) =>
        PutAsync(relativePath, data, contentType, ifMatch: null, ct);

    Task DeleteAsync(string relativePath, CancellationToken ct = default);
    Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default);
}
