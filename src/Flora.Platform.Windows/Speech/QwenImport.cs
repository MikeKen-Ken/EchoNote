using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Flora.Localization;

namespace Flora.Speech;

public sealed class GpuBusyException(string message) : InvalidOperationException(message);

/// Private CUDA worker with bounded 3-minute idle reuse for the same verified installation.
/// No endpoint, model switch, or transcript cache.
public static class QwenImport
{
    private static readonly SemaphoreSlim Slot = new(1, 1);

    public static bool IsAvailable()
    {
        try { _ = QwenInstallation.Discover(); return true; }
        catch (InvalidOperationException) { return false; }
    }

    public static async Task<Session> Recognize(string file, ModelStore models, IProgress<double>? progress,
        CancellationToken token, string? saveAudioWavPath = null, Action<string>? stage = null,
        bool distinguishVoices = false, Action? speakersUnavailable = null,
        Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? fix = null,
        string? glossaryContext = null)
    {
        if (!await Slot.WaitAsync(0, token).ConfigureAwait(false))
            throw new GpuBusyException(L.T("已有 Qwen 转写任务，请稍后再试。"));
        try
        {
            var installation = QwenInstallation.Discover();
            stage?.Invoke("正在校验微信本地模型…");
            try
            {
                await installation.VerifyAsync(token).ConfigureAwait(false);
            }
            catch
            {
                QwenWorkerPool.Shared.EvictIdle();
                throw;
            }
            if (!models.IsVadReady)
            {
                stage?.Invoke("正在下载语音分段组件（约 1.8 MB）…");
                await models.EnsureVadAsync(ct: token).ConfigureAwait(false);
            }
            if (distinguishVoices)
            {
                stage?.Invoke("正在准备发言人模型…");
                distinguishVoices = await PrepareVoices(models, token).ConfigureAwait(false);
                if (!distinguishVoices) speakersUnavailable?.Invoke();
            }
            using var lease = await QwenWorkerPool.Shared.AcquireAsync(installation, token, stage).ConfigureAwait(false);
            lease.Fix = fix;
            lease.Context = glossaryContext;
            stage?.Invoke("正在使用本机 GPU 转写…");
            try
            {
                var session = await WindowsMediaImport.Recognize(file, lease, models, distinguishVoices, progress, token, saveAudioWavPath)
                    .ConfigureAwait(false);
                lease.MarkReusable();
                return session;
            }
            catch
            {
                lease.Invalidate();
                throw;
            }
        }
        finally { Slot.Release(); }
    }

    internal static async Task<bool> PrepareVoices(ModelStore models, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await models.EnsureSpeakerAsync(limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            Log.Debug($"Qwen speaker model unavailable ({e.GetType().Name})");
            return false;
        }
    }
}

internal interface IQwenWorker : ISpeechRecognizer
{
    bool IsAlive { get; }
    bool IsFaulted { get; }
    void MarkFaulted();
    Recognized Recognize(float[] samples, CancellationToken callToken);
    void Dispose(int gracefulWaitMs);
    string? Context { get => null; set { } }
    IReadOnlyList<Recognized> RecognizeBatch(IReadOnlyList<float[]> chunks, string language, CancellationToken callToken)
    {
        var results = new Recognized[chunks.Count];
        for (var i = 0; i < chunks.Count; i++)
            results[i] = Recognize(chunks[i], callToken);
        return results;
    }
}

/// Single-instance resident pool for the private Qwen3-ASR Python worker. Reuses the warm GPU
/// process for the same installation within 3 minutes and immediately terminates on cancellation,
/// worker faults/exit/timeout, installation switch, GpuBusyException, or process exit.
internal sealed class QwenWorkerPool
{
    internal static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(3);
    internal static readonly QwenWorkerPool Shared = CreateShared();

    private readonly object gate = new();
    private readonly CancellationTokenSource shutdownCts = new();
    private readonly TimeSpan idleTimeout;
    private readonly Func<QwenInstallation, CancellationToken, Task<IQwenWorker>> factory;
    private IQwenWorker? idleWorker;
    private string? idleKey;
    private IQwenWorker? activeWorker;
    private Timer? idleTimer;
    private long idleGeneration;
    private bool shuttingDown;

