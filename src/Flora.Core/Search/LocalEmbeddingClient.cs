using System.Buffers.Text;
using System.Net;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Flora.Search;

public enum LocalEmbeddingProviderKind
{
    Disabled = 0,
    Ollama = 1,
    Sidecar = 2
}

public sealed record LocalEmbeddingOptions
{
    public LocalEmbeddingProviderKind Provider { get; init; } = LocalEmbeddingProviderKind.Disabled;
    public string Endpoint { get; init; } = "http://127.0.0.1:11434/v1/embeddings";
    public string Model { get; init; } = "nomic-embed-text";
    public string? CacheFilePath { get; init; }
    public int MaxCacheEntries { get; init; } = 4096;
    public int MaxBatchSize { get; init; } = 32;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
}

public interface ILocalEmbeddingProvider
{
    bool IsEnabled { get; }
    string ModelName { get; }
    Task<float[]?> EmbedQueryAsync(string text, CancellationToken ct = default);
    Task<IReadOnlyList<float[]?>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default);
}

/// Optional local-only embedding client for Ollama (/v1/embeddings) or an isolated desktop sidecar (/embed).
/// Enforces fail-closed loopback validation and bounded atomic disk caching without native dependencies.
public sealed class LocalEmbeddingClient : ILocalEmbeddingProvider, IDisposable
{
    private const long MaxCacheFileBytes = 64L * 1024 * 1024;

    private readonly LocalEmbeddingOptions options;
    private readonly Uri? endpointUri;
    private readonly HttpClient? http;
    private readonly bool ownsHttp;
    private readonly object cacheGate = new();
    private readonly Dictionary<string, CacheEntry> cache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> lruOrder = new();
    private bool cacheLoaded;
    private bool cacheDirty;
    private bool disposed;

    private sealed class CacheEntry
    {
        public required float[] Vector { get; init; }
        public required LinkedListNode<string> Node { get; set; }
    }

    private sealed record PersistedCacheFile(int Version, PersistedCacheEntry[] Entries);
    private sealed record PersistedCacheEntry(string Key, string VectorBase64);

