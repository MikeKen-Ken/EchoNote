using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Flora.Localization;

namespace Flora.Speech;

public sealed class GpuBusyException(string message) : InvalidOperationException(message);

/// One private CUDA worker per import. No endpoint, model switch, transcript cache or shared process.
public static class QwenImport
{
    private static readonly SemaphoreSlim Slot = new(1, 1);

    public static async Task<Session> Recognize(string file, ModelStore models, IProgress<double>? progress,
        CancellationToken token, string? saveAudioWavPath = null, Action<string>? stage = null,
        bool distinguishVoices = false, Action? speakersUnavailable = null)
    {
        if (!await Slot.WaitAsync(0, token).ConfigureAwait(false))
            throw new GpuBusyException(L.T("已有 Qwen 转写任务，请稍后再试。"));
        try
        {
            var installation = QwenInstallation.Discover();
            stage?.Invoke("正在校验微信本地模型…");
            await installation.VerifyAsync(token).ConfigureAwait(false);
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
            stage?.Invoke("正在加载 Qwen3-ASR 到显卡，首次启动可能需要几十秒…");
            using var worker = await QwenWorker.StartAsync(installation, token).ConfigureAwait(false);
            stage?.Invoke("正在使用本机 GPU 转写…");
            return await WindowsMediaImport.Recognize(file, worker, models, distinguishVoices, progress, token, saveAudioWavPath)
                .ConfigureAwait(false);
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

internal sealed class QwenWorker : ISpeechRecognizer
{
    public AsrModel Model => AsrModel.Qwen3Import;
    public bool IsRemote => false;
    public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }
    private readonly Process process;
    private readonly CancellationToken cancellation;
    private int sequence;

    internal QwenWorker(Process process, CancellationToken token)
    {
        this.process = process;
        cancellation = token;
    }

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
            await worker.Exchange(null, 0).ConfigureAwait(false);
            return worker;
        }
        catch
        {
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
            var code = tag switch
            {
                "Chinese" => "zh", "Cantonese" => "yue",
                _ => Languages.WhisperSource.FirstOrDefault(lang =>
                    Languages.EnglishName(lang.Code).Equals(tag, StringComparison.OrdinalIgnoreCase))?.Code
            };
            return new(text, Languages.FromRecognizer(code, text, multilingual: true));
        }
        catch (JsonException) { throw Failure(); }
    }

    private static string ReadString(JsonElement value)
    {
        try { return value.GetString() ?? ""; }
        catch (InvalidOperationException) { throw Failure(); }
    }

    private async Task<Recognized> Exchange(string? payload, int expected)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(expected == 0 ? 180 : 300));
        using var registration = deadline.Token.Register(() => _ = Task.Run(Kill));
        try
        {
            if (payload != null)
                await process.StandardInput.WriteLineAsync(payload.AsMemory(), deadline.Token).ConfigureAwait(false);
            string? response = await process.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return Decode(response, expected);
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            cancellation.ThrowIfCancellationRequested();
            throw Failure("timeout");
        }
        catch (IOException) { throw Failure(); }
    }

    public Recognized Recognize(float[] samples)
    {
        cancellation.ThrowIfCancellationRequested();
        int id = ++sequence;
        var request = JsonSerializer.Serialize(new { id, audio = Convert.ToBase64String(MemoryMarshal.AsBytes(samples.AsSpan())) });
        return Exchange(request, id).GetAwaiter().GetResult();
    }

    private void Kill()
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is AggregateException or System.ComponentModel.Win32Exception or InvalidOperationException or ObjectDisposedException)
        {
            // A child may exit during enumeration. Cancellation callbacks must never throw.
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception retry) when (retry is System.ComponentModel.Win32Exception or InvalidOperationException or ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        try
        {
            try { process.StandardInput.Close(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }

            var exited = false;
            try { exited = process.HasExited; }
            catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { exited = true; }

            if (!exited && !process.WaitForExit(1500))
            {
                Kill();
                try { process.WaitForExit(1500); }
                catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { }
            }
        }
        finally
        {
            try { process.Dispose(); } catch { }
        }
    }
}
