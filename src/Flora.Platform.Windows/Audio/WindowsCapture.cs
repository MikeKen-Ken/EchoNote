using System.Runtime.InteropServices;
using Flora.Localization;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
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

/// Optional endpoint metadata exposed by capture backends without breaking minimal test mocks.
internal interface ICaptureEndpointInfo
{
    string? DeviceId => null;
    bool IsHeadphoneOutput => false;
    double RenderLatencySeconds => 0.0;
}

internal sealed class WasapiCaptureBackend(
    WasapiCapture capture,
    string deviceName,
    MMDevice? ownedDevice = null,
    string? deviceId = null,
    bool isHeadphoneOutput = false,
    double renderLatencySeconds = 0.0) : ICaptureBackend, ICaptureEndpointInfo
{
    public WaveFormat WaveFormat => capture.WaveFormat;
    public string DeviceName => deviceName;
    public string? DeviceId => deviceId;
    public bool IsHeadphoneOutput => isHeadphoneOutput;
    public double RenderLatencySeconds => renderLatencySeconds;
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

/// Watches Windows MMDevice default endpoint changes and cleans up COM callback registration on Dispose.
internal sealed class EndpointNotificationClient : IMMNotificationClient, IDisposable
{
    private readonly MMDeviceEnumerator enumerator;
    private readonly Action<DataFlow, Role, string?> onDefaultChanged;
    private int disposed;

    public EndpointNotificationClient(Action<DataFlow, Role, string?> onDefaultChanged)
    {
        this.onDefaultChanged = onDefaultChanged;
        enumerator = new MMDeviceEnumerator();
        enumerator.RegisterEndpointNotificationCallback(this);
    }

    public static IDisposable? TryCreate(Action<DataFlow, Role, string?> onDefaultChanged)
    {
        try { return new EndpointNotificationClient(onDefaultChanged); }
        catch (Exception e)
        {
            Log.Debug($"audio: notification registration unavailable ({e.GetType().Name}, 0x{e.HResult:X8})");
            return null;
        }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
    public void OnDeviceAdded(string pwstrDeviceId) { }
    public void OnDeviceRemoved(string deviceId) { }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        onDefaultChanged(flow, role, defaultDeviceId);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
        try { enumerator.Dispose(); } catch { }
    }
}

/// Windows CoreAudio endpoint property helpers (EndpointFormFactor and GetStreamLatency).
internal static class WindowsEndpointProbe
{
    public const int FormFactorHeadphones = 3;
    public const int FormFactorHeadset = 5;

    public static bool IsHeadphoneFormFactor(int formFactor) =>
        formFactor is FormFactorHeadphones or FormFactorHeadset;

    public static double ConvertLatency100nsToSeconds(long latency100ns) =>
        latency100ns > 0 ? latency100ns / 10_000_000.0 : 0.0;

    public static bool QueryIsHeadphone(MMDevice device)
    {
        try
        {
            var store = device.Properties;
            if (store != null && store.Contains(PropertyKeys.PKEY_AudioEndpoint_FormFactor))
            {
                var value = store[PropertyKeys.PKEY_AudioEndpoint_FormFactor].Value;
                if (value != null)
                    return IsHeadphoneFormFactor(Convert.ToInt32(value));
            }
        }
        catch { }
        return false;
    }

    public static double QueryRenderLatencySeconds(MMDeviceEnumerator enumerator, string deviceId)
    {
        try
        {
            using var probeDevice = enumerator.GetDevice(deviceId);
            using var client = probeDevice.AudioClient;
            long latency100ns;
            try
            {
                latency100ns = client.StreamLatency;
            }
            catch (COMException)
            {
                client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None, 0, 0, client.MixFormat, Guid.Empty);
                latency100ns = client.StreamLatency;
            }
            return ConvertLatency100nsToSeconds(latency100ns);
        }
        catch
        {
            return 0.0;
        }
    }
}

