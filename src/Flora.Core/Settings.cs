using System.Text.Json;

namespace Flora;

public enum DisplayMode { Notes, Subtitles }
/// The hold-to-talk key. `RightCommand` is the Mac's (where `RightCtrl`, the default, means 右 Option).
public enum SpeakKey { RightCtrl, RightAlt, RightCommand }
/// How named speakers appear in transcripts, notes and exports.
public enum SpeakerDisplayMode { Name, NameWithNumber, NumberOnly }
/// Visual theme across the app. System follows the OS appearance.
public enum ThemeMode { System, Light, Dark }

/// Every setting, saved as %APPDATA%\Flora\settings.json. Never holds an API key.
public sealed class AppSettings
{
    /// The AI services set up (notes, sentence translation, speaker names), and the one in use.
    public List<AiProvider> Providers { get; set; } = [];
    public string? ActiveProviderId { get; set; }

    public AiProvider? ActiveProvider() =>
        Providers.FirstOrDefault(p => p.Id == ActiveProviderId) ?? Providers.FirstOrDefault();

    /// "auto" follows the system languages; otherwise a target code ("zh-CN", "en"…).
    public string Target { get; set; } = "auto";
    public DisplayMode Display { get; set; } = DisplayMode.Notes;
    /// Interface only; subtitle and notes languages keep their own settings.
    public string UiLanguage { get; set; } = "auto";
    /// Visual theme across all windows, the live panel, and floating subtitles.
    public ThemeMode Theme { get; set; } = ThemeMode.System;

    public static ThemeMode NextTheme(ThemeMode current) => current switch
    {
        ThemeMode.System => ThemeMode.Light,
        ThemeMode.Light => ThemeMode.Dark,
        _ => ThemeMode.System,
    };

    public static ThemeMode ParseTheme(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "light" => ThemeMode.Light,
        "dark" => ThemeMode.Dark,
        _ => ThemeMode.System,
    };
    /// Listen to the microphone too, beside what the PC plays: my own words, or a room round one
    /// mic. On by default, as a meeting app records both ends.
    public bool ListenMic { get; set; } = true;
    /// The microphone listened to (an endpoint id); null: my real one, never the virtual cable.
    public string? ListenMicId { get; set; }
    /// Keep the live panel and subtitles out of screenshots, recordings and screen shares (with a
    /// badge). Existing profiles retain their explicit preference.
    public bool HideFromCaptures { get; set; } = true;
    /// Translate the subtitles. Off by default: many meetings only need the words and the notes,
    /// and with it off nothing is sent to a translator.
    public bool TranslationOn { get; set; }
    /// The free translator for the line being said (and whole lines without an AI service):
    /// "auto" or an engine id from MachineTranslators.
    public string MachineTranslator { get; set; } = MachineTranslators.Auto;
    /// Tell the other side's voices apart (发言人 1、发言人 2…). On by default.
    public bool SpeakerVoices { get; set; } = true;
    /// After a meeting, check who said what again over its whole recording (kept until then). On by default.
    public bool RedoSpeakers { get; set; } = true;
    /// Default way named speakers appear across transcripts, notes and exports.
    public SpeakerDisplayMode SpeakerDisplay { get; set; } = SpeakerDisplayMode.Name;
    /// Custom trigger keywords that prompt earlier AI speaker-name extraction; null uses SpeakerNameGuess.DefaultKeywords.
    public List<string>? SpeakerNameKeywords { get; set; }
    // Local opt-in is scoped to an exact service configuration. Never save a credential here.
    public string? AutoCoachTarget { get; set; }
    // Earlier opt-ins covered only a short window of speech.
    public bool AutoCoachCumulative { get; set; }
    public bool AutoCoachRoom { get; set; }
    /// Notes updated every ~45 s while the meeting runs; off, written once when it ends (issue #3: tokens).
    public bool LiveNotes { get; set; } = true;
    /// Live focus / AI coach ("实时重点") starts automatically on meetings when enabled and an AI service is configured. Off by default.
    public bool LiveFocus { get; set; } = false;
    // Device preferences, never authorization to start a coach or send speech.
    private int focusSeconds = 10, notesSeconds = 45;
    public int FocusIntervalSeconds
    {
        get => focusSeconds;
        set => focusSeconds = MeetingUpdates.FocusIntervals.Contains(value) ? value : 10;
    }
    public int NotesIntervalSeconds
    {
        get => notesSeconds;
        set => notesSeconds = MeetingUpdates.NotesIntervals.Contains(value) ? value : 45;
    }

    public bool TrySaveLiveUpdates(bool live, int focus, int notes) =>
        TrySaveLiveUpdates(live, focus, notes, LiveFocus);

