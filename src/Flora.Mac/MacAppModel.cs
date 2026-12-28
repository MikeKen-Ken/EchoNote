using Avalonia.Controls;
using Avalonia.Threading;
using Flora.Audio;
using Flora.Localization;
using Flora.Speak;
using Flora.Speech;

namespace Flora.Mac;

/// The Mac app's model: inherits shared Core state from <see cref="AppModelBase"/> and wires Mac audio,
/// archive, screen snip, key watch, and permissions.
public sealed class MacAppModel : AppModelBase
{
    /// 同声传译: hold the key, speak, and the translation is said into BlackHole.
    public SpeakEngine? Speak { get; private set; }
    /// While 同声传译 is on, the system microphone is BlackHole; my words come from my real mic.
    public MacMicRouting Routing { get; }

    public event Action? SpeakChanged;

    private readonly SemaphoreSlim listenGate = new(1, 1);
    private ListenEngine? listenEngine;
    private Voiceprints? voiceprints;
    private SwitchableSource? micSwitch;

    public static IReadOnlyList<string> SystemLanguages() => MacWindows.PreferredLanguages();

    protected override IReadOnlyList<string> GetPlatformLanguages() => SystemLanguages();
    protected override Task OnFinalNotesAsync(string sessionId) => ExportFinalNotesAsync(sessionId);

    public MacAppModel(bool preview = false) : base(new AppModelOptions
    {
        ConfigureSettings = s =>
        {
            L.SetLanguage(s.UiLanguage);
            ReadingScale.Factor = s.ReadingScale;
        },
    })
    {
        Routing = new MacMicRouting(Settings);
        Store.ConcatAudio = MacAudioArchive.ConcatToM4a;
        // Preserve any recordings left behind by a crash and repair truncated WAV headers safely.
        if (!preview)
        {
            RecoverOrphanedRecordings();
            Models.PreferChinaMirror = Settings.ChinaMirror;
            if (Ai.State == AiClient.KeyState.Unchecked) _ = Ai.Check();
            if (ModelsReady) _ = RunModelLoadingAsync(Load);
            ApplySpeakKey();
            ScheduleAudioPrune();
            Sync.RequestAutoSync(2500);
        }
    }

    public override void Ui(Action a)
    {
        if (Dispatcher.UIThread.CheckAccess()) a();
        else Dispatcher.UIThread.Post(a);
    }

