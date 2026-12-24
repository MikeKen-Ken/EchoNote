using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using Flora.Audio;
using Flora.Localization;

namespace Flora.Speak;

/// The virtual microphone: BlackHole 2ch. What we play into it, meeting apps hear as a microphone.
/// Never bundled (it is someone else's driver): the user installs it from its site or with Homebrew.
public static class MacVirtualMic
{
    public const string Download = "https://existential.audio/blackhole/";
    public const string Brew = "brew install blackhole-2ch";

    /// Its Core Audio device UID (the same device is the speaker we play into and the mic apps hear).
    public static string? Uid => Native(MacNative.hy_virtual_mic_uid);

    public static bool Installed => Uid != null;

    /// The command that makes Core Audio load a driver just installed (instead of restarting the Mac).
    public const string Reload = "sudo killall coreaudiod";

    /// Installed but not loaded yet: the driver is in place and Core Audio hasn't picked it up (the
    /// installer says to restart; restarting Core Audio is enough).
    public static bool NeedsReload => !Installed && Directory.Exists("/Library/Audio/Plug-Ins/HAL")
        && Directory.EnumerateDirectories("/Library/Audio/Plug-Ins/HAL", "BlackHole*.driver").Any();

    public static bool IsVirtual(string name) => name.Contains("BlackHole", StringComparison.OrdinalIgnoreCase);

    internal static string? Native(Func<IntPtr> call)
    {
        try { return MacNative.TakeString(call()); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }
}

/// The system's default input: what meeting apps use when their microphone is "默认".
public static class MacDefaultInput
{
    public static string? Uid => MacVirtualMic.Native(MacNative.hy_default_input_uid);

    public static bool Set(string uid)
    {
        var st = MacNative.hy_set_default_input(uid);
        if (st != 0) Log.Debug($"routing: set default input {MacNative.Status(st)}");
        return st == 0;
    }
}

/// While interpreting is on, the system microphone is BlackHole, so whatever meeting app uses
/// "默认" hears only the interpreted voice; my own words are recorded from my real mic (the Mac
/// version of MicRouting, same settings).
public sealed class MacMicRouting(AppSettings settings)
{
    private static bool Active(string uid) => MacAudioDevices.Inputs().Any(d => d.Id == uid && !MacVirtualMic.IsVirtual(d.Name));

    /// The microphone I speak into, never the virtual one.
    public string? MyMicId()
    {
        if (settings.SpeakMicId is { } chosen && Active(chosen)) return chosen;
        if (settings.SpeakSavedMicId is { } saved && Active(saved)) return saved;
        if (MacDefaultInput.Uid is { } current && Active(current)) return current;
        return MacAudioDevices.Inputs().FirstOrDefault(d => !MacVirtualMic.IsVirtual(d.Name))?.Id;
    }

    public bool Routed => MacVirtualMic.Uid is { } v && MacDefaultInput.Uid == v;

    /// Puts the default mic where the settings say it should be. Safe to call any time.
    public void Apply()
    {
        var want = settings.SpeakEnabled && settings.SpeakRouteMic;
        var virtualMic = MacVirtualMic.Uid;
        var current = MacDefaultInput.Uid;
        if (want && virtualMic != null)
        {
            if (current == virtualMic) return;
            if (current != null && settings.SpeakSavedMicId != current)
            {
                settings.SpeakSavedMicId = current;
                settings.Save();
            }
            var ok = MacDefaultInput.Set(virtualMic);
            Log.Debug($"routing: default mic → BlackHole ({(ok ? "ok" : "failed")})");
        }
        else Restore();
    }

    /// Gives the default mic back, if we took it and nobody has changed it since.
    public void Restore()
    {
        if (settings.SpeakSavedMicId is not { } saved) return;
        var virtualMic = MacVirtualMic.Uid;
        if (virtualMic != null && MacDefaultInput.Uid == virtualMic && Active(saved))
        {
            var ok = MacDefaultInput.Set(saved);
            Log.Debug($"routing: default mic restored ({(ok ? "ok" : "failed")})");
        }
        settings.SpeakSavedMicId = null;
        settings.Save();
    }
}

/// A voice of the Mac's own (系统设置 › 辅助功能 › 朗读内容): `Quality` 1 default, 2 enhanced, 3 premium.
public sealed record MacVoice(string Id, string Name, string Language, int Quality);

/// The Mac's own voices. Picks one for a language code, the best quality first.
public static class MacVoices
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly object Lock = new();
    private static IReadOnlyList<MacVoice>? all;

