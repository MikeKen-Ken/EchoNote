using System.Globalization;
using Flora.Audio;
using Flora.Localization;
using Flora.Speech;
using Flora.Sync;

namespace Flora;

/// Optional dependency overrides for constructing <see cref="AppModelBase"/> (primarily for tests).
public sealed class AppModelOptions
{
    public AppSettings? Settings { get; init; }
    public SessionStore? Store { get; init; }
    public AiClient? Ai { get; init; }
    public ModelStore? Models { get; init; }
    public Glossary? Glossary { get; init; }
    public VoiceLibrary? Voices { get; init; }
    public List<NoteTemplate>? MyTemplates { get; init; }
    public Action<AppSettings>? ConfigureSettings { get; init; }
    public string? ProfileDir { get; init; }
    public Func<long>? NowTicksMs { get; init; }
    public TimeSpan? AudioPruneDelay { get; init; }
}

/// Shared application state and Core engine orchestration across Windows, macOS, and Android.
public abstract partial class AppModelBase
{
    public AppSettings Settings { get; }
    public SessionStore Store { get; }
    public AiClient Ai { get; }
    public ModelStore Models { get; }
    public TranslationService Translator { get; }
    public NotesEngine Notes { get; }
    public Glossary Glossary { get; }
    public VoiceLibrary Voices { get; }
    public SyncEngine Sync { get; }
    public List<NoteTemplate> MyTemplates { get; }
    public IReadOnlyList<NoteTemplate> Templates => NoteTemplates.All(MyTemplates);

    public MeetingController? Meeting { get; protected set; }
    public ISpeechRecognizer? Recognizer { get; protected set; }

    public virtual bool IsListening => Meeting?.IsListening == true;
    public virtual bool IsPaused => Meeting?.IsPaused == true;
    public virtual string? LiveSessionId => Meeting?.SessionId;
    public AsrModel ActiveAsrModel => AsrModels.Parse(Settings.AsrModel);
    public virtual bool ModelsReady => Settings.UseRemoteAsr
        ? (Models.IsVadReady && Settings.RemoteAsr.IsConfigured())
        : Models.IsReady(ActiveAsrModel);

    public event Action? StateChanged;
    public event Action? DisplaySettingsChanged;
    public event Action<MeetingController.Subtitle>? Subtitle;
    public event Action<string>? LineChanged;
    public event Action? NotesChanged;
    public event Action<string>? Toast;
    public event Action<MeetingEndWatch.Pending?>? EndPending;
    public event Action<string, bool>? SaveAlert;
    public event Action? SaveAlertCleared;

    public (string Message, bool IsDiskFull)? LatestSaveAlert { get; private set; }
    internal TimeSpan SaveAlertCooldown { get; set; } = TimeSpan.FromSeconds(15);
    internal TimeSpan? AudioPruneDelay { get; set; }
    internal Task? AudioPruneTask => Volatile.Read(ref audioPruneTask);

    protected readonly SemaphoreSlim engineGate = new(1, 1);
    protected readonly CancellationTokenSource shutdownCts = new();
    private readonly string profileDir;
    private readonly Func<long> nowTicksMs;
    private readonly object saveAlertGate = new();
    private long lastSaveAlertMs = long.MinValue;
    private bool lastSaveAlertWasDiskFull;
    private Task? audioPruneTask;
    private int shutDownOnce;

    protected string ProfileDirectory => profileDir;