    /// Loads the active speech recognizer and builds the engines that need it.
    private bool Load(int expectedEpoch)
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
            rec = CreateSpeechRecognizer(asrModel, asrLang, threads, useRemote);
            TimeSpan? partialEvery = useRemote
                ? TimeSpan.Zero
                : asrModel switch
                {
                    AsrModel.WhisperBase => TimeSpan.FromMilliseconds(1000),
                    AsrModel.WhisperSmall => TimeSpan.FromMilliseconds(1800),
                    _ => (TimeSpan?)null,
                };
            var maxSpeech = useRemote ? 10f : 12f;
            listen = new ListenEngine(rec, Models, partialEvery: partialEvery, maxSpeech: maxSpeech);
            // Voiceprints load on first use; without the model, lines just stay 对方.
            var printsFailed = false;
            Voiceprints? Prints()
            {
                if (prints != null || printsFailed) return prints;
                try
                {
                    prints = new Voiceprints(Models);
                    if (CurrentModelEpoch == expectedEpoch) voiceprints = prints;
                }
                catch (Exception e)
                {
                    printsFailed = true;
                    Log.Debug($"voiceprint model failed to load ({e.GetType().Name})");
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
            WireMeetingEvents(meeting, (id, paths) => MacAudioArchive.CompressToLocalArchive(Store.SessionFolder(id), paths), MacAudioArchive.ConcatToM4a);
            meeting.Redo = (slice, lines, step) => Prints() is { } vp ? MeetingRedo.Run(slice, lines, vp.Embed, rec.Recognize, step) : null;
            speak.MyMic = Routing.MyMicId;
            speak.StateChanged += () => Ui(() => SpeakChanged?.Invoke());
            speak.Problem += m => Ui(() => Say(m));
            speak.Spoke += (src, sl, dst, dl) => meeting.AddMine(src, sl, dst, dl);

            if (CurrentModelEpoch != expectedEpoch)
            {
                try { listen.Dispose(); } catch { }
                try { rec.Dispose(); } catch { }
                try { prints?.Dispose(); } catch { }
                return false;
            }
            listenEngine = listen;
            Recognizer = rec;
            Meeting = meeting;
            Speak = speak;
            Log.Debug(useRemote
                ? $"app: remote recognizer ({Settings.RemoteAsr.Provider}/{Settings.RemoteAsr.Protocol}) ready in {watch.ElapsedMilliseconds} ms"
                : $"app: recognizer ({AsrModels.IdOf(asrModel)}, lang={asrLang}) loaded in {watch.ElapsedMilliseconds} ms");
            return true;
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
        AdvanceModelEpoch();
        var oldRec = Recognizer;
        var oldListen = listenEngine;
        var oldPrints = voiceprints;
        Recognizer = null;
        listenEngine = null;
        voiceprints = null;
        Meeting = null;
        Speak = null;
        ClearModelLoadingTask();
        try { oldListen?.Dispose(); } catch { }
        try { oldRec?.Dispose(); } catch { }
        try { oldPrints?.Dispose(); } catch { }
    }

    private async Task UnloadEnginesAsync()
    {
        await engineGate.WaitAsync();
        try
        {
            await WaitPendingModelLoadingAsync();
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
                try { await Models.EnsureVadAsync(); }
                catch (Exception ex)
                {
                    Log.Debug($"remote-asr: vad download failed ({ex.GetType().Name})");
                    Say(L.T("下载语音检测模型失败，请检查网络后重试"));
                    return false;
                }
            }

            await UnloadEnginesAsync();
            RaiseStateChanged();
            if (ModelsReady)
            {
                var ok = await EnsureEngines();
                RaiseStateChanged();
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
            RaiseStateChanged();
            if (Models.IsReady(nextModel))
            {
                var ok = await EnsureEngines();
                RaiseStateChanged();
                return ok;
            }
            return true;
        }
        finally
        {
            listenGate.Release();
        }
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
            return await RunModelLoadingAsync(Load, e =>
            {
                Log.Debug($"app: recognizer failed ({e.GetType().Name})");
                Say(L.T("识别模型加载失败：") + e.Message);
            });
        }
        finally
        {
            engineGate.Release();
        }
    }

