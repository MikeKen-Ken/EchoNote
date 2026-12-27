using Avalonia.Threading;
using Flora.Audio;
using Flora.Localization;
using Flora.Speak;
using Flora.Speech;
using Flora.Sync;

namespace Flora.Mac;

/// The Mac app's model: the Windows AppModel (src/Flora/AppModel.cs) with the Mac's audio, archive
/// and languages. Kept close to it, member for member, so a change there is easy to bring here.
/// Engines raise events on worker threads; every handler here hops to the UI thread first.
public sealed class MacAppModel
{
    public AppSettings Settings { get; } = AppSettings.Load();
    public SessionStore Store { get; } = new();
    public AiClient Ai { get; } = new();
    public ModelStore Models { get; } = new();
    public TranslationService Translator { get; }
    public NotesEngine Notes { get; }
    public MeetingController? Meeting { get; private set; }
    public ISpeechRecognizer? Recognizer { get; private set; }
    /// 同声传译: hold the key, speak, and the translation is said into BlackHole.
    public SpeakEngine? Speak { get; private set; }
    /// While 同声传译 is on, the system microphone is BlackHole; my words come from my real mic.
    public MacMicRouting Routing { get; }
    /// The user's own notes templates (built-in ones are in `NoteTemplates.BuiltIn`).
    public List<NoteTemplate> MyTemplates { get; } = NoteTemplates.LoadMine();
    /// The user's glossary: recognition is corrected against it, translations and notes follow it.
    public Glossary Glossary { get; } = new();
    /// Cross-meeting voiceprint library (stores normalized embeddings only, never raw audio).
    public VoiceLibrary Voices { get; } = new();
    /// Cross-device WebDAV cloud sync engine (completed meetings, organization, glossary, templates).
    public SyncEngine Sync { get; }

    public IReadOnlyList<NoteTemplate> Templates => NoteTemplates.All(MyTemplates);

    /// The template a meeting's notes follow: its own pick, else the default.
    public NoteTemplate TemplateFor(Session? s) => NoteTemplates.Find(s?.TemplateId ?? Settings.DefaultTemplateId, MyTemplates);

