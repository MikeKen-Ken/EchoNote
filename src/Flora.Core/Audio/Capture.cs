using System.Buffers.Binary;
using System.Diagnostics;

namespace Flora.Audio;

/// Turns whatever WASAPI or Android AudioRecord hands us (usually 48 kHz or 44.1 kHz) into 16 kHz
/// mono float for VAD and speech recognition using a stateful polyphase Blackman-windowed sinc FIR
/// resampler (continuous across arbitrary chunk sizes, no chunk-boundary discontinuities or aliasing).
public sealed class Resampler
{
    private const int Phases = 64;
    private readonly int inputRate;
    private readonly int outputRate;
    private readonly int halfTaps;
    private readonly int taps;
    private readonly int histLen;
    private readonly float[][]? kernels;
    private readonly float[]? history;
    private float[]? work;
    // Exact rational sample position: logical input index = phaseNum / (double)outputRate.
    // Eliminates floating-point accumulation drift over long meetings and across arbitrary chunk sizes.
    private long phaseNum;

    public Resampler(int inputRate, int outputRate = 16000)
    {
        if (inputRate <= 0) throw new ArgumentOutOfRangeException(nameof(inputRate));
        if (outputRate <= 0) throw new ArgumentOutOfRangeException(nameof(outputRate));
        this.inputRate = inputRate;
        this.outputRate = outputRate;
        if (inputRate == outputRate) return;

        var step = (double)inputRate / outputRate;
        // Anti-aliasing cutoff at 90% of output Nyquist preserves English fricatives/consonants up to
        // ~7.2 kHz while attenuating fold-back aliasing above 8 kHz by >58 dB (Blackman window).
        var cutoff = step > 1.0 ? 0.90 / step : 1.0;
        halfTaps = step > 1.0 ? Math.Clamp((int)Math.Ceiling(6 * step), 6, 32) : 6;
        taps = halfTaps * 2;
        histLen = taps + 1;
        history = new float[histLen];
        kernels = BuildKernels(taps, halfTaps, cutoff);
    }

    private static float[][] BuildKernels(int taps, int halfTaps, double cutoff)
    {
        var table = new float[Phases][];
        var span = 2.0 * halfTaps;
        for (var p = 0; p < Phases; p++)
        {
            var frac = p / (double)Phases;
            var k = new float[taps];
            double norm = 0;
            for (var t = 0; t < taps; t++)
            {
                var x = halfTaps - 1 - t + frac;
                var u = (x + halfTaps) / span;
                var win = u <= 0 || u >= 1
                    ? 0.0
                    : 0.42 - 0.5 * Math.Cos(2.0 * Math.PI * u) + 0.08 * Math.Cos(4.0 * Math.PI * u);
                var pix = Math.PI * cutoff * x;
                var sinc = Math.Abs(pix) < 1e-9 ? 1.0 : Math.Sin(pix) / pix;
                var c = win * sinc;
                k[t] = (float)c;
                norm += c;
            }
            if (norm > 1e-9)
            {
                var inv = (float)(1.0 / norm);
                for (var t = 0; t < taps; t++) k[t] *= inv;
            }
            table[p] = k;
        }
        return table;
    }