/// What the PC plays: WASAPI loopback on the default output device. Follows the default device
/// when it changes (headphones plugged in/unplugged) via IMMNotificationClient and reopen fallback.
public sealed class LoopbackSource : IAudioSource, IAudioEchoContext
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;

    public bool IsHeadphoneOutput => Volatile.Read(ref isHeadphoneOutput);
    public double RenderLatencySeconds => Volatile.Read(ref renderLatencySeconds);

    private readonly Func<ICaptureBackend> backendFactory;
    private readonly Func<Action<DataFlow, Role, string?>, IDisposable?>? watcherFactory;
    private readonly TimeSpan reopenDelay;
    private readonly object gate = new();
    private ICaptureBackend? capture;
    private IDisposable? deviceWatcher;
    private CancellationTokenSource? reopenCts;
    private string? currentDeviceId;
    private int reopenPending;
    private int generation;
    private bool running;
    private bool disposed;
    private bool isHeadphoneOutput;
    private double renderLatencySeconds;

    public LoopbackSource() : this(CreateDefaultBackend, TimeSpan.FromMilliseconds(500), EndpointNotificationClient.TryCreate) { }

    internal LoopbackSource(
        Func<ICaptureBackend> backendFactory,
        TimeSpan reopenDelay,
        Func<Action<DataFlow, Role, string?>, IDisposable?>? watcherFactory = null)
    {
        this.backendFactory = backendFactory;
        this.reopenDelay = reopenDelay;
        this.watcherFactory = watcherFactory;
    }

    private static ICaptureBackend CreateDefaultBackend()
    {
        MMDevice? dev = null;
        WasapiLoopbackCapture? cap = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var deviceName = dev.FriendlyName;
            var deviceId = dev.ID;
            var isHeadphone = WindowsEndpointProbe.QueryIsHeadphone(dev);
            var renderLatencySec = isHeadphone ? 0.0 : WindowsEndpointProbe.QueryRenderLatencySeconds(enumerator, deviceId);
            cap = new WasapiLoopbackCapture(dev);
            var backend = new WasapiCaptureBackend(
                cap,
                deviceName,
                ownedDevice: dev,
                deviceId: deviceId,
                isHeadphoneOutput: isHeadphone,
                renderLatencySeconds: renderLatencySec);
            cap = null;
            dev = null;
            return backend;
        }
        catch
        {
            try { cap?.Dispose(); } catch { }
            try { dev?.Dispose(); } catch { }
            throw;
        }
    }

    public void Start()
    {
        int gen;
        CancellationToken token;
        CancellationTokenSource? oldCts;
        IDisposable? oldWatcher;
        lock (gate)
        {
            if (disposed || running) return;
            running = true;
            gen = ++generation;
            oldCts = reopenCts;
            reopenCts = new CancellationTokenSource();
            token = reopenCts.Token;
            oldWatcher = deviceWatcher;
            deviceWatcher = null;
            Interlocked.Exchange(ref reopenPending, 0);
        }
        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }
        try { oldWatcher?.Dispose(); } catch { }

        IDisposable? newWatcher = null;
        if (watcherFactory != null)
        {
            newWatcher = watcherFactory((flow, role, defaultId) => OnDefaultDeviceChanged(flow, role, defaultId, gen, token));
            if (newWatcher != null)
            {
                var keepWatcher = false;
                lock (gate)
                {
                    if (!disposed && running && generation == gen && !token.IsCancellationRequested)
                    {
                        deviceWatcher = newWatcher;
                        keepWatcher = true;
                    }
                }
                if (!keepWatcher)
                {
                    try { newWatcher.Dispose(); } catch { }
                    return;
                }
            }
        }
        Open(gen, token);
    }

    private void OnDefaultDeviceChanged(DataFlow flow, Role role, string? defaultDeviceId, int expectedGen, CancellationToken token)
    {
        if (flow != DataFlow.Render || role is not (Role.Multimedia or Role.Console))
            return;
        lock (gate)
        {
            if (disposed || !running || generation != expectedGen || token.IsCancellationRequested)
                return;
            if (currentDeviceId != null && defaultDeviceId != null &&
                string.Equals(currentDeviceId, defaultDeviceId, StringComparison.OrdinalIgnoreCase))
                return;
        }
        _ = Task.Run(() => ScheduleReopenAsync(expectedGen, token));
    }

    private void Open(int expectedGen, CancellationToken token)
    {
        ICaptureBackend? created = null;
        string? failMessage = null;
        lock (gate)
        {
            if (disposed || !running || generation != expectedGen || token.IsCancellationRequested)
                return;

            Interlocked.Exchange(ref reopenPending, 0);
            try
            {
                created = backendFactory();
                var info = created as ICaptureEndpointInfo;
                currentDeviceId = info?.DeviceId;
                Volatile.Write(ref isHeadphoneOutput, info?.IsHeadphoneOutput ?? false);
                Volatile.Write(ref renderLatencySeconds, info?.RenderLatencySeconds ?? 0.0);

                var format = created.WaveFormat;
                var resampler = new Resampler(format.SampleRate);
                Log.Debug($"loopback: {format.SampleRate} Hz {format.Channels} ch {format.Encoding} on {created.DeviceName} (headphone={IsHeadphoneOutput}, latency={RenderLatencySeconds:F3}s)");
                var thisBackend = created;
                created.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded == 0 || token.IsCancellationRequested) return;
                    var mono = format.ToMonoFloat(e.Buffer, e.BytesRecorded);
                    Samples?.Invoke(resampler.Process(mono));
                };
                created.RecordingStopped += (_, e) =>
                {
                    if (e.Exception != null) Log.Debug($"loopback: stopped ({e.Exception.GetType().Name}, 0x{e.Exception.HResult:X8})");
                    if (!token.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref capture), thisBackend))
                    {
                        // Device change or an error: reopen on the (new) default device.
                        _ = ScheduleReopenAsync(expectedGen, token);
                    }
                };
                Volatile.Write(ref capture, created);
                created.StartRecording();
                created = null;
            }
            catch (Exception e)
            {
                var toDispose = created ?? capture;
                if (ReferenceEquals(capture, toDispose)) Volatile.Write(ref capture, null);
                try { toDispose?.Dispose(); } catch { }
                Log.Debug($"loopback: start failed ({e.GetType().Name}, 0x{e.HResult:X8})");
                if (!disposed && !token.IsCancellationRequested)
                    failMessage = L.T("无法采集系统声音：") + e.Message;
            }
        }
        if (failMessage != null) Failed?.Invoke(failMessage);
    }

    private async Task ScheduleReopenAsync(int expectedGen, CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref reopenPending, 1, 0) != 0)
            return;
        try
        {
            await Task.Delay(reopenDelay, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            Interlocked.Exchange(ref reopenPending, 0);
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
            {
                Interlocked.Exchange(ref reopenPending, 0);
                return;
            }
            old = capture;
            Volatile.Write(ref capture, null);
            currentDeviceId = null;
        }
        try { old?.StopRecording(); } catch { }
        try { old?.Dispose(); } catch { }
        Open(expectedGen, token);
    }

    public void Stop()
    {
        ICaptureBackend? toStop;
        CancellationTokenSource? cts;
        IDisposable? watcher;
        lock (gate)
        {
            running = false;
            generation++;
            Interlocked.Exchange(ref reopenPending, 0);
            cts = reopenCts;
            reopenCts = null;
            toStop = capture;
            Volatile.Write(ref capture, null);
            currentDeviceId = null;
            watcher = deviceWatcher;
            deviceWatcher = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { toStop?.StopRecording(); } catch { }
        try { toStop?.Dispose(); } catch { }
        try { watcher?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        ICaptureBackend? toDispose;
        CancellationTokenSource? cts;
        IDisposable? watcher;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            running = false;
            generation++;
            Interlocked.Exchange(ref reopenPending, 0);
            cts = reopenCts;
            reopenCts = null;
            toDispose = capture;
            Volatile.Write(ref capture, null);
            currentDeviceId = null;
            watcher = deviceWatcher;
            deviceWatcher = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { toDispose?.StopRecording(); } catch { }
        try { toDispose?.Dispose(); } catch { }
        try { watcher?.Dispose(); } catch { }
    }
}

/// The microphone (default capture device, or one chosen by endpoint id). Follows default device
/// changes via IMMNotificationClient when using the system default mic, and reopens on drop.
public sealed class MicSource : IAudioSource
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;

    private readonly Func<ICaptureBackend> backendFactory;
    private readonly Func<string?>? pick;
    private readonly Func<Action<DataFlow, Role, string?>, IDisposable?>? watcherFactory;
    private readonly TimeSpan reopenDelay;
    private readonly object gate = new();
    private ICaptureBackend? capture;
    private IDisposable? deviceWatcher;
    private CancellationTokenSource? reopenCts;
    private string? currentDeviceId;
    private int reopenPending;
    private int generation;
    private bool running;
    private bool disposed;

    public MicSource(string? deviceId = null) : this(() => deviceId) { }
    public MicSource(Func<string?> pick)
        : this(() => CreateDefaultBackend(pick), TimeSpan.FromMilliseconds(1000), EndpointNotificationClient.TryCreate, pick) { }

    internal MicSource(
        Func<ICaptureBackend> backendFactory,
        TimeSpan reopenDelay,
        Func<Action<DataFlow, Role, string?>, IDisposable?>? watcherFactory = null,
        Func<string?>? pick = null)
    {
        this.backendFactory = backendFactory;
        this.reopenDelay = reopenDelay;
        this.watcherFactory = watcherFactory;
        this.pick = pick;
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
            var deviceId = device.ID;
            cap = new WasapiCapture(device, true, 20);
            var backend = new WasapiCaptureBackend(cap, friendlyName, ownedDevice: device, deviceId: deviceId);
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
        IDisposable? oldWatcher;
        lock (gate)
        {
            if (disposed || running) return;
            running = true;
            gen = ++generation;
            oldCts = reopenCts;
            reopenCts = new CancellationTokenSource();
            token = reopenCts.Token;
            oldWatcher = deviceWatcher;
            deviceWatcher = null;
            Interlocked.Exchange(ref reopenPending, 0);
        }
        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }
        try { oldWatcher?.Dispose(); } catch { }

        IDisposable? newWatcher = null;
        if (watcherFactory != null)
        {
            newWatcher = watcherFactory((flow, role, defaultId) => OnDefaultDeviceChanged(flow, role, defaultId, gen, token));
            if (newWatcher != null)
            {
                var keepWatcher = false;
                lock (gate)
                {
                    if (!disposed && running && generation == gen && !token.IsCancellationRequested)
                    {
                        deviceWatcher = newWatcher;
                        keepWatcher = true;
                    }
                }
                if (!keepWatcher)
                {
                    try { newWatcher.Dispose(); } catch { }
                    return;
                }
            }
        }
        Open(gen, token);
    }

    private void OnDefaultDeviceChanged(DataFlow flow, Role role, string? defaultDeviceId, int expectedGen, CancellationToken token)
    {
        if (flow != DataFlow.Capture || role is not (Role.Communications or Role.Console or Role.Multimedia))
            return;
        string? desiredId = null;
        try { desiredId = pick?.Invoke(); } catch { }
        var targetId = desiredId ?? defaultDeviceId;
        lock (gate)
        {
            if (disposed || !running || generation != expectedGen || token.IsCancellationRequested)
                return;
            if (currentDeviceId != null && targetId != null &&
                string.Equals(currentDeviceId, targetId, StringComparison.OrdinalIgnoreCase))
                return;
        }
        _ = Task.Run(() => ScheduleReopenAsync(expectedGen, token));
    }

    private void Open(int expectedGen, CancellationToken token)
    {
        ICaptureBackend? created = null;
        string? failMessage = null;
        lock (gate)
        {
            if (disposed || !running || generation != expectedGen || token.IsCancellationRequested)
                return;

            Interlocked.Exchange(ref reopenPending, 0);
            try
            {
                created = backendFactory();
                currentDeviceId = (created as ICaptureEndpointInfo)?.DeviceId;
                var format = created.WaveFormat;
                var resampler = new Resampler(format.SampleRate);
                Log.Debug($"mic: {format.SampleRate} Hz {format.Channels} ch on {created.DeviceName}");
                var thisBackend = created;
                created.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded == 0 || token.IsCancellationRequested) return;
                    Samples?.Invoke(resampler.Process(format.ToMonoFloat(e.Buffer, e.BytesRecorded)));
                };
                created.RecordingStopped += (_, e) =>
                {
                    if (e.Exception != null) Log.Debug($"mic: stopped ({e.Exception.GetType().Name}, 0x{e.Exception.HResult:X8})");
                    if (!token.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref capture), thisBackend))
                        _ = ScheduleReopenAsync(expectedGen, token);
                };
                Volatile.Write(ref capture, created);
                created.StartRecording();
                created = null;
            }
            catch (Exception e)
            {
                var toDispose = created ?? capture;
                if (ReferenceEquals(capture, toDispose)) Volatile.Write(ref capture, null);
                try { toDispose?.Dispose(); } catch { }
                Log.Debug($"mic: start failed ({e.GetType().Name}, 0x{e.HResult:X8})");
                if (!disposed && !token.IsCancellationRequested)
                    failMessage = L.T("无法打开麦克风：") + e.Message;
            }
        }
        if (failMessage != null) Failed?.Invoke(failMessage);
    }

    private async Task ScheduleReopenAsync(int expectedGen, CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref reopenPending, 1, 0) != 0)
            return;
        try
        {
            await Task.Delay(reopenDelay, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            Interlocked.Exchange(ref reopenPending, 0);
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
            {
                Interlocked.Exchange(ref reopenPending, 0);
                return;
            }
            old = capture;
            Volatile.Write(ref capture, null);
            currentDeviceId = null;
        }
        try { old?.StopRecording(); } catch { }
        try { old?.Dispose(); } catch { }
        Open(expectedGen, token);
    }

    public void Stop()
    {
        ICaptureBackend? toStop;
        CancellationTokenSource? cts;
        IDisposable? watcher;
        lock (gate)
        {
            running = false;
            generation++;
            Interlocked.Exchange(ref reopenPending, 0);
            cts = reopenCts;
            reopenCts = null;
            toStop = capture;
            Volatile.Write(ref capture, null);
            currentDeviceId = null;
            watcher = deviceWatcher;
            deviceWatcher = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { toStop?.StopRecording(); } catch { }
        try { toStop?.Dispose(); } catch { }
        try { watcher?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        ICaptureBackend? toDispose;
        CancellationTokenSource? cts;
        IDisposable? watcher;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            running = false;
            generation++;
            Interlocked.Exchange(ref reopenPending, 0);
            cts = reopenCts;
            reopenCts = null;
            toDispose = capture;
            Volatile.Write(ref capture, null);
            currentDeviceId = null;
            watcher = deviceWatcher;
            deviceWatcher = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { toDispose?.StopRecording(); } catch { }
        try { toDispose?.Dispose(); } catch { }
        try { watcher?.Dispose(); } catch { }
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