    public static IReadOnlyList<MacVoice> All
    {
        get
        {
            lock (Lock) return all ??= Load();
        }
    }

    /// Read again (the user may have added voices in System Settings).
    public static void Refresh()
    {
        lock (Lock) all = null;
    }

    private static IReadOnlyList<MacVoice> Load()
    {
        var json = MacVirtualMic.Native(MacNative.hy_tts_voices_json);
        if (json == null) return [];
        var list = JsonSerializer.Deserialize<List<MacVoice>>(json, Json) ?? [];
        // Novelty voices (Bells, Bubbles…, "com.apple.speech.synthesis.voice.*") and the Eloquence
        // ones (Eddy, Flo…) have no place in a meeting.
        return list.Where(v => !v.Id.StartsWith("com.apple.speech.synthesis.voice.", StringComparison.Ordinal)
                            && !v.Id.StartsWith("com.apple.eloquence.", StringComparison.Ordinal))
            .OrderByDescending(v => v.Quality).ThenBy(v => v.Name, StringComparer.Ordinal).ToList();
    }

    public static bool Fits(MacVoice v, string code)
    {
        var lang = v.Language; // "zh-CN", "en-US"…
        return code switch
        {
            "zh-CN" => lang.Equals("zh-CN", StringComparison.OrdinalIgnoreCase),
            "zh-TW" => lang is "zh-TW" or "zh-HK",
            "yue" => lang is "zh-HK",
            _ => lang.StartsWith(code + "-", StringComparison.OrdinalIgnoreCase) || lang.Equals(code, StringComparison.OrdinalIgnoreCase),
        };
    }

    public static IEnumerable<MacVoice> For(string code) => All.Where(v => Fits(v, code));

    public static MacVoice? For(string code, string? preferredId) =>
        All.FirstOrDefault(v => v.Id == preferredId && Fits(v, code)) ?? For(code).FirstOrDefault();
}

/// 同声传译 on the Mac: my mic through Core Audio, BlackHole as the virtual mic, AVAudioEngine
/// playback and the Mac's own voices.
public sealed class MacSpeakPlatform : ISpeakPlatform
{
    public const int Rate = 24000;

    public bool VirtualMicInstalled => MacVirtualMic.Installed;
    public string MissingVirtualMic => L.T("还没装虚拟麦克风（BlackHole 2ch），先在设置 › 同声传译里安装");
    public IAudioSource OpenMic(string? id) => new MacMicSource(id);

    public bool HasVoice(string language, string? preferredVoice) => MacVoices.For(language, preferredVoice) != null;

    public string MissingVoice(string language) =>
        L.F("系统里没有{0}语音，这句没有播报：在「系统设置 › 辅助功能 › 朗读内容 › 系统声音」里添加", Languages.ChineseName(language));

    public Task<byte[]?> Synthesize(string text, string language, string? preferredVoice) => Task.Run(() =>
        MacVoices.For(language, preferredVoice) is { } voice ? Speak(text, voice) : null);

    /// The voice's speech as a 24 kHz WAV (the synthesizer hands its buffers over on the main thread:
    /// never called on it).
    private static unsafe byte[]? Speak(string text, MacVoice voice)
    {
        var samples = MacNative.hy_tts_synthesize(text, voice.Id, voice.Language, out var frames);
        if (samples == null) return null;
        try
        {
            if (frames <= 0 || frames > int.MaxValue / 2) return null;
            return Wav.Build(new ReadOnlySpan<byte>(samples, frames * 2), Rate);
        }
        finally { MacNative.hy_free((IntPtr)samples); }
    }

