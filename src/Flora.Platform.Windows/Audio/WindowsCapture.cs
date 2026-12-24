using Flora.Localization;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Flora.Audio;

/// NAudio <see cref="WaveFormat"/> conversion helpers for Windows capture and decoding.
public static class WaveFormatExtensions
{
    public static float[] ToMonoFloat(this WaveFormat format, byte[] buffer, int bytes) =>
        Resampler.ToMonoFloat(buffer.AsSpan(0, bytes), format.Channels, format.BitsPerSample, IsFloat(format));

    public static bool IsFloat(WaveFormat format) =>
        format.Encoding == WaveFormatEncoding.IeeeFloat
        || (format is WaveFormatExtensible { SubFormat: var sf } && sf == NAudio.MediaFoundation.AudioSubtypes.MFAudioFormat_Float);
}

/// Internal capture backend abstraction so WASAPI lifecycle races and reopen cancellation can be tested deterministically.
internal interface ICaptureBackend : IDisposable
{
    WaveFormat WaveFormat { get; }
    string DeviceName { get; }
    event EventHandler<WaveInEventArgs>? DataAvailable;
    event EventHandler<StoppedEventArgs>? RecordingStopped;
    void StartRecording();
    void StopRecording();
}

internal sealed class WasapiCaptureBackend(WasapiCapture capture, string deviceName, MMDevice? ownedDevice = null) : ICaptureBackend
{
    public WaveFormat WaveFormat => capture.WaveFormat;
    public string DeviceName => deviceName;
    public event EventHandler<WaveInEventArgs>? DataAvailable
    {
        add => capture.DataAvailable += value;
        remove => capture.DataAvailable -= value;
    }
    public event EventHandler<StoppedEventArgs>? RecordingStopped
    {
        add => capture.RecordingStopped += value;
        remove => capture.RecordingStopped -= value;
    }
    public void StartRecording() => capture.StartRecording();
    public void StopRecording() => capture.StopRecording();
    public void Dispose()
    {
        try { capture.Dispose(); } catch { }
        try { ownedDevice?.Dispose(); } catch { }
    }
}

