using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flora.Localization;

namespace Flora;

/// Platform-provided secret store for AI API keys.
public interface IKeyStore
{
    string? Read(string providerId);
    bool Save(string providerId, string key);
    void Remove(string providerId);
}

/// API keys, one per AI service, delegated to the platform's <see cref="Backend"/> (DPAPI on
/// Windows). Never in settings, logs or exports.
public static class AIKey
{
    private static readonly Dictionary<string, string?> Cache = new();
    private static IKeyStore? backend;

    /// Active key storage backend; assigning it clears the in-memory cache so keys never leak across backends.
    public static IKeyStore? Backend
    {
        get { lock (Cache) return backend; }
        set
        {
            lock (Cache)
            {
                backend = value;
                Cache.Clear();
            }
        }
    }

    public static string? Read(string providerId)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(providerId, out var hit)) return hit;
            string? key = null;
            if (backend is { } store)
            {
                try
                {
                    key = store.Read(providerId)?.Trim();
                    if (string.IsNullOrEmpty(key)) key = null;
                }
                catch
                {
                    Log.Debug("ai key: could not read a key");
                }
            }
            Cache[providerId] = key;
            return key;
        }
    }

    public static bool Save(string providerId, string key)
    {
        lock (Cache)
        {
            if (backend is not { } store) return false;
            try
            {
                if (!store.Save(providerId, key)) return false;
                Cache[providerId] = key;
                return true;
            }
            catch
            {
                Log.Debug("ai key: save failed");
                return false;
            }
        }
    }

    public static void Remove(string providerId)
    {
        lock (Cache)
        {
            if (backend is { } store)
            {
                try { store.Remove(providerId); } catch { }
            }
            Cache[providerId] = null;
        }
    }

    /// "sk-…3f9a" for display.
    public static string Masked(string key) => key.Length <= 8 ? "••••" : key[..3] + new string('•', 12) + key[^4..];
}

public enum AiFailure { NoKey, InvalidKey, Forbidden, RateLimited, Hijacked, Timeout, Http, Network, Parse }

public sealed class AiException(AiFailure failure, int code = 0, string? detail = null)
    : Exception($"ai: {failure}{(code > 0 ? $" {code}" : "")}")
{
    public AiFailure Failure { get; } = failure;
    public int StatusCode { get; } = code;
    /// Short error message extracted from the provider's JSON error payload (for UI display; never logged).
    public string? Detail { get; } = detail;
    /// Optional server-requested retry delay parsed from Retry-After and clamped to [0.5s, 15s].
    internal TimeSpan? RetryAfter { get; init; }
    /// Internal-only error text used to decide parameter fallback retries; never surfaced to UI or logs.
    internal string? RawErrorMessage { get; init; }
}

/// The AI service in use (see `AiProvider`): any OpenAI-compatible chat completions API. One shared
/// instance: request starts go through one gate in priority order (speak-back, translation, notes),
/// spaced as the platform needs (Ling allows ~2 a second). Deep thinking is turned off where the
/// platform has it, and the content goes in the system message with a fixed user instruction, which
/// keeps models translating and summarising instead of answering what was said.
public sealed class AiClient
{
    public enum Priority { Speak = 0, Translate = 1, Interactive = 2, Notes = 3 }
    public enum KeyState { None, Unchecked, Checking, Ok, Invalid, Unreachable }
    public enum ReasoningHint { Auto = 0, Low = 1, Medium = 2 }

    private enum ParamFallback { None, StripTemperature, StripReasoningEffort, ForceMediumReasoning }
    internal enum ResponseFormatLevel { Full = 0, JsonObjectOnly = 1, Strip = 2 }

    private const int MaxJsonResponseBytes = 16 * 1024 * 1024;
    private const int MaxParamFallbackEntries = 256;
    private static readonly ConcurrentDictionary<string, ParamFallback> ParamFallbacks = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, ResponseFormatLevel> ResponseFormatFallbacks = new(StringComparer.Ordinal);

    internal static void ClearParamFallbacksForTest()
    {
        ParamFallbacks.Clear();
        ResponseFormatFallbacks.Clear();
    }

    internal static string ResponseFormatCacheKey(AiProvider p) =>
        $"{p.Info.NormalizeBaseUrl(p.BaseUrl)}\0{p.Model.Trim()}";

    internal static bool SupportsStrictJsonSchema(AiProvider p) =>
        string.Equals(p.Preset, "openai", StringComparison.OrdinalIgnoreCase);

    internal static ResponseFormatLevel GetResponseFormatLevel(AiProvider p) =>
        ResponseFormatFallbacks.TryGetValue(ResponseFormatCacheKey(p), out var level) ? level : ResponseFormatLevel.Full;

    private static void CacheResponseFormatFallback(AiProvider p, ResponseFormatLevel level)
    {
        var key = ResponseFormatCacheKey(p);
        if (ResponseFormatFallbacks.Count >= MaxParamFallbackEntries && !ResponseFormatFallbacks.ContainsKey(key))
            ResponseFormatFallbacks.Clear();
        ResponseFormatFallbacks.AddOrUpdate(key, level, (_, existing) => level > existing ? level : existing);
    }

    private static void CacheParamFallback(string targetKey, ParamFallback fallback)
    {
        if (ParamFallbacks.Count >= MaxParamFallbackEntries && !ParamFallbacks.ContainsKey(targetKey))
            ParamFallbacks.Clear();
        ParamFallbacks[targetKey] = fallback;
    }

    private static void ApplyCachedParamFallback(JsonObject body, string targetKey)
    {
        if (!ParamFallbacks.TryGetValue(targetKey, out var fallback)) return;
        switch (fallback)
        {
            case ParamFallback.StripTemperature:
                body.Remove("temperature");
                break;
            case ParamFallback.StripReasoningEffort:
                body.Remove("reasoning_effort");
                break;
            case ParamFallback.ForceMediumReasoning:
                if (body.ContainsKey("reasoning_effort"))
                    body["reasoning_effort"] = "medium";
                break;
        }
    }

    internal static bool ResolveLowLatency(Priority priority, TimeSpan? timeout, ReasoningHint reasoning) => reasoning switch
    {
        ReasoningHint.Low => true,
        ReasoningHint.Medium => false,
        _ => priority is Priority.Speak or Priority.Translate
            || (priority == Priority.Interactive && timeout is { } t && t <= TimeSpan.FromSeconds(15)),
    };

    private static readonly string[] HijackPrefixes = ["根据现有检索证据", "暂未找到足够可靠的信息", "根据检索"];
    /// Default User-Agent sent on every AI HTTP request so gateways/WAFs that block empty UA accept Flora.
    public static string DefaultUserAgent { get; } = BuildDefaultUserAgent();
    private static readonly HttpClient SharedHttp = CreateDefaultHttpClient();
    private readonly HttpClient http;