    public bool TrySaveLiveUpdates(bool live, int focus, int notes, bool liveFocus)
    {
        var previous = (LiveNotes, LiveFocus, FocusIntervalSeconds, NotesIntervalSeconds);
        (LiveNotes, LiveFocus, FocusIntervalSeconds, NotesIntervalSeconds) = (live, liveFocus, focus, notes);
        if (TrySave()) return true;
        (LiveNotes, LiveFocus, FocusIntervalSeconds, NotesIntervalSeconds) = previous;
        return false;
    }
    /// Correct recognized text against the glossary (its misheard spellings and sound-alikes). On by default.
    public bool GlossaryOn { get; set; } = true;
    /// When a line has words that sound close to a glossary term, ask the AI whether they were
    /// misheard. Off by default: it uses the user's AI quota.
    public bool GlossaryAiCheck { get; set; }
    public double SubtitleFontSize { get; set; } = 26;
    /// Whole-window opacity (0.35–1.0) for the Windows live panel & floating subtitles and Android floating subtitle bar.
    public double OverlayOpacity { get; set; } = 1.0;
    public static double ClampOpacity(double value) =>
        Math.Clamp(double.IsNaN(value) || double.IsInfinity(value) ? 1.0 : value, 0.35, 1.0);
    /// How large the reading text is (transcript lines and notes, in the live panel and the records
    /// window): 1.0 is the original size, 0.8–2.0. The floating subtitles keep their own size.
    public double ReadingScale { get; set; } = 1.0;
    public static double ClampReadingScale(double value) =>
        Math.Clamp(double.IsNaN(value) || double.IsInfinity(value) ? 1.0 : value, 0.8, 2.0);
    /// Persisted desktop layout and replay preferences.
    public double SidebarWidth { get; set; } = 268;
    public bool SidebarCollapsed { get; set; }
    public double RecordSplitRatio { get; set; } = 0.5;
    public double LiveSplitRatio { get; set; } = 0.5;
    public double AudioPlaybackRate { get; set; } = 1.0;
    public WindowBounds? SubtitleBounds { get; set; }