    public float[] Process(float[] mono)
    {
        if (inputRate == outputRate || mono.Length == 0) return mono;
        var hist = history!;
        var table = kernels!;
        var total = histLen + mono.Length;
        if (work == null || work.Length < total) work = new float[total];
        Array.Copy(hist, 0, work, 0, histLen);
        Array.Copy(mono, 0, work, histLen, mono.Length);

        var limit = (long)mono.Length * outputRate;
        var cap = (int)((limit - phaseNum + inputRate - 1) / inputRate) + 1;
        if (cap < 0) cap = 0;
        var output = new float[cap];
        var outCount = 0;
        var baseOffset = halfTaps;

        while (phaseNum < limit)
        {
            var cInt = (int)(phaseNum / outputRate) + baseOffset;
            var rem = phaseNum % outputRate;
            var phase = (int)((rem * Phases + outputRate / 2) / outputRate);
            if (phase >= Phases)
            {
                phase = 0;
                cInt++;
            }
            var kernel = table[phase];
            var start = cInt - halfTaps + 1;
            float sum = 0;
            for (var t = 0; t < taps; t++)
                sum += work[start + t] * kernel[t];
            if (outCount == output.Length) Array.Resize(ref output, Math.Max(4, output.Length * 2));
            output[outCount++] = sum;
            phaseNum += inputRate;
        }
        phaseNum -= limit;

        if (mono.Length >= histLen)
            Array.Copy(mono, mono.Length - histLen, hist, 0, histLen);
        else
            Array.Copy(work, total - histLen, hist, 0, histLen);

        if (outCount == output.Length) return output;
        var trimmed = new float[outCount];
        Array.Copy(output, trimmed, outCount);
        return trimmed;
    }

    /// Converts interleaved little-endian 16/32-bit PCM or 32-bit IEEE float audio bytes to mono float samples.
    public static float[] ToMonoFloat(ReadOnlySpan<byte> buffer, int channels, int bitsPerSample, bool isFloat)
    {
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (isFloat && bitsPerSample == 32)
        {
            var frames = buffer.Length / 4 / channels;
            var mono = new float[frames];
            for (var f = 0; f < frames; f++)
            {
                float sum = 0;
                for (var c = 0; c < channels; c++)
                    sum += BinaryPrimitives.ReadSingleLittleEndian(buffer[((f * channels + c) * 4)..]);
                mono[f] = sum / channels;
            }
            return mono;
        }
        if (!isFloat && bitsPerSample == 16)
        {
            var frames = buffer.Length / 2 / channels;
            var mono = new float[frames];
            for (var f = 0; f < frames; f++)
            {
                float sum = 0;
                for (var c = 0; c < channels; c++)
                    sum += BinaryPrimitives.ReadInt16LittleEndian(buffer[((f * channels + c) * 2)..]) / 32768f;
                mono[f] = sum / channels;
            }
            return mono;
        }
        if (!isFloat && bitsPerSample == 32)
        {
            var frames = buffer.Length / 4 / channels;
            var mono = new float[frames];
            for (var f = 0; f < frames; f++)
            {
                float sum = 0;
                for (var c = 0; c < channels; c++)
                    sum += BinaryPrimitives.ReadInt32LittleEndian(buffer[((f * channels + c) * 4)..]) / 2147483648f;
                mono[f] = sum / channels;
            }
            return mono;
        }
        throw new NotSupportedException($"audio format {channels} ch {bitsPerSample}-bit {(isFloat ? "float" : "pcm")}");
    }
}

/// An audio source that delivers 16 kHz mono float chunks on its own thread.
public interface IAudioSource : IDisposable
{
    event Action<float[]>? Samples;
    event Action<string>? Failed;
    void Start();
    void Stop();
    /// A file read faster than real time may wait for the decoder; live audio never can.
    bool CanWait => false;
}

/// Optional endpoint audio context exposed by platform capture sources so echo suppression can
/// bypass text-LCS checks when headphones/headsets are active and calibrate max lag from render
/// endpoint latency when speakers are used.
public interface IAudioEchoContext
{
    bool IsHeadphoneOutput { get; }
    double RenderLatencySeconds { get; }
}

/// A finite audio source (such as a media file) that signals when decoding reaches the end.
public interface IFiniteAudioSource : IAudioSource
{
    event Action? Finished;
}

