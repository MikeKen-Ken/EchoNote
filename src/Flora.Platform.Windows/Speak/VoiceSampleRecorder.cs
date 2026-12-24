using System.Diagnostics;
using Flora.Audio;
using Flora.Localization;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Flora.Speak;

/// Records a clean 24 kHz 16-bit mono reference voice sample in memory from a real microphone
/// (excluding VB-CABLE virtual microphones) without leaving temporary audio files on disk.
public sealed class VoiceSampleRecorder : IDisposable
{
    public const int SampleRate = 24000;
    public const double MinSeconds = 3.0;
    public const double MaxSeconds = 30.0;

    private const int MaxSamples = (int)(MaxSeconds * SampleRate);
    private static readonly long NotifyIntervalTicks = (long)(Stopwatch.Frequency * 0.2);

    private readonly Func<string?> pickMicId;
    private readonly object gate = new();
    private readonly List<float> samples = [];

    private WasapiCapture? capture;
    private MMDevice? device;
    private long sessionId;
    private bool isRecording;
    private double elapsedSeconds;
    private long lastNotifyTicks;
    private bool disposed;

    public VoiceSampleRecorder(Func<string?> pickMicId)
    {
        this.pickMicId = pickMicId ?? (() => null);
    }

    public bool IsRecording
    {
        get { lock (gate) return isRecording; }
    }

    public double ElapsedSeconds
    {
        get { lock (gate) return elapsedSeconds; }
    }

    public event Action<double>? ElapsedChanged;
    public event Action? AutoStopped;
    public event Action<string>? Failed;

