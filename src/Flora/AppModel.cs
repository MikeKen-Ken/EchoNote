using System.IO;
using Flora.Localization;
using System.Windows;
using System.Windows.Threading;
using Flora.Audio;
using Flora.Speak;
using Flora.Speech;
using Flora.Sync;

namespace Flora.App;

/// The product name shown to users, kept in one place.
public static class Brand
{
    public static string Name => L.T("拾声 · EchoNote");
    public static string Tagline => L.T("会议实时字幕与纪要");
}

/// Wires the engines together and owns the windows. Engines raise events on worker threads; every
/// handler here hops to the UI thread first.
public sealed partial class AppModel
{
    public AppSettings Settings { get; } = AppSettings.Load();

    // Apply before the first frame and keep already-open dialogs in sync until their HWND closes.
    private event Action? captureSettingChanged;
    internal void FollowCaptureSetting(Window window, Action? refresh = null)
    {
        void Apply()
        {
            if (refresh != null) refresh();
            else ApplyCaptureSetting(window);
        }

        window.SourceInitialized += (_, _) =>
        {
            captureSettingChanged += Apply;
            Apply();
        };
        window.Closed += (_, _) => captureSettingChanged -= Apply;
    }

    internal void RefreshCaptureSetting() => captureSettingChanged?.Invoke();

    // Only the user's preference may exclude an in-scope window, never its contents.
    internal bool ApplyCaptureSetting(Window window, bool inScope = true) =>
        Native.SetCapturable(window, !inScope || !Settings.HideFromCaptures);

    internal InboxController? Inbox { get; }
    public SessionStore Store { get; } = new();
    public AiClient Ai { get; } = new();
    public ModelStore Models { get; } = new();
    public TranslationService Translator { get; }
    public NotesEngine Notes { get; }
    public MeetingController? Meeting { get; private set; }
    public SpeakEngine? Speak { get; private set; }
    /// 同声传译's microphone switch: CABLE Output as the system mic while it is on.
    public MicRouting Routing { get; }
    public ISpeechRecognizer? Recognizer { get; private set; }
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
    public event Action? DisplaySettingsChanged;
    public event Action<MeetingController.Subtitle>? Subtitle;
    public event Action<string>? LineChanged;
    public event Action? NotesChanged;
    public event Action? SpeakChanged;
    public event Action<string>? Toast;
    public event Action<MeetingEndWatch.Pending?>? EndPending;

    private readonly Dispatcher ui = Application.Current.Dispatcher;
    private readonly SemaphoreSlim engineGate = new(1, 1);
    private readonly SemaphoreSlim groupExportGate = new(1, 1);
    private readonly CancellationTokenSource shutdownCts = new();
    private readonly object settingsIoGate = new();
    private readonly object settingsSaveGate = new();
    private Timer? settingsSaveTimer;
    private bool settingsSaveDirty;
    private bool shuttingDown;
    private Task? loading;
    private ListenEngine? listenEngine;
    private Voiceprints? voiceprints;
    private Native.KeyWatch? keyWatch;

    public bool IsListening => Meeting?.IsListening == true;
    public bool IsPaused => Meeting?.IsPaused == true;
    public string? LiveSessionId => Meeting?.SessionId;
    public AsrModel ActiveAsrModel => AsrModels.Parse(Settings.AsrModel);
    public bool ModelsReady => Settings.UseRemoteAsr
        ? (Models.IsVadReady && Settings.RemoteAsr.IsConfigured())
        : Models.IsReady(ActiveAsrModel);

    public static IReadOnlyList<string> SystemLanguages()
    {
        try { return Windows.System.UserProfile.GlobalizationPreferences.Languages.ToArray(); }
        catch { return [System.Globalization.CultureInfo.CurrentUICulture.Name]; }
    }

    internal int RecoveredRecordingCount { get; private set; }