/// Both ends of a meeting: what the PC plays (the far side) and the microphone (me, or a room
/// round one mic). ListenEngine hears them as two channels, each recognized on its own, so two
/// people talking at once both land in the transcript. `MuteMic`: the microphone is silenced while
/// it returns true (my words while I hold the interpreting key become a 我 line of their own).
/// `MutePc`: PC loopback is silenced while it returns true (e.g. while speak-back monitoring plays
/// our own translated voice to local speakers/headphones, preventing self-echo as a new speaker).
/// Not a source to read samples from: Start/Stop only pass through.
public sealed class BothEnds(IAudioSource pc, IAudioSource? mic, Func<bool>? muteMic = null, Func<bool>? mutePc = null) : IAudioSource, IAudioEchoContext
{
    public IAudioSource Pc { get; } = pc;
    public IAudioSource? Mic { get; } = mic;
    public Func<bool>? MuteMic { get; } = muteMic;
    public Func<bool>? MutePc { get; } = mutePc;
    public bool IsHeadphoneOutput => (Pc as IAudioEchoContext)?.IsHeadphoneOutput ?? false;
    public double RenderLatencySeconds => (Pc as IAudioEchoContext)?.RenderLatencySeconds ?? 0.0;
#pragma warning disable CS0067 // the channels raise their own
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
#pragma warning restore CS0067
    public void Start() { Pc.Start(); Mic?.Start(); }
    public void Stop() { Pc.Stop(); Mic?.Stop(); }
    public void Dispose() { Pc.Dispose(); Mic?.Dispose(); }
}

/// A source that can be closed and opened again mid-meeting (the microphone button on the panel and
/// the subtitles). Closed, the device itself is let go, so Windows shows no microphone in use; put it
/// under a `SteadySource` and the gap is heard as silence, keeping the channel on the wall clock.
public sealed class SwitchableSource(Func<IAudioSource> open, bool on) : IAudioSource, IAudioEchoContext
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    private readonly object gate = new();
    private IAudioSource? inner;
    private bool started;

    public bool IsHeadphoneOutput
    {
        get { lock (gate) return (inner as IAudioEchoContext)?.IsHeadphoneOutput ?? false; }
    }

    public double RenderLatencySeconds
    {
        get { lock (gate) return (inner as IAudioEchoContext)?.RenderLatencySeconds ?? 0.0; }
    }

    public bool On
    {
        get { lock (gate) return on; }
        set
        {
            lock (gate)
            {
                if (on == value) return;
                on = value;
                if (started) { if (on) Open(); else Close(); }
            }
        }
    }

    public void Start()
    {
        lock (gate)
        {
            started = true;
            if (on) Open();
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            started = false;
            Close();
        }
    }

    public void Dispose() => Stop();

    private void Open()
    {
        if (inner != null) return;
        inner = open();
        inner.Samples += Forward;
        inner.Failed += Fail;
        inner.Start();
    }

    private void Close()
    {
        if (inner is not { } i) return;
        inner = null;
        i.Samples -= Forward;
        i.Failed -= Fail;
        try { i.Stop(); } catch { }
        try { i.Dispose(); } catch { }
    }

    private void Forward(float[] chunk) => Samples?.Invoke(chunk);
    private void Fail(string message) => Failed?.Invoke(message);
}