    private static QwenWorkerPool CreateShared()
    {
        var pool = new QwenWorkerPool(
            DefaultIdleTimeout,
            static async (inst, ct) => await QwenWorker.StartAsync(inst, ct).ConfigureAwait(false));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => pool.Shutdown(gracefulWaitMs: 400);
        return pool;
    }

    internal QwenWorkerPool(TimeSpan idleTimeout, Func<QwenInstallation, CancellationToken, Task<IQwenWorker>> factory)
    {
        this.idleTimeout = idleTimeout;
        this.factory = factory;
    }

    internal static string KeyOf(QwenInstallation installation) =>
        Path.GetFullPath(installation.Python) + "\0" + Path.GetFullPath(installation.Weights);

    internal bool HasIdleWorker
    {
        get { lock (gate) return idleWorker != null; }
    }

    internal async Task<Lease> AcquireAsync(QwenInstallation installation, CancellationToken token, Action<string>? stage = null)
    {
        token.ThrowIfCancellationRequested();
        var key = KeyOf(installation);
        IQwenWorker? reused = null;
        IQwenWorker? stale = null;
        CancellationToken shutdownToken;
        lock (gate)
        {
            if (shuttingDown) throw new ObjectDisposedException(nameof(QwenWorkerPool));
            shutdownToken = shutdownCts.Token;
            CancelTimerLocked();
            if (idleWorker != null)
            {
                if (string.Equals(idleKey, key, StringComparison.OrdinalIgnoreCase) && idleWorker.IsAlive)
                {
                    reused = idleWorker;
                    activeWorker = reused;
                }
                else
                {
                    stale = idleWorker;
                }
                idleWorker = null;
                idleKey = null;
            }
        }
        stale?.Dispose();
        if (reused != null)
        {
            Log.Debug("qwen: reusing warm worker process");
            return new Lease(this, key, reused, token);
        }

        stage?.Invoke("正在加载 Qwen3-ASR 到显卡，首次启动可能需要几十秒…");
        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(token, shutdownToken);
        var created = await factory(installation, startCts.Token).ConfigureAwait(false);
        var discard = false;
        lock (gate)
        {
            if (shuttingDown || token.IsCancellationRequested || !created.IsAlive)
                discard = true;
            else
                activeWorker = created;
        }
        if (discard)
        {
            created.MarkFaulted();
            created.Dispose();
            token.ThrowIfCancellationRequested();
            if (shutdownToken.IsCancellationRequested) throw new ObjectDisposedException(nameof(QwenWorkerPool));
            throw new InvalidOperationException(L.T("本地 Qwen 转写失败，未切换到其他模型。"));
        }
        return new Lease(this, key, created, token);
    }

    private void Release(string key, IQwenWorker worker, bool reusable, CancellationToken token)
    {
        IQwenWorker? toDispose = null;
        var keep = reusable && !token.IsCancellationRequested && !worker.IsFaulted && worker.IsAlive;
        worker.Fix = null;
        worker.Context = null;
        lock (gate)
        {
            if (ReferenceEquals(activeWorker, worker)) activeWorker = null;
            if (!keep || shuttingDown)
            {
                toDispose = worker;
            }
            else
            {
                toDispose = idleWorker;
                idleWorker = worker;
                idleKey = key;
                ArmTimerLocked();
            }
        }
        if (toDispose != null)
        {
            if (!keep) toDispose.MarkFaulted();
            toDispose.Dispose();
        }
    }

    private void ArmTimerLocked()
    {
        CancelTimerLocked();
        var gen = ++idleGeneration;
        if (idleTimeout <= TimeSpan.Zero)
        {
            var expired = idleWorker;
            idleWorker = null;
            idleKey = null;
            if (expired != null) _ = Task.Run(() => expired.Dispose());
            return;
        }
        idleTimer = new Timer(_ => OnIdleTimeout(gen), null, idleTimeout, Timeout.InfiniteTimeSpan);
    }