    /// Repairs unfinalized RIFF/data sizes on orphaned PCM16 WAV recordings (>44 bytes) and moves them
    /// safely into a recovery folder instead of deleting user audio on startup.
    internal static int RecoverOrphanRecordings(string recordingsDir, string? recoveryDir = null)
    {
        if (string.IsNullOrWhiteSpace(recordingsDir) || !Directory.Exists(recordingsDir)) return 0;
        var targetDir = recoveryDir ?? Path.Combine(recordingsDir, "recovered");
        var recovered = 0;
        Span<byte> header = stackalloc byte[44];
        Span<byte> sizeBuf = stackalloc byte[4];
        foreach (var wavPath in Directory.EnumerateFiles(recordingsDir, "*.wav", SearchOption.TopDirectoryOnly))
        {
            try
            {
                using (var stream = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    if (stream.Length <= 44) continue;
                    header.Clear();
                    if (stream.Read(header) < 44) continue;
                    if (!header[0..4].SequenceEqual("RIFF"u8) ||
                        !header[8..12].SequenceEqual("WAVE"u8) ||
                        !header[12..16].SequenceEqual("fmt "u8) ||
                        !header[36..40].SequenceEqual("data"u8))
                        continue;

                    var riffSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
                    var dataSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[40..44]);
                    var expectedData = (uint)Math.Min(uint.MaxValue, (stream.Length - 44) & ~1L);
                    var expectedRiff = expectedData >= uint.MaxValue - 36 ? uint.MaxValue : 36 + expectedData;
                    if (dataSize == 0 || riffSize == 36 || dataSize != expectedData || riffSize != expectedRiff)
                    {
                        stream.Seek(4, SeekOrigin.Begin);
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sizeBuf, expectedRiff);
                        stream.Write(sizeBuf);

                        stream.Seek(40, SeekOrigin.Begin);
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sizeBuf, expectedData);
                        stream.Write(sizeBuf);
                        stream.Flush(flushToDisk: true);
                    }
                }