/// Keeps a source on the wall clock: WASAPI loopback sends nothing while nothing plays, so its
/// sample count would fall behind the microphone's (and a sentence cut off by a pause would never
/// see the quiet that ends it). Silence fills any gap longer than `Slack`, on arrival and from a
/// timer, so sample n is always about n / 16000 s after Start.
public sealed class SteadySource(IAudioSource inner, Func<double>? clock = null) : IAudioSource, IAudioEchoContext
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    public bool IsHeadphoneOutput => (inner as IAudioEchoContext)?.IsHeadphoneOutput ?? false;
    public double RenderLatencySeconds => (inner as IAudioEchoContext)?.RenderLatencySeconds ?? 0.0;
    private const int Rate = 16000;
    /// How far behind the clock the source may run before silence is put in (0.25 s).
    public const int Slack = Rate / 4;
    /// Maximum samples allocated in a single silence slice (1 s at 16 kHz = 64 KB).
    public const int SilenceChunkSize = Rate;
    /// Maximum silence emitted for a single jump before resetting the sample clock (e.g. after system sleep).
    public const long MaxCatchUpSamples = Rate * 10L;
    private readonly object gate = new();
    private readonly Stopwatch watch = new();
    private Timer? timer;
    private long sent;
    private bool stopped = true;

    private double Now => clock?.Invoke() ?? watch.Elapsed.TotalSeconds;

    public void Start()
    {
        lock (gate)
        {
            if (!stopped) return;
            stopped = false;
            watch.Restart();
            sent = 0;
        }
        inner.Samples += OnSamples;
        inner.Failed += OnFailed;
        inner.Start();
        lock (gate)
        {
            if (!stopped && clock == null)
                timer = new Timer(_ => Tick(), null, 100, 100);
        }
    }

    private void OnFailed(string m)
    {
        lock (gate)
        {
            if (stopped) return;
        }
        Failed?.Invoke(m);
    }

    private void OnSamples(float[] chunk)
    {
        lock (gate)
        {
            if (stopped) return;
            // The gap before this chunk arrived: the chunk itself ends now.
            Fill((long)(Now * Rate) - chunk.Length);
            if (stopped) return;
            sent += chunk.Length;
            Samples?.Invoke(chunk);
        }
    }

    /// Called from the timer (or a test): silence up to the clock when nothing came in.
    public void Tick()
    {
        lock (gate)
        {
            if (stopped) return;
            Fill((long)(Now * Rate) - Slack / 2);
        }
    }

    private void Fill(long upTo)
    {
        if (stopped) return;
        var gap = upTo - sent;
        if (gap <= Slack) return;

        long toEmit;
        if (gap > MaxCatchUpSamples)
        {
            // Extreme jump (e.g., OS sleep/resume): advance clock to avoid OOM/long stalls and emit bounded silence.
            sent = upTo;
            toEmit = MaxCatchUpSamples;
        }
        else
        {
            sent += gap;
            toEmit = gap;
        }

        while (toEmit > 0 && !stopped)
        {
            var slice = (int)Math.Min(toEmit, SilenceChunkSize);
            toEmit -= slice;
            Samples?.Invoke(new float[slice]);
        }
    }

    public void Stop()
    {
        Timer? t;
        lock (gate)
        {
            if (stopped) return;
            stopped = true;
            t = timer;
            timer = null;
        }
        t?.Dispose();
        inner.Samples -= OnSamples;
        inner.Failed -= OnFailed;
        inner.Stop();
    }

    public void Dispose()
    {
        Stop();
        inner.Samples -= OnSamples;
        inner.Failed -= OnFailed;
        inner.Dispose();
    }
}

/// Tells the microphone hearing the speakers from someone speaking in the room, by what was said:
/// the PC's audio over the same moment is recognized too, and an echo says the same words (a
/// room's reverb and a dull speaker blur the loudness curve, but not the words). Measured on
/// simulated rooms: loudness matching could not tell a reverberant echo from a voice in the room.
public static class EchoCheck
{
    /// Seconds the speakers' sound may take to reach the microphone (output latency plus the room).
    public const double MaxLag = 0.4;
    /// Maximum calibrated speaker-to-mic echo window when hardware render latency is elevated (e.g. Bluetooth/HDMI).
    public const double MaxDynamicLag = 1.2;

    /// Calibrates the speaker-to-mic echo window from the active render endpoint's stream latency.
    public static double CalibrateMaxLag(double renderLatencySeconds)
    {
        if (!double.IsFinite(renderLatencySeconds) || renderLatencySeconds <= 0)
            return MaxLag;
        return Math.Clamp(MaxLag + renderLatencySeconds, MaxLag, MaxDynamicLag);
    }

    public static bool ShouldBypass(IAudioSource? pcSource, Func<bool>? overrideBypass = null) =>
        overrideBypass?.Invoke() == true || (pcSource is IAudioEchoContext ctx && ctx.IsHeadphoneOutput);

    public static double CalibrateMaxLag(IAudioSource? pcSource, Func<double>? overrideLatency = null) =>
        CalibrateMaxLag(overrideLatency?.Invoke() ?? (pcSource is IAudioEchoContext ctx ? ctx.RenderLatencySeconds : 0.0));

