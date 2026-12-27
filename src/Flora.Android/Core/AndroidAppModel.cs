using System.Globalization;
using Android.Content;
using Android.OS;
using Flora.App.Platform;
using Flora.Audio;
using Flora.Localization;
using Flora.Speech;
using Flora.Sync;

namespace Flora.App.Core;

/// Product identity shared across Android UI surfaces.
public static class Brand
{
    public static string Name => L.T("拾声 · EchoNote");
    public static string Tagline => L.T("会议实时字幕与纪要");
}

internal sealed record MeetingStart(string? ResumeId, MeetingUpdates Updates);

/// Coordinates Flora.Core engines on Android and marshals worker-thread events onto the main Looper.
public sealed partial class AndroidAppModel
{
    public AppSettings Settings { get; }
    public SessionStore Store { get; }
    public AiClient Ai { get; }
    public ModelStore Models { get; }
    public TranslationService Translator { get; }
    public NotesEngine Notes { get; }
    public Glossary Glossary { get; }
    public VoiceLibrary Voices { get; }
    public List<NoteTemplate> MyTemplates { get; }
    public SyncEngine Sync { get; }
    public AndroidUpdater Updates { get; }
    public MeetingController? Meeting { get; private set; }
    public ISpeechRecognizer? Recognizer { get; private set; }

    public IReadOnlyList<NoteTemplate> Templates => NoteTemplates.All(MyTemplates);

    public NoteTemplate TemplateFor(Session? s) =>
        NoteTemplates.Find(s?.TemplateId ?? Settings.DefaultTemplateId, MyTemplates);

    public SpeakerDisplayMode SpeakerDisplayFor(Session? s) =>
        SpeakerLabels.DisplayModeOf(s, Settings.SpeakerDisplay);

    public bool IsListening => Meeting?.IsListening == true;
    public bool IsPaused => Meeting?.IsPaused == true;
    public string? LiveSessionId => Meeting?.SessionId;
    public bool IsMicMuted { get; private set; }
    public bool IsMicSilenced { get; private set; }
    public MeetingController.Subtitle? CurrentSubtitle { get; private set; }
    public MeetingEndWatch.Pending? CurrentEndPending { get; private set; }

    /// Bound by MeetingForegroundService so idle memory cleanup and cold-start checks know when background work is active.
    public Func<bool> IsBackgroundServiceBusy { get; set; } = () => false;
    internal Func<Context, MeetingStart, Task>? OnStartMeetingRequested { get; set; }
    public Action<Context>? OnStopMeetingRequested { get; set; }

    public event Action? StateChanged;
    public event Action<string>? MeetingEnded;
    public event Action<MeetingController.Subtitle>? Subtitle;
    public event Action<string>? LineChanged;
    public event Action<MeetingEndWatch.Pending?>? EndPending;
    public event Action? NotesChanged;
    public event Action<string>? Toast;
    public event Action<bool>? MicSilencedChanged;

    private readonly Handler mainHandler = new(Looper.MainLooper!);
    private readonly object engineGate = new();
    private readonly object speakerCacheGate = new();
    private readonly SemaphoreSlim listenGate = new(1, 1);
    private SpeakerLookupCache? speakerCache;
    // Draft survives fragment replacement but never an app restart or a completed start.
    internal MeetingUpdates Preparation { get; set; } = MeetingUpdates.Defaults;
    private volatile MeetingUpdates activeUpdates = MeetingUpdates.Defaults;
    public bool LiveNotes => activeUpdates.LiveNotes(Settings) &&
        (LiveSessionId is not { } id || Store.Get(id)?.AutomaticNotesDisabled == false);
    public int NotesInterval => activeUpdates.NotesInterval(Settings);
    public int FocusInterval => activeUpdates.FocusInterval(Settings);
    private Task<bool>? loading;
    private bool isLoading;
    private int startingCount;
    private long stopEpoch;
    private ListenEngine? listenEngine;
    private Voiceprints? voiceprints;
    private bool printsFailed;
    private Task? speakerDownload;

    private const string PrivacyPrefsName = "flora_privacy_prefs";
    private const string KeyBlockScreenCapture = "block_screen_capture";

    /// Opt-in device-local preference mapping Android FLAG_SECURE across main and detail activities.
    public bool BlockScreenCapture
    {
        get
        {
            var prefs = global::Android.App.Application.Context.GetSharedPreferences(PrivacyPrefsName, FileCreationMode.Private);
            return prefs?.GetBoolean(KeyBlockScreenCapture, false) == true;
        }
        set
        {
            var prefs = global::Android.App.Application.Context.GetSharedPreferences(PrivacyPrefsName, FileCreationMode.Private);
            prefs?.Edit()?.PutBoolean(KeyBlockScreenCapture, value)?.Apply();
            Ui(() => StateChanged?.Invoke());
        }
    }

    public void ApplyScreenSecurity(global::Android.App.Activity activity)
    {
        var window = activity.Window;
        if (window == null) return;
        if (BlockScreenCapture) window.AddFlags(global::Android.Views.WindowManagerFlags.Secure);
        else window.ClearFlags(global::Android.Views.WindowManagerFlags.Secure);
    }

