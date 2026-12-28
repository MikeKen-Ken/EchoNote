using Flora.Audio;
using Flora.Localization;
using Flora.Speech;

namespace Flora.Speak;

/// What 同声传译 needs from the computer: the microphone I speak into, the virtual microphone the
/// meeting app listens to, playback and the system's own voices. Windows: NAudio, VB-CABLE and WinRT
/// voices; Mac: Core Audio, BlackHole and AVSpeechSynthesizer.
public interface ISpeakPlatform
{
    /// The virtual microphone is there to speak into.
    bool VirtualMicInstalled { get; }
    /// What to tell the user when it isn't (each platform names its own).
    string MissingVirtualMic { get; }
    /// My microphone (never the virtual one), 16 kHz mono.
    IAudioSource OpenMic(string? id);
    /// Streamed 24 kHz mono 16-bit PCM, played as it arrives: into the virtual mic when `intoRoom`,
    /// and to my own speakers when `monitor`.
    Task PlayStream(IAsyncEnumerable<byte[]> pcm, bool intoRoom, bool monitor, CancellationToken ct);
    /// A whole WAV, to the same places.
    Task PlayWav(byte[] wav, bool intoRoom, bool monitor);
    /// The system has a voice for the language (the preferred one, or any).
    bool HasVoice(string language, string? preferredVoice);
    /// The text in the system's voice for the language, as a WAV; null when it has none.
    Task<byte[]?> Synthesize(string text, string language, string? preferredVoice);
    /// What to tell the user when the system has no voice for the language.
    string MissingVoice(string language);
}

/// 同声传译: hold the key and speak: my real mic → SenseVoice → translation → my voice, Ming or a
/// system voice → the virtual mic. Never speaks untranslated text into the room.
public sealed class SpeakEngine
{
    public enum State { Idle, Recording, Working, Speaking }

    private State status;
    public State Status
    {
        get { lock (gate) return status; }
    }
    public event Action? StateChanged;
    /// A user-facing problem ("没装虚拟麦克风"…).
    public event Action<string>? Problem;
    /// What was said and what was spoken into the room.
    public event Action<string, string, string, string>? Spoke; // src, srcLang, dst, dstLang

    private readonly AppSettings settings;
    private readonly ISpeechRecognizer recognizer;
    private readonly TranslationService translator;
    private readonly Func<string?> theirLanguage;
    private readonly Func<IReadOnlyList<string>> systemLanguages;
    private readonly ISpeakPlatform? platform;
    private IAudioSource? mic;
    private readonly List<float> recorded = [];
    private readonly object gate = new();
    private DateTime pressedAt;

    private readonly AiClient? ai;
    private volatile bool monitorPlaying;
    private long monitorTailUntilTick;
    /// True while translated speak-back or voice preview is playing to the local speakers/headphones
    /// (plus a short drain tail so loopback capture does not re-capture our own voice as a new speaker).
    public bool IsMonitoringPlayback =>
        monitorPlaying || Environment.TickCount64 < Interlocked.Read(ref monitorTailUntilTick);
    /// The microphone I speak into (never the virtual one, which may be the system default while interpreting).
    public Func<string?> MyMic { get; set; } = () => null;

    /// `platform`: null in tests, which play through `PlayStreamOverride` and have no system voices.
    public SpeakEngine(AppSettings settings, ISpeechRecognizer recognizer, TranslationService translator,
        Func<string?> theirLanguage, Func<IReadOnlyList<string>> systemLanguages, AiClient? ai = null, ISpeakPlatform? platform = null)
    {
        this.ai = ai;
        this.settings = settings;
        this.recognizer = recognizer;
        this.translator = translator;
        this.theirLanguage = theirLanguage;
        this.systemLanguages = systemLanguages;
        this.platform = platform;
    }

    private void Set(State s)
    {
        lock (gate) status = s;
        StateChanged?.Invoke();
    }

    /// The language spoken into the room. Never returns "auto" or empty: multilingual Whisper lines
    /// with unknown Latin language ("auto") fall back to the default opposite language (e.g. "en").
    public string Target() => ResolveTarget(settings.SpeakTarget, theirLanguage(), systemLanguages());

