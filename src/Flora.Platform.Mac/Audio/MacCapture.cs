using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Flora.Localization;

namespace Flora.Audio;

/// Why a Mac capture stopped or never started, for telling the user what to do about it.
public enum MacCaptureFailure
{
    None,
    /// Microphone not allowed: System Settings › Privacy & Security › Microphone.
    PermissionDenied,
    /// coreaudiod holds the device for a client that is gone: every app fails to start it (after
    /// ~10 s, 'stop') until coreaudiod restarts. A reboot, or `sudo killall coreaudiod`, fixes it.
    DeviceStuck,
    Other,
}

/// A capture running in libflora_macaudio: mono frames arrive at the device's rate on a Core Audio
/// queue and leave as 16 kHz mono, like the Windows sources. The native side reopens the device
/// when it changes (the rate may change with it, so the resampler follows the rate it is given).
public abstract unsafe class MacNativeSource : IAudioSource
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;

    private readonly object gate = new();
    private GCHandle self;
    private IntPtr handle;
    private Resampler? resampler;
    private int rate;

    /// Frames received from the device so far, and the device's rate (for checks and the CLI).
    public long FramesIn { get; private set; }
    /// Why the last start, or the device reopened since, failed; None while it runs.
    public MacCaptureFailure Failure { get; private set; }
    public int DeviceRate => rate;

    private protected abstract string Name { get; }
    private protected abstract string FailurePrefix { get; }
    private protected abstract int Open(
        delegate* unmanaged[Cdecl]<float*, int, int, IntPtr, void> samples,
        delegate* unmanaged[Cdecl]<int, byte*, IntPtr, void> evt,
        IntPtr ctx, out IntPtr handle);
    private protected abstract void Close(IntPtr handle);

    /// Blocks while macOS asks the user for permission the first time: call off the UI thread.
    public void Start()
    {
        string? failedMessage = null;
        lock (gate)
        {
            if (handle != IntPtr.Zero) return;
            var allocated = GCHandle.Alloc(this);
            self = allocated;
            int status;
            try
            {
                status = Open(&OnSamples, &OnEvent, GCHandle.ToIntPtr(allocated), out handle);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                status = -1;
                handle = IntPtr.Zero;
                Log.Debug($"{Name}: native library missing ({e.GetType().Name})");
            }
            catch (Exception e)
            {
                status = -1;
                handle = IntPtr.Zero;
                Log.Debug($"{Name}: open threw ({e.GetType().Name})");
            }
            Failure = FailureOf(status);
            if (status == 0 && handle != IntPtr.Zero) return;
            handle = IntPtr.Zero;
            if (self.IsAllocated) self.Free();
            self = default;
            if (status == 0) status = -1;
            Failure = FailureOf(status);
            Log.Debug($"{Name}: start failed {MacNative.Status(status)}");
            failedMessage = Message(Failure, FailurePrefix + MacNative.Status(status));
        }
        if (failedMessage != null) Failed?.Invoke(failedMessage);
    }

    /// What to tell the user: what to do about a refusal or a stuck device, else the raw status.
    private protected virtual string Message(MacCaptureFailure failure, string raw) => failure switch
    {
        MacCaptureFailure.PermissionDenied => L.T("麦克风没有授权：请在「系统设置 › 隐私与安全性 › 麦克风」里允许拾声"),
        MacCaptureFailure.DeviceStuck => L.T("麦克风被系统音频服务占住了，任何应用都打不开它。重启电脑后再试"),
        _ => raw,
    };

    public void Stop()
    {
        IntPtr h;
        GCHandle s;
        lock (gate)
        {
            if (handle == IntPtr.Zero) return;
            h = handle;
            s = self;
            handle = IntPtr.Zero;
            self = default;
        }
        // Returns only after the last callback has run, so the handle can go.
        try { Close(h); }
        finally { if (s.IsAllocated) s.Free(); }
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }

    internal static MacCaptureFailure FailureOf(int status) => status switch
    {
        0 => MacCaptureFailure.None,
        MacNative.PermissionDenied => MacCaptureFailure.PermissionDenied,
        MacNative.DeviceStuck => MacCaptureFailure.DeviceStuck,
        _ => MacCaptureFailure.Other,
    };

    internal void Deliver(ReadOnlySpan<float> mono, int deviceRate)
    {
        FramesIn += mono.Length;
        if (deviceRate != rate || resampler == null)
        {
            rate = deviceRate;
            resampler = new Resampler(deviceRate);
        }
        Samples?.Invoke(resampler.Process(mono.ToArray()));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSamples(float* mono, int frames, int deviceRate, IntPtr ctx)
    {
        if (frames <= 0 || deviceRate <= 0) return;
        try
        {
            if (GCHandle.FromIntPtr(ctx).Target is MacNativeSource source)
                source.Deliver(new ReadOnlySpan<float>(mono, frames), deviceRate);
        }
        catch (Exception e)
        {
            // An exception must never unwind into Core Audio's thread.
            Log.Debug($"mac capture: callback threw {e.GetType().Name}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEvent(int code, byte* message, IntPtr ctx)
    {
        try
        {
            var text = Marshal.PtrToStringUTF8((IntPtr)message) ?? "";
            Log.Debug(text);
            if (GCHandle.FromIntPtr(ctx).Target is not MacNativeSource source) return;
            // 1: reopened, 2: failed, 3: failed on a stuck device.
            if (code == 1) source.Failure = MacCaptureFailure.None;
            if (code is 2 or 3)
            {
                source.Failure = code == 3 ? MacCaptureFailure.DeviceStuck : MacCaptureFailure.Other;
                source.Failed?.Invoke(source.Message(source.Failure, source.FailurePrefix + text));
            }
        }
        catch (Exception e)
        {
            Log.Debug($"mac capture: event threw {e.GetType().Name}");
        }
    }
}

/// What the Mac plays: a Core Audio process tap on every process's output (macOS 14.2+), following
/// the default output device. The Mac version of LoopbackSource; wrap it in a SteadySource.
public sealed unsafe class MacLoopbackSource : MacNativeSource
{
    private protected override string Name => "tap";
    private protected override string FailurePrefix => L.T("无法采集系统声音：");

    private protected override int Open(
        delegate* unmanaged[Cdecl]<float*, int, int, IntPtr, void> samples,
        delegate* unmanaged[Cdecl]<int, byte*, IntPtr, void> evt,
        IntPtr ctx, out IntPtr handle) => MacNative.hy_tap_start(samples, evt, ctx, out handle);

    private protected override void Close(IntPtr handle) => MacNative.hy_tap_stop(handle);
}

/// The microphone: the default input, or the one with a Core Audio device UID (`AppSettings.ListenMicId`
/// on the Mac). Picked again when the device goes away or comes back, like MicSource.
public sealed unsafe class MacMicSource(string? deviceUid = null) : MacNativeSource
{
    private protected override string Name => "mic";
    private protected override string FailurePrefix => L.T("无法打开麦克风：");

    private protected override int Open(
        delegate* unmanaged[Cdecl]<float*, int, int, IntPtr, void> samples,
        delegate* unmanaged[Cdecl]<int, byte*, IntPtr, void> evt,
        IntPtr ctx, out IntPtr handle) => MacNative.hy_mic_start(deviceUid, samples, evt, ctx, out handle);

    private protected override void Close(IntPtr handle) => MacNative.hy_mic_stop(handle);
}

/// A microphone as Core Audio lists it.
public sealed record MacInputDevice(string Id, string Name, bool IsDefault);

public static class MacAudioDevices
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// Whether a microphone (the default when `uid` is null) is stuck in coreaudiod (see
    /// MacCaptureFailure.DeviceStuck); null when there is no such device.
    public static bool? IsStuck(string? uid = null) => MacNative.hy_input_device_stuck(uid) switch
    {
        1 => true,
        0 => false,
        _ => null,
    };

    /// The microphones on this Mac, the default one marked.
    public static IReadOnlyList<MacInputDevice> Inputs()
    {
        var json = MacNative.TakeString(MacNative.hy_input_devices_json());
        return json == null ? [] : JsonSerializer.Deserialize<List<MacInputDevice>>(json, Json) ?? [];
    }
}

/// Where the user stands on the microphone (AVCaptureDevice's answer).
public enum MacPermission { NotAsked = 0, Restricted = 1, Denied = 2, Allowed = 3 }

public static class MacPermissions
{
    public static MacPermission Microphone => (MacPermission)MacNative.hy_mic_permission();

    /// Asks the user the first time (blocking until they answer: off the UI thread); true once allowed.
    /// Denied before, it stays denied: only System Settings › Privacy & Security › Microphone changes it.
    public static bool RequestMicrophone() => MacNative.hy_mic_request() == 1;

    /// System Audio Recording (what the meeting app plays). Read through TCC's private calls: when
    /// those are missing (a future macOS) it reads NotAsked, and the first tap asks instead.
    public static MacPermission SystemAudio => MacNative.hy_audio_capture_permission() switch
    {
        0 => MacPermission.Allowed,
        1 => MacPermission.Denied,
        _ => MacPermission.NotAsked,
    };

    /// Asks for System Audio Recording (the prompt shows once; blocking: off the UI thread). True
    /// once allowed; null when it cannot be asked this way (the first tap asks then).
    public static bool? RequestSystemAudio() => MacNative.hy_audio_capture_request() switch
    {
        1 => true,
        0 => false,
        _ => null,
    };

    /// System Settings at the page where a refused permission is switched back on.
    public static string SettingsUrl(MacPermissionKind kind) => kind switch
    {
        MacPermissionKind.Microphone => "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone",
        MacPermissionKind.SystemAudio => "x-apple.systempreferences:com.apple.preference.security?Privacy_AudioCapture",
        MacPermissionKind.ScreenRecording => "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture",
        _ => "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility",
    };
}

public enum MacPermissionKind { Microphone, SystemAudio, ScreenRecording, Accessibility }