    public AndroidAppModel()
    {
        Settings = AppSettings.Load();
        // Android always records locally and separates speakers, including existing installations.
        Settings.KeepAudio = true;
        Settings.SpeakerVoices = true;
        L.SetLanguage(L.Resolve(Settings.UiLanguage, SystemLanguages().FirstOrDefault()));

        Store = new SessionStore();
        Models = new ModelStore { PreferChinaMirror = Settings.ChinaMirror };
        if (Settings.UseRemoteAsr && Models.IsVadReady) PrepareSpeakerModel();
        Ai = new AiClient { Provider = Settings.ActiveProvider };
        Ai.Settings = () => Settings;
        Ai.Refresh();

        Translator = new TranslationService(Ai);
        MyTemplates = NoteTemplates.LoadMine();
        Glossary = new Glossary();
        Voices = new VoiceLibrary();
        Updates = new AndroidUpdater(global::Android.App.Application.Context, Ui, () => Settings.ChinaMirror);
        Notes = new NotesEngine(Ai, Store)
        {
            Template = TemplateFor,
            SpeakerDisplay = SpeakerDisplayFor,
            Terms = Glossary,
            Live = () => LiveNotes,
            LiveIntervalSeconds = () => NotesInterval,
            Language = () => Languages.EnglishName(Settings.NotesLanguage != "auto"
                ? Settings.NotesLanguage
                : Settings.Target != "auto" ? Settings.Target : Languages.MyLanguage(SystemLanguages())),
        };

        coach = new LiveCoach(Ai, () => Notes.Language())
        {
            AutomaticIntervalSeconds = () => FocusInterval
        };
        coach.BriefReady += Store.RecordCoach;
        coach.Changed += OnCoachChanged;
        StateChanged += SyncCoach;
        LineChanged += _ => ObserveCoach();

        Translator.Terms = Glossary;
        Translator.Machine = () => Settings.MachineTranslator;
        Glossary.CurrentTemplate = () => LiveSessionId is { } live
            ? TemplateFor(Store.Get(live)).Id
            : Settings.DefaultTemplateId;

        Ai.Changed += () => Ui(() => StateChanged?.Invoke());
        Sync = new SyncEngine(() => Settings.Sync, Store, Glossary, () => MyTemplates.ToList(), ApplySyncedTemplates, voices: Voices);
        Sync.Changed += () => Ui(() => StateChanged?.Invoke());
        Notes.Changed += () => Ui(() =>
        {
            NotesChanged?.Invoke();
            if (!IsListening) Sync.RequestAutoSync(6000);
        });
        Store.Changed += () =>
        {
            if (!IsListening) Sync.RequestAutoSync(6000);
        };
        Glossary.Changed += () =>
        {
            if (!IsListening) Sync.RequestAutoSync(6000);
        };
        Voices.Changed += () =>
        {
            if (!IsListening) Sync.RequestAutoSync(6000);
        };
        Translator.MachineLimited += id => Ui(() =>
        {
            var who = MachineTranslators.ById(id) is { } e ? L.T(e.Name) : L.T("免费翻译");
            Toast?.Invoke(Ai.Usable
                ? L.F("{0}暂时连不上，正在说的话先不翻译，整句译文由 {1} 提供", who, Ai.Current?.Name)
                : L.F("{0}暂时连不上，字幕先只显示原文。可在「{1}」切换翻译源。", who,
                    $"{L.T("设置")} › {L.T("字幕与翻译")} › {L.T("翻译源")}"));
        });

        CleanupOrphanedRecordings();
        if (Ai.State == AiClient.KeyState.Unchecked) _ = Ai.Check();
        Sync.RequestAutoSync(2500);
    }

    public void Ui(Action action)
    {
        if (Looper.MainLooper?.IsCurrentThread == true) action();
        else mainHandler.Post(action);
    }

    public static IReadOnlyList<string> SystemLanguages()
    {
        try
        {
            var list = LocaleList.Default;
            if (list != null && list.Size() > 0)
            {
                var languages = new List<string>(list.Size());
                for (var i = 0; i < list.Size(); i++)
                {
                    var tag = list.Get(i)?.ToLanguageTag();
                    if (!string.IsNullOrWhiteSpace(tag)) languages.Add(tag!);
                }
                if (languages.Count > 0) return languages;
            }
        }
        catch
        {
            // Fall back to .NET UI culture when LocaleList is unavailable.
        }
        return [CultureInfo.CurrentUICulture.Name];
    }

    public AsrModel ActiveAsrModel => AsrModels.Parse(Settings.AsrModel);
    public bool ModelsReady => Settings.UseRemoteAsr
        ? (Models.IsVadReady && Settings.RemoteAsr.IsConfigured())
        : Models.IsReady(ActiveAsrModel);