/// What the PC plays: WASAPI loopback on the default output device. Follows the default device
/// when it changes (headphones plugged in) by restarting.
public sealed class LoopbackSource : IAudioSource
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;

    private readonly Func<ICaptureBackend> backendFactory;
    private readonly TimeSpan reopenDelay;
    private readonly object gate = new();
    private ICaptureBackend? capture;
    private CancellationTokenSource? reopenCts;
    private int generation;
    private bool running;
    private bool disposed;

    public LoopbackSource() : this(CreateDefaultBackend, TimeSpan.FromMilliseconds(500)) { }

    internal LoopbackSource(Func<ICaptureBackend> backendFactory, TimeSpan reopenDelay)
    {
        this.backendFactory = backendFactory;
        this.reopenDelay = reopenDelay;
    }

    private static ICaptureBackend CreateDefaultBackend()
    {
        var cap = new WasapiLoopbackCapture();
        try
        {
            string deviceName = "default";
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                deviceName = dev.FriendlyName;
            }
            catch { }
            return new WasapiCaptureBackend(cap, deviceName);
        }
        catch
        {
            try { cap.Dispose(); } catch { }
            throw;
        }
    }

    public void Start()
    {
        int gen;
        CancellationToken token;
        CancellationTokenSource? oldCts;
        lock (gate)
        {
            if (disposed || running) return;
            running = true;
            gen = ++generation;
            oldCts = reopenCts;
            reopenCts = new CancellationTokenSource();
            token = reopenCts.Token;
        }
        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }
        Open(gen, token);
    }

    private void Open(int expectedGen, CancellationToken token)
    {
        ICaptureBackend? created = null;
        string? failMessage = null;
        lock (gate)
        {
            if (disposed || !running || generation != expectedGen || token.IsCancellationRequested)
                return;

            try
            {
                created = backendFactory();
                var format = created.WaveFormat;
                var resampler = new Resampler(format.SampleRate);
                Log.Debug($"loopback: {format.SampleRate} Hz {format.Channels} ch {format.Encoding} on {created.DeviceName}");
                created.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded == 0 || token.IsCancellationRequested) return;
                    var mono = format.ToMonoFloat(e.Buffer, e.BytesRecorded);
                    Samples?.Invoke(resampler.Process(mono));
                };
                created.RecordingStopped += (_, e) =>
                {
                    if (e.Exception != null) Log.Debug($"loopback: stopped {e.Exception.Message}");
                    if (!token.IsCancellationRequested)
                    {
                        // Device change or an error: reopen on the (new) default device.
                        _ = ScheduleReopenAsync(expectedGen, token);
                    }
                };
                capture = created;
                created.StartRecording();
                created = null;
            }
            catch (Exception e)
            {
                var toDispose = created ?? capture;
                if (ReferenceEquals(capture, toDispose)) capture = null;
                try { toDispose?.Dispose(); } catch { }
                Log.Debug($"loopback: start failed {e.Message}");
                if (!disposed && !token.IsCancellationRequested)
                    failMessage = L.T("无法采集系统声音：") + e.Message;
            }
        }
        if (failMessage != null) Failed?.Invoke(failMessage);
    }

    private async Task ScheduleReopenAsync(int expectedGen, CancellationToken token)
    {
        try
        {
            await Task.Delay(reopenDelay, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        Reopen(expectedGen, token);
    }

    private void Reopen(int expectedGen, CancellationToken token)
    {
        ICaptureBackend? old;
        lock (gate)
        {
            if (disposed || !running || generation != expectedGen || token.IsCancellationRequested)
                return;
            old = capture;
            capture = null;
        }
        try { old?.Dispose(); } catch { }
        Open(expectedGen, token);
    }

    public void Stop()
    {
        ICaptureBackend? toStop;
        CancellationTokenSource? cts;
        lock (gate)
        {
            running = false;
            generation++;
            cts = reopenCts;
            reopenCts = null;
            toStop = capture;
            capture = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { toStop?.StopRecording(); } catch { }
        try { toStop?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        ICaptureBackend? toDispose;
        CancellationTokenSource? cts;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            running = false;
            generation++;
            cts = reopenCts;
            reopenCts = null;
            toDispose = capture;
            capture = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { toDispose?.StopRecording(); } catch { }
        try { toDispose?.Dispose(); } catch { }
    }
}

/// The microphone (default capture device, or one chosen by endpoint id). The device is picked
/// again whenever capture drops (a USB conference mic unplugged and back), like LoopbackSource.
public sealed class MicSource : IAudioSource
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;

    private readonly Func<ICaptureBackend> backendFactory;
    private readonly TimeSpan reopenDelay;
    private readonly object gate = new();
    private ICaptureBackend? capture;
    private CancellationTokenSource? reopenCts;
    private int generation;
    private bool running;
    private bool disposed;

    public MicSource(string? deviceId = null) : this(() => deviceId) { }
    public MicSource(Func<string?> pick) : this(() => CreateDefaultBackend(pick), TimeSpan.FromMilliseconds(1000)) { }

    internal MicSource(Func<ICaptureBackend> backendFactory, TimeSpan reopenDelay)
    {
        this.backendFactory = backendFactory;
        this.reopenDelay = reopenDelay;
    }

    private static ICaptureBackend CreateDefaultBackend(Func<string?> pick)
    {
        MMDevice? device = null;
        WasapiCapture? cap = null;
        try
        {
            using var en = new MMDeviceEnumerator();
            var id = pick();
            if (id != null)
            {
                var endpoints = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
                foreach (var d in endpoints)
                {
                    if (device == null && d.ID == id) device = d;
                    else d.Dispose();
                }
            }
            device ??= en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            var friendlyName = device.FriendlyName;
            cap = new WasapiCapture(device, true, 20);
            var backend = new WasapiCaptureBackend(cap, friendlyName, ownedDevice: device);
            cap = null;
            device = null;
            return backend;
        }
        finally
        {
            try { cap?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
        }
    }

    public void Start()
    {
        int gen;
        CancellationToken token;
        CancellationTokenSource? oldCts;
        lock (gate)
        {
            if (disposed || running) return;
            running = true;
            gen = ++generation;
            oldCts = reopenCts;
            reopenCts = new CancellationTokenSource();
            token = reopenCts.Token;
        }
        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }
        Open(gen, token);
    }

    private void Open(int expectedGen, CancellationToken token)
    {
        ICaptureBackend? created = null;
        string? failMessage = null;
        lock (gate)
        {
            if (disposed || !running || generation != expectedGen || token.IsCancellationRequested)
                return;

            try
            {
                created = backendFactory();
                var format = created.WaveFormat;
                var resampler = new Resampler(format.SampleRate);
                Log.Debug($"mic: {format.SampleRate} Hz {format.Channels} ch on {created.DeviceName}");
                created.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded == 0 || token.IsCancellationRequested) return;
                    Samples?.Invoke(resampler.Process(format.ToMonoFloat(e.Buffer, e.BytesRecorded)));
                };
                created.RecordingStopped += (_, e) =>
                {
                    if (e.Exception != null) Log.Debug($"mic: stopped {e.Exception.Message}");
                    if (!token.IsCancellationRequested)
                        _ = ScheduleReopenAsync(expectedGen, token);
                };
                capture = created;
                created.StartRecording();
                created = null;
            }
            catch (Exception e)
            {
                var toDispose = created ?? capture;
                if (ReferenceEquals(capture, toDispose)) capture = null;
                try { toDispose?.Dispose(); } catch { }
                Log.Debug($"mic: start failed {e.Message}");
                if (!disposed && !token.IsCancellationRequested)
                    failMessage = L.T("无法打开麦克风：") + e.Message;
            }
        }
        if (failMessage != null) Failed?.Invoke(failMessage);
    }

    private async Task ScheduleReopenAsync(int expectedGen, CancellationToken token)
    {
        try
        {
            await Task.Delay(reopenDelay, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        Reopen(expectedGen, token);
    }

    private void Reopen(int expectedGen, CancellationToken token)
    {
        ICaptureBackend? old;
        lock (gate)
        {
            if (disposed || !running || generation != expectedGen || token.IsCancellationRequested)
                return;
            old = capture;
            capture = null;
        }
        try { old?.Dispose(); } catch { }
        Open(expectedGen, token);
    }

    public void Stop()
    {
        ICaptureBackend? toStop;
        CancellationTokenSource? cts;
        lock (gate)
        {
            running = false;
            generation++;
            cts = reopenCts;
            reopenCts = null;
            toStop = capture;
            capture = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { toStop?.StopRecording(); } catch { }
        try { toStop?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        ICaptureBackend? toDispose;
        CancellationTokenSource? cts;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            running = false;
            generation++;
            cts = reopenCts;
            reopenCts = null;
            toDispose = capture;
            capture = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { toDispose?.StopRecording(); } catch { }
        try { toDispose?.Dispose(); } catch { }
    }
}

/// An audio file played through the pipeline at real speed (tests and the self-check), or as fast
/// as possible.
public sealed class FileSource(string path, bool realTime = true) : IFiniteAudioSource
{
    public bool CanWait => !realTime;
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    public event Action? Finished;
    private readonly object gate = new();
    private CancellationTokenSource? cts;

    public void Start()
    {
        CancellationTokenSource? previous;
        var localCts = new CancellationTokenSource();
        var token = localCts.Token;
        lock (gate)
        {
            previous = cts;
            cts = localCts;
        }
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }

        _ = Task.Run(async () =>
        {
            try
            {
                using var reader = new MediaFoundationReader(path);
                var format = reader.WaveFormat;
                var resampler = new Resampler(format.SampleRate);
                var chunk = new byte[Math.Max(format.BlockAlign, format.AverageBytesPerSecond / 10 / format.BlockAlign * format.BlockAlign)];
                int n;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                double fed = 0;
                while (!token.IsCancellationRequested && (n = reader.Read(chunk, 0, chunk.Length)) > 0)
                {
                    var mono = format.ToMonoFloat(chunk, n);
                    Samples?.Invoke(resampler.Process(mono));
                    fed += (double)mono.Length / format.SampleRate;
                    if (realTime)
                    {
                        var ahead = fed - clock.Elapsed.TotalSeconds;
                        if (ahead > 0) await Task.Delay(TimeSpan.FromSeconds(ahead), token);
                    }
                }
                // A little silence so the last sentence ends.
                for (var i = 0; i < 20 && !token.IsCancellationRequested; i++)
                {
                    Samples?.Invoke(new float[1600]);
                    if (realTime) await Task.Delay(100, token);
                }
                if (!token.IsCancellationRequested)
                    Finished?.Invoke();
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (!token.IsCancellationRequested)
                    Failed?.Invoke(e.Message);
            }
            finally
            {
                lock (gate)
                {
                    if (ReferenceEquals(cts, localCts)) cts = null;
                }
                localCts.Dispose();
            }
        });
    }

    public void Stop()
    {
        CancellationTokenSource? current;
        lock (gate) current = cts;
        try { current?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose() => Stop();
}