    /// Where the voice goes: the virtual mic, plus my speakers when monitoring (or only them for a try).
    private static List<IntPtr> Open(bool intoRoom, bool monitor, int rate)
    {
        var outs = new List<IntPtr>();
        if (intoRoom && MacVirtualMic.Uid is { } uid && MacNative.hy_out_open(uid, rate) is var room && room != IntPtr.Zero) outs.Add(room);
        if (monitor && MacNative.hy_out_open(null, rate) is var mine && mine != IntPtr.Zero) outs.Add(mine);
        if (outs.Count == 0) throw new InvalidOperationException("speak: no output opened");
        return outs;
    }

    private static unsafe void Push(List<IntPtr> outs, ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length < 2) return;
        fixed (byte* p = pcm)
            foreach (var o in outs) MacNative.hy_out_push(o, (short*)p, pcm.Length / 2);
    }

    private static async Task Drain(List<IntPtr> outs, CancellationToken ct)
    {
        while (outs.Any(o => MacNative.hy_out_pending(o) > 0)) await Task.Delay(50, ct);
        await Task.Delay(150, ct);
    }

    /// Plays streamed 24 kHz mono PCM as it arrives (the first words start before the rest exist).
    public async Task PlayStream(IAsyncEnumerable<byte[]> chunks, bool intoRoom, bool monitor, CancellationToken ct)
    {
        var outs = Open(intoRoom, monitor, Rate);
        try
        {
            // A chunk may end in the middle of a sample: its odd byte waits for the next one.
            byte? carry = null;
            var any = false;
            await foreach (var chunk in chunks.WithCancellation(ct))
            {
                if (chunk.Length == 0) continue;
                any = true;
                var data = chunk;
                if (carry is { } c)
                {
                    data = new byte[chunk.Length + 1];
                    data[0] = c;
                    chunk.CopyTo(data, 1);
                    carry = null;
                }
                if (data.Length % 2 == 1)
                {
                    carry = data[^1];
                    Push(outs, data.AsSpan(0, data.Length - 1));
                }
                else Push(outs, data);
            }
            if (!any) throw new InvalidDataException("speech: no audio");
            await Drain(outs, ct);
        }
        finally
        {
            foreach (var o in outs) MacNative.hy_out_close(o);
        }
    }

    public async Task PlayWav(byte[] wav, bool intoRoom, bool monitor)
    {
        var (pcm, rate) = Wav.Read(wav);
        var outs = Open(intoRoom, monitor, rate);
        try
        {
            Push(outs, pcm);
            await Drain(outs, CancellationToken.None);
        }
        finally
        {
            foreach (var o in outs) MacNative.hy_out_close(o);
        }
    }
}

