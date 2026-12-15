using System.Runtime.Versioning;
using Android;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using AndroidX.Core.Content;
using Flora.Audio;
using Flora.Localization;
using Flora.Speech;

namespace Flora.App.Platform;

/// Captures microphone audio on a dedicated thread, preferring wideband 48 kHz AudioSource.Mic
/// resampled to 16 kHz mono PCM (matching Windows capture and avoiding OEM close-talk far-field
/// noise gating on VOICE_RECOGNITION), and reports system silence transitions (API 29+).
public sealed class AndroidMicSource : IAudioSource
{
    private const int OutputSampleRate = Recognizer.SampleRate;
    private const int PreferredCaptureRate = 48000;
    private const int ChunkMs = 40;
    private const int BytesPerSample = sizeof(short);
    private const int LevelLogSamples = OutputSampleRate * 10;

    private static readonly (AudioSource Source, int SampleRate)[] CaptureCandidates =
    [
        (AudioSource.Mic, PreferredCaptureRate),
        (AudioSource.Mic, OutputSampleRate),
        (AudioSource.Camcorder, PreferredCaptureRate),
        (AudioSource.Camcorder, OutputSampleRate),
        (AudioSource.VoiceRecognition, OutputSampleRate),
    ];

    // Android emulator's ranchu/tinyalsa virtual audio HAL throws I/O errors and inserts silence at 48 kHz;
    // prefer native 16 kHz there while keeping 48 kHz wideband capture on real phones.
    private static readonly (AudioSource Source, int SampleRate)[] EmulatorCaptureCandidates =
    [
        (AudioSource.Mic, OutputSampleRate),
        (AudioSource.VoiceRecognition, OutputSampleRate),
        (AudioSource.Mic, PreferredCaptureRate),
    ];

    private static bool IsEmulator()
    {
        var hw = Build.Hardware ?? "";
        var product = Build.Product ?? "";
        var model = Build.Model ?? "";
        return hw.Contains("ranchu", StringComparison.OrdinalIgnoreCase)
            || hw.Contains("goldfish", StringComparison.OrdinalIgnoreCase)
            || product.Contains("sdk_gphone", StringComparison.OrdinalIgnoreCase)
            || model.Contains("Emulator", StringComparison.OrdinalIgnoreCase);
    }

    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    public event Action<bool>? SilencedChanged;

    private readonly Context appContext;
    private readonly object stateGate = new();
    private readonly object lifecycleGate = new();

    private AudioRecord? record;
    private AudioManager? audioManager;
    private AudioManager.AudioRecordingCallback? recordingCallback;
    private Thread? captureThread;
    private volatile bool running;
    private volatile bool disposed;
    private volatile bool muted;
    private bool lastSilenced;

    /// Software mute gate: outputs zeroed PCM while keeping AudioRecord alive so Android 14+
    /// foreground microphone permissions are never revoked mid-meeting.
    public bool IsMuted
    {
        get => muted;
        set => muted = value;
    }

    public AndroidMicSource(Context? context = null)
    {
        appContext = context?.ApplicationContext
            ?? context
            ?? global::Android.App.Application.Context;
    }

