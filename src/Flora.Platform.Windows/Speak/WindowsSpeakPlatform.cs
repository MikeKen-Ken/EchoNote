using Flora.Localization;
using Flora.Audio;
using Flora.Speech;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Windows.Media.SpeechSynthesis;

namespace Flora.Speak;

/// Windows' own voices (Settings › Time & language › Speech). Picks one for a language code.
public static class Voices
{
    public static IReadOnlyList<VoiceInformation> All => SpeechSynthesizer.AllVoices;

    public static bool Fits(VoiceInformation v, string code)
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

    public static VoiceInformation? For(string code, string? preferredId)
    {
        var all = All;
        return all.FirstOrDefault(v => v.Id == preferredId && Fits(v, code)) ?? all.FirstOrDefault(v => Fits(v, code));
    }

    private static readonly Dictionary<string, string> AllowedLocales = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh"] = "zh-CN", ["zh-CN"] = "zh-CN", ["zh-TW"] = "zh-TW", ["zh-HK"] = "zh-HK", ["yue"] = "zh-HK",
        ["en"] = "en-US", ["en-US"] = "en-US", ["en-GB"] = "en-GB", ["en-AU"] = "en-AU", ["en-CA"] = "en-CA", ["en-IN"] = "en-IN",
        ["ja"] = "ja-JP", ["ja-JP"] = "ja-JP",
        ["ko"] = "ko-KR", ["ko-KR"] = "ko-KR",
        ["de"] = "de-DE", ["de-DE"] = "de-DE",
        ["fr"] = "fr-FR", ["fr-FR"] = "fr-FR", ["fr-CA"] = "fr-CA",
        ["es"] = "es-ES", ["es-ES"] = "es-ES", ["es-MX"] = "es-MX",
        ["pt"] = "pt-BR", ["pt-BR"] = "pt-BR", ["pt-PT"] = "pt-PT",
        ["ru"] = "ru-RU", ["ru-RU"] = "ru-RU",
        ["it"] = "it-IT", ["it-IT"] = "it-IT",
        ["vi"] = "vi-VN", ["vi-VN"] = "vi-VN",
        ["th"] = "th-TH", ["th-TH"] = "th-TH",
        ["id"] = "id-ID", ["id-ID"] = "id-ID",
        ["ar"] = "ar-SA", ["ar-SA"] = "ar-SA", ["ar-EG"] = "ar-EG",
        ["tr"] = "tr-TR", ["tr-TR"] = "tr-TR",
        ["nl"] = "nl-NL", ["nl-NL"] = "nl-NL",
        ["pl"] = "pl-PL", ["pl-PL"] = "pl-PL",
        ["uk"] = "uk-UA", ["uk-UA"] = "uk-UA",
        ["hi"] = "hi-IN", ["hi-IN"] = "hi-IN",
        ["sv"] = "sv-SE", ["sv-SE"] = "sv-SE",
        ["da"] = "da-DK", ["da-DK"] = "da-DK",
        ["fi"] = "fi-FI", ["fi-FI"] = "fi-FI",
        ["nb"] = "nb-NO", ["nb-NO"] = "nb-NO",
        ["cs"] = "cs-CZ", ["cs-CZ"] = "cs-CZ",
        ["el"] = "el-GR", ["el-GR"] = "el-GR",
        ["he"] = "he-IL", ["he-IL"] = "he-IL",
        ["hu"] = "hu-HU", ["hu-HU"] = "hu-HU",
        ["ro"] = "ro-RO", ["ro-RO"] = "ro-RO",
        ["sk"] = "sk-SK", ["sk-SK"] = "sk-SK",
        ["bg"] = "bg-BG", ["bg-BG"] = "bg-BG",
        ["hr"] = "hr-HR", ["hr-HR"] = "hr-HR",
        ["ms"] = "ms-MY", ["ms-MY"] = "ms-MY",
        ["ca"] = "ca-ES", ["ca-ES"] = "ca-ES",
    };

    /// Resolves a language code against the strict Windows TTS locale allowlist.
    public static bool TryResolveLocale(string? code, out string locale)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            locale = "";
            return false;
        }
        return AllowedLocales.TryGetValue(code.Trim(), out locale!);
    }

    /// The Windows locale whose voice pack speaks a target language.
    /// Rejects unknown or unsafe language codes instead of passing them through verbatim.
    public static string Locale(string code) =>
        TryResolveLocale(code, out var locale)
            ? locale
            : throw new ArgumentException($"Unsupported voice language code.", nameof(code));

    public enum InstallResult { Installed, NeedsRestart, Cancelled, Failed }

    /// Adds Windows' own voice pack for a language: the "Text-to-speech" Feature on Demand, the same
    /// thing Settings › Time & language › Speech › Add voices installs. Needs administrator (UAC).
    public static async Task<InstallResult> Install(string code)
    {
        if (!TryResolveLocale(code, out var locale))
        {
            Log.Debug("voices: rejected unsupported language code");
            return InstallResult.Failed;
        }
        var capability = $"Language.TextToSpeech~~~{locale}~0.0.1.0";
        var script = $"try {{ Add-WindowsCapability -Online -Name '{capability}' -ErrorAction Stop | Out-Null; exit 0 }} catch {{ exit 1 }}";
        var encodedCommand = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encodedCommand}")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            });
            if (p == null) return InstallResult.Failed;
            await p.WaitForExitAsync();
            Log.Debug($"voices: {capability} exit {p.ExitCode}");
            if (p.ExitCode != 0) return InstallResult.Failed;
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            return InstallResult.Cancelled;
        }
        catch (Exception e)
        {
            Log.Debug($"voices: install failed ({e.GetType().Name}, 0x{e.HResult:X8})");
            return InstallResult.Failed;
        }
        return All.Any(v => Fits(v, code)) ? InstallResult.Installed : InstallResult.NeedsRestart;
    }
}