    public sealed class WindowBounds
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
    }

    public static double ClampSidebarWidth(double value) =>
        Math.Clamp(double.IsFinite(value) ? value : 268, 200, 460);

    public static double ClampSplitRatio(double value) =>
        Math.Clamp(double.IsFinite(value) ? value : 0.5, 0.22, 0.78);

    public static double ClampPlaybackRate(double value) =>
        Math.Clamp(double.IsFinite(value) ? value : 1.0, 0.75, 2.0);

    /// Validates saved floating subtitle coordinates against the current virtual desktop.
    /// Falls back to the primary work area bottom-center when disconnected monitors leave the window off-screen.
    public static WindowBounds ClampWindowBounds(
        WindowBounds? saved,
        double vLeft, double vTop, double vWidth, double vHeight,
        double workLeft, double workTop, double workWidth, double workHeight)
    {
        var defaultWidth = Math.Min(1000, Math.Max(320, workWidth * 0.66));
        var fallback = new WindowBounds
        {
            Width = defaultWidth,
            Height = 160,
            Left = workLeft + (workWidth - defaultWidth) / 2,
            Top = Math.Max(workTop, workTop + workHeight - 200),
        };
        if (saved == null ||
            !double.IsFinite(saved.Left) || !double.IsFinite(saved.Top) ||
            !double.IsFinite(saved.Width) || !double.IsFinite(saved.Height) ||
            saved.Width < 200 || saved.Height < 40 ||
            vWidth <= 0 || vHeight <= 0)
        {
            return fallback;
        }

        var vRight = vLeft + vWidth;
        var vBottom = vTop + vHeight;
        var width = Math.Clamp(saved.Width, 320, Math.Max(320, vWidth));
        var height = Math.Clamp(saved.Height, 60, Math.Max(60, vHeight));
        var overlapW = Math.Min(saved.Left + width, vRight) - Math.Max(saved.Left, vLeft);
        var overlapH = Math.Min(saved.Top + height, vBottom) - Math.Max(saved.Top, vTop);
        if (overlapW < Math.Min(120, width * 0.3) || overlapH < Math.Min(48, height * 0.4))
            return fallback;

        var left = Math.Clamp(saved.Left, vLeft, Math.Max(vLeft, vRight - width));
        var top = Math.Clamp(saved.Top, vTop, Math.Max(vTop, vBottom - Math.Min(height, 140)));
        return new WindowBounds { Left = left, Top = top, Width = width, Height = height };
    }
    /// The notes template new meetings use (built-in id or one of the user's).
    public string DefaultTemplateId { get; set; } = NoteTemplates.DefaultId;
    /// "auto": the notes follow the subtitles' target language.
    public string NotesLanguage { get; set; } = "auto";

    public bool SpeakEnabled { get; set; }
    public SpeakKey SpeakKey { get; set; } = SpeakKey.RightCtrl;
    /// What I speak into the room: "auto" is the language the other side last spoke.
    public string SpeakTarget { get; set; } = "auto";
    /// The Windows voice for speak-back, per language code; empty picks the first that fits.
    public Dictionary<string, string> Voices { get; set; } = new();
    /// Also play what is spoken into the room on my own speakers.
    public bool SpeakMonitor { get; set; }
    /// While interpreting is on, make "CABLE Output" the system's default microphone, so meeting apps on
    /// "default" hear the interpreted voice with no setup; switched back when it goes off or the app quits.
    public bool SpeakRouteMic { get; set; } = true;
    /// The microphone I speak into (an endpoint id); null: the system default from before the switch.
    public string? SpeakMicId { get; set; }
    /// The default microphone the switch replaced, kept on disk so a crash still gets it back next start.
    public string? SpeakSavedMicId { get; set; }
    private VoiceCloneSettings voiceClone = new();
    /// Cloud voice cloning ("我的声音") preferences for simultaneous interpretation; API keys live only in AIKey.
    public VoiceCloneSettings VoiceClone
    {
        get => voiceClone;
        set => voiceClone = value ?? new();
    }

    public bool FollowMeetingApps { get; set; } = true;
    public MeetingEndWatch.Silence SilenceEnd { get; set; } = MeetingEndWatch.Silence.Prompt;
    public int SilenceMinutes { get; set; } = 10;

    public bool LaunchAtLogin { get; set; }
    /// Prefer China mirror (hf-mirror) when downloading on-device speech models; falls back to official hosts on failure.
    public bool ChinaMirror { get; set; } = true;
    /// On-device speech recognition model id ("sensevoice", "whisper-base", "whisper-small").
    public string AsrModel { get; set; } = "sensevoice";
    /// Spoken language hint for multilingual Whisper models ("auto" or ISO code like "ru", "de", "fr").
    public string AsrLanguage { get; set; } = "auto";
    /// When true, replaces on-device ASR inference with a configured remote ASR HTTP API (local Silero VAD still segments speech).
    public bool UseRemoteAsr { get; set; }
    /// When using local ASR, optionally send each finished utterance to the configured remote ASR in the background to refine accuracy.
    public bool RefineWithRemoteAsr { get; set; }
    private Speech.RemoteAsrSettings remoteAsr = new();
    /// Remote ASR configuration (DeepSeek ASR / OpenAI-compatible `/audio/transcriptions`); API key lives only in AIKey.
    public Speech.RemoteAsrSettings RemoteAsr
    {
        get => remoteAsr;
        set => remoteAsr = value ?? new();
    }
    /// CPU threads the on-device recognizer uses (1–8). Fewer: quieter and lighter beside other apps.
    public int AsrThreads { get; set; } = 4;
    public static int ClampAsrThreads(int value) => Math.Clamp(value, 1, 8);
    /// A click on the tray icon starts recording at once. Off by default: the click opens the live
    /// panel, and recording starts with its 开始会议 button, so nothing is recorded by accident.
    public bool TrayClickStarts { get; set; }
    /// Automatically run AI vision description on captured meeting screenshots when an AI service is configured.
    public bool SnapshotVisionOn { get; set; } = true;
    /// Optional local compressed audio retention for click-to-replay transcript verification (off by default, never synced).
    public bool KeepAudio { get; set; }
    /// Automatic retention window in days for locally kept meeting audio (0 = keep until deleted).
    public int AudioRetentionDays { get; set; } = 30;
    /// Notify when a meeting app activates the microphone while Flora is idle (never auto-records without user click).
    public bool MeetingDetectPrompt { get; set; } = true;
    /// Android floating bilingual subtitle overlay toggle (requires SYSTEM_ALERT_WINDOW on demand).
    public bool AndroidFloatingSubtitles { get; set; }
    public bool OnboardingDone { get; set; }
    /// Optional WebDAV cloud sync configuration (passwords and E2EE passphrases live only in AIKey).
    public Sync.SyncSettings Sync { get; set; } = new();

    private static string File => Path.Combine(Paths.Roaming, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (System.IO.File.Exists(File))
                return JsonSerializer.Deserialize<AppSettings>(System.IO.File.ReadAllText(File), Json.Options) ?? new();
        }
        catch (Exception e)
        {
            Log.Debug($"settings: unreadable ({e.GetType().Name}), using defaults");
        }
        return new();
    }

    public void Save() => TrySave();

    public bool TrySave()
    {
        try
        {
            Directory.CreateDirectory(Paths.Roaming);
            var path = File;
            var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None, 16384))
                {
                    JsonSerializer.Serialize(fs, this, Json.Options);
                    fs.Flush(flushToDisk: true);
                }
                System.IO.File.Move(staging, path, overwrite: true);
                return true;
            }
            finally { if (System.IO.File.Exists(staging)) System.IO.File.Delete(staging); }
        }
        catch (Exception e)
        {
            Log.Debug($"settings: save failed ({e.GetType().Name})");
            return false;
        }
    }
}