    public void SaveTemplates()
    {
        NoteTemplates.SaveMine(MyTemplates);
        // A deleted default falls back to the general template.
        if (Templates.All(t => t.Id != Settings.DefaultTemplateId))
        {
            Settings.DefaultTemplateId = NoteTemplates.DefaultId;
            SaveSettingsNowCore();
        }
        StateChanged?.Invoke();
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
                SaveSettingsNowCore();
            }
            StateChanged?.Invoke();
        });
    }

    public event Action? StateChanged;
    public event Action<MeetingController.Subtitle>? Subtitle;
    public event Action<string>? LineChanged;
    public event Action? NotesChanged;
    public event Action<string>? Toast;
    public event Action<MeetingEndWatch.Pending?>? EndPending;
    public event Action? SpeakChanged;

    private readonly SemaphoreSlim engineGate = new(1, 1);
    private readonly SemaphoreSlim listenGate = new(1, 1);
    private readonly object settingsIoGate = new();
    private readonly object settingsSaveGate = new();
    private Timer? settingsSaveTimer;
    private bool settingsSaveDirty;
    private bool shuttingDown;
    private int engineEpoch;
    private Task? loading;
    private ListenEngine? listenEngine;
    private Voiceprints? voiceprints;

    public bool IsListening => Meeting?.IsListening == true;
    public bool IsPaused => Meeting?.IsPaused == true;
    public string? LiveSessionId => Meeting?.SessionId;
    public AsrModel ActiveAsrModel => AsrModels.Parse(Settings.AsrModel);
    public bool ModelsReady => Settings.UseRemoteAsr
        ? (Models.IsVadReady && Settings.RemoteAsr.IsConfigured())
        : Models.IsReady(ActiveAsrModel);

    public static IReadOnlyList<string> SystemLanguages() => MacWindows.PreferredLanguages();

    public MacAppModel(bool preview = false)
    {
        L.SetLanguage(Settings.UiLanguage);
        ReadingScale.Factor = Settings.ReadingScale;
        // Preserve any recordings left behind by a crash and repair truncated WAV headers safely.
        if (!preview)
        {
            RecoverOrphanedRecordings();
        }
        Ai.Provider = Settings.ActiveProvider;
        Ai.Settings = () => Settings;
        Ai.Refresh();
        Routing = new MacMicRouting(Settings);
        Translator = new TranslationService(Ai);
        Notes = new NotesEngine(Ai, Store)
        {
            Template = TemplateFor,
            SpeakerDisplay = SpeakerDisplayFor,
            Terms = Glossary,
            Live = () => Settings.LiveNotes,
            Language = () => Languages.EnglishName(
                Settings.NotesLanguage != "auto" ? Settings.NotesLanguage
                : Settings.Target != "auto" ? Settings.Target : Languages.MyLanguage(SystemLanguages())),
            OnFinalNotes = ExportFinalNotesAsync,
        };
        Translator.Terms = Glossary;
        Translator.Machine = () => Settings.MachineTranslator;
        // Groups limited to some templates count only in those meetings: the one being heard now,
        // else (imports, the try-it box) the default template.
        Glossary.CurrentTemplate = () => LiveSessionId is { } live ? TemplateFor(Store.Get(live)).Id : Settings.DefaultTemplateId;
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
                : L.F("{0}暂时连不上，字幕先只显示原文。可以在「设置 › 字幕」换一个翻译源", who));
        });
        if (!preview)
        {
            Models.PreferChinaMirror = Settings.ChinaMirror;
            if (Ai.State == AiClient.KeyState.Unchecked) _ = Ai.Check();
            if (ModelsReady)
            {
                var initEpoch = Volatile.Read(ref engineEpoch);
                loading = Task.Run(() => Load(initEpoch));
            }
            ApplySpeakKey();
            _ = Task.Run(() => AudioArchive.PruneExpired(Store, Settings.AudioRetentionDays));
            Sync.RequestAutoSync(2500);
        }
    }

    private static void Ui(Action a)
    {
        if (Dispatcher.UIThread.CheckAccess()) a();
        else Dispatcher.UIThread.Post(a);
    }

    /// Loads the active speech recognizer and builds the engines that need it.
    private void Load(int expectedEpoch)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var asrModel = ActiveAsrModel;
        var asrLang = Settings.AsrLanguage;
        var threads = AppSettings.ClampAsrThreads(Settings.AsrThreads);
        var useRemote = Settings.UseRemoteAsr && Settings.RemoteAsr.IsConfigured();
        ISpeechRecognizer? rec = null;
        ListenEngine? listen = null;
        Voiceprints? prints = null;
        try
        {
            TimeSpan? partialEvery;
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
                    Fix = text => Settings.GlossaryOn ? Glossary.FixWithDetails(text) : (text, []),
                };
                // Remote HTTP ASR runs once per completed sentence (or ~10 s acoustic energy valley) to avoid
                // 0.6 s draft request storms while keeping latency ~0.5-1.2 s and local CPU near zero.
                partialEvery = TimeSpan.Zero;
                maxSpeech = 10f;
            }
            else
            {
                rec = new Recognizer(Models, threads: threads, model: asrModel, language: asrLang)
                {
                    Fix = text => Settings.GlossaryOn ? Glossary.FixWithDetails(text) : (text, []),
                };
                // Whisper decodes autoregressively over a 30 s window: use 12 s max segments (cut at acoustic
                // energy valleys) so full sentences stay intact without mid-word chops or cut-boundary ellipses,
                // and pace live drafts by model speed (backlog guard skips drafts if behind).
                partialEvery = asrModel switch
                {
                    AsrModel.WhisperBase => TimeSpan.FromMilliseconds(1000),
                    AsrModel.WhisperSmall => TimeSpan.FromMilliseconds(1800),
                    _ => (TimeSpan?)null,
                };
                maxSpeech = 12f;
            }
            listen = new ListenEngine(rec, Models, partialEvery: partialEvery, maxSpeech: maxSpeech);
            // Voiceprints load on first use; without the model, lines just stay 对方.
            var printsFailed = false;
            Voiceprints? Prints()
            {
                if (prints != null || printsFailed) return prints;
                try
                {
                    prints = new Voiceprints(Models);
                    if (Volatile.Read(ref engineEpoch) == expectedEpoch) voiceprints = prints;
                }
                catch (Exception e)
                {
                    printsFailed = true;
                    Log.Debug($"voiceprint model failed to load: {e.Message}");
                }
                return prints;
            }
            var tagger = new SpeakerTagger(Prints);
            // A long stretch holding two people (no pause between them) is cut where the voice changes.
            listen.Turns = (samples, heard) =>
            {
                if (!Settings.SpeakerVoices || Prints() is not { } p) return [];
                var finder = new TurnFinder(p.Embed, tagger.Nearest);
                return finder.Points(samples, heard.SentenceEnds());
            };
            var meeting = new MeetingController(Settings, Store, Translator, Notes, listen, SystemLanguages,
                tagger, new SpeakerNamer(Ai, Store), Voices);
            var speak = new SpeakEngine(Settings, rec, Translator, () => meeting.TheirLanguage, SystemLanguages, Ai, new MacSpeakPlatform());
            meeting.SubtitleChanged += s => Ui(() => Subtitle?.Invoke(s));
            meeting.LineChanged += id => Ui(() => LineChanged?.Invoke(id));
            meeting.StateChanged += () => Ui(() => StateChanged?.Invoke());
            meeting.Error += m => Ui(() => Toast?.Invoke(m));
            meeting.EndPending += p => Ui(() => EndPending?.Invoke(p));
            meeting.Redo = (slice, lines, step) => Prints() is { } vp ? MeetingRedo.Run(slice, lines, vp.Embed, rec.Recognize, step) : null;
            meeting.ArchiveAudio = (id, paths) => MacAudioArchive.CompressToLocalArchive(Store.SessionFolder(id), paths);
            meeting.CheckLine = CheckLine;
            meeting.RefineLine = RefineLineAsync;
            meeting.Redone += (id, relabelled, split) => Ui(() => Toast?.Invoke(
                L.F("已用整场录音重新校对了发言人：{0} 句有调整{1}，纪要会随之更新。", relabelled + split, (split > 0 ? $"（其中 {split} 句拆成了两个人）" : ""))));
            speak.MyMic = Routing.MyMicId;
            speak.StateChanged += () => Ui(() => SpeakChanged?.Invoke());
            speak.Problem += m => Ui(() => Toast?.Invoke(m));
            speak.Spoke += (src, sl, dst, dl) => meeting.AddMine(src, sl, dst, dl);

            if (Volatile.Read(ref engineEpoch) != expectedEpoch)
            {
                try { listen.Dispose(); } catch { }
                try { rec.Dispose(); } catch { }
                try { prints?.Dispose(); } catch { }
                return;
            }
            listenEngine = listen;
            Recognizer = rec;
            Meeting = meeting;
            Speak = speak;
            Log.Debug(useRemote
                ? $"app: remote recognizer ({Settings.RemoteAsr.Provider}/{Settings.RemoteAsr.Protocol}) ready in {watch.ElapsedMilliseconds} ms"
                : $"app: recognizer ({AsrModels.IdOf(asrModel)}, lang={asrLang}) loaded in {watch.ElapsedMilliseconds} ms");
        }
        catch
        {
            try { listen?.Dispose(); } catch { }
            try { rec?.Dispose(); } catch { }
            try { prints?.Dispose(); } catch { }
            throw;
        }
    }

    private void UnloadEnginesCore()
    {
        Interlocked.Increment(ref engineEpoch);
        var oldRec = Recognizer;
        var oldListen = listenEngine;
        var oldPrints = voiceprints;
        Recognizer = null;
        listenEngine = null;
        voiceprints = null;
        Meeting = null;
        Speak = null;
        loading = null;
        try { oldListen?.Dispose(); } catch { }
        try { oldRec?.Dispose(); } catch { }
        try { oldPrints?.Dispose(); } catch { }
    }

    private async Task UnloadEnginesAsync()
    {
        await engineGate.WaitAsync();
        try
        {
            if (loading != null)
            {
                try { await loading; } catch { }
            }
            UnloadEnginesCore();
        }
        finally
        {
            engineGate.Release();
        }
    }

    /// Switches between local ASR and remote ASR, saving the encrypted API key when touched and reloading engines.
    public async Task<bool> ApplyRemoteAsrSettings(bool useRemote, RemoteAsrSettings config, string? newApiKey = null, bool apiKeyTouched = false)
    {
        // Strict lock order: listenGate -> engineGate (matches StartListening).
        await listenGate.WaitAsync();
        try
        {
            if (IsListening) return false;
            if (apiKeyTouched)
            {
                if (string.IsNullOrWhiteSpace(newApiKey)) AIKey.Remove(RemoteAsrSettings.KeyId);
                else AIKey.Save(RemoteAsrSettings.KeyId, newApiKey.Trim());
            }
            Settings.UseRemoteAsr = useRemote;
            Settings.RemoteAsr = config.Clone();
            SaveSettingsNowCore();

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

            await UnloadEnginesAsync();
            StateChanged?.Invoke();
            if (ModelsReady)
            {
                var ok = await EnsureEngines();
                StateChanged?.Invoke();
                return ok;
            }
            return true;
        }
        finally
        {
            listenGate.Release();
        }
    }

    /// Switches the active ASR model (and/or Whisper language hint) when idle, reloading the recognizer if ready.
    public async Task<bool> SwitchAsrModel(AsrModel nextModel, string? language = null)
    {
        // Strict lock order: listenGate -> engineGate (matches StartListening).
        await listenGate.WaitAsync();
        try
        {
            if (IsListening) return false;
            Settings.UseRemoteAsr = false;
            Settings.AsrModel = AsrModels.IdOf(nextModel);
            if (language != null) Settings.AsrLanguage = language;
            SaveSettingsNowCore();
            await UnloadEnginesAsync();
            StateChanged?.Invoke();
            if (Models.IsReady(nextModel))
            {
                var ok = await EnsureEngines();
                StateChanged?.Invoke();
                return ok;
            }
            return true;
        }
        finally
        {
            listenGate.Release();
        }
    }

    /// Deletes a non-active ASR model's files to free disk space.
    public bool DeleteAsrModel(AsrModel target)
    {
        if (IsListening || target == ActiveAsrModel) return false;
        Models.DeleteAsr(target);
        StateChanged?.Invoke();
        return true;
    }

    /// Makes sure the engines exist: false when the models still need downloading.
    public async Task<bool> EnsureEngines()
    {
        if (Meeting != null) return true;
        if (!ModelsReady) return false;
        await engineGate.WaitAsync();
        try
        {
            if (Meeting != null) return true;
            if (!ModelsReady) return false;
            var epoch = Volatile.Read(ref engineEpoch);
            loading ??= Task.Run(() => Load(epoch));
            try { await loading; }
            catch (Exception e)
            {
                loading = null;
                Log.Debug($"app: recognizer failed {e.Message}");
                Toast?.Invoke(L.T("识别模型加载失败：") + e.Message);
                return false;
            }
            if (Meeting == null) loading = null;
            return Meeting != null;
        }
        finally
        {
            engineGate.Release();
        }
    }

    /// Developer switch (--feed): listen to this audio file instead of the PC, at real speed.
    public string? FeedFile { get; set; }
    /// Developer switch (--feed-mic): the microphone channel from this file too (with --feed), e.g. the
    /// video as a microphone hears it from the speakers.
    public string? FeedMicFile { get; set; }

    public async Task<bool> StartListening(string? resumeSessionId = null)
    {
        await listenGate.WaitAsync();
        try
        {
            if (IsListening) return true;
            if (!await EnsureEngines()) return false;
            IAudioSource source;
            SwitchableSource? createdMicSwitch = null;
            if (FeedFile != null)
                source = FeedMicFile != null ? new BothEnds(new MacFileSource(FeedFile), new MacFileSource(FeedMicFile)) : new MacFileSource(FeedFile);
            else
            {
                // macOS asks for each permission the first time, and the capture waits for the answer:
                // ask here, off the UI thread, before the meeting's clock starts.
                if (!await Task.Run(AskPermissions)) return false;
                // Both ends of the meeting, each recognized on its own: the far side in the video and me
                // in the room can talk at once. The microphone can be closed and opened again from the
                // panel or the subtitles mid-meeting; while closed the device is let go and the channel
                // hears silence, on the same clock.
                var hasMic = await Task.Run(() => MacAudioDevices.Inputs().Count > 0);
                createdMicSwitch = hasMic ? new SwitchableSource(() => new MacMicSource(ListenMicId()), Settings.ListenMic) : null;
                var mic = createdMicSwitch != null ? new SteadySource(createdMicSwitch) : null;
                // While I hold the interpreting key my words become a 我 line of their own, so the
                // microphone is muted for them here; and our own voice in my speakers is never heard as theirs.
                source = new BothEnds(new SteadySource(new MacLoopbackSource()), mic,
                    muteMic: () => Speak?.Status == SpeakEngine.State.Recording || Speak?.IsMonitoringPlayback == true,
                    mutePc: () => Speak?.IsMonitoringPlayback == true);
            }
            // Starting a Core Audio tap or device can take a moment: never on the UI thread.
            var meeting = Meeting;
            if (meeting == null)
            {
                try { source.Dispose(); } catch { }
                return false;
            }
            micSwitch = createdMicSwitch;
            try
            {
                await Task.Run(() => meeting.Start(source, resumeSessionId));
            }
            catch
            {
                if (ReferenceEquals(micSwitch, createdMicSwitch)) micSwitch = null;
                try { source.Dispose(); } catch { }
                throw;
            }
            StateChanged?.Invoke();
            return true;
        }
        finally
        {
            listenGate.Release();
        }
    }

    /// System Audio Recording, and the microphone when it is on. False (with the reason said) when
    /// the system's sound was refused: without it there is no meeting to hear. A refused microphone
    /// only leaves the room unheard, and the capture says so itself.
    private bool AskPermissions()
    {
        if (MacPermissions.SystemAudio != MacPermission.Allowed && MacPermissions.RequestSystemAudio() == false)
        {
            Say(L.T("拾声没有录制系统声音的权限：请在「系统设置 › 隐私与安全性 › 屏幕与系统录音」里允许拾声，然后再开始。"));
            return false;
        }
        if (Settings.ListenMic && MacPermissions.Microphone == MacPermission.NotAsked) MacPermissions.RequestMicrophone();
        return true;
    }

    public Task<bool> ResumeMeeting(string sessionId) => StartListening(sessionId);

    private SwitchableSource? micSwitch;

    /// The microphone button (panel and subtitles): heard or not, now and for the next meetings.
    public void SetMic(bool on)
    {
        if (Settings.ListenMic == on) return;
        Settings.ListenMic = on;
        SaveSettingsNowCore();
        if (micSwitch != null) micSwitch.On = on;
        Log.Debug($"listen: microphone {(on ? "on" : "off")}");
        StateChanged?.Invoke();
    }

    /// The room's microphone: the one chosen while it is there, else my real one (never BlackHole,
    /// which is the system's default while interpreting).
    public string? ListenMicId() =>
        Settings.ListenMicId is { } chosen && MacAudioDevices.Inputs().Any(d => d.Id == chosen) ? chosen : Routing.MyMicId();

    public void StopListening()
    {
        Meeting?.Stop();
        StateChanged?.Invoke();
        Sync.RequestAutoSync(4000);
    }

    public void SetPaused(bool paused) => Meeting?.SetPaused(paused);
    public void TogglePaused() => Meeting?.TogglePaused();

    public void KeepGoing() => Meeting?.KeepGoing();

    /// The translation switch (panel, tray menu, settings): one place, so they all agree.
    public void SetTranslation(bool on)
    {
        if (Settings.TranslationOn == on) return;
        Settings.TranslationOn = on;
        SaveSettingsNowCore();
        if (on) Meeting?.TranslationResumed();
        StateChanged?.Invoke();
    }

    public SpeakerDisplayMode SpeakerDisplayFor(Session? s) => SpeakerLabels.DisplayModeOf(s, Settings.SpeakerDisplay);

    /// Who said a line of the live meeting ("发言人 2", a name, "名称（发言人 2）", or 发言人) and their number, if shown.
    public (string Who, int? Number) SpeakerOf(string? lineId)
    {
        if (lineId == null || LiveSessionId is not { } id || Store.Snapshot(id) is not { } s) return (L.T("发言人"), null);
        var line = s.Lines.FirstOrDefault(l => l.Id == lineId);
        if (line == null) return (L.T("发言人"), null);
        var numbers = SpeakerLabels.Numbers(s);
        var names = SpeakerLabels.Names(s);
        var mode = SpeakerDisplayFor(s);
        int? number = numbers.TryGetValue(lineId, out var n) ? n : null;
        var label = line.Speaker == "me" ? L.T("我") : number is { } speaker
            ? SpeakerLabels.Format(speaker, names.GetValueOrDefault(speaker), mode, num => L.F("发言人 {0}", num)) : L.T("发言人");
        return (label, number);
    }

    /// The glossary's AI check: only for a line with words that sound close to a term, and only
    /// corrections into the glossary's spellings are taken.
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

    private Task ExportFinalNotesAsync(string id)
    {
        var group = Store.GroupOf(id);
        if (group == null || Store.GroupExportFolder(group) is not { } folder || Store.Snapshot(id) is not { EndedAt: not null } session)
            return Task.CompletedTask;
        return Task.Run(() =>
        {
            if (!SessionGroupExport.TryWrite(session, Store.SessionFolder(id), folder, SpeakerDisplayFor(session)))
                Ui(() => Toast?.Invoke(L.T("会议已保存，但自动导出失败。请检查分组绑定的文件夹。")));
        });
    }

    /// A short message at the corner of the screen.
    public void Say(string message) => Ui(() => Toast?.Invoke(message));

    /// A misheard word written right everywhere in one meeting: each line holding it is corrected
    /// (and marked, as glossary corrections are), and lines that had a translation are translated
    /// again. Returns how many places changed.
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
        foreach (var l in changed.Where(l => l.Dst != null && Settings.TranslationOn))
        {
            var line = l;
            _ = Task.Run(async () =>
            {
                var dst = await Translator.Translate(line.Src, line.SrcLang, line.DstLang, TranslationService.Kind.Sentence);
                if (dst != null) Store.Mutate(sessionId, _ => line.Dst = dst);
            });
        }
        return count;
    }

    /// Attaches a PNG screenshot to a meeting and optionally runs AI vision extraction in the background.
    private bool askedScreen;

    /// 截取画面: the region the user picks goes into the meeting as an illustration, at the meeting's
    /// current moment (live) or its end. `hide`/`show` put our own windows out of the way meanwhile.
    public async Task Snip(string sessionId, Action? hide = null, Action? show = null)
    {
        if (Store.Snapshot(sessionId) is not { } s) return;
        if (!MacScreenSnip.Allowed && !MacScreenSnip.Request())
        {
            // The first refusal is the system's own prompt; after that, the settings page.
            if (askedScreen) MacWindows.Open(MacScreenSnip.SettingsLink);
            askedScreen = true;
            Say(L.T("截取画面需要「屏幕与系统录音」权限：请在「系统设置 › 隐私与安全性 › 屏幕与系统录音」里打开拾声，然后重新打开拾声。"));
            return;
        }
        hide?.Invoke();
        byte[]? png;
        try
        {
            await Task.Delay(150);
            png = await MacScreenSnip.Capture();
        }
        finally { show?.Invoke(); }
        if (png == null) return;
        var t = s.Id == LiveSessionId
            ? Math.Max(0, (DateTime.UtcNow - s.StartedAt.ToUniversalTime()).TotalSeconds)
            : s.Lines.LastOrDefault()?.T ?? 0;
        AttachSnapshot(sessionId, t, png);
    }

    public MeetingSnapshot? AttachSnapshot(string sessionId, double secondsIn, byte[] pngBytes)
    {
        var snap = Store.AddSnapshot(sessionId, secondsIn, pngBytes, ".png");
        if (snap == null) return null;
        Say(L.T("已保存会议截图"));
        if (Settings.SnapshotVisionOn && Ai.HasKey)
            _ = DescribeSnapshotAsync(sessionId, snap.Id, pngBytes);
        return snap;
    }

    public async Task<bool> DescribeSnapshotAsync(string sessionId, string snapshotId, byte[]? pngBytes = null)
    {
        if (!Ai.HasKey) return false;
        try
        {
            if (pngBytes == null)
            {
                var snap = Store.Snapshot(sessionId)?.Snapshots?.FirstOrDefault(x => x.Id == snapshotId);
                if (snap == null) return false;
                var path = Path.Combine(Store.SessionFolder(sessionId), "snapshots", snap.FileName);
                if (!File.Exists(path)) return false;
                pngBytes = await File.ReadAllBytesAsync(path);
            }
            var caption = await Ai.DescribeImageAsync(pngBytes, "image/png");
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

    /// Whether this speaker has a saved or live voiceprint centroid that can be enrolled in the global library.
    public bool CanEnrollVoice(string sessionId, int voice) => VoiceVectorOf(sessionId, voice) != null;

    /// Enrolls a speaker's voiceprint centroid into the cross-meeting global voice library.
    public bool EnrollVoice(string sessionId, int voice, string name)
    {
        var vec = VoiceVectorOf(sessionId, voice);
        if (vec == null || string.IsNullOrWhiteSpace(name)) return false;
        return Voices.Enroll(name, vec) != null;
    }

    private float[]? VoiceVectorOf(string sessionId, int voice)
    {
        if (Meeting?.SessionId == sessionId && Meeting.VoiceCentroid(voice) is { Length: > 0 } live)
            return live;
        return Store.Snapshot(sessionId)?.VoiceVectors?.GetValueOrDefault(voice.ToString());
    }

    /// Names a voice in a meeting; every view of its notes redraws with the name.
    public void RenameVoice(string sessionId, int voice, string name)
    {
        {
            // The name another speaker already goes by: the same person heard as two voices (issue #5).
            var twin = Store.Snapshot(sessionId) is { } s ? SpeakerLabels.NamedAlike(s, voice, name) : null;
            Store.SetVoiceName(sessionId, voice, name);
            if (twin is { } into)
            {
                if (Meeting != null) Meeting.MergeVoices(sessionId, voice, into);
                else Store.Mutate(sessionId, x => SpeakerLabels.MergeVoice(x, voice, into));
            }
            NotesChanged?.Invoke();
        }
    }

    /// Reassigns a single transcript line to another speaker ("me", an existing voice, or a new named speaker).
    public bool ReassignLineSpeaker(string sessionId, string lineId, string speaker, int? voice, string? newSpeakerName = null)
    {
        var changed = Store.ReassignLineSpeaker(sessionId, lineId, speaker, voice, newSpeakerName);
        if (changed)
        {
            LineChanged?.Invoke(lineId);
            NotesChanged?.Invoke();
        }
        return changed;
    }

    /// Updates a single transcript line's text (and optionally translation), notifies live views, and schedules cloud sync.
    public bool UpdateLineText(string sessionId, string lineId, string src, string? dst = null)
    {
        var changed = Store.UpdateLineText(sessionId, lineId, src, dst);
        if (changed)
        {
            LineChanged?.Invoke(lineId);
            Sync.RequestAutoSync(3000);
        }
        return changed;
    }

    /// Deletes a single transcript line, notifies live views, and schedules cloud sync.
    public bool DeleteLine(string sessionId, string lineId)
    {
        var removed = Store.DeleteLine(sessionId, lineId);
        if (removed)
        {
            LineChanged?.Invoke(lineId);
            Sync.RequestAutoSync(3000);
        }
        return removed;
    }

    /// Repairs truncated RIFF/data headers on leftover crash WAV files without deleting recordings.
    internal static int RecoverOrphanedRecordings(string? recordingsDir = null)
    {
        var dir = recordingsDir ?? Paths.Recordings;
        if (!Directory.Exists(dir)) return 0;
        var repaired = 0;
        Span<byte> header = stackalloc byte[44];
        Span<byte> size = stackalloc byte[4];
        foreach (var path in Directory.EnumerateFiles(dir, "*.wav"))
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                if (fs.Length < 44) continue;
                fs.ReadExactly(header);
                if (!header[0..4].SequenceEqual("RIFF"u8)
                    || !header[8..12].SequenceEqual("WAVE"u8)
                    || !header[36..40].SequenceEqual("data"u8))
                {
                    continue;
                }

                var changed = false;
                var dataLen = fs.Length - 44;
                if ((dataLen & 1) != 0)
                {
                    // Trim a partial 16-bit PCM sample left by an abrupt crash.
                    fs.SetLength(fs.Length - 1);
                    dataLen--;
                    changed = true;
                }

                var expectedData = (uint)Math.Min(uint.MaxValue, dataLen);
                var expectedRiff = (uint)Math.Min(uint.MaxValue, 36 + dataLen);
                var currentRiff = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
                var currentData = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[40..44]);
                if (currentRiff != expectedRiff || currentData != expectedData)
                {
                    fs.Seek(4, SeekOrigin.Begin);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(size, expectedRiff);
                    fs.Write(size);
                    fs.Seek(40, SeekOrigin.Begin);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(size, expectedData);
                    fs.Write(size);
                    changed = true;
                }

                if (changed)
                {
                    fs.Flush(flushToDisk: true);
                    repaired++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
            {
                // Skip files currently locked by another process or unreadable.
            }
        }
        if (repaired > 0) Log.Debug($"recordings: repaired {repaired} orphaned wav header(s)");
        return repaired;
    }

    private void SaveSettingsNowCore()
    {
        lock (settingsIoGate)
        {
            lock (settingsSaveGate)
            {
                settingsSaveDirty = false;
                settingsSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
            Settings.Save();
        }
    }

    public void SaveSettingsDebounced(int delayMs = 200)
    {
        var due = Math.Max(0, delayMs);
        lock (settingsSaveGate)
        {
            if (shuttingDown) return;
            settingsSaveDirty = true;
            settingsSaveTimer ??= new Timer(_ => FlushPendingSettingsSave(), null, Timeout.Infinite, Timeout.Infinite);
            settingsSaveTimer.Change(due, Timeout.Infinite);
        }
    }

    public void FlushPendingSettingsSave()
    {
        lock (settingsIoGate)
        {
            bool shouldSave;
            lock (settingsSaveGate)
            {
                settingsSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                shouldSave = settingsSaveDirty;
                settingsSaveDirty = false;
            }
            if (!shouldSave) return;
            try { Settings.Save(); }
            catch (Exception ex) { Log.Debug($"settings: debounced save failed ({ex.GetType().Name})"); }
        }
    }

    /// Reading text size (transcript lines and notes) for every open window; debounced save.
    public void SetReadingScale(double value)
    {
        Settings.ReadingScale = AppSettings.ClampReadingScale(value);
        ReadingScale.Factor = Settings.ReadingScale;
        SaveSettingsDebounced();
        StateChanged?.Invoke();
    }

    public void SaveSettings()
    {
        SaveSettingsDebounced();
        if (micSwitch != null) micSwitch.On = Settings.ListenMic;
        // The system mic changes only when 同声传译 or its routing did, not for every switch flipped.
        ApplySpeakKey(route: routedFor != (Settings.SpeakEnabled, Settings.SpeakRouteMic));
        StateChanged?.Invoke();
    }

    // MARK: 同声传译

    private (bool On, bool Route)? routedFor;
    private MacKeyWatch? keyWatch;
    private SpeakKey? watchedKey;

    /// The hold key can't be seen: 输入监控 is off for 拾声 (the panel and settings say so).
    public bool SpeakKeyBlocked { get; private set; }

    /// 同声传译 on or off, from the menu bar, the panel or settings.
    public void SetSpeak(bool on)
    {
        if (Settings.SpeakEnabled == on) return;
        Settings.SpeakEnabled = on;
        SaveSettings();
        SpeakChanged?.Invoke();
    }

    /// The hold key is watched, and the system mic switched to BlackHole, only while 同声传译 is on.
    public void ApplySpeakKey(bool route = true)
    {
        if (route)
        {
            routedFor = (Settings.SpeakEnabled, Settings.SpeakRouteMic);
            // Core Audio's device list can take a moment: off the UI thread.
            _ = Task.Run(() =>
            {
                try { Routing.Apply(); }
                catch (Exception e) { Log.Debug($"routing: {e.Message}"); }
            });
        }
        if (!Settings.SpeakEnabled)
        {
            keyWatch?.Dispose();
            keyWatch = null;
            watchedKey = null;
            SpeakKeyBlocked = false;
            return;
        }
        if (keyWatch != null)
        {
            if (watchedKey != Settings.SpeakKey) keyWatch.Set(Settings.SpeakKey);
            watchedKey = Settings.SpeakKey;
            return;
        }
        _ = WatchKey();
    }

    /// Asks for 输入监控 the first time (the system's own dialog), then watches the key.
    private async Task WatchKey()
    {
        var allowed = await Task.Run(() => MacKeyWatch.Allowed || MacKeyWatch.Request());
        if (!Settings.SpeakEnabled || keyWatch != null) return;
        keyWatch = allowed ? MacKeyWatch.Start(Settings.SpeakKey) : null;
        SpeakKeyBlocked = keyWatch == null;
        if (keyWatch != null)
        {
            watchedKey = Settings.SpeakKey;
            keyWatch.Down += BeginHoldSpeak;
            keyWatch.Up += EndHoldSpeak;
        }
        else
        {
            Log.Debug("speak: key watch refused (input monitoring)");
            Say(L.T("按住说话需要「输入监控」权限：请在「系统设置 › 隐私与安全性 › 输入监控」里打开拾声，然后重新打开拾声。"));
            WaitForKeyPermission();
        }
        SpeakChanged?.Invoke();
    }

    private DispatcherTimer? keyPermissionWait;

    /// Until 输入监控 is switched on: looks again every two seconds and tries once more when it is
    /// (macOS usually lets the key be seen only after the app is reopened: it offers 退出并重新打开).
    private void WaitForKeyPermission()
    {
        if (keyPermissionWait != null) return;
        keyPermissionWait = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        keyPermissionWait.Tick += (_, _) =>
        {
            if (Settings.SpeakEnabled && keyWatch == null && !MacKeyWatch.Allowed) return;
            keyPermissionWait?.Stop();
            keyPermissionWait = null;
            if (!Settings.SpeakEnabled || keyWatch != null) return;
            keyWatch = MacKeyWatch.Start(Settings.SpeakKey);
            SpeakKeyBlocked = keyWatch == null;
            if (keyWatch != null)
            {
                watchedKey = Settings.SpeakKey;
                keyWatch.Down += BeginHoldSpeak;
                keyWatch.Up += EndHoldSpeak;
                Log.Debug("speak: key watch started after permission");
            }
            SpeakChanged?.Invoke();
        };
        keyPermissionWait.Start();
    }

    private volatile bool speakKeyDown;

    public void BeginHoldSpeak()
    {
        speakKeyDown = true;
        Ui(() => _ = PressSpeak());
    }

    public void EndHoldSpeak()
    {
        speakKeyDown = false;
        Ui(() => Speak?.Release());
    }

    private async Task PressSpeak()
    {
        if (!await EnsureEngines()) { Toast?.Invoke(L.T("请先完成识别模型下载")); return; }
        if (MacPermissions.Microphone == MacPermission.NotAsked && !await Task.Run(MacPermissions.RequestMicrophone))
        {
            Say(L.T("拾声没有使用麦克风的权限：请在「系统设置 › 隐私与安全性 › 麦克风」里允许拾声。"));
            return;
        }
        if (!speakKeyDown) return;
        Speak?.Press();
    }

    private bool? virtualMicSeen;

    /// BlackHole as last seen by a window. When it shows up while the app runs (installed, or Core
    /// Audio restarted), the system mic is switched to it now, as Windows does after installing
    /// VB-CABLE, not at the next start.
    public void VirtualMicSeen(bool installed)
    {
        var was = virtualMicSeen;
        virtualMicSeen = installed;
        if (installed && was == false) ApplySpeakKey();
    }

    private int shutDown;

    /// Once, whichever way the app quits.
    public void Shutdown()
    {
        if (Interlocked.Exchange(ref shutDown, 1) == 1) return;
        Log.Debug("app: shutting down");
        Timer? timerToDispose;
        lock (settingsIoGate)
        {
            bool shouldSave;
            lock (settingsSaveGate)
            {
                shuttingDown = true;
                timerToDispose = settingsSaveTimer;
                settingsSaveTimer = null;
                shouldSave = settingsSaveDirty;
                settingsSaveDirty = false;
            }
            if (shouldSave)
            {
                try { Settings.Save(); }
                catch (Exception ex) { Log.Debug($"settings: shutdown flush failed ({ex.GetType().Name})"); }
            }
        }
        timerToDispose?.Dispose();
        Sync.Dispose();
        keyWatch?.Dispose();
        try { Routing.Restore(); }
        catch (Exception e) { Log.Debug($"routing: {e.Message}"); }
        if (IsListening) Meeting!.Stop();
        Store.Flush();
    }
}