                Directory.CreateDirectory(targetDir);
                var fileName = Path.GetFileName(wavPath);
                var destPath = Path.Combine(targetDir, fileName);
                if (File.Exists(destPath))
                {
                    var stem = Path.GetFileNameWithoutExtension(fileName);
                    var ext = Path.GetExtension(fileName);
                    var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                    var n = 1;
                    do
                    {
                        destPath = Path.Combine(targetDir, $"{stem}-{stamp}-{n++}{ext}");
                    } while (File.Exists(destPath));
                }
                File.Move(wavPath, destPath);
                recovered++;
            }
            catch (IOException)
            {
                // Still open/locked by another running process or active session: leave untouched.
            }
            catch (UnauthorizedAccessException) { }
            catch (Exception ex)
            {
                Log.Debug($"recordings: recovery skipped ({ex.GetType().Name})");
            }
        }
        return recovered;
    }

    public AppModel(bool preview = false, bool separateProfile = false)
    {
        L.SetLanguage(Settings.UiLanguage);
        ReadingScale.Instance.Factor = Settings.ReadingScale;
        Routing = new MicRouting(Settings);
        // --data can run alongside the regular app. Its shared recording folder may still be in use.
        // Never destroy orphaned recordings: repair RIFF/data headers and preserve them in a recovery folder.
        if (!preview && !separateProfile)
        {
            _ = Task.Run(() =>
            {
                var count = RecoverOrphanRecordings(Paths.Recordings);
                if (count > 0)
                {
                    RecoveredRecordingCount = count;
                    Log.Debug($"recordings: recovered {count} orphaned WAV file(s)");
                    ui.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                        Toast?.Invoke(L.F("检测到 {0} 个未完成的本地录音，已修复并保留至恢复目录", count)));
                }
            });
        }
        Ai.Provider = Settings.ActiveProvider;
        Ai.Settings = () => Settings;
        Ai.Refresh();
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
            OnFinalNotes = id => TryAutoExportAsync(id),
        };
        coach = new LiveCoach(Ai, () => Notes.Language())
        {
            CheckContext = notes => ProjectContext.IsCurrent(new ProjectMemory(Paths.Roaming), Store, notes)
        };
        WireCoach();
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
        try
        {
            Inbox = new InboxController(this, preview);
            Inbox.Automation.ActivityChanged += () => Ui(() => NotesChanged?.Invoke());
        }
        catch { Log.Debug("inbox: queue unavailable"); }
        if (!preview)
        {
            Models.PreferChinaMirror = Settings.ChinaMirror;
            if (Ai.State == AiClient.KeyState.Unchecked) _ = Ai.Check();
            if (ModelsReady) loading = Task.Run(Load);
            ApplySpeakKey();
            _ = Task.Run(() => AudioArchive.PruneExpired(Store, Settings.AudioRetentionDays));
            Sync.RequestAutoSync(2500);
        }
    }

    private void WireMeetingEvents(MeetingController meeting)
    {
        meeting.SubtitleChanged += s => Ui(() => Subtitle?.Invoke(s));
        meeting.LineChanged += id => Ui(() => LineChanged?.Invoke(id));
        meeting.StateChanged += () => Ui(() => StateChanged?.Invoke());
        meeting.CaptureStopping += () => Ui(() =>
        {
            if (Meeting == meeting) EndCoach();
        });
        meeting.Error += m => Ui(() => Toast?.Invoke(m));
        meeting.EndPending += p => Ui(() => EndPending?.Invoke(p));
    }

    private void Ui(Action a)
    {
        if (ui.CheckAccess()) a();
        else ui.BeginInvoke(a);
    }

    /// Loads the active speech recognizer and builds the engines that need it.
    private void Load()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var asrModel = ActiveAsrModel;
        var asrLang = Settings.AsrLanguage;
        var threads = AppSettings.ClampAsrThreads(Settings.AsrThreads);
        var useRemote = Settings.UseRemoteAsr && Settings.RemoteAsr.IsConfigured();
        ISpeechRecognizer rec;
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
        var listen = new ListenEngine(rec, Models, partialEvery: partialEvery, maxSpeech: maxSpeech);
        // Voiceprints load on first use; without the model, lines just stay 对方.
        Voiceprints? prints = null;
        var printsFailed = false;
        Voiceprints? Prints()
        {
            if (prints != null || printsFailed) return prints;
            try { prints = new Voiceprints(Models); voiceprints = prints; }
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
        var speak = new SpeakEngine(Settings, rec, Translator, () => meeting.TheirLanguage, SystemLanguages, Ai, new WindowsSpeakPlatform());
        WireMeetingEvents(meeting);
        meeting.Redo = (slice, lines, step) => Prints() is { } vp ? MeetingRedo.Run(slice, lines, vp.Embed, rec.Recognize, step) : null;
        meeting.ArchiveAudio = (id, paths) => WindowsAudioArchive.CompressToLocalArchive(Store.SessionFolder(id), paths);
        meeting.CheckLine = CheckLine;
        meeting.RefineLine = RefineLineAsync;
        meeting.Redone += (id, relabelled, split) => Ui(() => Toast?.Invoke(
            L.F("已用整场录音重新校对了发言人：{0} 句有调整{1}，纪要会随之更新。", relabelled + split, (split > 0 ? $"（其中 {split} 句拆成了两个人）" : ""))));
        speak.MyMic = Routing.MyMicId;
        speak.StateChanged += () => Ui(() => SpeakChanged?.Invoke());
        speak.Problem += m => Ui(() => Toast?.Invoke(m));
        speak.Spoke += (src, sl, dst, dl) => meeting.AddMine(src, sl, dst, dl);
        listenEngine = listen;
        Recognizer = rec;
        Meeting = meeting;
        Speak = speak;
        Log.Debug(useRemote
            ? $"app: remote recognizer ({Settings.RemoteAsr.Provider}/{Settings.RemoteAsr.Protocol}) ready in {watch.ElapsedMilliseconds} ms"
            : $"app: recognizer ({AsrModels.IdOf(asrModel)}, lang={asrLang}) loaded in {watch.ElapsedMilliseconds} ms");
    }

    private void UnloadEngines()
    {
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

    /// Switches between local ASR and remote ASR, saving the encrypted API key when touched and reloading engines.
    public async Task<bool> ApplyRemoteAsrSettings(bool useRemote, RemoteAsrSettings config, string? newApiKey = null, bool apiKeyTouched = false)
    {
        await engineGate.WaitAsync();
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

            if (loading != null)
            {
                try { await loading; } catch { }
            }
            UnloadEngines();
            StateChanged?.Invoke();
            if (ModelsReady)
            {
                var ok = await EnsureEnginesCoreAsync();
                StateChanged?.Invoke();
                return ok;
            }
            return true;
        }
        finally
        {
            engineGate.Release();
        }
    }

    /// Switches the active ASR model (and/or Whisper language hint) when idle, reloading the recognizer if ready.
    public async Task<bool> SwitchAsrModel(AsrModel nextModel, string? language = null)
    {
        await engineGate.WaitAsync();
        try
        {
            if (IsListening) return false;
            Settings.UseRemoteAsr = false;
            Settings.AsrModel = AsrModels.IdOf(nextModel);
            if (language != null) Settings.AsrLanguage = language;
            SaveSettingsNowCore();
            if (loading != null)
            {
                try { await loading; } catch { }
            }
            UnloadEngines();
            StateChanged?.Invoke();
            if (Models.IsReady(nextModel))
            {
                var ok = await EnsureEnginesCoreAsync();
                StateChanged?.Invoke();
                return ok;
            }
            return true;
        }
        finally
        {
            engineGate.Release();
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
        await engineGate.WaitAsync();
        try
        {
            return await EnsureEnginesCoreAsync();
        }
        finally
        {
            engineGate.Release();
        }
    }

    private async Task<bool> EnsureEnginesCoreAsync()
    {
        if (Meeting != null) return true;
        if (!ModelsReady) return false;
        loading ??= Task.Run(Load);
        try { await loading; }
        catch (Exception e)
        {
            loading = null;
            Log.Debug($"app: recognizer failed {e.Message}");
            Toast?.Invoke(L.T("识别模型加载失败：") + e.Message);
            return false;
        }
        return Meeting != null;
    }

    /// Developer switch (--feed): listen to this audio file instead of the PC, at real speed.
    public string? FeedFile { get; set; }
    /// Developer switch (--feed-mic): the microphone channel from this file too (with --feed), e.g. the
    /// video as a microphone hears it from the speakers.
    public string? FeedMicFile { get; set; }

    public async Task<bool> StartListening(string? resumeSessionId = null)
    {
        await engineGate.WaitAsync();
        try
        {
            if (IsListening) return true;
            if (!await EnsureEnginesCoreAsync()) return false;
            IAudioSource source;
            if (FeedFile != null)
                source = FeedMicFile != null ? new BothEnds(new FileSource(FeedFile), new FileSource(FeedMicFile)) : new FileSource(FeedFile);
            else
            {
                // Listening to the cable would hear only our own interpreted voice, never the meeting.
                DefaultDevices.KeepRealSpeaker();
                // Both ends of the meeting, each recognized on its own: the far side in the video and me
                // in the room can talk at once. While I hold the interpreting key my words become a 我
                // line of their own, so the microphone is muted for them here.
                // The microphone can be closed and opened again from the panel or the subtitles mid-meeting;
                // while closed the device is let go and the channel hears silence, on the same clock.
                micSwitch = DefaultDevices.Mics().Count > 0 ? new SwitchableSource(() => new MicSource(ListenMicId), Settings.ListenMic) : null;
                var mic = micSwitch != null ? new SteadySource(micSwitch) : null;
                source = new BothEnds(
                    new SteadySource(new LoopbackSource()),
                    mic,
                    muteMic: () => Speak?.Status == SpeakEngine.State.Recording || Speak?.IsMonitoringPlayback == true,
                    mutePc: () => Speak?.IsMonitoringPlayback == true);
            }
            BeginCoach(resumeSessionId);
            Meeting!.Start(source, resumeSessionId);
            StateChanged?.Invoke();
            return true;
        }
        finally
        {
            engineGate.Release();
        }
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

    /// The room's microphone: the one chosen, else my real one (never the cable, which is the
    /// system default while interpreting is on).
    public string? ListenMicId() =>
        Settings.ListenMicId is { } chosen && DefaultDevices.Active(chosen) ? chosen : Routing.MyMicId();

    public void StopListening()
    {
        Meeting?.Stop();
        StateChanged?.Invoke();
        // When post-meeting speaker redo is enabled, defer cloud auto-sync so we upload the refined record once.
        var delayMs = Meeting?.IsRedoing == true ? 25000 : 4000;
        Sync.RequestAutoSync(delayMs);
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
            ? SpeakerLabels.Format(speaker, names.GetValueOrDefault(speaker), mode, num => L.F("发言人 {0}", num)) : LineVM.Unconfirmed(line);
        if (number is { } index && names.ContainsKey(index) && LineVM.IsProposed(s, line, mode))
            label = L.F("{0}（待确认）", label);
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

    private static IReadOnlyDictionary<string, ConversationMark>? TryReadConversationMarks()
    {
        try { return new ConversationShelf(Paths.Roaming).Read(); }
        catch (Exception ex)
        {
            Log.Debug($"group export: tags unavailable ({ex.GetType().Name})");
            return null;
        }
    }

    private static IReadOnlyList<string>? ReadMeetingTags(IReadOnlyDictionary<string, ConversationMark>? marks, string sessionId)
    {
        if (marks == null || !marks.TryGetValue(ConversationShelf.Meeting(sessionId), out var mark) || string.IsNullOrWhiteSpace(mark.Tags))
            return null;
        var list = mark.Tags.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return list.Length > 0 ? list : null;
    }

    internal Task TryAutoExportAsync(string id, bool quiet = false)
    {
        if (string.IsNullOrEmpty(id)) return Task.CompletedTask;
        var group = Store.GroupOf(id);
        if (group == null || Store.GroupExportFolder(group) == null || Store.Get(id) is not { EndedAt: not null })
            return Task.CompletedTask;
        return Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                await groupExportGate.WaitAsync(shutdownCts.Token).ConfigureAwait(false);
                acquired = true;
                var currentGroup = Store.GroupOf(id);
                if (currentGroup == null || Store.GroupExportFolder(currentGroup) is not { } folder) return;
                if (Store.Snapshot(id) is not { EndedAt: not null } session) return;
                var groupName = Store.Groups.FirstOrDefault(g => g.Id == currentGroup)?.Name;
                var tags = ReadMeetingTags(TryReadConversationMarks(), id);
                var options = new GroupExportOptions(IncludeFrontmatter: true, GroupName: groupName, Tags: tags);
                if (!SessionGroupExport.TryWrite(session, Store.SessionFolder(id), folder, SpeakerDisplayFor(session), options) && !quiet)
                    Ui(() => Toast?.Invoke(L.T("会议已保存，但自动导出失败。请检查分组绑定的文件夹。")));
            }
            catch (OperationCanceledException) when (shutdownCts.IsCancellationRequested) { }
            finally
            {
                if (acquired) groupExportGate.Release();
            }
        });
    }

    internal Task<(int Exported, int Failed)> ExportGroupAsync(string groupId)
    {
        if (string.IsNullOrEmpty(groupId) || Store.GroupExportFolder(groupId) == null)
            return Task.FromResult((0, 0));
        return Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                await groupExportGate.WaitAsync(shutdownCts.Token).ConfigureAwait(false);
                acquired = true;
                var folder = Store.GroupExportFolder(groupId);
                if (folder == null) return (0, 0);
                var groupName = Store.Groups.FirstOrDefault(g => g.Id == groupId)?.Name;
                var marks = TryReadConversationMarks();
                var ids = Store.All
                    .Where(s => s.EndedAt != null && Store.GroupOf(s.Id) == groupId)
                    .Select(s => s.Id)
                    .ToList();
                var exported = 0;
                var failed = 0;
                foreach (var sid in ids)
                {
                    shutdownCts.Token.ThrowIfCancellationRequested();
                    if (Store.GroupExportFolder(groupId) != folder) break;
                    if (Store.GroupOf(sid) != groupId) continue;
                    if (Store.Snapshot(sid) is not { EndedAt: not null } session) continue;
                    var options = new GroupExportOptions(
                        IncludeFrontmatter: true,
                        GroupName: groupName,
                        Tags: ReadMeetingTags(marks, sid));
                    if (SessionGroupExport.TryWrite(session, Store.SessionFolder(sid), folder, SpeakerDisplayFor(session), options))
                        exported++;
                    else
                        failed++;
                }
                return (exported, failed);
            }
            finally
            {
                if (acquired) groupExportGate.Release();
            }
        });
    }

    /// A short message at the corner of the screen.
    public void Say(string message) => Ui(() => Toast?.Invoke(message));

    /// A misheard word written right everywhere in one meeting: each line holding it is corrected
    /// (and marked, as glossary corrections are), and lines that had a translation are translated
    /// again. Returns how many places changed.
    public int CorrectMeeting(string sessionId, string heard, string right, CancellationToken ct = default)
    {
        if (heard.Length == 0 || heard == right) return 0;
        var toTranslate = new List<(string Id, string Src, string SrcLang, string DstLang)>();
        var anyChanged = false;
        var translateOn = Settings.TranslationOn;
        var count = 0;
        Store.Mutate(sessionId, s =>
        {
            foreach (var l in s.Lines)
            {
                if (!l.Src.Contains(heard)) continue;
                count += Glossary.CountOf(l.Src, heard);
                l.Src = l.Src.Replace(heard, right);
                l.Fixes = LineFix.Merge(l.Fixes, [new LineFix { From = heard, To = right }]);
                anyChanged = true;
                if (l.Dst != null && translateOn)
                    toTranslate.Add((l.Id, l.Src, l.SrcLang, l.DstLang));
            }
        });
        if (anyChanged && sessionId == LiveSessionId) Ui(ObserveCoach);
        if (toTranslate.Count > 0)
        {
            var linked = ct.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token, ct)
                : null;
            var token = linked?.Token ?? shutdownCts.Token;
            _ = RetranslateCorrectedLinesAsync(sessionId, toTranslate, token, linked);
        }
        return count;
    }

    private async Task RetranslateCorrectedLinesAsync(
        string sessionId,
        List<(string Id, string Src, string SrcLang, string DstLang)> targets,
        CancellationToken ct,
        CancellationTokenSource? linked = null)
    {
        using var _ = linked;
        using var gate = new SemaphoreSlim(4, 4);
        try
        {
            var tasks = targets.Select(async item =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    // Yield to active live meeting traffic so background bulk retranslation doesn't starve the AI pacing gate.
                    while (IsListening && !ct.IsCancellationRequested)
                        await Task.Delay(250, ct);
                    var dst = await Translator.Translate(item.Src, item.SrcLang, item.DstLang, TranslationService.Kind.Sentence);
                    if (dst == null || ct.IsCancellationRequested) return;
                    Store.Mutate(sessionId, s =>
                    {
                        var live = s.Lines.FirstOrDefault(x => x.Id == item.Id);
                        if (live != null && live.Src == item.Src)
                            live.Dst = dst;
                    });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    Log.Debug($"correct: retranslate failed ({ex.GetType().Name})");
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Debug($"correct: batch failed ({ex.GetType().Name})");
        }
    }

    /// Attaches a PNG screenshot to a meeting and optionally runs AI vision extraction in the background.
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
            var snap = Store.Snapshot(sessionId)?.Snapshots?.FirstOrDefault(x => x.Id == snapshotId);
            var mime = SnapshotMimeType(snap?.FileName);
            if (pngBytes == null)
            {
                if (snap == null) return false;
                var path = Path.Combine(Store.SessionFolder(sessionId), "snapshots", snap.FileName);
                if (!File.Exists(path)) return false;
                pngBytes = await File.ReadAllBytesAsync(path);
            }
            var caption = await Ai.DescribeImageAsync(pngBytes, mime);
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

    internal static string SnapshotMimeType(string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "");
        return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            ? "image/jpeg"
            : "image/png";
    }

    /// Whether this speaker has a saved or live voiceprint centroid that can be enrolled in the global library.
    public bool CanEnrollVoice(string sessionId, int voice) => VoiceVectorOf(sessionId, voice) != null;

    /// Enrolls a speaker's voiceprint centroid into the cross-meeting global voice library.
    public bool EnrollVoice(string sessionId, int voice, string name)
    {
        var vec = VoiceVectorOf(sessionId, voice);
        if (vec == null || string.IsNullOrWhiteSpace(name)) return false;
        if (Store.Snapshot(sessionId) is not { } s ||
            s.VoiceNames?.GetValueOrDefault(voice.ToString()) != name.Trim() ||
            SpeakerLabels.NamedAlike(s, voice, name) != null) return false;
        return Voices.Enroll(name, vec, updateExisting: false) != null;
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
        UiWatch.Time("rename voice", () =>
        {
            // The name another speaker already goes by: the same person heard as two voices (issue #5).
            var twin = Store.Snapshot(sessionId) is { } s ? SpeakerLabels.ConfirmedTwin(s, voice, name) : null;
            Store.SetVoiceName(sessionId, voice, name);
            if (twin is { } into)
            {
                if (Meeting != null) Meeting.MergeVoices(sessionId, voice, into);
                else Store.Mutate(sessionId, x => SpeakerLabels.MergeVoice(x, voice, into));
            }
            NotesChanged?.Invoke();
        });
        if (Store.Get(sessionId) is { EndedAt: not null } &&
            Store.GroupOf(sessionId) is { } groupId &&
            Store.GroupExportFolder(groupId) != null)
        {
            _ = TryAutoExportAsync(sessionId, quiet: true);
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
            if (Store.Get(sessionId) is { EndedAt: not null } &&
                Store.GroupOf(sessionId) is { } groupId &&
                Store.GroupExportFolder(groupId) != null)
            {
                _ = TryAutoExportAsync(sessionId, quiet: true);
            }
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

    // Never reassign an endpoint's key slot to a new endpoint. In-flight requests may still
    // hold the old provider, and a failed settings write must leave the previous key intact.
    internal bool TrySaveProvider(AiProvider? original, AiProvider draft, string? typed)
    {
        int index = original == null ? Settings.Providers.Count : Settings.Providers.IndexOf(original);
        if (index < 0) return false;
        var active = Settings.ActiveProviderId;
        var oldKey = original == null ? null : AIKey.Read(original.Id);
        var changed = original != null && (original.Preset != draft.Preset ||
            original.Info.NormalizeBaseUrl(original.BaseUrl) != draft.Info.NormalizeBaseUrl(draft.BaseUrl));
        bool writeKey = !string.IsNullOrEmpty(typed) && (changed || oldKey != typed);
        if (changed || (writeKey && oldKey != null)) draft.Id = new AiProvider().Id;
        if (writeKey && !AIKey.Save(draft.Id, typed!)) return false;
        if (original == null) Settings.Providers.Add(draft);
        else Settings.Providers[index] = draft;
        Settings.ActiveProviderId = draft.Id;
        if (!TrySaveSettingsNowCore())
        {
            if (original == null) Settings.Providers.Remove(draft);
            else Settings.Providers[index] = original;
            Settings.ActiveProviderId = active;
            if (writeKey) AIKey.Remove(draft.Id);
            return false;
        }
        if (original != null && original.Id != draft.Id) AIKey.Remove(original.Id);
        Ai.Refresh();
        StateChanged?.Invoke();
        return true;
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

    internal bool TrySaveSettingsNowCore()
    {
        lock (settingsIoGate)
        {
            lock (settingsSaveGate)
            {
                settingsSaveDirty = false;
                settingsSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
            return Settings.TrySave();
        }
    }

    public void SaveSettings()
    {
        SaveSettingsNowCore();
        if (micSwitch != null) micSwitch.On = Settings.ListenMic;
        // Checking the system mic asks Windows about every audio device (half a second or more): only
        // when 同声传译 or its routing changed, not for every switch flipped in settings (issue #1).
        ApplySpeakKey(route: routedFor != (Settings.SpeakEnabled, Settings.SpeakRouteMic));
        StateChanged?.Invoke();
    }

    /// Saves display-only settings (font size, reading scale, overlay opacity) after a short debounce
    /// so slider drags do not hammer disk I/O or broadcast full StateChanged refreshes.
    public void SaveSettingsDebounced(int delayMs = 250)
    {
        var due = Math.Max(0, delayMs);
        lock (settingsSaveGate)
        {
            if (shuttingDown) return;
            settingsSaveDirty = true;
            settingsSaveTimer ??= new Timer(_ => OnSettingsDebounceTick(), null, Timeout.Infinite, Timeout.Infinite);
            settingsSaveTimer.Change(due, Timeout.Infinite);
        }
    }

    private void OnSettingsDebounceTick()
    {
        lock (settingsSaveGate)
        {
            if (shuttingDown || !settingsSaveDirty) return;
        }
        if (ui.HasShutdownStarted || ui.HasShutdownFinished) return;
        try
        {
            ui.BeginInvoke(FlushPendingSettingsSave);
        }
        catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException or InvalidOperationException) { }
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

    public void NotifyDisplaySettingsChanged() => DisplaySettingsChanged?.Invoke();

    /// Reading text size (transcript lines and notes) for every open window; debounced save.
    public void SetReadingScale(double value)
    {
        var clamped = AppSettings.ClampReadingScale(value);
        if (Settings.ReadingScale == clamped && ReadingScale.Instance.Factor == clamped) return;
        Settings.ReadingScale = clamped;
        ReadingScale.Instance.Factor = clamped;
        SaveSettingsDebounced();
        NotifyDisplaySettingsChanged();
    }

    public void SetOverlayOpacity(double value)
    {
        var clamped = AppSettings.ClampOpacity(value);
        if (Settings.OverlayOpacity == clamped) return;
        Settings.OverlayOpacity = clamped;
        SaveSettingsDebounced();
        NotifyDisplaySettingsChanged();
    }

    public void SetSubtitleFontSize(double value)
    {
        if (Settings.SubtitleFontSize == value) return;
        Settings.SubtitleFontSize = value;
        SaveSettingsDebounced();
        NotifyDisplaySettingsChanged();
    }

    private (bool On, bool Route)? routedFor;

    /// 同声传译 on or off: the push-to-talk key is watched, and the system mic switched, only while it is on.
    public void ApplySpeakKey(bool route = true)
    {
        if (route)
        {
            routedFor = (Settings.SpeakEnabled, Settings.SpeakRouteMic);
            try { Routing.Apply(); }
            catch (Exception e) { Log.Debug($"routing: {e.Message}"); }
        }
        var key = Settings.SpeakKey == SpeakKey.RightAlt ? Native.VK_RMENU : Native.VK_RCONTROL;
        if (!Settings.SpeakEnabled)
        {
            keyWatch?.Dispose();
            keyWatch = null;
            return;
        }
        if (keyWatch == null)
        {
            keyWatch = new Native.KeyWatch(key);
            keyWatch.Down += BeginHoldSpeak;
            keyWatch.Up += EndHoldSpeak;
        }
        keyWatch.Key = key;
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
        if (!speakKeyDown) return;
        Speak?.Press();
    }

    /// One-click VB-CABLE (settings and setup share it). Returns what to tell the user, null when it just worked.
    public async Task<string?> InstallCable(IProgress<string>? progress = null)
    {
        var (result, error) = await VirtualCable.Install(progress);
        if (result == VirtualCable.InstallResult.Installed) ApplySpeakKey();
        StateChanged?.Invoke();
        return result switch
        {
            VirtualCable.InstallResult.Installed => null,
            VirtualCable.InstallResult.NeedsRestart => L.T("安装程序已经运行完。如果这里还显示没装上，重启电脑后就能用了。"),
            VirtualCable.InstallResult.Cancelled => L.T("安装已取消。"),
            _ => L.T("安装没成功：") + error + L.T("。也可以去 vb-audio.com/Cable 手动下载安装。"),
        };
    }

    public void Shutdown()
    {
        shutdownCts.Cancel();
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
        ProjectMemory.Changed -= MemoryChanged;
        EndCoach();
        Inbox?.Dispose();
        Sync.Dispose();
        keyWatch?.Dispose();
        try { Routing.Restore(); }
        catch (Exception e) { Log.Debug($"routing: restore failed {e.Message}"); }
        if (IsListening) Meeting!.Stop();
        Store.Flush();
    }
}