    protected AppModelBase(AppModelOptions? options = null)
    {
        profileDir = string.IsNullOrWhiteSpace(options?.ProfileDir) ? Paths.Roaming : options.ProfileDir;
        nowTicksMs = options?.NowTicksMs ?? (() => Environment.TickCount64);
        AudioPruneDelay = options?.AudioPruneDelay;
        Settings = options?.Settings ?? AppSettings.Load();
        options?.ConfigureSettings?.Invoke(Settings);

        Store = options?.Store ?? new SessionStore();
        Models = options?.Models ?? new ModelStore();
        Ai = options?.Ai ?? new AiClient();
        Ai.Provider = Settings.ActiveProvider;
        Ai.Settings = () => Settings;
        Ai.Refresh();

        MyTemplates = options?.MyTemplates ?? NoteTemplates.LoadMine();
        Glossary = options?.Glossary ?? new Glossary();
        Voices = options?.Voices ?? new VoiceLibrary();

        Translator = new TranslationService(Ai)
        {
            Terms = Glossary,
            Machine = () => Settings.MachineTranslator,
        };

        Notes = new NotesEngine(Ai, Store)
        {
            Template = TemplateFor,
            SpeakerDisplay = SpeakerDisplayFor,
            Terms = Glossary,
            Live = IsLiveNotesActive,
            LiveIntervalSeconds = GetNotesIntervalSeconds,
            Language = () => Languages.EnglishName(
                Settings.NotesLanguage != "auto" ? Settings.NotesLanguage
                : Settings.Target != "auto" ? Settings.Target
                : Languages.MyLanguage(GetPlatformLanguages())),
            OnFinalNotes = OnFinalNotesAsync,
        };

        coach = new LiveCoach(Ai, () => Notes.Language())
        {
            AutomaticIntervalSeconds = GetFocusIntervalSeconds,
            CheckContext = CheckCoachContext,
        };

        // Groups limited to some templates count only in those meetings: the one being heard now,
        // else (imports, the try-it box) the default template.
        Glossary.CurrentTemplate = () => LiveSessionId is { } live
            ? TemplateFor(Store.Get(live)).Id
            : Settings.DefaultTemplateId;

        Sync = new SyncEngine(
            () => Settings.Sync,
            Store,
            Glossary,
            () => MyTemplates.ToList(),
            ApplySyncedTemplates,
            voices: Voices);

        WireCoreEvents();
        WireCoach();
        WireProactive();
    }