    private void CancelTimerLocked()
    {
        idleGeneration++;
        if (idleTimer != null)
        {
            try { idleTimer.Dispose(); } catch { }
            idleTimer = null;
        }
    }

    private void OnIdleTimeout(long expectedGen)
    {
        IQwenWorker? toDispose = null;
        lock (gate)
        {
            if (expectedGen != idleGeneration) return;
            CancelTimerLocked();
            toDispose = idleWorker;
            idleWorker = null;
            idleKey = null;
        }
        if (toDispose != null)
        {
            Log.Debug("qwen: releasing idle worker after timeout");
            toDispose.Dispose();
        }
    }

    internal void Shutdown(int gracefulWaitMs = 1500)
    {
        IQwenWorker? idle;
        IQwenWorker? active;
        lock (gate)
        {
            shuttingDown = true;
            CancelTimerLocked();
            idle = idleWorker;
            idleWorker = null;
            idleKey = null;
            active = activeWorker;
            activeWorker = null;
        }
        try { shutdownCts.Cancel(); } catch (ObjectDisposedException) { }
        idle?.Dispose(gracefulWaitMs);
        if (active != null && !ReferenceEquals(active, idle))
        {
            active.MarkFaulted();
            active.Dispose(gracefulWaitMs);
        }
    }

    internal void EvictIdle()
    {
        IQwenWorker? idle;
        lock (gate)
        {
            CancelTimerLocked();
            idle = idleWorker;
            idleWorker = null;
            idleKey = null;
        }
        idle?.Dispose();
    }

    internal sealed class Lease(QwenWorkerPool pool, string key, IQwenWorker worker, CancellationToken token) : IBatchSpeechRecognizer
    {
        private int released;
        private bool reusable;

        public AsrModel Model => worker.Model;
        public bool IsRemote => worker.IsRemote;
        public int PreferredBatchSize => QwenWorker.DefaultBatchSize;
        public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }
        public string? Context { get; set; }

        internal void MarkReusable() => reusable = true;

        internal void Invalidate()
        {
            reusable = false;
            worker.MarkFaulted();
        }

        public Recognized Recognize(float[] samples)
        {
            try
            {
                worker.Fix = Fix;
                worker.Context = Context;
                return worker.Recognize(samples, token);
            }
            catch
            {
                Invalidate();
                throw;
            }
        }

        public IReadOnlyList<Recognized> RecognizeBatch(IReadOnlyList<float[]> chunks, string language = "auto", CancellationToken ct = default)
        {
            if (chunks.Count == 0) return [];
            using var linked = ct.CanBeCanceled && token.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(token, ct)
                : null;
            var callToken = linked?.Token ?? (ct.CanBeCanceled ? ct : token);
            try
            {
                worker.Fix = Fix;
                worker.Context = Context;
                return worker.RecognizeBatch(chunks, language, callToken);
            }
            catch
            {
                Invalidate();
                throw;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            pool.Release(key, worker, reusable, token);
        }
    }
}

internal sealed class QwenWorker : IQwenWorker
{
    internal const int MinBatchSize = 8;
    internal const int DefaultBatchSize = 12;
    internal const int MaxBatchSize = 16;
    internal const int MaxContextChars = 600;
    private const int MaxBatchResponseLength = 1024 * 1024;