    public static string ResolveTarget(string? speakTarget, string? theirLanguage, IReadOnlyList<string> systemLanguages)
    {
        if (!string.IsNullOrWhiteSpace(speakTarget) && !speakTarget.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return speakTarget;
        var mine = Languages.MyLanguage(systemLanguages);
        if (!string.IsNullOrWhiteSpace(theirLanguage)
            && !theirLanguage.Equals("auto", StringComparison.OrdinalIgnoreCase)
            && !Languages.SameLanguage(theirLanguage, mine))
            return theirLanguage == "yue" ? "zh-TW" : theirLanguage;
        return mine.StartsWith("zh") ? "en" : "zh-CN";
    }

    private bool ReadyToSpeak()
    {
        if (platform is { VirtualMicInstalled: true }) return true;
        Problem?.Invoke(platform?.MissingVirtualMic ?? L.T("还没装虚拟麦克风（VB-CABLE），先在设置里安装"));
        return false;
    }

    public void Press()
    {
        lock (gate)
        {
            if (status != State.Idle) return;
            status = State.Recording;
            recorded.Clear();
            pressedAt = DateTime.Now;
        }
        if (!ReadyToSpeak())
        {
            Set(State.Idle);
            return;
        }
        IAudioSource? opened = null;
        try
        {
            opened = platform!.OpenMic(MyMic());
            opened.Samples += s => { lock (gate) recorded.AddRange(s); };
            opened.Failed += m => Problem?.Invoke(m);
            lock (gate)
            {
                if (status != State.Recording)
                {
                    try { opened.Dispose(); } catch { }
                    return;
                }
                mic = opened;
            }
            opened.Start();
            Log.Debug("speak: press");
            StateChanged?.Invoke();
        }
        catch (Exception e)
        {
            IAudioSource? toDispose;
            lock (gate)
            {
                toDispose = mic ?? opened;
                mic = null;
                status = State.Idle;
            }
            try { toDispose?.Dispose(); } catch { }
            Log.Debug($"speak: press failed ({e.GetType().Name})");
            Problem?.Invoke(L.T("无法打开麦克风：") + e.Message);
            StateChanged?.Invoke();
        }
    }

    public void Release()
    {
        IAudioSource? toDispose;
        float[] audio;
        TimeSpan held;
        bool shortHold;
        lock (gate)
        {
            if (status != State.Recording) return;
            toDispose = mic;
            mic = null;
            audio = recorded.ToArray();
            held = DateTime.Now - pressedAt;
            shortHold = held < TimeSpan.FromMilliseconds(400) || audio.Length < Recognizer.SampleRate / 3;
            status = shortHold ? State.Idle : State.Working;
        }
        try { toDispose?.Dispose(); } catch { }
        Log.Debug($"speak: release {held.TotalMilliseconds:0} ms, {audio.Length} samples");
        StateChanged?.Invoke();
        if (shortHold) return;
        _ = Task.Run(() => Process(audio));
    }

    /// Translates typed text and speaks it into the virtual microphone using the exact same
    /// translation safety check and TTS pipeline as voice speak-back.
    public bool SpeakText(string rawText)
    {
        lock (gate)
        {
            if (status != State.Idle) return false;
        }
        var text = rawText?.Trim() ?? "";
        if (!text.Any(char.IsLetterOrDigit))
        {
            Problem?.Invoke(L.T("输入要转译播报的内容"));
            return false;
        }
        if (!ReadyToSpeak()) return false;
        lock (gate)
        {
            if (status != State.Idle) return false;
            status = State.Working;
        }
        StateChanged?.Invoke();
        var srcLang = Languages.FromRecognizer(null, text);
        _ = Task.Run(() => TranslateAndSpeak(text, srcLang));
        return true;
    }

    private async Task Process(float[] audio)
    {
        try
        {
            var r = recognizer.Recognize(audio);
            var text = HeardText.Clean(r.Text);
            if (!text.Any(char.IsLetter))
            {
                Problem?.Invoke(L.T("没听清，再说一次"));
                Set(State.Idle);
                return;
            }
            await TranslateAndSpeak(text, r.Lang);
        }
        catch (Exception e)
        {
            Log.Debug($"speak: failed ({e.GetType().Name})");
            Problem?.Invoke(L.T("说话功能出错：") + e.Message);
            Set(State.Idle);
        }
    }

    private async Task TranslateAndSpeak(string text, string srcLang)
    {
        try
        {
            var target = Target();
            string spoken;
            if (Languages.SameLanguage(srcLang, target))
            {
                // Already in their language: say it as it was said.
                spoken = text;
            }
            else
            {
                var t = await translator.Translate(text, srcLang, target, TranslationService.Kind.Speak);
                if (t == null || !TranslationService.LooksTranslated(text, t, target))
                {
                    Problem?.Invoke(L.T("翻译没成功，这句没有说出去"));
                    Log.Debug("speak: no usable translation, nothing spoken");
                    return;
                }
                spoken = t;
            }
            Spoke?.Invoke(text, srcLang, spoken, target);
            Set(State.Speaking);
            await SayIntoRoom(spoken, target);
        }
        catch (Exception e)
        {
            Log.Debug($"speak: failed ({e.GetType().Name})");
            Problem?.Invoke(L.T("说话功能出错：") + e.Message);
        }
        finally
        {
            Set(State.Idle);
        }
    }

    /// Ming's built-in voice for a language (nil: Ming has none for it), and its `language_id`.
    public static (string Voice, string? Language)? MingVoice(string code)
    {
        var k = code.Split('-')[0];
        return k switch
        {
            "en" => ("US_Emma", null),
            "zh" or "yue" => ("灵小雅", null),
            "ja" or "ko" or "de" or "fr" or "es" => ("US_Emma", k),
            _ => null,
        };
    }

    /// Optional test hook replacing playback in unit tests without touching real audio hardware.
    internal Func<IAsyncEnumerable<byte[]>, bool, CancellationToken, Task>? PlayStreamOverride { get; set; }

    private async Task RunWithMonitorGuard(bool intoRoom, Func<Task> play)
    {
        var monitoring = !intoRoom || settings.SpeakMonitor;
        if (!monitoring)
        {
            await play();
            return;
        }
        monitorPlaying = true;
        try
        {
            await play();
        }
        finally
        {
            // Keep loopback/mic muted briefly after playback returns so hardware render buffers drain cleanly.
            Interlocked.Exchange(ref monitorTailUntilTick, Environment.TickCount64 + 450);
            monitorPlaying = false;
        }
    }

    /// Where the voice goes: the virtual mic, plus my speakers when monitoring (or only them for a try).
    private bool Monitor(bool intoRoom) => !intoRoom || settings.SpeakMonitor;

    private Task PlayChunks(IAsyncEnumerable<byte[]> chunks, bool intoRoom, CancellationToken ct = default) =>
        RunWithMonitorGuard(intoRoom, () => PlayStreamOverride != null
            ? PlayStreamOverride(chunks, intoRoom, ct)
            : platform?.PlayStream(chunks, intoRoom, Monitor(intoRoom), ct) ?? Task.CompletedTask);

    /// Speaks `text` into the virtual mic: cloud cloned voice ("我的声音") when enabled, else Ming
    /// with an Ant Ling service (natural voices, every language it has), else a system voice.
    public async Task SayIntoRoom(string text, string language, bool intoRoom = true)
    {
        if (settings.VoiceClone.Enabled && ai?.CanUseVoiceClone == true)
        {
            try
            {
                await PlayChunks(ai.CloneSpeech(text, language), intoRoom);
                Log.Debug("speak: voiced by voice-clone");
                return;
            }
            catch (Exception e)
            {
                Log.Debug($"speak: voice-clone failed {e.GetType().Name}, falling back");
            }
        }
        var chosen = settings.Voices.GetValueOrDefault(language);
        var useSystemVoice = chosen != null && platform?.HasVoice(language, chosen) == true;
        if (!useSystemVoice && ai?.HasMingVoices == true && MingVoice(language) is { } ming)
        {
            try
            {
                await PlayChunks(ai.Speech(text, ming.Voice, ming.Language), intoRoom);
                Log.Debug("speak: voiced by ming");
                return;
            }
            catch (Exception e)
            {
                Log.Debug($"speak: ming failed ({e.GetType().Name}), using a system voice");
            }
        }
        var wav = platform == null ? null : await platform.Synthesize(text, language, chosen);
        if (wav == null)
        {
            Problem?.Invoke(platform?.MissingVoice(language)
                ?? L.F("系统里没有{0}语音，这句没有播报：在「设置 › 同声传译 › 播报声音」里一键安装", Languages.ChineseName(language)));
            return;
        }
        await RunWithMonitorGuard(intoRoom, () => platform!.PlayWav(wav, intoRoom, Monitor(intoRoom)));
        Log.Debug("speak: voiced by a system voice");
    }

    /// Streams the enrolled cloned voice directly to local speakers for Settings preview without silent fallback.
    public async Task PreviewClonedVoiceAsync(string text, string language, CancellationToken ct = default)
    {
        if (ai == null) throw new InvalidOperationException("AI client is not configured.");
        await PlayChunks(ai.CloneSpeech(text, language, requireEnabled: false, ct), intoRoom: false, ct);
    }
}
