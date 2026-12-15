using System.Diagnostics;
using Flora.Audio;

namespace Flora.Speak;

/// 我的声音: records a reference sample from my microphone for cloud voice cloning, as a 24 kHz
/// 16-bit mono WAV, stopping by itself at 30 seconds (the Mac version of VoiceSampleRecorder).
public sealed class MacVoiceSampleRecorder(Func<string?> pickMicId) : IDisposable
{
    public const int SampleRate = 24000;
    public const double MinSeconds = 3.0;
    public const double MaxSeconds = 30.0;
    private const int InRate = 16000;
    private const int MaxIn = (int)(MaxSeconds * InRate);
    private static readonly long NotifyIntervalTicks = (long)(Stopwatch.Frequency * 0.2);

    private readonly object gate = new();
    private readonly List<float> samples = [];
    private MacMicSource? mic;
    private bool recording;
    private long lastNotify;

    public bool IsRecording { get { lock (gate) return recording; } }
    public double ElapsedSeconds { get { lock (gate) return samples.Count / (double)InRate; } }

    public event Action<double>? ElapsedChanged;
    public event Action? AutoStopped;
    public event Action<string>? Failed;

    public void Start()
    {
        lock (gate)
        {
            if (recording) return;
            samples.Clear();
            recording = true;
        }
        var source = new MacMicSource(pickMicId());
        source.Samples += OnSamples;
        source.Failed += m =>
        {
            lock (gate) recording = false;
            Failed?.Invoke(m);
        };
        mic = source;
        try { source.Start(); }
        catch (Exception e)
        {
            lock (gate) recording = false;
            Failed?.Invoke(e.Message);
        }
    }

    private void OnSamples(float[] s)
    {
        double elapsed;
        bool full;
        lock (gate)
        {
            if (!recording) return;
            var room = MaxIn - samples.Count;
            samples.AddRange(room >= s.Length ? s : s.AsSpan(0, Math.Max(0, room)).ToArray());
            elapsed = samples.Count / (double)InRate;
            full = samples.Count >= MaxIn;
            if (full) recording = false;
        }
        var now = Stopwatch.GetTimestamp();
        if (full || now - lastNotify >= NotifyIntervalTicks)
        {
            lastNotify = now;
            ElapsedChanged?.Invoke(elapsed);
        }
        if (full) AutoStopped?.Invoke();
    }

    /// Stops, and the sample as a WAV with its length in seconds.
    public (byte[] WavBytes, double Seconds) StopAndBuildWav()
    {
        float[] data;
        lock (gate)
        {
            recording = false;
            data = samples.ToArray();
        }
        mic?.Dispose();
        mic = null;
        // 16 kHz from the microphone, 24 kHz for the voice services: linear interpolation.
        var outLength = (int)((long)data.Length * SampleRate / InRate);
        var pcm = new byte[outLength * 2];
        for (var i = 0; i < outLength; i++)
        {
            var pos = i * (double)InRate / SampleRate;
            var a = (int)pos;
            var b = Math.Min(a + 1, data.Length - 1);
            var v = data[a] + (data[b] - data[a]) * (float)(pos - a);
            var x = (short)Math.Clamp(v * 32767f, short.MinValue, short.MaxValue);
            pcm[2 * i] = (byte)x;
            pcm[2 * i + 1] = (byte)(x >> 8);
        }
        return (Wav.Build(pcm, SampleRate), data.Length / (double)InRate);
    }

    public void Dispose()
    {
        lock (gate) recording = false;
        mic?.Dispose();
        mic = null;
    }
}