    internal static HttpClient CreateDefaultHttpClient(HttpMessageHandler? handler = null)
    {
        var effectiveHandler = handler ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(effectiveHandler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(DefaultUserAgent);
        return client;
    }

    private static string BuildDefaultUserAgent()
    {
        var entry = Assembly.GetEntryAssembly()?.GetName();
        if (entry?.Name?.StartsWith("Flora", StringComparison.OrdinalIgnoreCase) == true && entry.Version is { } v
            && (v.Major > 0 || v.Minor > 0 || v.Build > 0))
        {
            return v.Build >= 0 ? $"Flora/{v.Major}.{v.Minor}.{v.Build}" : $"Flora/{v.Major}.{v.Minor}";
        }
        return "Flora/1.0";
    }

    /// The service in use, from settings; nil when none is set up.
    public Func<AiProvider?> Provider = () => null;
    /// Current app settings, used by voice cloning to resolve provider, model, voice_id and fallback AI credentials.
    public Func<AppSettings?> Settings = () => null;
    private VoiceCloneClient? voiceClone;
    internal VoiceCloneClient VoiceClone
    {
        get => voiceClone ??= new VoiceCloneClient(http);
        set => voiceClone = value;
    }

    public KeyState State { get; private set; } = KeyState.Unchecked;
    public double CheckSeconds { get; private set; }
    public string? CheckError { get; private set; }
    public DateTime? RateLimitedAt { get; private set; }
    public event Action? Changed;

    public AiProvider? Current => Provider() is { } p && p.BaseUrl.Length > 0 && p.Model.Length > 0 ? p : null;
    public static string? TargetId(AiProvider? p) => p == null ? null :
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { p.Id, p.Preset, p.BaseUrl, p.Model })));

    public string? Key => Current is { } p ? AIKey.Read(p.Id) : null;
    /// A service is set up and can be called (Ollama needs no key).
    public bool HasKey => Current is { } p && (p.Info.KeyOptional || AIKey.Read(p.Id) != null);
    public bool Usable => HasKey && State != KeyState.Invalid;
    public bool HasMingVoices => Current?.Info.HasMingVoices == true && Usable;
    /// True when cloud voice cloning ("我的声音") is enabled, has an enrolled voice_id, and resolves credentials.
    public bool CanUseVoiceClone
    {
        get
        {
            var settings = Settings();
            var vc = settings?.VoiceClone;
            if (vc is not { Enabled: true }) return false;
            var info = VoiceCloneProvider.Find(vc.Provider);
            return !string.IsNullOrWhiteSpace(vc.VoiceIdFor(info.Id))
                && VoiceCloneClient.ResolveCredentials(settings, info.Id) != null;
        }
    }
    /// "DeepSeek · deepseek-chat", for the UI.
    public string Describe => Current is { } p ? $"{p.Name} · {p.Model}" : "未设置";

    public AiClient() : this(null) { }

    internal AiClient(HttpClient? httpClient)
    {
        http = httpClient ?? SharedHttp;
        Refresh();
    }

    /// The service or its key changed: start over from "not checked".
    public void Refresh()
    {
        Interlocked.Increment(ref checkRevision);
        State = !HasKey ? KeyState.None : KeyState.Unchecked;
        CheckError = null;
        Changed?.Invoke();
    }

    private void SetState(KeyState s)
    {
        State = s;
        Changed?.Invoke();
    }

    /// Checks the service with the cheapest possible request to its model.
    private int checkRevision;

    public async Task Check()
    {
        var revision = Interlocked.Increment(ref checkRevision);
        CheckError = null;
        if (Current is not { } p || !HasKey) { SetState(KeyState.None); return; }
        var target = TargetId(p);
        var key = AIKey.Read(p.Id);
        SetState(KeyState.Checking);
        var started = DateTime.Now;
        var body = Body(p, new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" }), lowLatency: true);
        var state = KeyState.Unreachable;
        string? error = null;
        try
        {
            var response = await Post(p, "chat/completions", body, TimeSpan.FromSeconds(20),
                approvedTarget: target, approvedKey: key, checking: true);
            if (response["choices"] is not JsonArray { Count: > 0 } choices || choices[0]?["message"] == null)
                throw new AiException(AiFailure.Parse);
            state = KeyState.Ok;
        }
        catch (AiException e) when (e.Failure == AiFailure.InvalidKey) { state = KeyState.Invalid; }
        catch (AiException e) { error = Explain(e); }
        catch { error = L.T("连不上这个服务，请检查 Base URL、网络或代理"); }
        if (revision != Volatile.Read(ref checkRevision) || target != TargetId(Current) || key != AIKey.Read(p.Id)) return;
        CheckSeconds = (DateTime.Now - started).TotalSeconds;
        CheckError = error;
        SetState(state);
        Log.Debug($"ai: check {p.Preset} → {State}");
    }

    public static string Explain(AiException e) => e.Failure switch
    {
        AiFailure.Forbidden => FormatForbiddenError(e.Detail),
        AiFailure.InvalidKey => L.T("验证失败（401），请检查平台和 API key。"),
        AiFailure.RateLimited => L.T("已限流或额度不足（429），请检查账户并稍后重试。"),
        AiFailure.Timeout => L.T("请求超时，请稍后重试。"),
        AiFailure.Http when e.StatusCode == 400 && e.Detail != null =>
            L.F("请求参数不兼容（400）· {0}。请检查平台与模型。", e.Detail),
        AiFailure.Http when e.StatusCode == 400 => L.T("请求被拒绝（400），请核对模型名与参数。"),
        AiFailure.Http when e.StatusCode == 404 => L.T("找不到模型或接口（404），请核对模型名与 Base URL。"),
        AiFailure.Http => L.F("服务返回错误（{0}）", e.StatusCode),
        AiFailure.Parse => L.T("服务响应格式异常，请检查兼容接口。"),
        _ => L.T("连不上这个服务，请检查 Base URL、网络或代理")
    };

    public static string FormatForbiddenError(string? detail) =>
        string.IsNullOrWhiteSpace(detail)
            ? L.T("服务拒绝访问（403），可能是客户端限制、地区或额度问题")
            : L.F("服务拒绝访问（403）：{0}", detail);

    /// Extracts a concise single-line message from common OpenAI / New API JSON error payloads.
    internal static string? ExtractErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            var root = JsonNode.Parse(body);
            string? raw = null;
            if (root is JsonObject obj)
            {
                if (obj["error"] is JsonObject errObj)
                    raw = TryReadString(errObj["message"]) ?? TryReadString(errObj["msg"]);
                raw ??= TryReadString(obj["error"])
                    ?? TryReadString(obj["message"])
                    ?? TryReadString(obj["msg"])
                    ?? TryReadString(obj["detail"]);
            }
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var compact = string.Join(" ", raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (compact.Length == 0) return null;
            return compact.Length > 140 ? compact[..140] + "…" : compact;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadString(JsonNode? node) =>
        node is JsonValue val && val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static string? TryReadRawString(JsonNode? node) =>
        node is JsonValue val && val.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    internal static TimeSpan? ParseRetryAfter(HttpResponseMessage resp, DateTimeOffset? now = null)
    {
        TimeSpan? raw = null;
        if (resp.Headers.RetryAfter is { } ra)
        {
            if (ra.Delta is { } d) raw = d;
            else if (ra.Date is { } dt) raw = dt - (now ?? DateTimeOffset.UtcNow);
        }
        else if (resp.Headers.TryGetValues("Retry-After", out var values))
        {
            var value = values.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(value))
            {
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds))
                    raw = TimeSpan.FromSeconds(seconds);
                else if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                    raw = dt - (now ?? DateTimeOffset.UtcNow);
            }
        }
        if (raw is not { } span) return null;
        return TimeSpan.FromSeconds(Math.Clamp(span.TotalSeconds, 0.5, 15.0));
    }

    private static async Task<string?> TryReadErrorDetailAsync(HttpResponseMessage resp, CancellationToken ct) =>
        (await TryReadErrorInfoAsync(resp, ct)).Detail;

    private static async Task<(string? Detail, string? RawMessage, string? ExplicitParam)> TryReadErrorInfoAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var body = await ReadBoundedStringAsync(resp.Content, 64 * 1024, ct);
            if (string.IsNullOrWhiteSpace(body)) return (null, null, null);
            var root = JsonNode.Parse(body);
            string? raw = null;
            string? explicitParam = null;
            if (root is JsonObject obj)
            {
                if (obj["error"] is JsonObject errObj)
                {
                    raw = TryReadString(errObj["message"]) ?? TryReadString(errObj["msg"]);
                    explicitParam = TryReadString(errObj["param"]);
                }
                raw ??= TryReadString(obj["error"])
                    ?? TryReadString(obj["message"])
                    ?? TryReadString(obj["msg"])
                    ?? TryReadString(obj["detail"]);
                explicitParam ??= TryReadString(obj["param"]);
            }
            if (string.IsNullOrWhiteSpace(raw)) return (null, null, explicitParam);
            var compact = string.Join(" ", raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (compact.Length == 0) return (null, null, explicitParam);
            var detail = compact.Length > 140 ? compact[..140] + "…" : compact;
            var rawBounded = compact.Length > 2048 ? compact[..2048] : compact;
            return (detail, rawBounded, explicitParam);
        }
        catch
        {
            return (null, null, null);
        }
    }

    /// The models the service offers (GET /models), for picking one.
    public static Task<List<string>> ListModels(AiProvider p) => ListModels(p, SharedHttp);

    internal static Task<List<string>> ListModels(AiProvider p, HttpClient httpClient) =>
        QueryModels(p, httpClient, AIKey.Read(p.Id), default);

    // Looking up a draft must not change the active provider, its key or any live meeting.
    public Task<List<string>> FetchModels(AiProvider draft, string? draftKey, CancellationToken token) =>
        QueryModels(draft, http, draftKey, token);

    private static async Task<List<string>> QueryModels(AiProvider p, HttpClient httpClient, string? key, CancellationToken token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseOf(p), "models"));
        if (!string.IsNullOrEmpty(key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        using var resp = await httpClient.SendAsync(req, cts.Token);
        if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new AiException(AiFailure.InvalidKey, 401);
        if (resp.StatusCode == HttpStatusCode.Forbidden)
            throw new AiException(AiFailure.Forbidden, 403, await TryReadErrorDetailAsync(resp, cts.Token));
        if (resp.StatusCode == HttpStatusCode.TooManyRequests) throw new AiException(AiFailure.RateLimited, 429);
        if (!resp.IsSuccessStatusCode) throw new AiException(AiFailure.Http, (int)resp.StatusCode);
        var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
        var list = (root?["data"] as JsonArray ?? root?["models"] as JsonArray ?? throw new AiException(AiFailure.Parse))
            .Select(m => m is JsonObject ? TryReadString(m["id"]) ?? TryReadString(m["name"]) : TryReadString(m))
            .Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).Distinct().ToList();
        // Chat models first: leave out what is plainly for images, video, speech or embeddings.
        string[] other = ["image", "video", "embed", "rerank", "tts", "asr", "whisper", "dall-e", "seedream", "seedance", "speech",
            "audio", "vision-exp", "ocr", "bge", "kling", "happyhorse", "vidu", "tripo", "wan2", "wan3", "easydoc", "-custom",
            ":batch", "-batch", "moderation"];
        return list.Where(id => !other.Any(o => id.Contains(o, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static Uri BaseOf(AiProvider p) => new(p.Info.NormalizeBaseUrl(p.BaseUrl) + "/");

    private static JsonObject Body(AiProvider p, JsonArray messages, bool json = false, double temperature = 0.2,
        bool lowLatency = false, AiJsonSchema? jsonSchema = null)
    {
        // Never send max_tokens globally: reasoning/thinking models consume tokens before content and
        // any cap silently truncates JSON or translation replies. Always apply the platform's thinking-off switch.
        var body = new JsonObject
        {
            ["model"] = p.Model,
            ["messages"] = messages,
            ["stream"] = false,
        };
        // Only the parameters this platform/model knows: others reject what they don't.
        p.Info.ApplyChatOptions(body, p.Model, temperature, lowLatency);
        if (TargetId(p) is { } targetKey)
            ApplyCachedParamFallback(body, targetKey);
        if (json)
        {
            var rfLevel = GetResponseFormatLevel(p);
            if (rfLevel != ResponseFormatLevel.Strip)
            {
                if (jsonSchema != null && rfLevel == ResponseFormatLevel.Full && SupportsStrictJsonSchema(p))
                {
                    body["response_format"] = new JsonObject
                    {
                        ["type"] = "json_schema",
                        ["json_schema"] = new JsonObject
                        {
                            ["name"] = jsonSchema.Name,
                            ["strict"] = true,
                            ["schema"] = JsonNode.Parse(jsonSchema.SchemaJson),
                        },
                    };
                }
                else
                {
                    body["response_format"] = new JsonObject { ["type"] = "json_object" };
                }
            }
        }
        return body;
    }

    /// One chat completion. `content` goes in the system message, `instruction` is the fixed user
    /// message. Notes retry 429s with backoff; translation and speak-back fail fast so the caller can
    /// fall back to another translator.
    /// `temperature`: 0 for a judgement that should not change from one call to the next.
    /// `maxTokens` is kept only for source compatibility and is never sent in the request payload.
    public Task<string> Chat(string content, string instruction, Priority priority, bool json = false,
        int? maxTokens = null, TimeSpan? timeout = null, CancellationToken ct = default, double temperature = 0.2,
        string? approvedTarget = null, ReasoningHint reasoning = ReasoningHint.Auto) =>
        ChatCoreAsync(content, instruction, priority, json, jsonSchema: null, maxTokens, timeout, ct, temperature, approvedTarget, reasoning);

    internal Task<string> ChatStructured(string content, string instruction, Priority priority, AiJsonSchema? schema,
        TimeSpan? timeout = null, CancellationToken ct = default, double temperature = 0.2,
        string? approvedTarget = null, ReasoningHint reasoning = ReasoningHint.Auto) =>
        ChatCoreAsync(content, instruction, priority, json: true, jsonSchema: schema, maxTokens: null, timeout, ct, temperature, approvedTarget, reasoning);

    private async Task<string> ChatCoreAsync(string content, string instruction, Priority priority, bool json,
        AiJsonSchema? jsonSchema, int? maxTokens, TimeSpan? timeout, CancellationToken ct, double temperature,
        string? approvedTarget, ReasoningHint reasoning)
    {
        ct.ThrowIfCancellationRequested();
        if (Current is not { } p || !HasKey) throw new AiException(AiFailure.NoKey);
        // Bind retries and queued work to the service and credential selected at request start.
        p = new AiProvider { Id = p.Id, Preset = p.Preset, Model = p.Model, BaseUrl = p.BaseUrl, Name = p.Name };
        bool explicitlyApproved = approvedTarget != null;
        approvedTarget ??= TargetId(p);
        if (approvedTarget != TargetId(p)) throw new AiException(AiFailure.NoKey);
        var approvedKey = AIKey.Read(p.Id);
        if (approvedKey == null && !p.Info.KeyOptional) throw new AiException(AiFailure.NoKey);
        if (State == KeyState.Invalid) throw new AiException(AiFailure.InvalidKey);
        var lowLatency = ResolveLowLatency(priority, timeout, reasoning);
        var body = Body(p, new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = content },
            new JsonObject { ["role"] = "user", ["content"] = instruction }), json, temperature, lowLatency, jsonSchema);
        var canRetry = priority is Priority.Notes or Priority.Interactive;
        var maxRateLimitRetries = priority == Priority.Notes ? 3 : priority == Priority.Interactive ? 2 : 0;
        var maxTransientRetries = canRetry ? 2 : 0;
        var rateLimitRetries = 0;
        var transientRetries = 0;
        var rateLimitDelay = 1.0;
        var transientDelay = 0.5;
        while (true)
        {
            var queued = NowMs();
            await Acquire(priority, p.Info.Spacing, ct);
            var started = NowMs();
            if (started - queued > 5000)
                Log.Debug($"ai: {priority} waited {(started - queued) / 1000.0:F0} s for a free slot ({Queued} still queued)");
            TimeSpan? retryWait = null;
            string? retryReason = null;
            try
            {
                var root = await Post(p, "chat/completions", body, timeout ?? TimeSpan.FromSeconds(30), ct,
                    approvedTarget, approvedKey, requireCurrentReply: explicitlyApproved);
                var choice = root["choices"]?[0];
                var text = choice?["message"]?["content"]?.GetValue<string>() ?? throw new AiException(AiFailure.Parse);
                var finish = choice?["finish_reason"]?.GetValue<string>();
                var trimmed = StripThinking(text).Trim();
                // JSON cut off at the token limit: whatever is missing cannot be mended, only asked for again.
                if (json && finish == "length")
                {
                    Log.Debug($"ai: {priority} JSON reply cut off at {(maxTokens is { } m ? m + " tokens" : "the platform's limit")} ({trimmed.Length} chars)");
                    throw new AiException(AiFailure.Parse);
                }
                if (p.Info.ChecksHijack && (finish == null || HijackPrefixes.Any(trimmed.StartsWith)))
                {
                    Log.Debug($"ai: {priority} search-style reply dropped");
                    throw new AiException(AiFailure.Hijacked);
                }
                Log.Debug($"ai: {p.Preset} {priority} ok {NowMs() - started} ms");
                RateLimitedAt = null;
                return trimmed;
            }
            catch (AiException e) when (e.Failure == AiFailure.RateLimited && rateLimitRetries < maxRateLimitRetries)
            {
                rateLimitRetries++;
                retryWait = e.RetryAfter ?? TimeSpan.FromSeconds(rateLimitDelay + Random.Shared.NextDouble() * 0.5);
                rateLimitDelay *= 2;
                retryReason = "429";
            }
            catch (AiException e) when (e.Failure == AiFailure.RateLimited)
            {
                RateLimitedAt = DateTime.Now;
                throw;
            }
            catch (AiException e) when (e.Failure == AiFailure.Http && e.StatusCode is 502 or 503 or 504 && transientRetries < maxTransientRetries)
            {
                transientRetries++;
                retryWait = e.RetryAfter ?? TimeSpan.FromSeconds(transientDelay + Random.Shared.NextDouble() * 0.25);
                transientDelay *= 2;
                retryReason = $"HTTP {e.StatusCode}";
            }
            finally { Release(priority); }

            if (retryWait is { } wait)
            {
                Log.Debug($"ai: {priority} {retryReason}, retry in {wait.TotalSeconds:F1} s");
                await Task.Delay(wait, ct);
            }
        }
    }

    /// One streaming chat completion (`stream: true`). Supports standard SSE (`data: {...}` / `[DONE]`)
    /// as well as non-streaming JSON responses from proxies that ignore `stream: true`. Filters leading
    /// `<think>...</think>` blocks without leaking tags to `onDelta` or delaying normal first tokens.
    public async Task<string> ChatStreamAsync(
        string content, string instruction, Priority priority,
        Action<string>? onDelta = null,
        TimeSpan? timeout = null, CancellationToken ct = default,
        double temperature = 0.2, string? approvedTarget = null,
        ReasoningHint reasoning = ReasoningHint.Auto)
    {
        ct.ThrowIfCancellationRequested();
        if (Current is not { } p || !HasKey) throw new AiException(AiFailure.NoKey);
        // Bind retries and queued work to the service and credential selected at request start.
        p = new AiProvider { Id = p.Id, Preset = p.Preset, Model = p.Model, BaseUrl = p.BaseUrl, Name = p.Name };
        bool explicitlyApproved = approvedTarget != null;
        approvedTarget ??= TargetId(p);
        if (approvedTarget != TargetId(p)) throw new AiException(AiFailure.NoKey);
        var approvedKey = AIKey.Read(p.Id);
        if (approvedKey == null && !p.Info.KeyOptional) throw new AiException(AiFailure.NoKey);
        if (State == KeyState.Invalid) throw new AiException(AiFailure.InvalidKey);
        var lowLatency = ResolveLowLatency(priority, timeout, reasoning);
        var body = Body(p, new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = content },
            new JsonObject { ["role"] = "user", ["content"] = instruction }), json: false, temperature, lowLatency);
        body["stream"] = true;

        var canRetry = priority is Priority.Notes or Priority.Interactive;
        var maxRateLimitRetries = priority == Priority.Notes ? 3 : priority == Priority.Interactive ? 2 : 0;
        var maxTransientRetries = canRetry ? 2 : 0;
        var rateLimitRetries = 0;
        var transientRetries = 0;
        var rateLimitDelay = 1.0;
        var transientDelay = 0.5;
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(60);

        while (true)
        {
            var queued = NowMs();
            await Acquire(priority, p.Info.Spacing, ct);
            var started = NowMs();
            if (started - queued > 5000)
                Log.Debug($"ai: {priority} stream waited {(started - queued) / 1000.0:F0} s for a free slot ({Queued} still queued)");
            TimeSpan? retryWait = null;
            string? retryReason = null;
            var consumedAny = false;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(effectiveTimeout);
                using var resp = await SendPostWithFallbackAsync(p, "chat/completions", body, ct, cts.Token,
                    approvedTarget, approvedKey, checking: false, requireCurrentReply: explicitlyApproved);

                void ValidateApprovedTarget()
                {
                    ct.ThrowIfCancellationRequested();
                    if (explicitlyApproved && (approvedTarget != TargetId(Current) || AIKey.Read(p.Id) != approvedKey))
                        throw new AiException(AiFailure.NoKey);
                }

                void MarkConsumed() => consumedAny = true;

                Action<string>? emitDelta = (onDelta != null || explicitlyApproved)
                    ? delta =>
                    {
                        ValidateApprovedTarget();
                        onDelta?.Invoke(delta);
                    }
                    : null;

                HijackPrefixGuard? hijackGuard = p.Info.ChecksHijack ? new HijackPrefixGuard(emitDelta) : null;
                Action<string>? streamDelta = hijackGuard != null
                    ? delta =>
                    {
                        hijackGuard.Push(delta);
                        if (hijackGuard.Hijacked)
                        {
                            Log.Debug($"ai: {priority} stream search-style reply dropped");
                            throw new AiException(AiFailure.Hijacked);
                        }
                    }
                    : emitDelta;
                Action? onFrame = explicitlyApproved ? ValidateApprovedTarget : null;

                string trimmed;
                string? finish;
                var mediaType = resp.Content.Headers.ContentType?.MediaType;
                if (mediaType != null && mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
                    (trimmed, finish) = await ReadJsonCompletionFallbackAsync(resp, cts, ct, emitDelta, p.Info.ChecksHijack, onFrame, MarkConsumed);
                else
                    (trimmed, finish) = await ReadSseOrJsonFallbackAsync(resp, cts, ct, streamDelta, emitDelta, p.Info.ChecksHijack, onFrame, MarkConsumed);

                ValidateApprovedTarget();

                if (p.Info.ChecksHijack && (finish == null || HijackPrefixes.Any(trimmed.StartsWith)))
                {
                    Log.Debug($"ai: {priority} stream search-style reply dropped");
                    throw new AiException(AiFailure.Hijacked);
                }

                if (hijackGuard != null)
                {
                    hijackGuard.Flush();
                    if (hijackGuard.Hijacked)
                    {
                        Log.Debug($"ai: {priority} stream search-style reply dropped");
                        throw new AiException(AiFailure.Hijacked);
                    }
                }

                Log.Debug($"ai: {p.Preset} {priority} stream ok {NowMs() - started} ms");
                RateLimitedAt = null;
                return trimmed;
            }
            catch (AiException e) when (e.Failure == AiFailure.InvalidKey)
            {
                if (approvedTarget == TargetId(Current) && AIKey.Read(p.Id) == approvedKey && State != KeyState.Invalid)
                    SetState(KeyState.Invalid);
                throw;
            }
            catch (AiException e) when (!consumedAny && e.Failure == AiFailure.RateLimited && rateLimitRetries < maxRateLimitRetries)
            {
                rateLimitRetries++;
                retryWait = e.RetryAfter ?? TimeSpan.FromSeconds(rateLimitDelay + Random.Shared.NextDouble() * 0.5);
                rateLimitDelay *= 2;
                retryReason = "429";
            }
            catch (AiException e) when (e.Failure == AiFailure.RateLimited)
            {
                RateLimitedAt = DateTime.Now;
                throw;
            }
            catch (AiException e) when (!consumedAny && e.Failure == AiFailure.Http && e.StatusCode is 502 or 503 or 504 && transientRetries < maxTransientRetries)
            {
                transientRetries++;
                retryWait = e.RetryAfter ?? TimeSpan.FromSeconds(transientDelay + Random.Shared.NextDouble() * 0.25);
                transientDelay *= 2;
                retryReason = $"HTTP {e.StatusCode}";
            }
            finally { Release(priority); }

            if (retryWait is { } wait)
            {
                Log.Debug($"ai: {priority} stream {retryReason}, retry in {wait.TotalSeconds:F1} s");
                await Task.Delay(wait, ct);
            }
        }
    }

    private static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } len && len > maxBytes)
            throw new AiException(AiFailure.Parse);
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            long total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                if (read <= 0) break;
                total += read;
                if (total > maxBytes)
                    throw new AiException(AiFailure.Parse);
                ms.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task<(string Text, string? Finish)> ReadJsonCompletionFallbackAsync(
        HttpResponseMessage resp, CancellationTokenSource cts, CancellationToken ct,
        Action<string>? onDelta, bool checksHijack, Action? onFrame, Action? onConsumed)
    {
        string raw;
        try
        {
            raw = await ReadBoundedStringAsync(resp.Content, MaxJsonResponseBytes, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AiException(AiFailure.Timeout);
        }
        catch (HttpRequestException e)
        {
            Log.Debug($"ai: stream fallback network error {e.HttpRequestError}");
            throw new AiException(AiFailure.Network);
        }
        catch (IOException) when (!ct.IsCancellationRequested)
        {
            throw cts.IsCancellationRequested ? new AiException(AiFailure.Timeout) : new AiException(AiFailure.Network);
        }
        return ParseJsonCompletionFallback(raw, onDelta, checksHijack, onFrame, onConsumed);
    }

    private static (string Text, string? Finish) ParseJsonCompletionFallback(
        string raw, Action<string>? onDelta, bool checksHijack, Action? onFrame, Action? onConsumed)
    {
        onFrame?.Invoke();
        JsonNode root;
        try { root = JsonNode.Parse(raw) ?? throw new AiException(AiFailure.Parse); }
        catch (JsonException) { throw new AiException(AiFailure.Parse); }

        if (root is JsonObject rootObj && TryParseStreamError(rootObj) is { } streamErr)
            throw streamErr;

        var choice = root["choices"]?[0];
        var text = choice?["message"]?["content"]?.GetValue<string>() ?? throw new AiException(AiFailure.Parse);
        onConsumed?.Invoke();
        var finish = choice?["finish_reason"]?.GetValue<string>();
        var trimmed = StripThinking(text).Trim();
        if (checksHijack && (finish == null || HijackPrefixes.Any(trimmed.StartsWith)))
            throw new AiException(AiFailure.Hijacked);
        if (trimmed.Length > 0) onDelta?.Invoke(trimmed);
        return (trimmed, finish);
    }

    private static AiException? TryParseStreamError(JsonObject obj)
    {
        if (!obj.TryGetPropertyValue("error", out var errNode) || errNode == null) return null;
        string? message = null;
        string? type = null;
        string? codeStr = null;
        var statusCode = 0;

        if (errNode is JsonObject errObj)
        {
            message = TryReadString(errObj["message"]) ?? TryReadString(errObj["msg"]);
            type = TryReadString(errObj["type"]);
            if (errObj["status"] is JsonValue sv && sv.TryGetValue<int>(out var sc)) statusCode = sc;
            if (errObj["code"] is JsonValue cv)
            {
                if (cv.TryGetValue<int>(out var ic)) statusCode = statusCode == 0 ? ic : statusCode;
                else if (cv.TryGetValue<string>(out var cs))
                {
                    codeStr = cs;
                    if (statusCode == 0 && int.TryParse(cs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                        statusCode = parsed;
                }
            }
        }
        else
        {
            message = TryReadString(errNode);
        }

        if (statusCode == 0 && obj["status"] is JsonValue topSv && topSv.TryGetValue<int>(out var topSc))
            statusCode = topSc;

        var detail = ExtractErrorMessage(obj.ToJsonString()) ?? message;

        var isAuth = statusCode == 401
            || string.Equals(type, "authentication_error", StringComparison.OrdinalIgnoreCase)
            || string.Equals(codeStr, "invalid_api_key", StringComparison.OrdinalIgnoreCase);
        if (isAuth) return new AiException(AiFailure.InvalidKey, 401, detail);

        if (statusCode == 403) return new AiException(AiFailure.Forbidden, 403, detail);

        var isRateLimit = statusCode == 429
            || string.Equals(type, "rate_limit_error", StringComparison.OrdinalIgnoreCase)
            || (codeStr?.Contains("rate_limit", StringComparison.OrdinalIgnoreCase) == true);
        if (isRateLimit) return new AiException(AiFailure.RateLimited, 429, detail);

        if (statusCode is >= 400 and <= 599) return new AiException(AiFailure.Http, statusCode, detail);
        return new AiException(AiFailure.Http, 500, detail);
    }

    private readonly record struct SseFrameResult(
        bool ValidJson,
        bool HasError,
        bool HasChoice,
        string? FinishReason,
        string? Content,
        bool HasReasoning);

    private static SseFrameResult TryParseSseFrame(string payload)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(payload.Length);
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var len = Encoding.UTF8.GetBytes(payload, rented);
            var reader = new Utf8JsonReader(rented.AsSpan(0, len));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return default;

            var hasError = false;
            var hasChoice = false;
            string? finishReason = null;
            string? deltaContent = null;
            string? msgContent = null;
            var hasReasoning = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    var trailing = rented.AsSpan((int)reader.BytesConsumed, len - (int)reader.BytesConsumed);
                    foreach (var b in trailing)
                        if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                            return default;
                    break;
                }
                if (reader.TokenType != JsonTokenType.PropertyName) continue;

                if (reader.ValueTextEquals("error"u8))
                {
                    if (!reader.Read()) return default;
                    if (reader.TokenType != JsonTokenType.Null)
                        hasError = true;
                    reader.TrySkip();
                }
                else if (reader.ValueTextEquals("choices"u8))
                {
                    if (!reader.Read()) return default;
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        var idx = 0;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (idx == 0 && reader.TokenType == JsonTokenType.StartObject)
                            {
                                hasChoice = true;
                                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                                {
                                    if (reader.TokenType != JsonTokenType.PropertyName) continue;
                                    if (reader.ValueTextEquals("finish_reason"u8))
                                    {
                                        if (!reader.Read()) return default;
                                        if (reader.TokenType == JsonTokenType.String)
                                        {
                                            var fr = reader.GetString();
                                            if (!string.IsNullOrEmpty(fr)) finishReason = fr;
                                        }
                                        else reader.TrySkip();
                                    }
                                    else if (reader.ValueTextEquals("delta"u8))
                                    {
                                        if (!reader.Read()) return default;
                                        if (reader.TokenType == JsonTokenType.StartObject)
                                            ReadChoiceMessageFields(ref reader, ref deltaContent, ref hasReasoning);
                                        else reader.TrySkip();
                                    }
                                    else if (reader.ValueTextEquals("message"u8))
                                    {
                                        if (!reader.Read()) return default;
                                        if (reader.TokenType == JsonTokenType.StartObject)
                                            ReadChoiceMessageFields(ref reader, ref msgContent, ref hasReasoning);
                                        else reader.TrySkip();
                                    }
                                    else
                                    {
                                        if (!reader.Read()) return default;
                                        reader.TrySkip();
                                    }
                                }
                            }
                            else
                            {
                                reader.TrySkip();
                            }
                            idx++;
                        }
                    }
                    else
                    {
                        reader.TrySkip();
                    }
                }
                else
                {
                    if (!reader.Read()) return default;
                    reader.TrySkip();
                }
            }

            return new SseFrameResult(
                ValidJson: true,
                HasError: hasError,
                HasChoice: hasChoice,
                FinishReason: finishReason,
                Content: deltaContent ?? msgContent,
                HasReasoning: hasReasoning);
        }
        catch (JsonException)
        {
            return default;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void ReadChoiceMessageFields(ref Utf8JsonReader reader, ref string? content, ref bool hasReasoning)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            if (reader.ValueTextEquals("content"u8))
            {
                if (!reader.Read()) return;
                if (reader.TokenType == JsonTokenType.String)
                {
                    var s = reader.GetString();
                    if (!string.IsNullOrEmpty(s)) content = s;
                }
                else reader.TrySkip();
            }
            else if (reader.ValueTextEquals("reasoning_content"u8) || reader.ValueTextEquals("reasoning"u8))
            {
                if (!reader.Read()) return;
                if (reader.TokenType == JsonTokenType.String)
                {
                    var s = reader.GetString();
                    if (!string.IsNullOrEmpty(s)) hasReasoning = true;
                }
                else reader.TrySkip();
            }
            else
            {
                if (!reader.Read()) return;
                reader.TrySkip();
            }
        }
    }

    private static async Task<(string Text, string? Finish)> ReadSseOrJsonFallbackAsync(
        HttpResponseMessage resp, CancellationTokenSource cts, CancellationToken ct,
        Action<string>? streamDelta, Action<string>? jsonFallbackDelta, bool checksHijack, Action? onFrame, Action? onConsumed)
    {
        var filter = new StreamingThinkFilter(streamDelta);
        string? finish = null;
        var sawEvent = false;
        var sawContent = false;
        var sawReasoning = false;
        var eventData = new StringBuilder();
        var stop = false;

        void ProcessPayload(string payload)
        {
            if (payload.Length == 0) return;
            if (payload == "[DONE]") { stop = true; return; }
            var frame = TryParseSseFrame(payload);
            if (!frame.ValidJson) return;

            if (frame.HasError)
            {
                JsonNode? errObj;
                try { errObj = JsonNode.Parse(payload); }
                catch (JsonException) { errObj = null; }
                if (errObj is JsonObject jsonObj && TryParseStreamError(jsonObj) is { } streamErr)
                    throw streamErr;
            }

            if (!frame.HasChoice) return;
            sawEvent = true;

            if (frame.FinishReason != null)
                finish = frame.FinishReason;

            if (frame.HasReasoning)
            {
                sawReasoning = true;
                onConsumed?.Invoke();
            }

            if (frame.Content is { Length: > 0 } piece)
            {
                sawContent = true;
                onConsumed?.Invoke();
                filter.Push(piece);
            }
        }

        void FlushEventBuffer()
        {
            if (eventData.Length == 0) return;
            var payload = eventData.ToString().Trim();
            eventData.Clear();
            ProcessPayload(payload);
        }

        try
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var checkedFirstContent = false;
            while (!stop && await reader.ReadLineAsync(cts.Token) is { } line)
            {
                if (!checkedFirstContent)
                {
                    var probe = line.TrimStart();
                    if (probe.Length == 0) continue;
                    checkedFirstContent = true;
                    if (probe.StartsWith('{'))
                    {
                        var rest = await ReadBoundedStringRemainderAsync(reader, MaxJsonResponseBytes - Encoding.UTF8.GetByteCount(line), cts.Token);
                        var full = rest.Length == 0 ? line : line + "\n" + rest;
                        return ParseJsonCompletionFallback(full, jsonFallbackDelta, checksHijack, onFrame, onConsumed);
                    }
                }

                if (line.Length == 0)
                {
                    FlushEventBuffer();
                    continue;
                }
                if (line[0] == ':') continue;
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    FlushEventBuffer();
                    continue;
                }
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                onFrame?.Invoke();
                var dataLine = line[5..];
                if (dataLine.Length > 0 && dataLine[0] == ' ') dataLine = dataLine[1..];
                var trimmedLine = dataLine.Trim();
                if (eventData.Length == 0)
                {
                    if (trimmedLine.Length == 0) continue;
                    if (trimmedLine == "[DONE]") { stop = true; break; }
                    if (TryParseSseFrame(trimmedLine).ValidJson)
                    {
                        ProcessPayload(trimmedLine);
                        continue;
                    }
                    if (dataLine.Length > MaxJsonResponseBytes)
                        throw new AiException(AiFailure.Parse);
                    eventData.Append(dataLine);
                }
                else
                {
                    if (trimmedLine == "[DONE]")
                    {
                        FlushEventBuffer();
                        stop = true;
                        break;
                    }
                    if (eventData.Length + 1 + dataLine.Length > MaxJsonResponseBytes)
                        throw new AiException(AiFailure.Parse);
                    var candidate = eventData.ToString() + '\n' + dataLine;
                    var candidateTrimmed = candidate.Trim();
                    if (TryParseSseFrame(candidateTrimmed).ValidJson)
                    {
                        eventData.Clear();
                        ProcessPayload(candidateTrimmed);
                        continue;
                    }
                    // Recover only when a standalone line is a complete top-level SSE frame (has choices/error),
                    // so nested JSON object lines inside valid multiline payloads are never discarded.
                    var standaloneFrame = TryParseSseFrame(trimmedLine);
                    if (standaloneFrame.ValidJson && (standaloneFrame.HasChoice || standaloneFrame.HasError))
                    {
                        eventData.Clear();
                        ProcessPayload(trimmedLine);
                        continue;
                    }
                    eventData.Append('\n').Append(dataLine);
                }
            }

            if (!stop) FlushEventBuffer();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AiException(AiFailure.Timeout);
        }
        catch (HttpRequestException e)
        {
            Log.Debug($"ai: stream network error {e.HttpRequestError}");
            throw new AiException(AiFailure.Network);
        }
        catch (IOException) when (!ct.IsCancellationRequested)
        {
            throw cts.IsCancellationRequested ? new AiException(AiFailure.Timeout) : new AiException(AiFailure.Network);
        }

        if (!sawEvent || !sawContent)
        {
            if (sawReasoning) Log.Debug("ai: stream returned reasoning content without final answer text");
            throw new AiException(AiFailure.Parse);
        }

        filter.Complete();
        var result = filter.Result;
        if (result.Length == 0)
            throw new AiException(AiFailure.Parse);

        return (result, finish);
    }

    private static async Task<string> ReadBoundedStringRemainderAsync(StreamReader reader, int maxRemainingBytes, CancellationToken ct)
    {
        if (maxRemainingBytes <= 0) throw new AiException(AiFailure.Parse);
        var sb = new StringBuilder();
        var buffer = ArrayPool<char>.Shared.Rent(4096);
        try
        {
            long byteCount = 0;
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                if (read <= 0) break;
                byteCount += Encoding.UTF8.GetByteCount(buffer, 0, read);
                if (byteCount > maxRemainingBytes)
                    throw new AiException(AiFailure.Parse);
                sb.Append(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
        return sb.ToString();
    }

    internal sealed class HijackPrefixGuard(Action<string>? downstream)
    {
        private const int MaxBufferChars = 12;
        private readonly StringBuilder buffer = new();
        private bool released;
        public bool Hijacked { get; private set; }

        public void Push(string chunk)
        {
            if (string.IsNullOrEmpty(chunk) || Hijacked) return;
            if (released)
            {
                downstream?.Invoke(chunk);
                return;
            }

            buffer.Append(chunk);
            var text = buffer.ToString();

            foreach (var prefix in HijackPrefixes)
            {
                if (text.StartsWith(prefix, StringComparison.Ordinal))
                {
                    Hijacked = true;
                    buffer.Clear();
                    return;
                }
            }

            if (text.Length < MaxBufferChars)
            {
                foreach (var prefix in HijackPrefixes)
                {
                    if (prefix.StartsWith(text, StringComparison.Ordinal))
                        return;
                }
            }

            released = true;
            buffer.Clear();
            downstream?.Invoke(text);
        }

        public void Flush()
        {
            if (Hijacked || released || buffer.Length == 0) return;
            var text = buffer.ToString();
            buffer.Clear();
            foreach (var prefix in HijackPrefixes)
            {
                if (text.StartsWith(prefix, StringComparison.Ordinal))
                {
                    Hijacked = true;
                    return;
                }
            }
            released = true;
            downstream?.Invoke(text);
        }
    }

    internal sealed class StreamingThinkFilter
    {
        private const string OpenTag = "<think>";
        private const string CloseTag = "</think>";

        private enum Phase { DetectStart, InThinking, TrimAfterThink, PassThrough }

        private Phase phase = Phase.DetectStart;
        private readonly StringBuilder startBuf = new();
        private string thinkTail = "";
        private readonly StringBuilder output = new();
        private readonly Action<string>? onDelta;

        public StreamingThinkFilter(Action<string>? onDelta) => this.onDelta = onDelta;

        public void Push(string chunk)
        {
            if (string.IsNullOrEmpty(chunk)) return;
            switch (phase)
            {
                case Phase.PassThrough:
                    Emit(chunk);
                    return;

                case Phase.TrimAfterThink:
                    PushTrimAfterThink(chunk);
                    return;

                case Phase.InThinking:
                    PushInThinking(chunk);
                    return;

                case Phase.DetectStart:
                    startBuf.Append(chunk);
                    var text = startBuf.ToString();
                    var lead = 0;
                    while (lead < text.Length && char.IsWhiteSpace(text[lead])) lead++;
                    if (lead == text.Length) return;

                    var rest = text.AsSpan(lead);
                    if (rest.Length < OpenTag.Length)
                    {
                        if (OpenTag.AsSpan().StartsWith(rest, StringComparison.Ordinal))
                            return;
                        phase = Phase.PassThrough;
                        startBuf.Clear();
                        Emit(lead == 0 ? text : text[lead..]);
                        return;
                    }

                    if (rest.StartsWith(OpenTag.AsSpan(), StringComparison.Ordinal))
                    {
                        phase = Phase.InThinking;
                        var remainder = text[(lead + OpenTag.Length)..];
                        startBuf.Clear();
                        if (remainder.Length > 0) PushInThinking(remainder);
                        return;
                    }

                    phase = Phase.PassThrough;
                    startBuf.Clear();
                    Emit(lead == 0 ? text : text[lead..]);
                    return;
            }
        }

        private void PushInThinking(string chunk)
        {
            var combined = thinkTail.Length == 0 ? chunk : thinkTail + chunk;
            var end = combined.IndexOf(CloseTag, StringComparison.Ordinal);
            if (end < 0)
            {
                const int keep = 7; // CloseTag.Length - 1
                thinkTail = combined.Length > keep ? combined[^keep..] : combined;
                return;
            }
            thinkTail = "";
            phase = Phase.TrimAfterThink;
            var after = combined[(end + CloseTag.Length)..];
            if (after.Length > 0) PushTrimAfterThink(after);
        }

        private void PushTrimAfterThink(string chunk)
        {
            var i = 0;
            while (i < chunk.Length && char.IsWhiteSpace(chunk[i])) i++;
            if (i == chunk.Length) return;
            phase = Phase.PassThrough;
            Emit(i == 0 ? chunk : chunk[i..]);
        }

        public void Complete()
        {
            if (phase == Phase.DetectStart && startBuf.Length > 0)
            {
                var text = startBuf.ToString().TrimStart();
                startBuf.Clear();
                phase = Phase.PassThrough;
                Emit(text);
            }
        }

        public string Result => output.ToString().Trim();

        private void Emit(string text)
        {
            if (text.Length == 0) return;
            output.Append(text);
            onDelta?.Invoke(text);
        }
    }

    /// Multimodal image understanding through the active OpenAI-compatible AI provider (strictly omitting max_tokens
    /// and respecting platform thinking-off switches). Retries transient 429/5xx errors with backoff and returns null
    /// gracefully when the active model is text-only.
    public async Task<string?> DescribeImageAsync(byte[] imageBytes, string mimeType = "image/png",
        string? instruction = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (Current is not { } current || !HasKey || State == KeyState.Invalid || imageBytes == null || imageBytes.Length == 0)
            return null;

        var p = new AiProvider { Id = current.Id, Preset = current.Preset, Model = current.Model, BaseUrl = current.BaseUrl, Name = current.Name };
        var imageTarget = TargetId(p);
        var imageKey = AIKey.Read(p.Id);
        if (imageKey == null && !p.Info.KeyOptional) return null;

        var dataUrl = $"data:{mimeType};base64,{Convert.ToBase64String(imageBytes)}";
        var prompt = string.IsNullOrWhiteSpace(instruction)
            ? "这是会议中的屏幕截图（可能是 PPT、流程图、数据表或白板）。请用简洁的中文提炼图中的核心标题、关键数据、架构要点或结论（不超过 120 字，不要寒暄）。"
            : instruction;

        var userContent = new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = prompt },
            new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject { ["url"] = dataUrl },
            });
        var body = Body(p, new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = "You extract concise factual information from meeting screen captures." },
            new JsonObject { ["role"] = "user", ["content"] = userContent }), json: false, temperature: 0.1);

        const int maxRateLimitRetries = 2;
        const int maxTransientRetries = 2;
        var rateLimitRetries = 0;
        var transientRetries = 0;
        var rateLimitDelay = 1.0;
        var transientDelay = 0.5;
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(35);

        while (true)
        {
            if (ct.IsCancellationRequested) return null;
            await Acquire(Priority.Notes, p.Info.Spacing, ct);
            TimeSpan? retryWait = null;
            string? retryReason = null;
            try
            {
                var root = await Post(p, "chat/completions", body, effectiveTimeout, ct, imageTarget, imageKey);
                var text = root["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(text)) return null;
                var cleaned = StripThinking(text).Trim();
                RateLimitedAt = null;
                return cleaned.Length == 0 ? null : cleaned;
            }
            catch (AiException e) when (e.Failure == AiFailure.RateLimited && rateLimitRetries < maxRateLimitRetries)
            {
                rateLimitRetries++;
                retryWait = e.RetryAfter ?? TimeSpan.FromSeconds(rateLimitDelay + Random.Shared.NextDouble() * 0.5);
                rateLimitDelay *= 2;
                retryReason = "429";
            }
            catch (AiException e) when (e.Failure == AiFailure.RateLimited)
            {
                RateLimitedAt = DateTime.Now;
                Log.Debug("ai: vision rate limited");
                return null;
            }
            catch (AiException e) when (e.Failure == AiFailure.Http && e.StatusCode is 502 or 503 or 504 && transientRetries < maxTransientRetries)
            {
                transientRetries++;
                retryWait = e.RetryAfter ?? TimeSpan.FromSeconds(transientDelay + Random.Shared.NextDouble() * 0.25);
                transientDelay *= 2;
                retryReason = $"HTTP {e.StatusCode}";
            }
            catch (Exception ex)
            {
                // Text-only models return 400/422 for image_url blocks: fail softly without logging image data.
                Log.Debug($"ai: vision unavailable ({ex.GetType().Name})");
                return null;
            }
            finally
            {
                Release(Priority.Notes);
            }

            if (retryWait is { } wait)
            {
                Log.Debug($"ai: vision {retryReason}, retry in {wait.TotalSeconds:F1} s");
                try { await Task.Delay(wait, ct); }
                catch (OperationCanceledException) { return null; }
            }
        }
    }

    /// Reasoning models that can't be told to skip thinking put it in <think>…</think>: drop it.
    internal static string StripThinking(string text)
    {
        var end = text.IndexOf("</think>", StringComparison.Ordinal);
        return text.TrimStart().StartsWith("<think>", StringComparison.Ordinal) && end >= 0 ? text[(end + 8)..] : text;
    }

    /// Ming's voice for `text` (Ant Ling only) as raw 24 kHz mono 16-bit PCM chunks, streamed.
    /// `language` is Ming's `language_id`, needed for Japanese, Korean, German, French and Spanish.
    public async IAsyncEnumerable<byte[]> Speech(string text, string voice, string? language,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        if (Current is not { Info.HasMingVoices: true } p || AIKey.Read(p.Id) is not { } key) throw new AiException(AiFailure.NoKey);
        await Acquire(Priority.Speak, p.Info.Spacing, ct);
        try
        {
        var body = new JsonObject
        {
            ["model"] = "Ming-3.0-tts-0.5B", ["input"] = text, ["voice"] = voice,
            ["response_format"] = "pcm", ["sample_rate"] = 24000, ["stream"] = true, ["stream_format"] = "sse",
        };
        if (language != null) body["language_id"] = language;
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseOf(p), "audio/speech"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        switch (resp.StatusCode)
        {
            case HttpStatusCode.OK: break;
            case HttpStatusCode.Unauthorized:
                SetState(KeyState.Invalid);
                throw new AiException(AiFailure.InvalidKey, 401);
            case HttpStatusCode.Forbidden:
                Log.Debug("ai: speech HTTP 403");
                throw new AiException(AiFailure.Forbidden, 403, await TryReadErrorDetailAsync(resp, cts.Token));
            case HttpStatusCode.TooManyRequests: throw new AiException(AiFailure.RateLimited);
            default: throw new AiException(AiFailure.Http, (int)resp.StatusCode);
        }
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(cts.Token));
        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (!line.StartsWith("data:")) continue;
            JsonNode? obj;
            try { obj = JsonNode.Parse(line[5..]); } catch { continue; }
            if (obj?["type"]?.GetValue<string>() == "speech.audio.done") break;
            if (obj?["audio"]?.GetValue<string>() is { } b64) yield return Convert.FromBase64String(b64);
        }
        }
        finally { Release(Priority.Speak); }
    }

    /// Uploads a reference voice sample to enroll a cloned voice through the start gate and returns its voice_id / URI.
    public async Task<string> EnrollVoiceAsync(
        string provider,
        byte[] audioBytes,
        string fileName,
        string? sampleText,
        CancellationToken ct = default)
    {
        var settings = Settings();
        var info = VoiceCloneProvider.Find(provider);
        var creds = VoiceCloneClient.ResolveCredentials(settings, info.Id) ?? throw new AiException(AiFailure.NoKey);
        var model = settings?.VoiceClone.ModelFor(info.Id) ?? info.Models[0];
        await Acquire(Priority.Speak, ProviderPreset.Find(info.Id).Spacing, ct);
        try
        {
            return await VoiceClone.EnrollAsync(info.Id, creds.Key, creds.BaseUrl, model, audioBytes, fileName, sampleText, ct);
        }
        finally { Release(Priority.Speak); }
    }

    /// Streams cloned speech for `text` as raw 24 kHz mono 16-bit PCM chunks through the start gate.
    /// Set `requireEnabled = false` when previewing an enrolled voice before enabling global cloned-voice playback.
    public async IAsyncEnumerable<byte[]> CloneSpeech(
        string text,
        string language,
        bool requireEnabled = true,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var settings = Settings();
        var vc = settings?.VoiceClone;
        if (vc == null || (requireEnabled && !vc.Enabled)) throw new AiException(AiFailure.NoKey);
        var info = VoiceCloneProvider.Find(vc.Provider);
        var voiceId = vc.VoiceIdFor(info.Id);
        if (string.IsNullOrWhiteSpace(voiceId)) throw new AiException(AiFailure.NoKey);
        var creds = VoiceCloneClient.ResolveCredentials(settings, info.Id) ?? throw new AiException(AiFailure.NoKey);
        var model = vc.ModelFor(info.Id);
        await Acquire(Priority.Speak, ProviderPreset.Find(info.Id).Spacing, ct);
        try
        {
            await foreach (var chunk in VoiceClone.SynthesizeAsync(info.Id, creds.Key, creds.BaseUrl, model, voiceId, text, language, ct))
            {
                yield return chunk;
            }
        }
        finally { Release(Priority.Speak); }
    }

    private async Task<HttpResponseMessage> SendPostAsync(
        AiProvider p, string path, JsonObject body, CancellationToken ct, CancellationToken timeoutToken,
        string? approvedTarget, string? approvedKey, bool checking, bool requireCurrentReply)
    {
        // Recheck after acquiring a slot and on each retry. An obsolete response must
        // not invalidate the key of a different service that is now active.
        void ValidateTarget()
        {
            ct.ThrowIfCancellationRequested();
            if (approvedTarget != null &&
                (approvedTarget != TargetId(Current) || AIKey.Read(p.Id) != approvedKey))
                throw new AiException(AiFailure.NoKey);
        }
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseOf(p), path));
        if ((approvedTarget == null ? AIKey.Read(p.Id) : approvedKey) is { } key)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage resp;
        try
        {
            ValidateTarget();
            resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutToken);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AiException(AiFailure.Timeout);
        }
        catch (HttpRequestException e)
        {
            Log.Debug($"ai: network error {e.HttpRequestError}");
            throw new AiException(AiFailure.Network);
        }

        var keep = false;
        try
        {
            // Let already-sent ordinary translations finish. Approved material requires an
            // unchanged recipient even on return. Obsolete errors never change the new service.
            if (requireCurrentReply || !resp.IsSuccessStatusCode) ValidateTarget();
            switch (resp.StatusCode)
            {
                case HttpStatusCode.OK:
                    keep = true;
                    return resp;
                case HttpStatusCode.Unauthorized:
                    if (!checking && State != KeyState.Invalid) SetState(KeyState.Invalid);
                    throw new AiException(AiFailure.InvalidKey, 401);
                case HttpStatusCode.Forbidden:
                    Log.Debug("ai: HTTP 403");
                    throw new AiException(AiFailure.Forbidden, 403, await TryReadErrorDetailAsync(resp, timeoutToken));
                case HttpStatusCode.BadRequest:
                    // Only surface known parameter names, never echo a payload or authorization value.
                    var (_, rawMessage, explicitParam) = await TryReadErrorInfoAsync(resp, timeoutToken);
                    string[] fields = ["reasoning_effort", "response_format", "temperature", "top_p"];
                    var field = (!string.IsNullOrWhiteSpace(explicitParam)
                            ? fields.FirstOrDefault(f => string.Equals(f, explicitParam.Trim(), StringComparison.OrdinalIgnoreCase))
                            : null)
                        ?? fields.FirstOrDefault(f => rawMessage?.Contains(f, StringComparison.OrdinalIgnoreCase) == true);
                    if (field == null && rawMessage != null &&
                        (rawMessage.Contains("json_schema", StringComparison.OrdinalIgnoreCase)
                         || rawMessage.Contains("json_object", StringComparison.OrdinalIgnoreCase)
                         || rawMessage.Contains("structured output", StringComparison.OrdinalIgnoreCase)))
                    {
                        field = "response_format";
                    }
                    Log.Debug("ai: HTTP 400");
                    throw new AiException(AiFailure.Http, 400, field) { RawErrorMessage = rawMessage };
                case HttpStatusCode.TooManyRequests:
                    throw new AiException(AiFailure.RateLimited, 429) { RetryAfter = ParseRetryAfter(resp) };
                default:
                    Log.Debug($"ai: HTTP {(int)resp.StatusCode}");
                    throw new AiException(AiFailure.Http, (int)resp.StatusCode)
                    {
                        RetryAfter = resp.StatusCode == HttpStatusCode.ServiceUnavailable ? ParseRetryAfter(resp) : null,
                    };
            }
        }
        finally
        {
            if (!keep) resp.Dispose();
        }
    }

    private static bool ShouldPromoteLowToMedium(AiProvider p, JsonObject body, AiException ex)
    {
        if (!ProviderPreset.IsMediumReasoningModel(p.Model)) return false;
        if (!string.Equals(body["reasoning_effort"]?.GetValue<string>(), "low", StringComparison.Ordinal)) return false;
        var raw = ex.RawErrorMessage;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (raw.Contains("unknown", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("extra", StringComparison.OrdinalIgnoreCase))
            return false;
        return raw.Contains("medium", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("supported values", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("invalid value", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("must be", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponseMessage> SendPostWithFallbackAsync(
        AiProvider p, string path, JsonObject body, CancellationToken ct, CancellationToken timeoutToken,
        string? approvedTarget, string? approvedKey, bool checking, bool requireCurrentReply)
    {
        var currentBody = body;
        ParamFallback? pendingParam = null;
        ResponseFormatLevel? pendingRf = null;
        AiException? firstError = null;

        for (var step = 0; step < 4; step++)
        {
            try
            {
                var resp = await SendPostAsync(p, path, currentBody, ct, timeoutToken, approvedTarget, approvedKey, checking, requireCurrentReply);
                if (pendingParam is { } pf && TargetId(p) is { } targetKey)
                {
                    CacheParamFallback(targetKey, pf);
                    Log.Debug($"ai: HTTP 400 param fallback succeeded ({pf})");
                }
                if (pendingRf is { } rf)
                {
                    CacheResponseFormatFallback(p, rf);
                    Log.Debug($"ai: HTTP 400 response_format fallback succeeded ({rf})");
                }
                return resp;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (AiException retryEx) when (step > 0 && retryEx.Failure is AiFailure.InvalidKey or AiFailure.NoKey or AiFailure.RateLimited or AiFailure.Forbidden or AiFailure.Timeout)
            {
                throw;
            }
            catch (AiException ex) when (ex.Failure == AiFailure.Http && ex.StatusCode == 400
                && ex.Detail is "reasoning_effort" or "temperature" or "response_format")
            {
                firstError ??= ex;
                var nextBody = (JsonObject)currentBody.DeepClone();
                var mutated = false;

                if (ex.Detail == "response_format" && nextBody["response_format"] is JsonObject rfObj)
                {
                    var rfType = TryReadString(rfObj["type"]);
                    if (string.Equals(rfType, "json_schema", StringComparison.OrdinalIgnoreCase))
                    {
                        nextBody["response_format"] = new JsonObject { ["type"] = "json_object" };
                        pendingRf = ResponseFormatLevel.JsonObjectOnly;
                        mutated = true;
                    }
                    else
                    {
                        nextBody.Remove("response_format");
                        pendingRf = ResponseFormatLevel.Strip;
                        mutated = true;
                    }
                }
                else if (ex.Detail == "reasoning_effort" && nextBody.ContainsKey("reasoning_effort"))
                {
                    if (pendingParam != ParamFallback.ForceMediumReasoning && ShouldPromoteLowToMedium(p, nextBody, ex))
                    {
                        nextBody["reasoning_effort"] = "medium";
                        pendingParam = ParamFallback.ForceMediumReasoning;
                        mutated = true;
                    }
                    else
                    {
                        nextBody.Remove("reasoning_effort");
                        pendingParam = ParamFallback.StripReasoningEffort;
                        mutated = true;
                    }
                }
                else if (ex.Detail == "temperature" && nextBody.ContainsKey("temperature"))
                {
                    nextBody.Remove("temperature");
                    pendingParam = ParamFallback.StripTemperature;
                    mutated = true;
                }

                if (!mutated) throw firstError;
                currentBody = nextBody;
            }
            catch
            {
                if (firstError != null) throw firstError;
                throw;
            }
        }
        throw firstError ?? new AiException(AiFailure.Http, 400);
    }

    private async Task<JsonNode> Post(AiProvider p, string path, JsonObject body, TimeSpan timeout,
        CancellationToken ct = default, string? approvedTarget = null, string? approvedKey = null, bool checking = false, bool requireCurrentReply = true)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var resp = await SendPostWithFallbackAsync(p, path, body, ct, cts.Token, approvedTarget, approvedKey, checking, requireCurrentReply);
        string text;
        try
        {
            text = await ReadBoundedStringAsync(resp.Content, MaxJsonResponseBytes, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AiException(AiFailure.Timeout);
        }
        catch (HttpRequestException e)
        {
            Log.Debug($"ai: network error {e.HttpRequestError}");
            throw new AiException(AiFailure.Network);
        }
        catch (IOException) when (!ct.IsCancellationRequested)
        {
            throw cts.IsCancellationRequested ? new AiException(AiFailure.Timeout) : new AiException(AiFailure.Network);
        }
        JsonNode root;
        try { root = JsonNode.Parse(text) ?? throw new AiException(AiFailure.Parse); }
        catch (JsonException) { throw new AiException(AiFailure.Parse); }

        if (root is JsonObject rootObj && TryParseStreamError(rootObj) is { } inlineErr)
        {
            if (inlineErr.Failure == AiFailure.InvalidKey && !checking
                && (approvedTarget == null || (approvedTarget == TargetId(Current) && AIKey.Read(p.Id) == approvedKey))
                && State != KeyState.Invalid)
            {
                SetState(KeyState.Invalid);
            }
            throw inlineErr;
        }
        return root;
    }

    // Start gate: request starts spaced as the platform allows, at most MaxInFlight out at once, the
    // most urgent waiting one first. A local model answers one request at a time: sent everything at
    // once it queues them itself, out of our sight, and the ones at the back time out.
    public const int MaxInFlight = 3;
    private sealed class Waiter(Priority priority, long seq)
    {
        public Priority Priority { get; } = priority;
        public long Seq { get; } = seq;
        public TaskCompletionSource Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration Registration;
    }

    private readonly object gate = new();
    internal Func<long> NowMs { get; set; } = static () => Environment.TickCount64;
    private long? lastStartMs;
    private readonly List<Waiter> waiting = [];
    private long seq;
    private bool pumping;
    private int inFlight;
    private int notesInFlight;
    private int interactiveInFlight;
    private int speakInFlight;
    private long spacingMs = 250;

    /// Requests waiting for a free slot.
    public int Queued
    {
        get { lock (gate) return waiting.Count; }
    }

    internal int InFlight
    {
        get { lock (gate) return inFlight; }
    }

    internal Task AcquireForTest(Priority p, double seconds, CancellationToken ct) => Acquire(p, seconds, ct);
    internal void ReleaseForTest() => Release(Priority.Translate);
    internal void ReleaseForTest(Priority p) => Release(p);

    private void TrackAcquire(Priority p)
    {
        inFlight++;
        switch (p)
        {
            case Priority.Notes: notesInFlight++; break;
            case Priority.Interactive: interactiveInFlight++; break;
            case Priority.Speak: speakInFlight++; break;
        }
    }

    private Task Acquire(Priority p, double seconds, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled(ct);
        Waiter entry;
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            spacingMs = Math.Max(0, (long)Math.Round(seconds * 1000.0));
            var now = NowMs();
            var ready = lastStartMs is not { } prev || now - prev >= spacingMs;
            if (waiting.Count == 0 && HasRoom(p) && ready)
            {
                lastStartMs = now;
                TrackAcquire(p);
                return Task.CompletedTask;
            }
            entry = new Waiter(p, ++seq);
            waiting.Add(entry);
            Pump();
        }
        if (ct.CanBeCanceled)
        {
            var reg = ct.Register(static state =>
            {
                var (self, w, token) = ((AiClient, Waiter, CancellationToken))state!;
                CancellationTokenRegistration toDispose = default;
                var removed = false;
                lock (self.gate)
                {
                    if (self.waiting.Remove(w))
                    {
                        removed = true;
                        toDispose = w.Registration;
                        w.Registration = default;
                    }
                }
                toDispose.Dispose();
                if (removed) w.Tcs.TrySetCanceled(token);
            }, (this, entry, ct));
            var alreadyDequeued = false;
            lock (gate)
            {
                if (waiting.Contains(entry))
                    entry.Registration = reg;
                else
                    alreadyDequeued = true;
            }
            if (alreadyDequeued) reg.Dispose();
        }
        return entry.Tcs.Task;
    }

    /// Speak-back gets one extra slot over MaxInFlight so it never waits behind slow notes;
    /// one interactive request (Q&A / LiveCoach / Timeline) can also bypass full notes slots
    /// so user-facing actions don't starve behind long background notes updates.
    private bool HasRoom(Priority p) => p switch
    {
        Priority.Speak => inFlight < MaxInFlight + 1 || (speakInFlight == 0 && notesInFlight > 0 && inFlight < MaxInFlight + 2),
        Priority.Interactive => inFlight < MaxInFlight || (interactiveInFlight == 0 && notesInFlight > 0 && inFlight < MaxInFlight + 1),
        _ => inFlight < MaxInFlight,
    };

    private Waiter? NextEligible()
    {
        Waiter? best = null;
        foreach (var w in waiting)
        {
            if (!HasRoom(w.Priority)) continue;
            if (best == null || w.Priority < best.Priority || (w.Priority == best.Priority && w.Seq < best.Seq))
                best = w;
        }
        return best;
    }

    /// A request is done (answered, failed or given up): its slot goes to the next one waiting.
    private void Release(Priority p)
    {
        lock (gate)
        {
            inFlight = Math.Max(0, inFlight - 1);
            switch (p)
            {
                case Priority.Notes: notesInFlight = Math.Max(0, notesInFlight - 1); break;
                case Priority.Interactive: interactiveInFlight = Math.Max(0, interactiveInFlight - 1); break;
                case Priority.Speak: speakInFlight = Math.Max(0, speakInFlight - 1); break;
            }
            Pump();
        }
    }

    private void Pump()
    {
        if (pumping || NextEligible() == null) return;
        pumping = true;
        var now = NowMs();
        var waitMs = lastStartMs is { } prev ? Math.Clamp(spacingMs - (now - prev), 0, spacingMs) : 0;
        _ = Task.Delay(TimeSpan.FromMilliseconds(waitMs)).ContinueWith(_ =>
        {
            Waiter? granted = null;
            CancellationTokenRegistration regToDispose = default;
            lock (gate)
            {
                pumping = false;
                if (NextEligible() is { } next)
                {
                    granted = next;
                    waiting.Remove(granted);
                    regToDispose = granted.Registration;
                    granted.Registration = default;
                    lastStartMs = NowMs();
                    TrackAcquire(granted.Priority);
                }
                Pump();
            }
            if (granted != null)
            {
                regToDispose.Dispose();
                granted.Tcs.TrySetResult();
            }
        }, TaskScheduler.Default);
    }
}

/// Fixed JSON schema descriptor for OpenAI strict Structured Outputs on whitelisted presets.
internal sealed record AiJsonSchema(string Name, string SchemaJson);

internal static class AiJsonSchemas
{
    internal static readonly AiJsonSchema CoachBrief = new("coach_brief", """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "evidence": { "type": "integer" },
            "focus": { "type": "string" },
            "need": { "type": "string" },
            "risk": { "type": "string" },
            "reply": { "type": "string" },
            "question": { "type": "string" },
            "scope": { "type": "string" },
            "acceptance": { "type": "string" },
            "missing": { "type": "string" },
            "history": { "type": "integer" },
            "difference": { "type": "string" }
          },
          "required": ["evidence", "focus", "need", "risk", "reply", "question", "scope", "acceptance", "missing", "history", "difference"]
        }
        """);

    internal static readonly AiJsonSchema CoachProgress = new("coach_progress", """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "ledger": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "type": { "type": "string" },
                  "line": { "type": "string" },
                  "text": { "type": "string" }
                },
                "required": ["type", "line", "text"]
              }
            },
            "focus": { "type": "string" }
          },
          "required": ["ledger", "focus"]
        }
        """);

    internal static readonly AiJsonSchema DeveloperBrief = new("developer_brief", """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "items": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "kind": { "type": "string", "enum": ["goal", "confirmed", "proposal", "change", "commitment", "task", "acceptance", "gap"] },
                  "text": { "type": "string" },
                  "lines": { "type": "array", "items": { "type": "integer" } }
                },
                "required": ["kind", "text", "lines"]
              }
            }
          },
          "required": ["items"]
        }
        """);

    internal static readonly AiJsonSchema ConversationTimeline = new("conversation_timeline", """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "points": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "text": { "type": "string" },
                  "lines": { "type": "array", "items": { "type": "integer" } }
                },
                "required": ["text", "lines"]
              }
            }
          },
          "required": ["points"]
        }
        """);

    internal static readonly AiJsonSchema SpeakerNameGuess = new("speaker_name_guess", """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "speakers": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "speaker": { "type": "integer" },
                  "name": { "type": "string" },
                  "evidence": { "type": "string" }
                },
                "required": ["speaker", "name", "evidence"]
              }
            }
          },
          "required": ["speakers"]
        }
        """);

    internal static readonly AiJsonSchema GlossaryAiCheck = new("glossary_ai_check", """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "words": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "n": { "type": "integer" },
                  "misheard": { "type": "boolean" }
                },
                "required": ["n", "misheard"]
              }
            }
          },
          "required": ["words"]
        }
        """);
}

/// Shared resilient JSON parser for structured AI responses: strips Markdown code fences,
/// repairs minor syntax slips via JsonMend, folds newlines/tabs to spaces instead of throwing
/// on control characters, and helps callers skip individual malformed list entries.
internal static class AiJson
{
    internal static JsonObject? ParseObject(string? raw, int maxLength = 0, int maxDepth = 32)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (maxLength > 0 && raw.Length > maxLength) return null;
        var candidate = ExtractObjectSlice(raw);
        if (candidate == null) return null;
        var obj = JsonMend.Object(candidate, out _);
        if (obj == null) return null;
        if (maxDepth > 0 && ExceedsDepth(obj, maxDepth)) return null;
        return obj;
    }

    internal static string? ExtractObjectSlice(string raw)
    {
        var s = StripCodeFence(raw);
        var a = s.IndexOf('{');
        var b = s.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        return s[a..(b + 1)];
    }

    internal static string StripCodeFence(string raw)
    {
        var trimmed = raw.Trim();
        var open = trimmed.IndexOf("```", StringComparison.Ordinal);
        if (open < 0) return trimmed;
        var lineEnd = trimmed.IndexOf('\n', open + 3);
        if (lineEnd < 0) return trimmed;
        var close = trimmed.IndexOf("```", lineEnd + 1, StringComparison.Ordinal);
        var body = close > lineEnd ? trimmed[(lineEnd + 1)..close] : trimmed[(lineEnd + 1)..];
        var inner = body.Trim();
        var firstBrace = inner.IndexOf('{');
        return firstBrace >= 0 && inner.LastIndexOf('}') > firstBrace ? inner : trimmed;
    }

    /// Folds \r, \n, \t and Unicode line separators into single spaces; rejects NUL or non-whitespace control chars.
    internal static bool TryCleanSingleLine(string? value, int maxLength, out string cleaned)
    {
        cleaned = "";
        if (value == null) return false;
        var sb = new StringBuilder(value.Length);
        var lastSpace = true;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is '\r' or '\n' or '\t' or '\u2028' or '\u2029')
            {
                if (!lastSpace)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
                continue;
            }
            if (char.IsControl(c)) return false;
            if (char.IsWhiteSpace(c))
            {
                if (!lastSpace)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                lastSpace = false;
            }
        }
        if (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        if (sb.Length > maxLength) return false;
        cleaned = sb.ToString();
        return true;
    }

    internal static string? ReadString(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;

    internal static bool TryReadInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<int>(out value)) return true;
        if (jv.TryGetValue<long>(out var l) && l >= int.MinValue && l <= int.MaxValue)
        {
            value = (int)l;
            return true;
        }
        if (jv.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;
        return false;
    }

    internal static bool TryReadBool(JsonNode? node, out bool value)
    {
        value = false;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<bool>(out value)) return true;
        if (jv.TryGetValue<string>(out var s) && bool.TryParse(s.Trim(), out value))
            return true;
        return false;
    }

    private static bool ExceedsDepth(JsonNode? node, int maxDepth, int current = 1)
    {
        if (current > maxDepth) return true;
        if (node is JsonObject obj)
        {
            foreach (var kv in obj)
                if (ExceedsDepth(kv.Value, maxDepth, current + 1)) return true;
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
                if (ExceedsDepth(item, maxDepth, current + 1)) return true;
        }
        return false;
    }
}