    // Remote-only installations may have downloaded only VAD. Keep recording available while
    // the shared speaker model downloads, and allow retry after a failed download.
    private void PrepareSpeakerModel()
    {
        lock (engineGate)
        {
            if (speakerDownload is { IsCompleted: false } ||
                (File.Exists(Models.Speaker) && File.Exists(Models.Speaker + ".ok"))) return;
            speakerDownload = Task.Run(async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                    await Models.EnsureSpeakerAsync(timeout.Token);
                    lock (engineGate) printsFailed = false;
                }
                catch (Exception e)
                {
                    Log.Debug($"speaker: setup failed ({e.GetType().Name})");
                    Say(L.T("声纹模型不可用，本次仅转写。"));
                }
            });
        }
    }

    /// Ensures the speech recognizer and meeting controller are loaded; returns false when models are missing or fail to load.
    public async Task<bool> EnsureEnginesAsync()
    {
        if (Settings.UseRemoteAsr) PrepareSpeakerModel();
        Task<bool> task;
        lock (engineGate)
        {
            if (Meeting != null) return true;
            if (!ModelsReady) return false;
            if (loading == null)
            {
                isLoading = true;
                loading = Task.Run(LoadCore);
            }
            task = loading;
        }
        try
        {
            var ok = await task;
            if (!ok)
            {
                lock (engineGate)
                {
                    if (ReferenceEquals(loading, task)) loading = null;
                }
            }
            return ok;
        }
        catch (Exception e)
        {
            lock (engineGate)
            {
                if (ReferenceEquals(loading, task)) loading = null;
            }
            Log.Debug($"app: recognizer failed {e.Message}");
            Ui(() => Toast?.Invoke(L.T("识别模型加载失败：") + e.Message));
            return false;
        }
    }

    private bool LoadCore()
    {
        ISpeechRecognizer? rec = null;
        ListenEngine? listen = null;
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var threads = Math.Clamp(System.Environment.ProcessorCount / 2, 2, 4);
            var asrModel = ActiveAsrModel;
            var asrLang = Settings.AsrLanguage;
            var useRemote = Settings.UseRemoteAsr && Settings.RemoteAsr.IsConfigured();
            TimeSpan partialInterval;
            float maxSpeech;
            if (useRemote)
            {
                rec = new RemoteAsrRecognizer(
                    Settings.RemoteAsr,
                    localFallbackFactory: () => Models.IsReady(asrModel)
                        ? new Recognizer(Models, threads: threads, model: asrModel, language: asrLang)
                        : null,
                    onRemoteFailure: Say)
                {
                    Fix = text => Settings.GlossaryOn ? Glossary.FixWithDetails(text) : (text, [])
                };
                partialInterval = TimeSpan.Zero;
                maxSpeech = 10f;
            }
            else
            {
                rec = new Recognizer(Models, threads: threads, model: asrModel, language: asrLang)
                {
                    Fix = text => Settings.GlossaryOn ? Glossary.FixWithDetails(text) : (text, [])
                };
                // Whisper decodes autoregressively over a 30 s window: use 10 s max segments (cut at acoustic
                // energy valleys) for full-sentence context without mid-word chops; Base keeps paced live drafts
                // (1.4 s) while heavier Small decodes finished segments only.
                partialInterval = asrModel switch
                {
                    AsrModel.WhisperBase => TimeSpan.FromMilliseconds(1400),
                    AsrModel.WhisperSmall => TimeSpan.Zero,
                    _ => TimeSpan.FromMilliseconds(600),
                };
                maxSpeech = AsrModels.IsWhisper(asrModel) ? 10f : 12f;
            }
            listen = new ListenEngine(rec, Models, partialInterval, maxSpeech: maxSpeech);
            // Voiceprints load lazily on first use; without the model, lines stay unlabelled.
            Voiceprints? Prints()
            {
                lock (engineGate)
                {
                    if (voiceprints != null || printsFailed || speakerDownload is { IsCompleted: false }) return voiceprints;
                    try { voiceprints = new Voiceprints(Models, threads: threads); }
                    catch (Exception e)
                    {
                        printsFailed = true;
                        Say(L.T("声纹模型不可用，本次仅转写。"));
                        Log.Debug($"voiceprint model failed to load: {e.Message}");
                    }
                    return voiceprints;
                }
            }
            var tagger = new SpeakerTagger(Prints);
            listen.Turns = (samples, heard) =>
            {
                if (!Settings.SpeakerVoices || Prints() is not { } p) return [];
                var finder = new TurnFinder(p.Embed, tagger.Nearest);
                return finder.Points(samples, heard.SentenceEnds());
            };
            var meeting = new MeetingController(Settings, Store, Translator, Notes, listen, SystemLanguages,
                tagger, new SpeakerNamer(Ai, Store), Voices) { KeepLocalWav = true };
            meeting.SubtitleChanged += s => Ui(() =>
            {
                CurrentSubtitle = s.Live ? s : null;
                Subtitle?.Invoke(s);
            });
            meeting.LineChanged += id => Ui(() => LineChanged?.Invoke(id));
            meeting.StateChanged += () => Ui(() =>
            {
                if (!IsListening)
                {
                    CurrentSubtitle = null;
                    CurrentEndPending = null;
                    lock (speakerCacheGate) speakerCache = null;
                }
                StateChanged?.Invoke();
            });
            meeting.MeetingEnded += id => Ui(() => MeetingEnded?.Invoke(id));
            meeting.Error += m => Ui(() => Toast?.Invoke(m));
            meeting.EndPending += p => Ui(() =>
            {
                CurrentEndPending = p;
                EndPending?.Invoke(p);
            });
            meeting.Redo = (slice, lines, step) => Prints() is { } vp
                ? MeetingRedo.Run(slice, lines, vp.Embed, rec.Recognize, step)
                : null;
            meeting.CheckLine = CheckLine;
            meeting.RefineLine = RefineLineAsync;
            meeting.Redone += (_, relabelled, split) => Ui(() => Toast?.Invoke(
                L.F("已用整场录音重新校对了发言人：{0} 句有调整{1}，纪要会随之更新。",
                    relabelled + split,
                    split > 0 ? $"（其中 {split} 句拆成了两个人）" : "")));

            lock (engineGate)
            {
                Recognizer = rec;
                listenEngine = listen;
                Meeting = meeting;
            }
            Log.Debug(useRemote
                ? $"app: remote recognizer ({Settings.RemoteAsr.Provider}/{Settings.RemoteAsr.Protocol}) ready in {watch.ElapsedMilliseconds} ms"
                : $"app: recognizer ({AsrModels.IdOf(asrModel)}, lang={asrLang}) loaded in {watch.ElapsedMilliseconds} ms (threads={threads})");
            return true;
        }
        catch
        {
            try { listen?.Dispose(); } catch { }
            try { rec?.Dispose(); } catch { }
            throw;
        }
        finally
        {
            lock (engineGate) isLoading = false;
        }
    }

    /// Switches between local ASR and remote ASR, saving the encrypted API key when touched and reloading engines.
    public async Task<bool> ApplyRemoteAsrSettingsAsync(bool useRemote, RemoteAsrSettings config, string? newApiKey = null, bool apiKeyTouched = false)
    {
        if (IsListening) return false;
        if (apiKeyTouched)
        {
            if (string.IsNullOrWhiteSpace(newApiKey)) AIKey.Remove(RemoteAsrSettings.KeyId);
            else AIKey.Save(RemoteAsrSettings.KeyId, newApiKey.Trim());
        }
        Settings.UseRemoteAsr = useRemote;
        Settings.RemoteAsr = config.Clone();
        Settings.Save();

        if (useRemote && !Models.IsVadReady)
        {
            try
            {
                await Models.EnsureVadAsync();
            }
            catch (Exception ex)
            {
                Log.Debug($"remote-asr: vad download failed ({ex.GetType().Name})");
                Say(L.T("下载语音检测模型失败，请检查网络后重试"));
                return false;
            }
        }

        Task<bool>? pending;
        lock (engineGate) pending = loading;
        if (pending != null)
        {
            try { await pending; } catch { }
        }
        DisposeCachedEngines();
        Ui(() => StateChanged?.Invoke());
        if (ModelsReady)
        {
            var ok = await EnsureEnginesAsync();
            Ui(() => StateChanged?.Invoke());
            return ok;
        }
        return true;
    }

    /// Switches the active ASR model (and/or Whisper language hint) when idle, unloading old engines.
    public async Task<bool> SwitchAsrModelAsync(AsrModel nextModel, string? language = null)
    {
        if (IsListening) return false;
        Settings.UseRemoteAsr = false;
        Settings.AsrModel = AsrModels.IdOf(nextModel);
        if (language != null) Settings.AsrLanguage = language;
        Settings.Save();
        Task<bool>? pending;
        lock (engineGate) pending = loading;
        if (pending != null)
        {
            try { await pending; } catch { }
        }
        DisposeCachedEngines();
        Ui(() => StateChanged?.Invoke());
        if (Models.IsReady(nextModel))
        {
            var ok = await EnsureEnginesAsync();
            Ui(() => StateChanged?.Invoke());
            return ok;
        }
        return true;
    }

    private void DisposeCachedEngines()
    {
        ISpeechRecognizer? rec;
        Voiceprints? prints;
        ListenEngine? listen;
        lock (engineGate)
        {
            rec = Recognizer;
            prints = voiceprints;
            listen = listenEngine;
            Recognizer = null;
            voiceprints = null;
            printsFailed = false;
            listenEngine = null;
            Meeting = null;
            loading = null;
        }
        try { listen?.Dispose(); } catch { }
        try { prints?.Dispose(); } catch { }
        try { rec?.Dispose(); } catch { }
    }

    /// Deletes a non-active ASR model's files to free device storage.
    public bool DeleteAsrModel(AsrModel target)
    {
        if (IsListening || target == ActiveAsrModel) return false;
        Models.DeleteAsr(target);
        Ui(() => StateChanged?.Invoke());
        return true;
    }

    public Task StartMeeting(Context context, bool quick = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = new MeetingStart(null, quick ? MeetingUpdates.Defaults : Preparation);
        return OnStartMeetingRequested?.Invoke(context, request) ?? Task.CompletedTask;
    }

    public Task ResumeMeeting(Context context, string sessionId)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(sessionId) || IsListening) return Task.CompletedTask;
        var request = new MeetingStart(sessionId, MeetingUpdates.Defaults);
        return OnStartMeetingRequested?.Invoke(context, request) ?? Task.CompletedTask;
    }

    public void StopMeeting(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        OnStopMeetingRequested?.Invoke(context);
    }

    public void SetPaused(bool paused)
    {
        Meeting?.SetPaused(paused);
    }

    public void TogglePaused()
    {
        Meeting?.TogglePaused();
    }

    public void SetMicMuted(bool muted)
    {
        if (IsMicMuted == muted) return;
        IsMicMuted = muted;
        Log.Debug($"mic: user mute {(muted ? "on" : "off")}");
        Ui(() => StateChanged?.Invoke());
    }

    public void ToggleMicMuted() => SetMicMuted(!IsMicMuted);

    /// Loads engines if needed and begins listening on the supplied audio source.
    internal async Task<bool> StartListeningInternalAsync(IAudioSource source, MeetingStart request)
    {
        ArgumentNullException.ThrowIfNull(source);
        long myEpoch;
        lock (engineGate)
        {
            myEpoch = stopEpoch;
            startingCount++;
        }
        var gateAcquired = false;
        try
        {
            await listenGate.WaitAsync();
            gateAcquired = true;

            var aborted = false;
            lock (engineGate)
            {
                if (stopEpoch != myEpoch || IsListening) aborted = true;
            }
            if (aborted)
            {
                try { source.Dispose(); } catch { }
                return false;
            }

            if (!await EnsureEnginesAsync())
            {
                try { source.Dispose(); } catch { }
                return false;
            }

            MeetingController? meeting = null;
            lock (engineGate)
            {
                if (stopEpoch != myEpoch)
                {
                    aborted = true;
                }
                else
                {
                    meeting = Meeting;
                    if (meeting == null || meeting.IsListening) aborted = true;
                }
            }
            if (aborted || meeting == null)
            {
                try { source.Dispose(); } catch { }
                return false;
            }

            IsMicMuted = false;
            ReportMicSilenced(false);
            var resumeId = request.ResumeId;
            if (!string.IsNullOrWhiteSpace(resumeId) && Store.Get(resumeId) == null) resumeId = null;
            previousSpeech = resumeId == null ? null : Store.LinesOf(resumeId).Select(l => l.Id).ToHashSet();
            activeUpdates = request.Updates;
            meeting.Start(source, resumeId, activeUpdates.AutomaticNotes(Settings));

            var stoppedDuringStart = false;
            lock (engineGate)
            {
                if (stopEpoch != myEpoch) stoppedDuringStart = true;
            }
            if (stoppedDuringStart)
            {
                meeting.Stop();
                ReportMicSilenced(false);
                Ui(() => StateChanged?.Invoke());
                return false;
            }

            var startedId = meeting.SessionId;
            Ui(() =>
            {
                var approved = ReferenceEquals(Preparation, request.Updates) ? request.Updates.ApprovedTarget : null;
                Preparation = MeetingUpdates.Defaults;
                StateChanged?.Invoke();
                if (approved != null && startedId != null) EnableFocus(startedId, approved);
            });
            return true;
        }
        finally
        {
            if (gateAcquired) listenGate.Release();
            lock (engineGate) startingCount--;
        }
    }

    /// Stops active capture immediately and notifies observers.
    public void StopListeningInternal()
    {
        MeetingController? meeting;
        lock (engineGate)
        {
            stopEpoch++;
            meeting = Meeting;
        }
        meeting?.Stop();
        lock (speakerCacheGate) speakerCache = null;
        IsMicMuted = false;
        ReportMicSilenced(false);
        Ui(() =>
        {
            CurrentSubtitle = null;
            CurrentEndPending = null;
            StateChanged?.Invoke();
        });
        Sync.RequestAutoSync(4000);
    }

    /// Waits until both MeetingRedo and final Notes generation (including any pass triggered by Redo) finish.
    public async Task WaitAllPostProcessingAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var waited = false;
        try
        {
            while (true)
            {
                MeetingController? meeting;
                lock (engineGate) meeting = Meeting;
                var redoing = meeting?.IsRedoing == true;
                var noting = Notes.IsBusy;
                if (!redoing && !noting) return;

                waited = true;
                if (meeting != null) await meeting.WaitPostProcessAsync(ct);
                await Notes.WaitIdleAsync(ct);
            }
        }
        finally
        {
            if (waited) Ui(() => StateChanged?.Invoke());
        }
    }

    public void ReportMicSilenced(bool silenced)
    {
        if (IsMicSilenced == silenced) return;
        IsMicSilenced = silenced;
        Ui(() => MicSilencedChanged?.Invoke(silenced));
    }

    public void KeepGoing() => Meeting?.KeepGoing();

    public void SetTranslation(bool on)
    {
        if (Settings.TranslationOn == on) return;
        Settings.TranslationOn = on;
        Settings.Save();
        if (on) Meeting?.TranslationResumed();
        Ui(() => StateChanged?.Invoke());
    }

    /// Returns the display speaker label and optional speaker number for a live transcript line.
    public (string Who, int? Number) SpeakerOf(string? lineId)
    {
        if (lineId == null || LiveSessionId is not { } id)
            return (L.T("发言人"), null);

        var editVersion = Store.GetEditVersion(id);
        var defaultDisplay = Settings.SpeakerDisplay;
        var language = L.Language;

        SpeakerLookupCache? cache;
        lock (speakerCacheGate)
        {
            cache = speakerCache;
            if (cache != null
                && cache.SessionId == id
                && cache.EditVersion == editVersion
                && cache.DefaultDisplay == defaultDisplay
                && cache.Language == language
                && cache.Resolved.TryGetValue(lineId, out var hit))
            {
                return hit;
            }
        }

        if (cache == null || cache.SessionId != id || cache.EditVersion != editVersion)
        {
            if (Store.Snapshot(id) is not { } s)
                return (L.T("发言人"), null);

            var numbers = SpeakerLabels.Numbers(s);
            var names = SpeakerLabels.Names(s);
            var lineSpeakers = new Dictionary<string, string>(s.Lines.Count, StringComparer.Ordinal);
            foreach (var l in s.Lines)
                lineSpeakers[l.Id] = l.Speaker;

            var rebuilt = new SpeakerLookupCache(id, editVersion, s.SpeakerDisplay, defaultDisplay, language, numbers, names, lineSpeakers);
            var postVersion = Store.GetEditVersion(id);
            if (postVersion == editVersion)
            {
                lock (speakerCacheGate)
                    speakerCache = rebuilt;
            }
            cache = rebuilt;
        }
        else if (cache.DefaultDisplay != defaultDisplay || cache.Language != language)
        {
            lock (speakerCacheGate)
            {
                if (ReferenceEquals(speakerCache, cache))
                {
                    cache.DefaultDisplay = defaultDisplay;
                    cache.Language = language;
                    cache.Resolved.Clear();
                }
            }
        }

        (string Who, int? Number) result;
        if (!cache.LineSpeakers.TryGetValue(lineId, out var speakerKind))
        {
            result = (L.T("发言人"), null);
        }
        else
        {
            var mode = cache.SessionDisplay ?? defaultDisplay;
            int? number = cache.Numbers.TryGetValue(lineId, out var n) ? n : null;
            var label = speakerKind == "me" ? L.T("我")
                : number is { } speaker ? SpeakerLabels.Format(speaker, cache.Names.GetValueOrDefault(speaker), mode, num => L.F("发言人 {0}", num))
                : L.T("发言人");
            result = (label, number);
        }

        lock (speakerCacheGate)
        {
            if (ReferenceEquals(speakerCache, cache)
                && cache.DefaultDisplay == defaultDisplay
                && cache.Language == language)
            {
                cache.Resolved[lineId] = result;
            }
        }

        return result;
    }

    private sealed class SpeakerLookupCache(
        string sessionId,
        long editVersion,
        SpeakerDisplayMode? sessionDisplay,
        SpeakerDisplayMode defaultDisplay,
        string language,
        Dictionary<string, int> numbers,
        Dictionary<int, string> names,
        Dictionary<string, string> lineSpeakers)
    {
        public string SessionId { get; } = sessionId;
        public long EditVersion { get; } = editVersion;
        public SpeakerDisplayMode? SessionDisplay { get; } = sessionDisplay;
        public SpeakerDisplayMode DefaultDisplay { get; set; } = defaultDisplay;
        public string Language { get; set; } = language;
        public Dictionary<string, int> Numbers { get; } = numbers;
        public Dictionary<int, string> Names { get; } = names;
        public Dictionary<string, string> LineSpeakers { get; } = lineSpeakers;
        public Dictionary<string, (string Who, int? Number)> Resolved { get; } = new(StringComparer.Ordinal);
    }

    private async Task<List<LineFix>?> CheckLine(string text)
    {
        if (!Settings.GlossaryAiCheck || !Settings.GlossaryOn || !Ai.Usable) return null;
        var template = Glossary.CurrentTemplate();
        var suspects = Glossary.Suspects(text, template);
        if (suspects.Count == 0) return null;
        var terms = Glossary.ActiveTerms(template);
        var reply = await Ai.Chat(GlossaryAiCheck.Prompt(text, suspects, terms), "Judge each word.", AiClient.Priority.Notes,
            json: true, maxTokens: null, timeout: TimeSpan.FromSeconds(20), temperature: 0);
        var fixes = GlossaryAiCheck.Corrections(reply, suspects);
        Log.Debug($"glossary: AI check on {suspects.Count} suspect(s), {(fixes == null ? "no change taken" : $"{fixes.Count} correction(s)")}");
        return fixes;
    }

    private Task<Recognized?> RefineLineAsync(float[] samples, CancellationToken ct)
    {
        if (Settings.UseRemoteAsr || !Settings.RefineWithRemoteAsr || !Settings.RemoteAsr.IsConfigured())
            return Task.FromResult<Recognized?>(null);
        Func<string, (string Text, IReadOnlyList<TermFix>? Fixes)>? fix = Settings.GlossaryOn
            ? text => Glossary.FixWithDetails(text)
            : null;
        return RemoteAsrRecognizer.TranscribeOnceAsync(Settings.RemoteAsr, samples, fix, ct: ct);
    }

    public void Say(string message) => Ui(() => Toast?.Invoke(message));

    /// Replaces a misheard phrase across all lines in a meeting and re-translates affected lines.
    public int CorrectMeeting(string sessionId, string heard, string right)
    {
        if (heard.Length == 0 || heard == right) return 0;
        var changed = new List<TranscriptLine>();
        var count = 0;
        Store.Mutate(sessionId, s =>
        {
            foreach (var l in s.Lines)
            {
                if (!l.Src.Contains(heard)) continue;
                count += Glossary.CountOf(l.Src, heard);
                l.Src = l.Src.Replace(heard, right);
                l.Fixes = LineFix.Merge(l.Fixes, [new LineFix { From = heard, To = right }]);
                changed.Add(l);
            }
        });
        if (changed.Count > 0) Ui(() => LineChanged?.Invoke(""));
        foreach (var l in changed.Where(l => l.Dst != null && Settings.TranslationOn))
        {
            var line = l;
            _ = Task.Run(async () =>
            {
                var dst = await Translator.Translate(line.Src, line.SrcLang, line.DstLang, TranslationService.Kind.Sentence);
                if (dst != null)
                {
                    Store.Mutate(sessionId, _ => line.Dst = dst);
                    Ui(() => LineChanged?.Invoke(line.Id));
                }
            });
        }
        return count;
    }

    /// Whether this speaker has a live or saved voiceprint centroid that can be enrolled in the global library.
    public bool CanEnrollVoice(string sessionId, int voice) => VoiceVectorOf(sessionId, voice) != null;

    /// Attaches a photo/screenshot to a meeting and optionally runs AI vision extraction in the background.
    public MeetingSnapshot? AttachSnapshot(string sessionId, double secondsIn, byte[] imageBytes, string ext = ".jpg")
    {
        var snap = Store.AddSnapshot(sessionId, secondsIn, imageBytes, ext);
        if (snap == null) return null;
        Ui(() => NotesChanged?.Invoke());
        Say(L.T("已保存会议截图") + " · " + TranscriptExport.Clock(secondsIn));
        if (Settings.SnapshotVisionOn && Ai.HasKey && Store.Get(sessionId)?.AutomaticNotesDisabled == false)
        {
            var mime = ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            _ = DescribeSnapshotAsync(sessionId, snap.Id, imageBytes, mime);
        }
        return snap;
    }

    public async Task<bool> DescribeSnapshotAsync(string sessionId, string snapshotId, byte[]? imageBytes = null, string? mimeType = null)
    {
        if (!Ai.HasKey) return false;
        try
        {
            var mime = mimeType ?? "image/jpeg";
            if (imageBytes == null)
            {
                var snap = Store.Snapshot(sessionId)?.Snapshots?.FirstOrDefault(x => x.Id == snapshotId);
                if (snap == null) return false;
                var path = Path.Combine(Store.SessionFolder(sessionId), "snapshots", snap.FileName);
                if (!File.Exists(path)) return false;
                imageBytes = await File.ReadAllBytesAsync(path);
                mime = snap.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            }
            var caption = await Ai.DescribeImageAsync(imageBytes, mime);
            if (string.IsNullOrWhiteSpace(caption)) return false;
            Store.SetSnapshotCaption(sessionId, snapshotId, caption);
            Ui(() => NotesChanged?.Invoke());
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"snapshot: vision failed ({ex.GetType().Name})");
            return false;
        }
    }

    /// Downscales an Android content URI into a compact JPEG byte array suitable for local archival and AI vision.
    public static byte[]? CompressUriToJpeg(Context context, Android.Net.Uri uri, int maxDim = 1600)
    {
        try
        {
            var bounds = new Android.Graphics.BitmapFactory.Options { InJustDecodeBounds = true };
            using (var s1 = context.ContentResolver?.OpenInputStream(uri))
            {
                if (s1 == null) return null;
                Android.Graphics.BitmapFactory.DecodeStream(s1, null, bounds);
            }
            if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0) return null;

            var sample = 1;
            while (Math.Max(bounds.OutWidth, bounds.OutHeight) / sample > maxDim * 2) sample *= 2;
            var opts = new Android.Graphics.BitmapFactory.Options { InSampleSize = sample };
            Android.Graphics.Bitmap? bmp;
            using (var s2 = context.ContentResolver?.OpenInputStream(uri))
            {
                if (s2 == null) return null;
                bmp = Android.Graphics.BitmapFactory.DecodeStream(s2, null, opts);
            }
            if (bmp == null) return null;
            try
            {
                var maxSide = Math.Max(bmp.Width, bmp.Height);
                if (maxSide > maxDim)
                {
                    var scale = (float)maxDim / maxSide;
                    var w = Math.Max(1, (int)Math.Round(bmp.Width * scale));
                    var h = Math.Max(1, (int)Math.Round(bmp.Height * scale));
                    var scaled = Android.Graphics.Bitmap.CreateScaledBitmap(bmp, w, h, true);
                    if (scaled != null && !ReferenceEquals(scaled, bmp))
                    {
                        bmp.Recycle();
                        bmp.Dispose();
                        bmp = scaled;
                    }
                }
                // Re-encoding strips EXIF. Bake the camera orientation into the shared JPEG first.
                try
                {
                    using var original = context.ContentResolver?.OpenInputStream(uri);
                    if (original != null)
                    {
                        using var exif = new global::Android.Media.ExifInterface(original);
                        var rotation = exif.GetAttributeInt(global::Android.Media.ExifInterface.TagOrientation!, 1) switch
                        {
                            3 => 180, 6 => 90, 8 => 270, _ => 0
                        };
                        if (rotation != 0)
                        {
                            using var matrix = new Android.Graphics.Matrix();
                            matrix.PostRotate(rotation);
                            var rotated = Android.Graphics.Bitmap.CreateBitmap(bmp, 0, 0, bmp.Width, bmp.Height, matrix, true);
                            if (rotated != null && !ReferenceEquals(rotated, bmp))
                            {
                                bmp.Dispose();
                                bmp = rotated;
                            }
                        }
                    }
                }
                catch (Exception) { /* Some content providers have no readable EXIF. */ }
                using var ms = new MemoryStream();
                bmp.Compress(Android.Graphics.Bitmap.CompressFormat.Jpeg!, 85, ms);
                return ms.ToArray();
            }
            finally
            {
                bmp.Recycle();
                bmp.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"snapshot: compress failed ({ex.GetType().Name})");
            return null;
        }
    }

    public static Android.Graphics.Bitmap? DecodeSampledBitmap(string filePath, int maxDim)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            var bounds = new Android.Graphics.BitmapFactory.Options { InJustDecodeBounds = true };
            Android.Graphics.BitmapFactory.DecodeFile(filePath, bounds);
            if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0) return null;
            var sample = 1;
            while (Math.Max(bounds.OutWidth, bounds.OutHeight) / sample > maxDim * 2) sample *= 2;
            return Android.Graphics.BitmapFactory.DecodeFile(filePath, new Android.Graphics.BitmapFactory.Options { InSampleSize = sample });
        }
        catch
        {
            return null;
        }
    }

    /// Enrolls a speaker's voiceprint centroid into the cross-meeting global voice library.
    public bool EnrollVoice(string sessionId, int voice, string name)
    {
        var vec = VoiceVectorOf(sessionId, voice);
        if (vec == null || string.IsNullOrWhiteSpace(name)) return false;
        var ok = Voices.Enroll(name, vec) != null;
        if (ok) Ui(() => StateChanged?.Invoke());
        return ok;
    }

    private float[]? VoiceVectorOf(string sessionId, int voice)
    {
        MeetingController? meeting;
        lock (engineGate) meeting = Meeting;
        if (meeting?.SessionId == sessionId && meeting.VoiceCentroid(voice) is { Length: > 0 } live)
            return live;
        return Store.Snapshot(sessionId)?.VoiceVectors?.GetValueOrDefault(voice.ToString());
    }

    /// Names a voice in a session and merges voices automatically if another already shares that name.
    public void RenameVoice(string sessionId, int voice, string name)
    {
        var twin = Store.Snapshot(sessionId) is { } s ? SpeakerLabels.NamedAlike(s, voice, name) : null;
        Store.SetVoiceName(sessionId, voice, name);
        if (twin is { } into)
        {
            MeetingController? meeting;
            lock (engineGate) meeting = Meeting;
            if (meeting != null) meeting.MergeVoices(sessionId, voice, into);
            else Store.Mutate(sessionId, x => SpeakerLabels.MergeVoice(x, voice, into));
        }
        Ui(() =>
        {
            LineChanged?.Invoke("");
            NotesChanged?.Invoke();
        });
    }

    /// Reassigns a single transcript line to another speaker ("me", an existing voice, or a new named speaker).
    public bool ReassignLineSpeaker(string sessionId, string lineId, string speaker, int? voice, string? newSpeakerName = null)
    {
        var changed = Store.ReassignLineSpeaker(sessionId, lineId, speaker, voice, newSpeakerName);
        if (changed)
        {
            Ui(() =>
            {
                LineChanged?.Invoke(lineId);
                NotesChanged?.Invoke();
            });
        }
        return changed;
    }

    /// Updates a single transcript line's source text (and optionally translation), notifies UI, and schedules cloud sync.
    public bool UpdateLineText(string sessionId, string lineId, string src, string? dst = null)
    {
        var changed = Store.UpdateLineText(sessionId, lineId, src, dst);
        if (changed)
        {
            Ui(() => LineChanged?.Invoke(lineId));
            Sync.RequestAutoSync(3000);
        }
        return changed;
    }

    /// Deletes a single transcript line, notifies UI, and schedules cloud sync.
    public bool DeleteLine(string sessionId, string lineId)
    {
        var removed = Store.DeleteLine(sessionId, lineId);
        if (removed)
        {
            Ui(() => LineChanged?.Invoke(lineId));
            Sync.RequestAutoSync(3000);
        }
        return removed;
    }

    public void SaveTemplates()
    {
        NoteTemplates.SaveMine(MyTemplates);
        if (Templates.All(t => t.Id != Settings.DefaultTemplateId))
        {
            Settings.DefaultTemplateId = NoteTemplates.DefaultId;
            Settings.Save();
        }
        Ui(() => StateChanged?.Invoke());
        Sync.RequestAutoSync(5000);
    }

    private void ApplySyncedTemplates(List<NoteTemplate> synced)
    {
        Ui(() =>
        {
            MyTemplates.Clear();
            MyTemplates.AddRange(synced.Where(t => !t.BuiltIn));
            NoteTemplates.SaveMine(MyTemplates);
            if (Templates.All(t => t.Id != Settings.DefaultTemplateId))
            {
                Settings.DefaultTemplateId = NoteTemplates.DefaultId;
                Settings.Save();
            }
            StateChanged?.Invoke();
        });
    }

    public void SaveSettings()
    {
        Models.PreferChinaMirror = Settings.ChinaMirror;
        Settings.Save();
        Ui(() => StateChanged?.Invoke());
    }

    /// Safely recovers orphaned crash recordings and deletes leftover temporary import WAV files when idle.
    public void CleanupOrphanedRecordings()
    {
        if (IsListening || IsBackgroundServiceBusy() || Meeting?.IsRedoing == true) return;
        try
        {
            var result = Pcm16WavWriter.RecoverOrphanRecordings(Paths.Recordings, Store, keepAudio: true);
            if (result.RecoveredSessions > 0 || result.RepairedFiles > 0)
                Log.Debug($"app: recovered {result.RecoveredSessions} session(s), repaired {result.RepairedFiles} orphaned wav file(s)");
        }
        catch (Exception e)
        {
            Log.Debug($"app: recordings recovery failed {e.GetType().Name}");
        }
        try
        {
            var cacheDir = global::Android.App.Application.Context.CacheDir?.AbsolutePath;
            if (!string.IsNullOrEmpty(cacheDir) && Directory.Exists(cacheDir))
            {
                foreach (var wav in Directory.EnumerateFiles(cacheDir, "flora-import-*.wav"))
                {
                    try { File.Delete(wav); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception e)
        {
            Log.Debug($"app: recordings cleanup failed {e.GetType().Name}");
        }
    }

    /// Disposes cached ONNX engines when completely idle so memory pressure does not keep ~260 MB resident.
    public void ReleaseIdleModels()
    {
        if (IsListening || IsBackgroundServiceBusy() || Notes.IsBusy) return;

        ISpeechRecognizer? rec;
        Voiceprints? prints;
        ListenEngine? listen;
        lock (engineGate)
        {
            if (IsListening || IsBackgroundServiceBusy() || Meeting?.IsRedoing == true || Notes.IsBusy || isLoading || startingCount > 0)
                return;
            if (Recognizer == null && voiceprints == null && listenEngine == null && Meeting == null && loading == null)
                return;

            rec = Recognizer;
            prints = voiceprints;
            listen = listenEngine;

            Recognizer = null;
            voiceprints = null;
            printsFailed = false;
            listenEngine = null;
            Meeting = null;
            loading = null;
        }

        try { listen?.Dispose(); } catch { }
        try { prints?.Dispose(); } catch { }
        try { rec?.Dispose(); } catch { }
        Log.Debug("app: released idle models");
    }

    public void Shutdown()
    {
        Sync.Dispose();
        StopListeningInternal();
        Store.Flush();
        ReleaseIdleModels();
    }
}