    public void Start()
    {
        lock (gate)
        {
            if (disposed || isRecording) return;
        }

        ReleaseCapture(waitForStop: true);

        MMDevice? selected = null;
        WasapiCapture? cap = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            selected = ResolveRealMic(enumerator, pickMicId());
            if (selected == null)
            {
                Log.Debug("voice-sample: no real microphone available");
                Failed?.Invoke(L.T("未找到可用的真实麦克风（已自动排除虚拟麦克风）"));
                return;
            }

            cap = new WasapiCapture(selected, true, 20);
            var format = cap.WaveFormat;
            var resampler = new Resampler(format.SampleRate, SampleRate);

            long activeSession;
            lock (gate)
            {
                if (disposed)
                {
                    cap.Dispose();
                    selected.Dispose();
                    return;
                }
                samples.Clear();
                elapsedSeconds = 0;
                lastNotifyTicks = Stopwatch.GetTimestamp();
                capture = cap;
                device = selected;
                activeSession = ++sessionId;
                isRecording = true;
            }

            Log.Debug($"voice-sample: recording {format.SampleRate} Hz {format.Channels} ch -> {SampleRate} Hz mono on {selected.FriendlyName}");

            cap.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded == 0) return;
                lock (gate)
                {
                    if (!isRecording || sessionId != activeSession || !ReferenceEquals(capture, cap)) return;
                }
                float[] resampled;
                try
                {
                    var mono = format.ToMonoFloat(e.Buffer, e.BytesRecorded);
                    resampled = resampler.Process(mono);
                }
                catch (Exception ex)
                {
                    Log.Debug($"voice-sample: resample failed {ex.GetType().Name}");
                    FailActiveRecording(L.T("麦克风音频格式不受支持：") + ex.Message, activeSession, cap);
                    return;
                }
                AppendResampled(resampled, expectedSession: activeSession, expectedCapture: cap);
            };

            cap.RecordingStopped += (_, e) =>
            {
                if (e.Exception == null) return;
                lock (gate)
                {
                    if (!isRecording || sessionId != activeSession || !ReferenceEquals(capture, cap)) return;
                }
                Log.Debug($"voice-sample: stopped unexpectedly {e.Exception.GetType().Name}");
                FailActiveRecording(L.T("麦克风录音中断：") + e.Exception.Message, activeSession, cap);
            };

            cap.StartRecording();
        }
        catch (Exception e)
        {
            WasapiCapture? capToDispose = cap;
            MMDevice? devToDispose = selected;
            lock (gate)
            {
                if (cap != null && ReferenceEquals(capture, cap))
                {
                    isRecording = false;
                    capture = null;
                    device = null;
                }
            }
            DisposeCaptureResources(capToDispose, devToDispose, waitForStop: true);
            Log.Debug($"voice-sample: start failed {e.GetType().Name}");
            Failed?.Invoke(L.T("无法打开麦克风：") + e.Message);
        }
    }

    public (byte[] WavBytes, double Seconds) StopAndBuildWav()
    {
        lock (gate) isRecording = false;
        ReleaseCapture(waitForStop: true);

        float[] data;
        double seconds;
        lock (gate)
        {
            data = samples.ToArray();
            seconds = data.Length / (double)SampleRate;
            elapsedSeconds = seconds;
        }

        var wav = WavEncoder.EncodePcm16Mono(data, SampleRate);
        return (wav, seconds);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            isRecording = false;
        }
        ReleaseCapture(waitForStop: true);
        lock (gate) samples.Clear();
    }

    internal long BeginSimulatedRecordingForTest(long startTicks = 0)
    {
        lock (gate)
        {
            samples.Clear();
            elapsedSeconds = 0;
            lastNotifyTicks = startTicks;
            isRecording = true;
            return ++sessionId;
        }
    }

    internal void AppendResampled(
        float[] resampled,
        long? nowTicks = null,
        long? expectedSession = null,
        WasapiCapture? expectedCapture = null)
    {
        if (resampled.Length == 0) return;

        var now = nowTicks ?? Stopwatch.GetTimestamp();
        double elapsed = 0;
        var notifyElapsed = false;
        var reachedMax = false;
        WasapiCapture? capToRelease = null;
        MMDevice? devToRelease = null;

        lock (gate)
        {
            if (!isRecording) return;
            if (expectedSession.HasValue && sessionId != expectedSession.Value) return;
            if (expectedCapture != null && !ReferenceEquals(capture, expectedCapture)) return;

            var remaining = MaxSamples - samples.Count;
            if (remaining > 0)
            {
                if (resampled.Length >= remaining)
                {
                    for (var i = 0; i < remaining; i++) samples.Add(resampled[i]);
                    reachedMax = true;
                    isRecording = false;
                }
                else
                {
                    samples.AddRange(resampled);
                }
            }
            else
            {
                reachedMax = true;
                isRecording = false;
            }

            if (reachedMax)
            {
                capToRelease = capture;
                devToRelease = device;
                capture = null;
                device = null;
            }

            elapsed = samples.Count / (double)SampleRate;
            elapsedSeconds = elapsed;

            if (reachedMax || (now - lastNotifyTicks) >= NotifyIntervalTicks)
            {
                notifyElapsed = true;
                lastNotifyTicks = now;
            }
        }

        // Never dispose WasapiCapture synchronously inside its own DataAvailable callback thread.
        if (reachedMax) DisposeCaptureResources(capToRelease, devToRelease, waitForStop: false);
        if (notifyElapsed) ElapsedChanged?.Invoke(elapsed);
        if (reachedMax) AutoStopped?.Invoke();
    }

    internal void FailActiveRecording(string message, long? expectedSession = null, WasapiCapture? expectedCapture = null)
    {
        WasapiCapture? capToRelease;
        MMDevice? devToRelease;
        lock (gate)
        {
            if (!isRecording) return;
            if (expectedSession.HasValue && sessionId != expectedSession.Value) return;
            if (expectedCapture != null && !ReferenceEquals(capture, expectedCapture)) return;
            isRecording = false;
            capToRelease = capture;
            devToRelease = device;
            capture = null;
            device = null;
        }
        DisposeCaptureResources(capToRelease, devToRelease, waitForStop: false);
        Failed?.Invoke(message);
    }

    private void ReleaseCapture(bool waitForStop)
    {
        WasapiCapture? cap;
        MMDevice? dev;
        lock (gate)
        {
            cap = capture;
            dev = device;
            capture = null;
            device = null;
        }
        DisposeCaptureResources(cap, dev, waitForStop);
    }

    private static void DisposeCaptureResources(WasapiCapture? cap, MMDevice? dev, bool waitForStop)
    {
        if (cap != null)
        {
            try { cap.StopRecording(); } catch { }
            if (waitForStop)
            {
                try { cap.Dispose(); } catch { }
            }
            else
            {
                _ = Task.Run(() =>
                {
                    try { cap.Dispose(); } catch { }
                    try { dev?.Dispose(); } catch { }
                });
                return;
            }
        }

        try { dev?.Dispose(); } catch { }
    }

    /// Picks a real active microphone: preferred id first, then default communications mic,
    /// then the first active non-cable mic. Never selects VB-Audio Virtual Cable endpoints,
    /// and disposes the endpoint collection plus every non-selected or virtual cable device.
    private static MMDevice? ResolveRealMic(MMDeviceEnumerator enumerator, string? preferredId)
    {
        string? defaultCommId = null;
        try
        {
            using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            if (!VirtualCable.IsCable(def.FriendlyName))
                defaultCommId = def.ID;
        }
        catch { }

        var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
        return SelectRealDevice(endpoints, d => d.ID, d => d.FriendlyName, preferredId, defaultCommId);
    }

    internal static T? SelectRealDevice<T>(
        IEnumerable<T> devices,
        Func<T, string> getId,
        Func<T, string> getName,
        string? preferredId,
        string? defaultCommId) where T : class, IDisposable
    {
        var activeMics = new List<T>();
        foreach (var d in devices)
        {
            if (VirtualCable.IsCable(getName(d)))
            {
                try { d.Dispose(); } catch { }
            }
            else
            {
                activeMics.Add(d);
            }
        }
        if (activeMics.Count == 0) return null;

        T? chosen = null;
        if (!string.IsNullOrWhiteSpace(preferredId))
            chosen = activeMics.FirstOrDefault(d => getId(d) == preferredId);

        if (chosen == null && !string.IsNullOrWhiteSpace(defaultCommId))
            chosen = activeMics.FirstOrDefault(d => getId(d) == defaultCommId);

        chosen ??= activeMics[0];
        foreach (var d in activeMics)
        {
            if (!ReferenceEquals(d, chosen))
            {
                try { d.Dispose(); } catch { }
            }
        }
        return chosen;
    }
}