    public AsrModel Model => AsrModel.Qwen3Import;
    public bool IsRemote => false;
    public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }
    public string? Context { get; set; }
    public int BatchSize { get; set; } = DefaultBatchSize;

    private readonly Process? process;
    private readonly TextWriter input;
    private readonly TextReader output;
    private readonly Action? onKill;
    private readonly Func<bool>? customIsAlive;
    private readonly CancellationToken defaultCancellation;
    private int sequence;
    private int faulted;
    private int disposed;

    internal QwenWorker(Process process, CancellationToken token)
    {
        this.process = process;
        input = process.StandardInput;
        output = process.StandardOutput;
        defaultCancellation = token;
    }

    internal QwenWorker(TextWriter input, TextReader output, CancellationToken token, Action? onKill = null, Func<bool>? isAlive = null)
    {
        this.input = input ?? throw new ArgumentNullException(nameof(input));
        this.output = output ?? throw new ArgumentNullException(nameof(output));
        this.onKill = onKill;
        customIsAlive = isAlive;
        defaultCancellation = token;
    }

    public bool IsFaulted => Volatile.Read(ref faulted) != 0;

    public bool IsAlive
    {
        get
        {
            if (Volatile.Read(ref disposed) != 0 || Volatile.Read(ref faulted) != 0) return false;
            if (customIsAlive != null) return customIsAlive();
            if (process == null) return true;
            try { return !process.HasExited; }
            catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { return false; }
        }
    }

    public void MarkFaulted() => Interlocked.Exchange(ref faulted, 1);

    internal static ProcessStartInfo StartInfo(QwenInstallation installation)
    {
        using var script = typeof(QwenWorker).Assembly.GetManifestResourceStream("Flora.QwenWorker.py")!;
        using var reader = new StreamReader(script);
        var info = new ProcessStartInfo(installation.Python)
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Environment.SystemDirectory
        };
        foreach (var arg in new[] { "-I", "-B", "-u", "-X", "utf8", "-c", reader.ReadToEnd(), installation.Weights })
            info.ArgumentList.Add(arg);
        // Keep API keys, user site packages, and exporter-specific switches out of the worker.
        info.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "SystemDrive", "COMSPEC", "PATH", "PATHEXT",
            "USERNAME", "USERPROFILE", "HOME", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP", "PROGRAMDATA", "ProgramFiles",
            "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "CUDA_PATH" })
            if (Environment.GetEnvironmentVariable(key) is { } value) info.Environment[key] = value;
        info.Environment["HF_HOME"] = Path.Combine(Paths.Local, "qwen", "hf");
        info.Environment["TORCHINDUCTOR_CACHE_DIR"] = Path.Combine(Paths.Local, "qwen", "inductor");
        info.Environment["TORCH_HOME"] = Path.Combine(Paths.Local, "qwen", "torch");
        info.Environment["HF_HUB_OFFLINE"] = "1";
        info.Environment["TRANSFORMERS_OFFLINE"] = "1";
        info.Environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
        info.Environment["TOKENIZERS_PARALLELISM"] = "false";
        info.Environment["TQDM_DISABLE"] = "1";
        return info;
    }

    internal static async Task<QwenWorker> StartAsync(QwenInstallation installation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Process process;
        try { process = Process.Start(StartInfo(installation)) ?? throw Failure(); }
        catch (System.ComponentModel.Win32Exception) { throw Failure(); }
        var worker = new QwenWorker(process, token);
        try
        {
            _ = DrainStderrAsync(process.StandardError.BaseStream);
            await worker.Exchange(null, 0, token).ConfigureAwait(false);
            return worker;
        }
        catch
        {
            worker.MarkFaulted();
            worker.Dispose();
            throw;
        }
    }

    private static async Task DrainStderrAsync(Stream stderr)
    {
        try { await stderr.CopyToAsync(Stream.Null).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
    }

    private static InvalidOperationException Failure(string? kind = null) => kind == "memory"
        ? new GpuBusyException(L.T("显存不足，请等其他 GPU 任务结束后重试。")) : new InvalidOperationException(kind switch
    {
        "cuda" => L.T("未检测到支持此模型的 CUDA 显卡。"),
        "timeout" => L.T("本地转写超时，已停止任务。"),
        _ => L.T("本地 Qwen 转写失败，未切换到其他模型。")
    });

    internal static string NormalizeContext(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var clean = string.Concat(raw.Trim().Select(c => char.IsControl(c) ? ' ' : c)).Trim();
        return clean.Length <= MaxContextChars ? clean : clean[..MaxContextChars].TrimEnd();
    }

    internal static Recognized ApplyFix(Recognized raw, Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? fix)
    {
        if (fix == null || string.IsNullOrEmpty(raw.Text)) return raw;
        var text = raw.Text;
        IReadOnlyList<TermFix>? fixes = null;
        try { (text, fixes) = fix(text); }
        catch (Exception e) { Log.Debug($"glossary: fix failed ({e.GetType().Name})"); }
        return new Recognized(text, raw.Lang, raw.Tokens, raw.Times, fixes is { Count: > 0 } ? fixes : null);
    }

    private static string MapLanguage(string? tag, string text)
    {
        var code = tag switch
        {
            "Chinese" => "zh", "Cantonese" => "yue",
            _ => Languages.WhisperSource.FirstOrDefault(lang =>
                Languages.EnglishName(lang.Code).Equals(tag, StringComparison.OrdinalIgnoreCase))?.Code
        };
        return Languages.FromRecognizer(code, text, multilingual: true);
    }

    internal static Recognized Decode(string? line, int expected)
    {
        if (string.IsNullOrEmpty(line) || line.Length > 65536) throw Failure();
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Failure();
            if (root.TryGetProperty("error", out var error))
                throw Failure(error.ValueKind == JsonValueKind.String ? ReadString(error) : null);
            if (expected == 0 && root.TryGetProperty("ready", out var ready) && ready.ValueKind == JsonValueKind.True)
                return new("", "");
            if (expected <= 0 || !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number
                || !id.TryGetInt32(out int actual)
                || expected != actual || !root.TryGetProperty("text", out var result)
                || result.ValueKind != JsonValueKind.String) throw Failure();
            string text = ReadString(result).Trim();
            string? tag = root.TryGetProperty("language", out var language) ? ReadString(language) : null;
            return new(text, MapLanguage(tag, text));
        }
        catch (JsonException) { throw Failure(); }
    }

    internal static IReadOnlyList<Recognized> DecodeBatch(string? line, int expectedId, int expectedCount)
    {
        if (string.IsNullOrEmpty(line) || line.Length > MaxBatchResponseLength) throw Failure();
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Failure();
            if (root.TryGetProperty("error", out var error))
                throw Failure(error.ValueKind == JsonValueKind.String ? ReadString(error) : null);
            if (expectedId <= 0 || !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number
                || !id.TryGetInt32(out int actual) || expectedId != actual)
                throw Failure();
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array
                || items.GetArrayLength() != expectedCount)
                throw Failure();

            var list = new Recognized[expectedCount];
            var idx = 0;
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("text", out var result)
                    || result.ValueKind != JsonValueKind.String)
                    throw Failure();
                string text = ReadString(result).Trim();
                string? tag = item.TryGetProperty("language", out var language) && language.ValueKind != JsonValueKind.Null
                    ? ReadString(language)
                    : null;
                list[idx++] = new Recognized(text, MapLanguage(tag, text));
            }
            return list;
        }
        catch (JsonException) { throw Failure(); }
    }

    private static string ReadString(JsonElement value)
    {
        try { return value.GetString() ?? ""; }
        catch (InvalidOperationException) { throw Failure(); }
    }

    private async Task<string?> ExchangeRawAsync(string? payload, int expected, CancellationToken callToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(callToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(expected == 0 ? 180 : 300));
        using var registration = deadline.Token.Register(() =>
        {
            MarkFaulted();
            _ = Task.Run(Kill);
        });
        try
        {
            if (payload != null)
            {
                await input.WriteLineAsync(payload.AsMemory(), deadline.Token).ConfigureAwait(false);
                await input.FlushAsync(deadline.Token).ConfigureAwait(false);
            }
            string? response = await output.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return response;
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            MarkFaulted();
            Kill();
            callToken.ThrowIfCancellationRequested();
            throw Failure("timeout");
        }
        catch (IOException)
        {
            MarkFaulted();
            Kill();
            throw Failure();
        }
        catch
        {
            MarkFaulted();
            throw;
        }
    }

    private async Task<Recognized> Exchange(string? payload, int expected, CancellationToken callToken)
    {
        var response = await ExchangeRawAsync(payload, expected, callToken).ConfigureAwait(false);
        return Decode(response, expected);
    }

    private async Task<IReadOnlyList<Recognized>> ExchangeBatchAsync(string payload, int expectedId, int expectedCount, CancellationToken callToken)
    {
        var response = await ExchangeRawAsync(payload, expectedId, callToken).ConfigureAwait(false);
        return DecodeBatch(response, expectedId, expectedCount);
    }

    public Recognized Recognize(float[] samples) => Recognize(samples, defaultCancellation);

    public Recognized Recognize(float[] samples, CancellationToken callToken)
    {
        if (callToken.IsCancellationRequested)
        {
            MarkFaulted();
            Kill();
            callToken.ThrowIfCancellationRequested();
        }
        int id = ++sequence;
        var context = NormalizeContext(Context);
        var audio = Convert.ToBase64String(MemoryMarshal.AsBytes(samples.AsSpan()));
        var request = string.IsNullOrEmpty(context)
            ? JsonSerializer.Serialize(new { id, audio })
            : JsonSerializer.Serialize(new { id, audio, context });
        var raw = Exchange(request, id, callToken).GetAwaiter().GetResult();
        return ApplyFix(raw, Fix);
    }

    public IReadOnlyList<Recognized> RecognizeBatch(IReadOnlyList<float[]> chunks, string language, CancellationToken callToken)
    {
        if (chunks.Count == 0) return [];
        if (callToken.IsCancellationRequested)
        {
            MarkFaulted();
            Kill();
            callToken.ThrowIfCancellationRequested();
        }

        var batchSize = Math.Clamp(BatchSize, MinBatchSize, MaxBatchSize);
        var context = NormalizeContext(Context);
        var langParam = string.IsNullOrWhiteSpace(language) || language.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : language.Trim();

        var all = new Recognized[chunks.Count];
        for (var offset = 0; offset < chunks.Count; offset += batchSize)
        {
            var count = Math.Min(batchSize, chunks.Count - offset);
            var audios = new string[count];
            for (var i = 0; i < count; i++)
                audios[i] = Convert.ToBase64String(MemoryMarshal.AsBytes(chunks[offset + i].AsSpan()));

            int id = ++sequence;
            var request = JsonSerializer.Serialize(new
            {
                id,
                audios,
                context,
                language = langParam,
                batch_size = batchSize,
            });
            var decoded = ExchangeBatchAsync(request, id, count, callToken).GetAwaiter().GetResult();
            for (var i = 0; i < count; i++)
                all[offset + i] = ApplyFix(decoded[i], Fix);
        }
        return all;
    }

    private void Kill()
    {
        if (onKill != null)
        {
            try { onKill(); } catch { }
            return;
        }
        if (process == null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is AggregateException or System.ComponentModel.Win32Exception or InvalidOperationException or ObjectDisposedException)
        {
            // A child may exit during enumeration. Cancellation callbacks must never throw.
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception retry) when (retry is System.ComponentModel.Win32Exception or InvalidOperationException or ObjectDisposedException) { }
        }
    }

    public void Dispose() => Dispose(gracefulWaitMs: 1500);

    public void Dispose(int gracefulWaitMs)
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try
        {
            var forceKill = Volatile.Read(ref faulted) != 0;
            try { input.Close(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }

            if (process == null)
            {
                if (forceKill) Kill();
                return;
            }

            var exited = false;
            try { exited = process.HasExited; }
            catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { exited = true; }

            if (!exited)
            {
                if (forceKill)
                {
                    Kill();
                    try { process.WaitForExit(Math.Min(gracefulWaitMs, 1500)); }
                    catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { }
                }
                else if (gracefulWaitMs <= 0 || !process.WaitForExit(gracefulWaitMs))
                {
                    Kill();
                    try { process.WaitForExit(1500); }
                    catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { }
                }
            }
        }
        finally
        {
            try { process?.Dispose(); } catch { }
        }
    }
}