/// 16-bit mono WAV, written and read back.
public static class Wav
{
    public static byte[] Build(ReadOnlySpan<byte> pcm, int rate)
    {
        var wav = new byte[44 + pcm.Length];
        var s = wav.AsSpan();
        "RIFF"u8.CopyTo(s);
        BinaryPrimitives.WriteInt32LittleEndian(s[4..], 36 + pcm.Length);
        "WAVEfmt "u8.CopyTo(s[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(s[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(s[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(s[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(s[24..], rate);
        BinaryPrimitives.WriteInt32LittleEndian(s[28..], rate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(s[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(s[34..], 16);
        "data"u8.CopyTo(s[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(s[40..], pcm.Length);
        pcm.CopyTo(s[44..]);
        return wav;
    }

    /// The samples of a 16-bit PCM WAV (the first channel when there are more) and its rate.
    public static (byte[] Pcm, int Rate) Read(byte[] wav)
    {
        var s = wav.AsSpan();
        if (s.Length < 12 || !s[..4].SequenceEqual("RIFF"u8) || !s[8..12].SequenceEqual("WAVE"u8))
            throw new InvalidDataException("wav: not a RIFF/WAVE file");
        int rate = 0, channels = 1, bits = 16;
        var hasFmt = false;
        var at = 12;
        while (at <= s.Length - 8)
        {
            var id = s.Slice(at, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(s[(at + 4)..]);
            if (size < 0) throw new InvalidDataException("wav: negative chunk size");
            var body = at + 8;
            long chunkEnd = (long)body + size;
            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16 || chunkEnd > s.Length)
                    throw new InvalidDataException("wav: truncated fmt chunk");
                channels = BinaryPrimitives.ReadInt16LittleEndian(s[(body + 2)..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(s[(body + 4)..]);
                bits = BinaryPrimitives.ReadInt16LittleEndian(s[(body + 14)..]);
                hasFmt = true;
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (!hasFmt || bits != 16 || rate <= 0 || channels <= 0)
                    throw new InvalidDataException($"wav: {bits}-bit, {channels} ch at {rate} Hz");
                var remaining = s.Length - body;
                var length = Math.Min(size, remaining);
                var frameBytes = 2 * channels;
                var usable = length - length % frameBytes;
                if (usable <= 0) throw new InvalidDataException("wav: no data");
                var data = s.Slice(body, usable);
                if (channels == 1) return (data.ToArray(), rate);
                var mono = new byte[data.Length / channels];
                for (int i = 0, o = 0; i < data.Length; i += frameBytes, o += 2)
                {
                    mono[o] = data[i];
                    mono[o + 1] = data[i + 1];
                }
                return (mono, rate);
            }
            long next = chunkEnd + (size & 1);
            if (next <= at || next > s.Length) break;
            at = (int)next;
        }
        throw new InvalidDataException("wav: no data");
    }
}

/// The hold-to-talk key: a right-hand modifier, watched outside the app (输入监控).
public sealed unsafe class MacKeyWatch : IDisposable
{
    /// The key and its device-dependent flag (NX_DEVICER…KEYMASK).
    public static (int Keycode, ulong Mask) For(SpeakKey key) => key switch
    {
        SpeakKey.RightCommand => (54, 0x10),
        _ => (61, 0x40), // 右 Option, also for the Windows default (Mac laptops have no right Control)
    };

    /// The user lets the app see keys pressed in other apps.
    public static bool Allowed
    {
        get
        {
            try { return MacNative.hy_listen_permission() == 1; }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
        }
    }

    /// Asks once (the system shows its dialog the first time; later it only answers).
    public static bool Request() => MacNative.hy_listen_request() == 1;

    public event Action? Down;
    public event Action? Up;

    private readonly object gate = new();
    private bool disposed;
    private IntPtr handle;
    private GCHandle self;

    private MacKeyWatch() { }

    /// Null when the system won't let us see keys (no 输入监控).
    public static MacKeyWatch? Start(SpeakKey key)
    {
        var watch = new MacKeyWatch();
        watch.self = GCHandle.Alloc(watch);
        var (code, mask) = For(key);
        try
        {
            watch.handle = MacNative.hy_key_watch_start(code, mask, &OnKey, GCHandle.ToIntPtr(watch.self));
        }
        catch
        {
            if (watch.self.IsAllocated) watch.self.Free();
            throw;
        }
        if (watch.handle != IntPtr.Zero) return watch;
        if (watch.self.IsAllocated) watch.self.Free();
        return null;
    }

    public void Set(SpeakKey key)
    {
        lock (gate)
        {
            if (disposed || handle == IntPtr.Zero) return;
            var (code, mask) = For(key);
            MacNative.hy_key_watch_set(handle, code, mask);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void OnKey(int down, IntPtr ctx)
    {
        try
        {
            if (GCHandle.FromIntPtr(ctx).Target is not MacKeyWatch w) return;
            if (down == 1) w.Down?.Invoke();
            else w.Up?.Invoke();
        }
        catch (Exception e)
        {
            Log.Debug($"keywatch: handler threw {e.GetType().Name}");
        }
    }

    public void Dispose()
    {
        IntPtr h;
        GCHandle s;
        lock (gate)
        {
            if (disposed || handle == IntPtr.Zero)
            {
                disposed = true;
                return;
            }
            disposed = true;
            h = handle;
            s = self;
            handle = IntPtr.Zero;
            self = default;
        }
        // Native stop invalidates the tap and waits for the run loop thread to exit before returning,
        // so freeing the GCHandle afterward cannot race any in-flight callback.
        try { MacNative.hy_key_watch_stop(h); }
        finally { if (s.IsAllocated) s.Free(); }
    }
}