    private void WireCoreEvents()
    {
        Ai.Changed += () => Ui(RaiseStateChanged);
        Sync.Changed += () => Ui(RaiseStateChanged);
        Notes.Changed += () => Ui(() =>
        {
            OnNotesChangedProactive();
            RaiseNotesChanged();
            if (!IsListening) Sync.RequestAutoSync(6000);
        });
        Store.Changed += OnStoreChangedCore;
        Store.SaveFailed += OnStoreSaveFailed;
        Store.SaveSucceeded += OnStoreSaveSucceeded;
        Store.Changed += OnStoreChangedForSaveAlert;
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
            RaiseToast(Ai.Usable
                ? L.F("{0}暂时连不上，正在说的话先不翻译，整句译文由 {1} 提供", who, Ai.Current?.Name)
                : MachineLimitedNoAiMessage(who));
        });
    }

    private void OnStoreChangedCore()
    {
        if (!IsListening) Sync.RequestAutoSync(6000);
        OnStoreChangedCoach();
    }

    private void OnStoreChangedForSaveAlert() => ClearSaveAlertIfRecovered();

    private void OnStoreSaveSucceeded(string _) => ClearSaveAlertIfRecovered();

    private void ClearSaveAlertIfRecovered()
    {
        if (Store.ConsecutiveSaveFailures == 0 && LatestSaveAlert != null)
            ClearSaveAlert();
    }

    private void OnStoreSaveFailed(string sessionId, Exception ex)
    {
        var isDiskFull = SessionStore.IsDiskFull(ex);
        var msg = isDiskFull
            ? L.T("磁盘空间不足，会议记录未能保存，请立即清理存储空间以免丢失内容")
            : L.F("会议记录保存失败（{0}），请检查磁盘权限或可用空间", ex.GetType().Name);
        var emit = false;
        var now = nowTicksMs();
        lock (saveAlertGate)
        {
            var first = lastSaveAlertMs == long.MinValue;
            var cooledDown = !first && (now - lastSaveAlertMs >= (long)SaveAlertCooldown.TotalMilliseconds || now < lastSaveAlertMs);
            var escalated = isDiskFull && !lastSaveAlertWasDiskFull;
            LatestSaveAlert = (msg, isDiskFull);
            if (first || cooledDown || escalated)
            {
                lastSaveAlertMs = now;
                lastSaveAlertWasDiskFull = isDiskFull;
                emit = true;
            }
        }
        if (emit)
        {
            Ui(() =>
            {
                SaveAlert?.Invoke(msg, isDiskFull);
                RaiseToast(msg);
            });
        }
    }

    public void ClearSaveAlert()
    {
        bool hadAlert;
        lock (saveAlertGate)
        {
            hadAlert = LatestSaveAlert != null;
            LatestSaveAlert = null;
            lastSaveAlertMs = long.MinValue;
            lastSaveAlertWasDiskFull = false;
        }
        if (hadAlert) Ui(() => SaveAlertCleared?.Invoke());
    }

    public abstract void Ui(Action action);
    protected virtual bool CanInvokeUi => true;
    protected virtual IReadOnlyList<string> GetPlatformLanguages() => [CultureInfo.CurrentUICulture.Name];
    protected virtual void OnStateChanged() { }
    protected virtual void OnSettingsSaved() { }
    protected virtual bool IsLiveNotesActive() => Settings.LiveNotes;
    protected virtual int GetNotesIntervalSeconds() => Settings.NotesIntervalSeconds;
    protected virtual int GetFocusIntervalSeconds() => Settings.FocusIntervalSeconds;
    protected virtual Task OnFinalNotesAsync(string sessionId) => Task.CompletedTask;
    protected virtual void OnAfterVoiceOrLineMutation(string sessionId) { }
    protected virtual bool ShouldEmitLineChangedOnRenameVoice => false;
    protected virtual bool RequireConfirmedVoiceMatchOnEnroll => false;
    protected virtual bool UpdateExistingVoiceOnEnroll => true;

    protected virtual string MachineLimitedNoAiMessage(string who) =>
        L.F("{0}暂时连不上，字幕先只显示原文。可以在「设置 › 字幕」换一个翻译源", who);

    protected void RaiseStateChanged()
    {
        OnStateChanged();
        StateChanged?.Invoke();
    }

    protected void RaiseDisplaySettingsChanged() => DisplaySettingsChanged?.Invoke();
    protected void RaiseSubtitle(MeetingController.Subtitle subtitle) => Subtitle?.Invoke(subtitle);
    protected void RaiseLineChanged(string lineId) => LineChanged?.Invoke(lineId);
    protected void RaiseNotesChanged() => NotesChanged?.Invoke();
    protected void RaiseToast(string message) => Toast?.Invoke(message);
    protected void RaiseEndPending(MeetingEndWatch.Pending? pending) => EndPending?.Invoke(pending);

    public void Say(string message) => Ui(() => RaiseToast(message));

    /// The template a meeting's notes follow: its own pick, else the default.
    public NoteTemplate TemplateFor(Session? s) =>
        NoteTemplates.Find(s?.TemplateId ?? Settings.DefaultTemplateId, MyTemplates);

    public SpeakerDisplayMode SpeakerDisplayFor(Session? s) =>
        SpeakerLabels.DisplayModeOf(s, Settings.SpeakerDisplay);

    public void SaveTemplates()
    {
        NoteTemplates.SaveMine(MyTemplates);
        // A deleted default falls back to the general template.
        if (Templates.All(t => t.Id != Settings.DefaultTemplateId))
        {
            Settings.DefaultTemplateId = NoteTemplates.DefaultId;
            SaveSettingsNowCore();
        }
        Ui(RaiseStateChanged);
        Sync.RequestAutoSync(5000);
    }

    protected internal void ApplySyncedTemplates(List<NoteTemplate> synced)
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
            RaiseStateChanged();
        });
    }

    /// Updates a single transcript line's text (and optionally translation), notifies live views, and schedules cloud sync.
    public bool UpdateLineText(string sessionId, string lineId, string src, string? dst = null)
    {
        var changed = Store.UpdateLineText(sessionId, lineId, src, dst);
        if (changed)
        {
            Ui(() => RaiseLineChanged(lineId));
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
            Ui(() => RaiseLineChanged(lineId));
            Sync.RequestAutoSync(3000);
        }
        return removed;
    }

    /// Whether this speaker has a saved or live voiceprint centroid that can be enrolled in the global library.
    public bool CanEnrollVoice(string sessionId, int voice) => VoiceVectorOf(sessionId, voice) != null;

    /// Enrolls a speaker's voiceprint centroid into the cross-meeting global voice library.
    public virtual bool EnrollVoice(string sessionId, int voice, string name)
    {
        var vec = VoiceVectorOf(sessionId, voice);
        if (vec == null || string.IsNullOrWhiteSpace(name)) return false;
        if (RequireConfirmedVoiceMatchOnEnroll)
        {
            if (Store.Snapshot(sessionId) is not { } s ||
                s.VoiceNames?.GetValueOrDefault(voice.ToString()) != name.Trim() ||
                SpeakerLabels.NamedAlike(s, voice, name) != null)
                return false;
        }
        var ok = Voices.Enroll(name, vec, updateExisting: UpdateExistingVoiceOnEnroll) != null;
        if (ok) Ui(RaiseStateChanged);
        return ok;
    }

    protected virtual MeetingController? ActiveMeeting => Meeting;

    protected float[]? VoiceVectorOf(string sessionId, int voice)
    {
        var meeting = ActiveMeeting;
        if (meeting?.SessionId == sessionId && meeting.VoiceCentroid(voice) is { Length: > 0 } live)
            return live;
        return Store.Snapshot(sessionId)?.VoiceVectors?.GetValueOrDefault(voice.ToString());
    }

    protected virtual int? FindVoiceTwin(Session session, int voice, string name) =>
        SpeakerLabels.ConfirmedTwin(session, voice, name);

    /// Names a voice in a meeting; every view of its notes redraws with the name.
    public virtual void RenameVoice(string sessionId, int voice, string name)
    {
        var twin = Store.Snapshot(sessionId) is { } s ? FindVoiceTwin(s, voice, name) : null;
        Store.SetVoiceName(sessionId, voice, name);
        if (twin is { } into)
        {
            var meeting = ActiveMeeting;
            if (meeting != null) meeting.MergeVoices(sessionId, voice, into);
            else Store.Mutate(sessionId, x => SpeakerLabels.MergeVoice(x, voice, into));
        }
        Ui(() =>
        {
            if (ShouldEmitLineChangedOnRenameVoice) RaiseLineChanged("");
            RaiseNotesChanged();
        });
        OnAfterVoiceOrLineMutation(sessionId);
    }

    /// Reassigns a single transcript line to another speaker ("me", an existing voice, or a new named speaker).
    public bool ReassignLineSpeaker(string sessionId, string lineId, string speaker, int? voice, string? newSpeakerName = null)
    {
        var changed = Store.ReassignLineSpeaker(sessionId, lineId, speaker, voice, newSpeakerName);
        if (changed)
        {
            Ui(() =>
            {
                RaiseLineChanged(lineId);
                RaiseNotesChanged();
            });
            OnAfterVoiceOrLineMutation(sessionId);
        }
        return changed;
    }

    /// Replaces a misheard phrase across all lines in a meeting and re-translates affected lines.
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
        if (anyChanged) Ui(() => RaiseLineChanged(""));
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
                    while (IsListening && !ct.IsCancellationRequested)
                        await Task.Delay(250, ct);
                    var dst = await Translator.Translate(item.Src, item.SrcLang, item.DstLang, TranslationService.Kind.Sentence);
                    if (dst == null || ct.IsCancellationRequested) return;
                    var updated = false;
                    Store.Mutate(sessionId, s =>
                    {
                        var live = s.Lines.FirstOrDefault(x => x.Id == item.Id);
                        if (live != null && live.Src == item.Src)
                        {
                            live.Dst = dst;
                            updated = true;
                        }
                    });
                    if (updated) Ui(() => RaiseLineChanged(item.Id));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) { Log.Debug($"correct: retranslate failed ({ex.GetType().Name})"); }
                finally { gate.Release(); }
            });
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Log.Debug($"correct: batch failed ({ex.GetType().Name})"); }
    }

    protected virtual void OnSnapshotAttached(double secondsIn) => Say(L.T("已保存会议截图"));
    protected virtual bool CanAutoDescribeSnapshot(string sessionId) => Settings.SnapshotVisionOn && Ai.HasKey;

    /// Attaches an image screenshot to a meeting and optionally runs AI vision extraction in the background.
    public MeetingSnapshot? AttachSnapshot(string sessionId, double secondsIn, byte[] imageBytes, string ext = ".png")
    {
        var snap = Store.AddSnapshot(sessionId, secondsIn, imageBytes, ext);
        if (snap == null) return null;
        OnSnapshotAttached(secondsIn);
        if (CanAutoDescribeSnapshot(sessionId))
        {
            var mime = SnapshotMimeType(snap.FileName);
            _ = DescribeSnapshotAsync(sessionId, snap.Id, imageBytes, mime);
        }
        return snap;
    }

    public async Task<bool> DescribeSnapshotAsync(string sessionId, string snapshotId, byte[]? imageBytes = null, string? mimeType = null)
    {
        if (!Ai.HasKey) return false;
        try
        {
            var snap = Store.Snapshot(sessionId)?.Snapshots?.FirstOrDefault(x => x.Id == snapshotId);
            var mime = mimeType ?? SnapshotMimeType(snap?.FileName);
            if (imageBytes == null)
            {
                if (snap == null) return false;
                var path = Path.Combine(Store.SessionFolder(sessionId), "snapshots", snap.FileName);
                if (!File.Exists(path)) return false;
                imageBytes = await File.ReadAllBytesAsync(path);
            }
            var caption = await Ai.DescribeImageAsync(imageBytes, mime);
            if (string.IsNullOrWhiteSpace(caption)) return false;
            Store.SetSnapshotCaption(sessionId, snapshotId, caption);
            Ui(RaiseNotesChanged);
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"snapshot: vision failed ({ex.GetType().Name})");
            return false;
        }
    }

    public static string SnapshotMimeType(string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "");
        return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            ? "image/jpeg"
            : "image/png";
    }

    /// Safely repairs truncated RIFF/data headers on orphaned recordings and archives them via <see cref="Pcm16WavWriter.RecoverOrphanRecordings"/>.
    protected internal OrphanRecoveryResult RecoverOrphanRecordings(
        string? recordingsDir = null,
        Func<string, string?[], string?>? archive = null,
        bool? keepAudio = null) =>
        Pcm16WavWriter.RecoverOrphanRecordings(
            recordingsDir ?? Paths.Recordings,
            Store,
            archive,
            keepAudio ?? Settings.KeepAudio);

    /// Deletes a non-active ASR model's files to free disk space.
    public bool DeleteAsrModel(AsrModel target)
    {
        if (IsListening || target == ActiveAsrModel) return false;
        Models.DeleteAsr(target);
        Ui(RaiseStateChanged);
        return true;
    }

    protected ISpeechRecognizer CreateSpeechRecognizer(AsrModel asrModel, string asrLang, int threads, bool useRemote)
    {
        if (useRemote)
        {
            return new RemoteAsrRecognizer(
                Settings.RemoteAsr,
                localFallbackFactory: () => Models.IsReady(asrModel)
                    ? new Recognizer(Models, threads: threads, model: asrModel, language: asrLang)
                    : null,
                onRemoteFailure: Say)
            {
                Fix = text => Settings.GlossaryOn ? Glossary.FixWithDetails(text) : (text, []),
                PromptTerms = () => Settings.GlossaryOn ? Glossary.ActivePromptTerms() : [],
            };
        }

        return new Recognizer(Models, threads: threads, model: asrModel, language: asrLang)
        {
            Fix = text => Settings.GlossaryOn ? Glossary.FixWithDetails(text) : (text, []),
        };
    }

    /// Glossary AI check for words sounding close to a glossary term.
    protected async Task<List<LineFix>?> CheckLine(string text)
    {
        if (!Settings.GlossaryAiCheck || !Settings.GlossaryOn || !Ai.Usable) return null;
        var template = Glossary.CurrentTemplate();
        var suspects = Glossary.Suspects(text, template);
        if (suspects.Count == 0) return null;
        var terms = Glossary.ActiveTerms(template);
        var fixes = await GlossaryAiCheck.CheckAsync(Ai, text, suspects, terms).ConfigureAwait(false);
        Log.Debug($"glossary: AI check on {suspects.Count} suspect(s), {(fixes == null ? "no change taken" : $"{fixes.Count} correction(s)")}");
        return fixes;
    }

    protected Task<Recognized?> RefineLineAsync(float[] samples, CancellationToken ct)
    {
        if (Settings.UseRemoteAsr || !Settings.RefineWithRemoteAsr || !Settings.RemoteAsr.IsConfigured())
            return Task.FromResult<Recognized?>(null);
        Func<string, (string Text, IReadOnlyList<TermFix>? Fixes)>? fix = Settings.GlossaryOn
            ? text => Glossary.FixWithDetails(text)
            : null;
        var promptTerms = Settings.GlossaryOn ? Glossary.ActivePromptTerms() : null;
        return RemoteAsrRecognizer.TranscribeOnceAsync(Settings.RemoteAsr, samples, fix, ct: ct, promptTerms: promptTerms);
    }

    /// Schedules expired local audio pruning after a startup delay linked to <see cref="shutdownCts"/>.
    protected void ScheduleAudioPrune(int delaySeconds = 10)
    {
        if (Volatile.Read(ref shutDownOnce) != 0 || shutdownCts.IsCancellationRequested) return;
        var delay = AudioPruneDelay ?? TimeSpan.FromSeconds(Math.Max(0, delaySeconds));
        var token = shutdownCts.Token;
        var task = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                AudioArchive.PruneExpired(Store, Settings.AudioRetentionDays);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Debug($"audio: prune failed ({ex.GetType().Name})");
            }
        });
        Volatile.Write(ref audioPruneTask, task);
    }

    public void SetPaused(bool paused) => Meeting?.SetPaused(paused);
    public void TogglePaused() => Meeting?.TogglePaused();
    public void KeepGoing() => Meeting?.KeepGoing();

    public virtual void SetTranslation(bool on)
    {
        if (Settings.TranslationOn == on) return;
        Settings.TranslationOn = on;
        SaveSettingsNowCore();
        if (on) Meeting?.TranslationResumed();
        Ui(RaiseStateChanged);
    }

    protected virtual void OnMeetingSubtitle(MeetingController.Subtitle subtitle) => RaiseSubtitle(subtitle);
    protected virtual void OnMeetingStateChanged() => RaiseStateChanged();
    protected virtual void OnMeetingEndPending(MeetingEndWatch.Pending? pending) => RaiseEndPending(pending);
    protected virtual void OnMeetingEnded(string sessionId) => OnMeetingEndedProactive(sessionId);

    protected void WireMeetingEvents(
        MeetingController meeting,
        Func<string, string?[], string?>? archiveAudio = null,
        Func<IReadOnlyList<string>, string, bool>? concatAudio = null)
    {
        meeting.SubtitleChanged += s => Ui(() => OnMeetingSubtitle(s));
        meeting.LineChanged += id => Ui(() => RaiseLineChanged(id));
        meeting.StateChanged += () => Ui(OnMeetingStateChanged);
        meeting.MeetingEnded += id => Ui(() => OnMeetingEnded(id));
        meeting.CaptureStopping += () => Ui(() =>
        {
            if (ReferenceEquals(Meeting, meeting)) EndCoach();
        });
        meeting.Error += m => Ui(() => RaiseToast(m));
        meeting.EndPending += p => Ui(() => OnMeetingEndPending(p));
        if (archiveAudio != null) meeting.ArchiveAudio = archiveAudio;
        if (concatAudio != null)
        {
            meeting.ConcatAudio = concatAudio;
            Store.ConcatAudio = concatAudio;
        }
        meeting.CheckLine = CheckLine;
        meeting.RefineLine = RefineLineAsync;
        meeting.Redone += (_, relabelled, split) => Ui(() => RaiseToast(
            L.F("已用整场录音重新校对了发言人：{0} 句有调整{1}，纪要会随之更新。",
                relabelled + split,
                split > 0 ? $"（其中 {split} 句拆成了两个人）" : "")));
    }

    /// Shuts down shared timers, cancels background tasks, ends LiveCoach, disposes Sync, and flushes Store.
    public void ShutdownBase()
    {
        if (Interlocked.Exchange(ref shutDownOnce, 1) == 1) return;
        shutdownCts.Cancel();
        Store.SaveFailed -= OnStoreSaveFailed;
        Store.SaveSucceeded -= OnStoreSaveSucceeded;
        Store.Changed -= OnStoreChangedForSaveAlert;
        FlushAndDisposeSettingsTimerOnShutdown();
        DisposeCoachTimerOnShutdown();
        ProjectMemory.Changed -= OnProjectMemoryChanged;
        EndCoach();
        Sync.Dispose();
        if (IsListening) Meeting?.Stop();
        Store.Flush();
        Store.SaveIndex();
    }
}