    /// Replaces non-finite samples (NaN/Infinity) with silence so a bad decoder frame cannot poison VAD.
    internal static float[] SanitizeSamples(float[] chunk)
    {
        var dirty = false;
        for (var i = 0; i < chunk.Length; i++)
        {
            if (!float.IsFinite(chunk[i])) { dirty = true; break; }
        }
        if (!dirty) return chunk;
        var clean = new float[chunk.Length];
        for (var i = 0; i < chunk.Length; i++)
        {
            var v = chunk[i];
            clean[i] = float.IsFinite(v) ? Math.Clamp(v, -1f, 1f) : 0f;
        }
        return clean;
    }

    /// Reads `[from, to)` from a circular audio ring buffer.
    internal static float[] SliceRing(float[] history, long from, long to)
    {
        from = Math.Max(from, to - history.Length);
        var n = (int)Math.Max(0, to - from);
        var outp = new float[n];
        for (var i = 0; i < n; i++) outp[i] = history[(from + i) % history.Length];
        return outp;
    }
    /// Share of the microphone's words found, in order, in what the PC played, above which it is an echo.
    public const double Threshold = 0.6;

    /// How much of `heard` (the microphone's line) appears, in order, in `played` (the PC's words
    /// over the same moment): longest common subsequence over letters and digits, 0–1.
    public static double Overlap(string heard, string played)
    {
        var a = Letters(heard);
        var b = Letters(played);
        if (a.Length == 0 || b.Length == 0) return 0;
        return LcsLength(a, b) / (double)a.Length;
    }

    private static int LcsLength(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
                cur[j] = a[i - 1] == b[j - 1] ? prev[j - 1] + 1 : Math.Max(prev[j], cur[j - 1]);
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// Best LCS overlap ratio against any contiguous window of `played` sized near `heard`,
    /// preventing short user replies from being swallowed as scattered subsequences of a long PC utterance.
    private static double BestLocalWindowOverlap(string a, string b)
    {
        var winLen = Math.Clamp((int)Math.Ceiling(a.Length * 1.15), a.Length + 2, b.Length);
        if (winLen >= b.Length)
            return LcsLength(a, b) / (double)a.Length;

        var step = Math.Max(1, a.Length / 8);
        var best = 0;
        var lastStart = b.Length - winLen;
        for (var start = 0; start <= lastStart; start += step)
        {
            var hit = LcsLength(a, b.AsSpan(start, winLen));
            if (hit > best) best = hit;
            if (best == a.Length) return 1.0;
        }
        if (lastStart % step != 0)
        {
            var hit = LcsLength(a, b.AsSpan(lastStart, winLen));
            if (hit > best) best = hit;
        }
        return best / (double)a.Length;
    }

    /// A short line (under 8 letters) has few words to match, and an echo of it is often misheard:
    /// it needs less. Measured: my own short lines over a video matched at most 33 %.
    public const double ShortThreshold = 0.4;
    private const double LongPlayedThreshold = 0.75;

    public static bool IsEcho(string heard, string played)
    {
        var a = Letters(heard);
        var b = Letters(played);
        if (a.Length == 0 || b.Length == 0) return false;
        if (a.Length < 8)
            return LcsLength(a, b) / (double)a.Length >= ShortThreshold;
        if (b.Length > a.Length * 2)
            return BestLocalWindowOverlap(a, b) >= LongPlayedThreshold;
        return LcsLength(a, b) / (double)a.Length >= Threshold;
    }

    /// Whether anything was playing at all (peak 20 ms loudness).
    public static bool Playing(float[] played)
    {
        const int frame = 320;
        for (var i = 0; i + frame <= played.Length; i += frame)
        {
            double sum = 0;
            for (var j = 0; j < frame; j++) { var v = played[i + j]; sum += v * v; }
            if (Math.Sqrt(sum / frame) >= 0.01) return true;
        }
        return false;
    }

    private static string Letters(string s) =>
        new([.. s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
}