/// 同声传译 on Windows: my mic through WASAPI, VB-CABLE as the virtual mic, NAudio playback and
/// Windows' own voices.
public sealed class WindowsSpeakPlatform : ISpeakPlatform
{
    public bool VirtualMicInstalled => VirtualCable.Installed;
    public string MissingVirtualMic => L.T("还没装虚拟麦克风（VB-CABLE），先在设置里安装");
    public IAudioSource OpenMic(string? id) => new MicSource(id);

    public bool HasVoice(string language, string? preferredVoice) => Voices.For(language, preferredVoice) != null;

    public string MissingVoice(string language) =>
        L.F("系统里没有{0}语音，这句没有播报：在「设置 › 同声传译 › 播报声音」里一键安装", Languages.ChineseName(language));

    public async Task<byte[]?> Synthesize(string text, string language, string? preferredVoice)
    {
        var voice = Voices.For(language, preferredVoice);
        if (voice == null) return null;
        using var synth = new SpeechSynthesizer { Voice = voice };
        using var stream = await synth.SynthesizeTextToStreamAsync(text);
        var bytes = new byte[stream.Size];
        using (var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0)))
        {
            await reader.LoadAsync((uint)stream.Size);
            reader.ReadBytes(bytes);
        }
        return bytes;
    }

    /// Where the voice goes: the virtual mic, plus my speakers when monitoring (or only them for a try).
    /// Callers own and must dispose every returned <see cref="MMDevice"/>.
    private static List<MMDevice> Outputs(bool intoRoom, bool monitor)
    {
        var devices = new List<MMDevice>();
        try
        {
            if (intoRoom && VirtualCable.Input() is { } cable) devices.Add(cable);
            if (monitor)
            {
                using var enumerator = new MMDeviceEnumerator();
                devices.Add(enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia));
            }
            return devices;
        }
        catch
        {
            foreach (var d in devices)
            {
                try { d.Dispose(); } catch { }
            }
            throw;
        }
    }

    public Task PlayWav(byte[] wav, bool intoRoom, bool monitor)
    {
        var devices = Outputs(intoRoom, monitor);
        if (devices.Count == 0) return Task.CompletedTask;
        var tasks = new List<Task>(devices.Count);
        for (var i = 0; i < devices.Count; i++)
        {
            tasks.Add(Play(wav, devices[i]));
        }
        return Task.WhenAll(tasks);
    }

    /// Plays streamed 24 kHz mono PCM as it arrives (the first words start before the rest exist).
    public async Task PlayStream(IAsyncEnumerable<byte[]> chunks, bool intoRoom, bool monitor, CancellationToken ct)
    {
        var format = new WaveFormat(24000, 16, 1);
        var devices = Outputs(intoRoom, monitor);
        var outs = new List<(BufferedWaveProvider buffer, WasapiOut player)>(devices.Count);
        var started = false;
        var any = false;
        try
        {
            foreach (var d in devices)
            {
                var buffer = new BufferedWaveProvider(format) { BufferDuration = TimeSpan.FromSeconds(120), DiscardOnBufferOverflow = true };
                WasapiOut? player = null;
                try
                {
                    player = new WasapiOut(d, AudioClientShareMode.Shared, true, 100);
                    player.Init(buffer);
                    outs.Add((buffer, player));
                    player = null;
                }
                finally
                {
                    if (player != null)
                    {
                        try { player.Dispose(); } catch { }
                    }
                }
            }

            await foreach (var chunk in chunks.WithCancellation(ct))
            {
                if (chunk.Length == 0) continue;
                any = true;
                foreach (var (buffer, _) in outs) buffer.AddSamples(chunk, 0, chunk.Length);
                if (!started)
                {
                    started = true;
                    foreach (var (_, player) in outs) player.Play();
                }
            }
            if (!any) throw new InvalidDataException("speech: no audio");
            // Let what is buffered play out.
            while (outs.Any(o => o.buffer.BufferedDuration > TimeSpan.Zero)) await Task.Delay(50, ct);
            await Task.Delay(150, ct);
        }
        finally
        {
            foreach (var (_, player) in outs)
            {
                try { player.Dispose(); } catch { }
            }
            foreach (var d in devices)
            {
                try { d.Dispose(); } catch { }
            }
        }
    }

    private static Task Play(byte[] wav, MMDevice device)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MemoryStream? stream = null;
        WaveFileReader? reader = null;
        WasapiOut? output = null;
        try
        {
            stream = new MemoryStream(wav, writable: false);
            reader = new WaveFileReader(stream);
            output = new WasapiOut(device, AudioClientShareMode.Shared, true, 100);
            output.Init(reader);
            var localOutput = output;
            var localReader = reader;
            var localStream = stream;
            output.PlaybackStopped += (_, e) =>
            {
                try { localOutput.Dispose(); } catch { }
                try { localReader.Dispose(); } catch { }
                try { localStream.Dispose(); } catch { }
                try { device.Dispose(); } catch { }
                if (e.Exception != null) done.TrySetException(e.Exception);
                else done.TrySetResult();
            };
            output.Play();
            return done.Task;
        }
        catch (Exception ex)
        {
            try { output?.Dispose(); } catch { }
            try { reader?.Dispose(); } catch { }
            try { stream?.Dispose(); } catch { }
            try { device.Dispose(); } catch { }
            done.TrySetException(ex);
            return done.Task;
        }
    }
}