    /// Developer switch (--feed): listen to this audio file instead of the PC, at real speed.
    public string? FeedFile { get; set; }
    /// Developer switch (--feed-mic): the microphone channel from this file too (with --feed).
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
                if (!await Task.Run(AskPermissions)) return false;
                var hasMic = await Task.Run(() => MacAudioDevices.Inputs().Count > 0);
                createdMicSwitch = hasMic ? new SwitchableSource(() => new MacMicSource(ListenMicId()), Settings.ListenMic) : null;
                var mic = createdMicSwitch != null ? new SteadySource(createdMicSwitch) : null;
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
            BeginCoach(resumeSessionId);
            try
            {
                await Task.Run(() => meeting.Start(source, resumeSessionId));
            }
            catch
            {
                EndCoach();
                if (ReferenceEquals(micSwitch, createdMicSwitch)) micSwitch = null;
                try { source.Dispose(); } catch { }
                throw;
            }
            RaiseStateChanged();
            return true;
        }
        finally
        {
            listenGate.Release();
        }
    }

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

    /// The microphone button (panel and subtitles): heard or not, now and for the next meetings.
    public void SetMic(bool on)
    {
        if (Settings.ListenMic == on) return;
        Settings.ListenMic = on;
        SaveSettingsNowCore();
        if (micSwitch != null) micSwitch.On = on;
        Log.Debug($"listen: microphone {(on ? "on" : "off")}");
        RaiseStateChanged();
    }

    /// The room's microphone: the one chosen while it is there, else my real one (never BlackHole).
    public string? ListenMicId() =>
        Settings.ListenMicId is { } chosen && MacAudioDevices.Inputs().Any(d => d.Id == chosen) ? chosen : Routing.MyMicId();

    public void StopListening()
    {
        Meeting?.Stop();
        RaiseStateChanged();
        Sync.RequestAutoSync(4000);
    }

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

    private Task ExportFinalNotesAsync(string id)
    {
        var group = Store.GroupOf(id);
        if (group == null || Store.GroupExportFolder(group) is not { } folder || Store.Snapshot(id) is not { EndedAt: not null } session)
            return Task.CompletedTask;
        return Task.Run(() =>
        {
            if (!SessionGroupExport.TryWrite(session, Store.SessionFolder(id), folder, SpeakerDisplayFor(session)))
                Say(L.T("会议已保存，但自动导出失败。请检查分组绑定的文件夹。"));
        });
    }

    private bool askedScreen;

    /// 截取画面: the region the user picks goes into the meeting as an illustration.
    public async Task Snip(string sessionId, Action? hide = null, Action? show = null)
    {
        if (Store.Snapshot(sessionId) is not { } s) return;
        if (!MacScreenSnip.Allowed && !MacScreenSnip.Request())
        {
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

    /// Repairs truncated RIFF/data headers on leftover crash WAV files and archives recovered sessions safely.
    internal OrphanRecoveryResult RecoverOrphanedRecordings(string? recordingsDir = null)
    {
        var result = RecoverOrphanRecordings(
            recordingsDir,
            (id, paths) => MacAudioArchive.CompressToLocalArchive(Store.SessionFolder(id), paths));
        if (result.RecoveredSessions > 0 || result.RepairedFiles > 0)
            Log.Debug($"recordings: recovered {result.RecoveredSessions} session(s), repaired {result.RepairedFiles} orphaned wav file(s)");
        return result;
    }

    /// Reading text size (transcript lines and notes) for every open window; debounced save.
    public void SetReadingScale(double value)
    {
        Settings.ReadingScale = AppSettings.ClampReadingScale(value);
        ReadingScale.Factor = Settings.ReadingScale;
        SaveSettingsDebounced();
        RaiseStateChanged();
    }

    private event Action? captureSettingChanged;

    /// Applies screen-capture exclusion on open and keeps the window synced until closed.
    internal void FollowCaptureSetting(Window window, Func<bool>? isPrivacySensitive = null)
    {
        void Apply()
        {
            if (window.TryGetPlatformHandle() is not { HandleDescriptor: "NSWindow" } h) return;
            var inScope = isPrivacySensitive?.Invoke() ?? true;
            MacWindows.SetCapturable(h.Handle, !(inScope && Settings.HideFromCaptures));
        }

        window.Opened += (_, _) =>
        {
            captureSettingChanged += Apply;
            Apply();
        };
        window.Closed += (_, _) => captureSettingChanged -= Apply;
    }

    internal void RefreshCaptureSetting() => captureSettingChanged?.Invoke();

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
        RaiseStateChanged();
        return true;
    }

    public override void SaveSettings()
    {
        SaveSettingsDebounced();
        if (micSwitch != null) micSwitch.On = Settings.ListenMic;
        // The system mic changes only when 同声传译 or its routing did, not for every switch flipped.
        ApplySpeakKey(route: routedFor != (Settings.SpeakEnabled, Settings.SpeakRouteMic));
        RaiseStateChanged();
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
            _ = Task.Run(() =>
            {
                try { Routing.Apply(); }
                catch (Exception e) { Log.Debug($"routing: ({e.GetType().Name})"); }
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
        if (!await EnsureEngines()) { Say(L.T("请先完成识别模型下载")); return; }
        if (MacPermissions.Microphone == MacPermission.NotAsked && !await Task.Run(MacPermissions.RequestMicrophone))
        {
            Say(L.T("拾声没有使用麦克风的权限：请在「系统设置 › 隐私与安全性 › 麦克风」里允许拾声。"));
            return;
        }
        if (!speakKeyDown) return;
        Speak?.Press();
    }

    private bool? virtualMicSeen;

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
        keyWatch?.Dispose();
        try { Routing.Restore(); }
        catch (Exception e) { Log.Debug($"routing: restore failed ({e.GetType().Name})"); }
        ShutdownBase();
    }
}