    public LocalEmbeddingClient(LocalEmbeddingOptions options, HttpMessageHandler? handler = null)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        if (TryResolveEndpoint(options.Endpoint, options.Provider, out var resolved))
        {
            endpointUri = resolved;
            if (handler != null)
            {
                http = new HttpClient(handler, disposeHandler: false) { Timeout = options.Timeout };
                ownsHttp = true;
            }
            else
            {
                http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true)
                {
                    Timeout = options.Timeout
                };
                ownsHttp = true;
            }
        }
    }

    public bool IsEnabled => !disposed && options.Provider != LocalEmbeddingProviderKind.Disabled && endpointUri != null && http != null;
    public string ModelName => options.Model?.Trim() ?? "";
    public Uri? ResolvedEndpoint => endpointUri;

    public static bool IsAllowedLocalEndpoint(Uri? uri)
    {
        if (uri == null || !uri.IsAbsoluteUri) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;

        var rawHost = (string.IsNullOrEmpty(uri.IdnHost) ? uri.Host : uri.IdnHost).Trim('[', ']');
        if (string.IsNullOrEmpty(rawHost)) return false;
        if (string.Equals(rawHost, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(rawHost, out var ip) &&
               (ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback));
    }

    public static Uri ValidateLocalEndpoint(string? endpoint, LocalEmbeddingProviderKind provider = LocalEmbeddingProviderKind.Ollama)
    {
        if (provider == LocalEmbeddingProviderKind.Disabled)
            throw new InvalidOperationException("Embedding provider is disabled.");
        if (!TryResolveEndpoint(endpoint, provider, out var uri) || uri == null)
            throw new InvalidOperationException("Embedding endpoint must be a loopback http/https URI (localhost, 127.0.0.1, or ::1).");
        return uri;
    }

    public static bool TryResolveEndpoint(string? endpoint, LocalEmbeddingProviderKind provider, out Uri? resolved)
    {
        resolved = null;
        if (provider == LocalEmbeddingProviderKind.Disabled || string.IsNullOrWhiteSpace(endpoint))
            return false;
        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var baseUri))
            return false;
        if (!IsAllowedLocalEndpoint(baseUri))
            return false;

        var builder = new UriBuilder(baseUri);
        var path = builder.Path ?? "";
        if (provider == LocalEmbeddingProviderKind.Ollama)
        {
            if (string.IsNullOrEmpty(path) || path == "/")
                builder.Path = "/v1/embeddings";
            else if (path.TrimEnd('/').Equals("/v1", StringComparison.OrdinalIgnoreCase))
                builder.Path = "/v1/embeddings";
        }
        else if (provider == LocalEmbeddingProviderKind.Sidecar)
        {
            if (string.IsNullOrEmpty(path) || path == "/")
                builder.Path = "/embed";
        }

        if (!IsAllowedLocalEndpoint(builder.Uri)) return false;
        resolved = builder.Uri;
        return true;
    }

    public static string ComputeContentHash(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "0";
        var bytes = Encoding.UTF8.GetBytes(text);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, digest);
        return Convert.ToHexString(digest[..16]);
    }

    public async Task<float[]?> EmbedQueryAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text) || !IsEnabled) return null;
        var batch = await EmbedBatchAsync([text], ct).ConfigureAwait(false);
        return batch.Count > 0 ? batch[0] : null;
    }

    public async Task<IReadOnlyList<float[]?>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var results = new float[]?[texts.Count];
        if (texts.Count == 0 || !IsEnabled) return results;

        var uri = endpointUri!;
        if (!IsAllowedLocalEndpoint(uri)) return results;

        var batchSize = Math.Clamp(options.MaxBatchSize, 1, 128);
        for (var offset = 0; offset < texts.Count; offset += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(batchSize, texts.Count - offset);
            var chunk = new string[count];
            for (var i = 0; i < count; i++) chunk[i] = texts[offset + i] ?? "";

            var embedded = await SendBatchRequestAsync(uri, chunk, ct).ConfigureAwait(false);
            if (embedded == null) continue;
            for (var i = 0; i < count && i < embedded.Count; i++)
                results[offset + i] = NormalizeVector(embedded[i]);
        }

        return results;
    }

    public async Task<float[]?> GetOrComputeAsync(string docId, string contentHash, string text, CancellationToken ct = default)
    {
        var list = await GetOrComputeBatchAsync([(docId, contentHash, text)], ct).ConfigureAwait(false);
        return list.Count > 0 ? list[0] : null;
    }

    public async Task<IReadOnlyList<float[]?>> GetOrComputeBatchAsync(
        IReadOnlyList<(string DocId, string ContentHash, string Text)> items,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var results = new float[]?[items.Count];
        if (items.Count == 0 || !IsEnabled) return results;

        EnsureCacheLoaded();
        var missingIndices = new List<int>();
        var missingTexts = new List<string>();
        var missingKeys = new List<string>();
        var model = ModelName;

        for (var i = 0; i < items.Count; i++)
        {
            var key = BuildCacheKey(items[i].DocId, items[i].ContentHash, model);
            if (TryGetCached(key, out var cached))
            {
                results[i] = cached;
            }
            else
            {
                missingIndices.Add(i);
                missingTexts.Add(items[i].Text);
                missingKeys.Add(key);
            }
        }

        if (missingTexts.Count == 0) return results;

        var computed = await EmbedBatchAsync(missingTexts, ct).ConfigureAwait(false);
        var added = false;
        for (var i = 0; i < missingIndices.Count && i < computed.Count; i++)
        {
            var vec = computed[i];
            if (vec == null) continue;
            results[missingIndices[i]] = vec;
            PutCached(missingKeys[i], vec);
            added = true;
        }

        if (added && !string.IsNullOrWhiteSpace(options.CacheFilePath))
            FlushCache();

        return results;
    }

    public bool TryGetCachedVector(string docId, string contentHash, out float[]? vector)
    {
        EnsureCacheLoaded();
        return TryGetCached(BuildCacheKey(docId, contentHash, ModelName), out vector);
    }

    public void FlushCache()
    {
        if (string.IsNullOrWhiteSpace(options.CacheFilePath)) return;
        PersistedCacheEntry[] snapshot;
        lock (cacheGate)
        {
            if (!cacheDirty) return;
            snapshot = new PersistedCacheEntry[cache.Count];
            var i = 0;
            foreach (var node in lruOrder)
            {
                if (!cache.TryGetValue(node, out var entry)) continue;
                var bytes = MemoryMarshal.AsBytes(entry.Vector.AsSpan());
                snapshot[i++] = new PersistedCacheEntry(node, Convert.ToBase64String(bytes));
            }
            if (i != snapshot.Length) snapshot = snapshot[..i];
            cacheDirty = false;
        }

        WriteCacheFileAtomic(options.CacheFilePath!, snapshot);
    }

    private async Task<IReadOnlyList<float[]?>?> SendBatchRequestAsync(Uri uri, string[] chunk, CancellationToken ct)
    {
        if (http == null || !IsAllowedLocalEndpoint(uri)) return null;
        try
        {
            object payload = options.Provider == LocalEmbeddingProviderKind.Sidecar
                ? new { model = ModelName, texts = chunk, input = chunk }
                : new { model = ModelName, input = chunk };
            var json = JsonSerializer.SerializeToUtf8Bytes(payload);
            using var req = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new ByteArrayContent(json)
            };
            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            return ParseEmbeddingsResponse(doc.RootElement, chunk.Length);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static IReadOnlyList<float[]?>? ParseEmbeddingsResponse(JsonElement root, int expectedCount)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var output = new float[]?[expectedCount];

        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
        {
            var seq = 0;
            foreach (var item in dataEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) { seq++; continue; }
                var idx = item.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out var parsedIdx)
                    ? parsedIdx
                    : seq;
                seq++;
                if ((uint)idx < (uint)expectedCount && item.TryGetProperty("embedding", out var embEl))
                    output[idx] = ReadFloatArray(embEl);
            }
            return output;
        }

        if (root.TryGetProperty("embeddings", out var embsEl) && embsEl.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var embEl in embsEl.EnumerateArray())
            {
                if (idx >= expectedCount) break;
                output[idx++] = ReadFloatArray(embEl);
            }
            return output;
        }

        if (expectedCount == 1 && root.TryGetProperty("embedding", out var singleEl))
        {
            output[0] = ReadFloatArray(singleEl);
            return output;
        }

        return null;
    }

    private static float[]? ReadFloatArray(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Array) return null;
        var len = el.GetArrayLength();
        if (len == 0) return null;
        var arr = new float[len];
        var i = 0;
        foreach (var item in el.EnumerateArray())
        {
            if (!item.TryGetSingle(out var val) || !float.IsFinite(val)) return null;
            arr[i++] = val;
        }
        return arr;
    }

    internal static float[]? NormalizeVector(float[]? raw)
    {
        if (raw == null || raw.Length == 0) return null;
        double sq = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            var v = raw[i];
            if (!float.IsFinite(v)) return null;
            sq += (double)v * v;
        }
        if (!double.IsFinite(sq) || sq <= 1e-12) return null;
        var invNorm = (float)(1.0 / Math.Sqrt(sq));
        var norm = new float[raw.Length];
        for (var i = 0; i < raw.Length; i++) norm[i] = raw[i] * invNorm;
        return norm;
    }

    internal static float DotProduct(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length == 0 || a.Length != b.Length) return 0f;
        var k = 0;
        var sum = 0f;
        if (Vector.IsHardwareAccelerated && a.Length >= Vector<float>.Count)
        {
            var va = MemoryMarshal.Cast<float, Vector<float>>(a);
            var vb = MemoryMarshal.Cast<float, Vector<float>>(b);
            var acc = Vector<float>.Zero;
            for (var i = 0; i < va.Length; i++) acc += va[i] * vb[i];
            sum = Vector.Sum(acc);
            k = va.Length * Vector<float>.Count;
        }
        for (; k < a.Length; k++) sum += a[k] * b[k];
        return float.IsFinite(sum) ? sum : 0f;
    }

    private static string BuildCacheKey(string docId, string contentHash, string model) =>
        $"{docId}\0{contentHash}\0{model}";

    private bool TryGetCached(string key, out float[]? vector)
    {
        lock (cacheGate)
        {
            if (cache.TryGetValue(key, out var entry))
            {
                lruOrder.Remove(entry.Node);
                lruOrder.AddLast(entry.Node);
                vector = entry.Vector;
                return true;
            }
        }
        vector = null;
        return false;
    }

    private void PutCached(string key, float[] vector)
    {
        var maxEntries = Math.Max(1, options.MaxCacheEntries);
        lock (cacheGate)
        {
            if (cache.TryGetValue(key, out var existing))
            {
                lruOrder.Remove(existing.Node);
                lruOrder.AddLast(existing.Node);
                cache[key] = new CacheEntry { Vector = vector, Node = existing.Node };
                cacheDirty = true;
                return;
            }

            while (cache.Count >= maxEntries && lruOrder.First is { } oldest)
            {
                lruOrder.RemoveFirst();
                cache.Remove(oldest.Value);
            }

            var node = lruOrder.AddLast(key);
            cache[key] = new CacheEntry { Vector = vector, Node = node };
            cacheDirty = true;
        }
    }

    private void EnsureCacheLoaded()
    {
        lock (cacheGate)
        {
            if (cacheLoaded) return;
            cacheLoaded = true;
        }

        if (string.IsNullOrWhiteSpace(options.CacheFilePath)) return;
        var path = options.CacheFilePath!;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                return;
            if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length is <= 0 or > MaxCacheFileBytes) return;
            var file = JsonSerializer.Deserialize<PersistedCacheFile>(fs);
            if (file is not { Version: 1, Entries: not null }) return;

            lock (cacheGate)
            {
                var maxEntries = Math.Max(1, options.MaxCacheEntries);
                foreach (var item in file.Entries)
                {
                    if (cache.Count >= maxEntries) break;
                    if (string.IsNullOrEmpty(item.Key) || string.IsNullOrEmpty(item.VectorBase64)) continue;
                    var rawBytes = Convert.FromBase64String(item.VectorBase64);
                    if (rawBytes.Length == 0 || (rawBytes.Length & 3) != 0) continue;
                    var floats = new float[rawBytes.Length / sizeof(float)];
                    MemoryMarshal.Cast<byte, float>(rawBytes).CopyTo(floats);
                    var norm = NormalizeVector(floats);
                    if (norm == null) continue;
                    if (!cache.ContainsKey(item.Key))
                    {
                        var node = lruOrder.AddLast(item.Key);
                        cache[item.Key] = new CacheEntry { Vector = norm, Node = node };
                    }
                }
                cacheDirty = false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            // Ignore corrupt/unavailable cache file and fall back cleanly.
        }
    }

    private static void WriteCacheFileAtomic(string path, PersistedCacheEntry[] entries)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
                if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) return;
            }
            if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return;

            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 16384))
                {
                    JsonSerializer.Serialize(fs, new PersistedCacheFile(1, entries));
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmp, path, true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Cache persistence failure is non-fatal.
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (ownsHttp) http?.Dispose();
    }
}