    public void Start()
    {
        lock (lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (running) return;

            if (ContextCompat.CheckSelfPermission(appContext, Manifest.Permission.RecordAudio) != Permission.Granted)
            {
                Log.Debug("mic: RECORD_AUDIO permission not granted");
                Failed?.Invoke(L.T("无法打开麦克风：") + "RECORD_AUDIO permission not granted");
                return;
            }

            AudioRecord? created = null;
            var captureRate = OutputSampleRate;
            var candidates = IsEmulator() ? EmulatorCaptureCandidates : CaptureCandidates;
            foreach (var (source, rate) in candidates)
            {
                created = TryCreateAudioRecord(source, rate);
                if (created != null)
                {
                    captureRate = rate;
                    break;
                }
            }

            if (created == null)
            {
                Failed?.Invoke(L.T("无法打开麦克风：") + "AudioRecord initialization failed");
                return;
            }

            try
            {
                created.StartRecording();
                if (created.RecordingState != RecordState.Recording)
                {
                    throw new InvalidOperationException($"Unexpected AudioRecord state: {created.RecordingState}");
                }
            }
            catch (Exception e)
            {
                Log.Debug($"mic: StartRecording failed ({e.GetType().Name}: {e.Message})");
                ReleaseAudioRecord(created);
                Failed?.Invoke(L.T("无法打开麦克风：") + e.Message);
                return;
            }

            var sessionId = created.AudioSessionId;
            AudioManager? am = null;
            AudioManager.AudioRecordingCallback? cb = null;
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                am = appContext.GetSystemService(Context.AudioService) as AudioManager;
                if (am != null)
                {
                    cb = new RecordingCallback(this, sessionId);
                    am.RegisterAudioRecordingCallback(cb, new Handler(Looper.MainLooper!));
                }
            }

            lock (stateGate)
            {
                record = created;
                audioManager = am;
                recordingCallback = cb;
                lastSilenced = false;
                running = true;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(29) && am != null)
            {
                UpdateSilencedFromConfigs(am.ActiveRecordingConfigurations, sessionId);
            }

            var thread = new Thread(() => CaptureLoop(created, captureRate))
            {
                IsBackground = true,
                Name = "flora-mic",
                Priority = System.Threading.ThreadPriority.AboveNormal
            };
            lock (stateGate)
            {
                captureThread = thread;
            }
            thread.Start();
        }
    }

    public void Stop() => StopCore(disposing: false);

    public void Dispose()
    {
        disposed = true;
        StopCore(disposing: true);
    }

    private void StopCore(bool disposing)
    {
        AudioRecord? rec;
        AudioManager? am;
        AudioManager.AudioRecordingCallback? cb;
        Thread? thread;
        bool wasSilenced;

        lock (lifecycleGate)
        {
            lock (stateGate)
            {
                if (!running && record == null && recordingCallback == null && captureThread == null)
                {
                    return;
                }

                running = false;
                rec = record;
                record = null;
                am = audioManager;
                audioManager = null;
                cb = recordingCallback;
                recordingCallback = null;
                thread = captureThread;
                captureThread = null;
                wasSilenced = lastSilenced;
                lastSilenced = false;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(29) && am != null && cb != null)
            {
                try { am.UnregisterAudioRecordingCallback(cb); } catch { }
                var callbackToDispose = cb;
                if (Looper.MainLooper is { } mainLooper)
                {
                    new Handler(mainLooper).Post(() =>
                    {
                        try { callbackToDispose.Dispose(); } catch { }
                    });
                }
                else
                {
                    try { callbackToDispose.Dispose(); } catch { }
                }
            }

            if (rec != null)
            {
                try { rec.Stop(); } catch { }
            }

            if (thread != null && thread != Thread.CurrentThread)
            {
                try { thread.Join(2000); } catch { }
            }

            if (rec != null)
            {
                ReleaseAudioRecord(rec);
            }
        }

        if (wasSilenced && !disposing)
        {
            SilencedChanged?.Invoke(false);
        }
    }

    private static AudioRecord? TryCreateAudioRecord(AudioSource source, int sampleRate)
    {
        var minBuf = AudioRecord.GetMinBufferSize(
            sampleRate,
            ChannelIn.Mono,
            global::Android.Media.Encoding.Pcm16bit);
        if (minBuf <= 0)
        {
            Log.Debug($"mic: {source} at {sampleRate} Hz unsupported (minBuf={minBuf})");
            return null;
        }

        // Hold at least 2 s of PCM in AudioRecord's ring buffer so GC pauses or ONNX spikes never drop audio.
        var bufferBytes = Math.Max(minBuf * 4, sampleRate * BytesPerSample * 2);

        AudioRecord? candidate = null;
        try
        {
            candidate = new AudioRecord(
                source,
                sampleRate,
                ChannelIn.Mono,
                global::Android.Media.Encoding.Pcm16bit,
                bufferBytes);

            if (candidate.State == global::Android.Media.State.Initialized)
            {
                Log.Debug($"mic: initialized {source} at {sampleRate} Hz (buffer {bufferBytes} B)");
                return candidate;
            }

            Log.Debug($"mic: {source} at {sampleRate} Hz init state={candidate.State}");
        }
        catch (Exception e)
        {
            Log.Debug($"mic: {source} at {sampleRate} Hz init failed ({e.GetType().Name}: {e.Message})");
        }

        ReleaseAudioRecord(candidate);
        return null;
    }

    private static void ReleaseAudioRecord(AudioRecord? rec)
    {
        if (rec == null) return;
        try { rec.Release(); } catch { }
        try { rec.Dispose(); } catch { }
    }

    private void CaptureLoop(AudioRecord rec, int captureRate)
    {
        try
        {
            global::Android.OS.Process.SetThreadPriority(global::Android.OS.ThreadPriority.Audio);
        }
        catch
        {
            // Continue with managed AboveNormal priority if OS rejects native audio priority.
        }

        var captureChunkSamples = captureRate * ChunkMs / 1000;
        var resampler = captureRate == OutputSampleRate ? null : new Resampler(captureRate, OutputSampleRate);
        var pcm = new short[captureChunkSamples];
        var mono = new float[captureChunkSamples];
        var offset = 0;

        double levelSumSq = 0;
        float levelPeak = 0;
        var levelSamples = 0;

        while (running)
        {
            int read;
            try
            {
                read = rec.Read(pcm, offset, captureChunkSamples - offset);
            }
            catch (Exception e)
            {
                if (!running) break;
                Log.Debug($"mic: read exception ({e.GetType().Name}: {e.Message})");
                Failed?.Invoke(L.T("无法打开麦克风：") + e.Message);
                break;
            }

            if (!running) break;

            if (read > 0)
            {
                offset += read;
                if (offset < captureChunkSamples) continue;

                for (var i = 0; i < captureChunkSamples; i++)
                {
                    mono[i] = pcm[i] / 32768f;
                }
                offset = 0;

                float[] samples;
                if (resampler != null)
                {
                    samples = resampler.Process(mono);
                }
                else
                {
                    samples = new float[captureChunkSamples];
                    Array.Copy(mono, samples, captureChunkSamples);
                }

                if (muted)
                {
                    Array.Clear(samples);
                }

                for (var i = 0; i < samples.Length; i++)
                {
                    var v = samples[i];
                    levelSumSq += v * v;
                    var a = Math.Abs(v);
                    if (a > levelPeak) levelPeak = a;
                }
                levelSamples += samples.Length;
                if (levelSamples >= LevelLogSamples)
                {
                    var rms = Math.Sqrt(levelSumSq / levelSamples);
                    Log.Debug($"mic: level rms={rms:F4} peak={levelPeak:F4} rate={captureRate} Hz");
                    levelSumSq = 0;
                    levelPeak = 0;
                    levelSamples = 0;
                }

                Samples?.Invoke(samples);
            }
            else if (read == 0)
            {
                Thread.Sleep(5);
            }
            else
            {
                if (!running) break;
                Log.Debug($"mic: read failed ({read})");
                Failed?.Invoke(L.T("无法打开麦克风：") + $"AudioRecord error {read}");
                break;
            }
        }
    }

    [SupportedOSPlatform("android29.0")]
    private void UpdateSilencedFromConfigs(IList<AudioRecordingConfiguration>? configs, int sessionId)
    {
        if (!running || disposed || configs == null) return;

        AudioRecordingConfiguration? mine = null;
        foreach (var cfg in configs)
        {
            if (cfg != null && cfg.ClientAudioSessionId == sessionId)
            {
                mine = cfg;
                break;
            }
        }

        if (mine == null) return;

        var silenced = mine.IsClientSilenced;
        lock (stateGate)
        {
            if (!running || disposed || lastSilenced == silenced) return;
            lastSilenced = silenced;
        }

        Log.Debug($"mic: silenced={silenced}");
        SilencedChanged?.Invoke(silenced);
    }

    [SupportedOSPlatform("android29.0")]
    private sealed class RecordingCallback(AndroidMicSource owner, int sessionId)
        : AudioManager.AudioRecordingCallback
    {
        public override void OnRecordingConfigChanged(IList<AudioRecordingConfiguration>? configs)
        {
            base.OnRecordingConfigChanged(configs);
            owner.UpdateSilencedFromConfigs(configs, sessionId);
        }
    }
}
