using System.IO;
using System.Windows;
using System.Windows.Threading;
using Flora.Audio;
using Flora.Localization;
using Flora.Speak;
using Flora.Speech;

namespace Flora.App;

/// The product name shown to users, kept in one place.
public static class Brand
{
    public static string Name => L.T("拾声 · EchoNote");
    public static string Tagline => L.T("会议实时字幕与纪要");
}

/// Wires the engines together and owns the windows. Engines raise events on worker threads; every
/// handler here hops to the UI thread first.
public sealed class AppModel : AppModelBase
{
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
    public SpeakEngine? Speak { get; private set; }
    /// 同声传译's microphone switch: CABLE Output as the system mic while it is on.
    public MicRouting Routing { get; }

    public event Action? SpeakChanged;

    private readonly Dispatcher ui = Application.Current.Dispatcher;
    private readonly SemaphoreSlim groupExportGate = new(1, 1);
    private ListenEngine? listenEngine;
    private Voiceprints? voiceprints;
    private Native.KeyWatch? keyWatch;
    private SwitchableSource? micSwitch;
    private int shutDown;

    public static IReadOnlyList<string> SystemLanguages()
    {
        try { return Windows.System.UserProfile.GlobalizationPreferences.Languages.ToArray(); }
        catch { return [System.Globalization.CultureInfo.CurrentUICulture.Name]; }
    }

    protected override IReadOnlyList<string> GetPlatformLanguages() => SystemLanguages();
    protected override bool CanInvokeUi => !ui.HasShutdownStarted && !ui.HasShutdownFinished;
    protected override bool RequireConfirmedVoiceMatchOnEnroll => true;
    protected override bool UpdateExistingVoiceOnEnroll => false;
    protected override Task OnFinalNotesAsync(string sessionId) => TryAutoExportAsync(sessionId);

    protected override void OnAfterVoiceOrLineMutation(string sessionId)
    {
        if (Store.Get(sessionId) is { EndedAt: not null } &&
            Store.GroupOf(sessionId) is { } groupId &&
            Store.GroupExportFolder(groupId) != null)
        {
            _ = TryAutoExportAsync(sessionId, quiet: true);
        }
    }

    internal int RecoveredRecordingCount { get; private set; }

    public AppModel(bool preview = false, bool separateProfile = false) : base(new AppModelOptions
    {
        ConfigureSettings = s =>
        {
            L.SetLanguage(s.UiLanguage);
            ReadingScale.Instance.Factor = s.ReadingScale;
        },
    })
    {
        Routing = new MicRouting(Settings);
        Store.ConcatAudio = WindowsAudioArchive.ConcatToM4a;
        // --data can run alongside the regular app. Its shared recording folder may still be in use.
        // Never destroy orphaned recordings: repair RIFF/data headers and preserve them in session archives.
        if (!preview && !separateProfile)
        {
            _ = Task.Run(() =>
            {
                var result = RecoverOrphanRecordings(
                    archive: (id, paths) => WindowsAudioArchive.CompressToLocalArchive(Store.SessionFolder(id), paths));
                var count = result.RecoveredSessions > 0 ? result.RecoveredSessions : result.RepairedFiles;
                if (count > 0)
                {
                    RecoveredRecordingCount = count;
                    Log.Debug($"recordings: recovered {result.RecoveredSessions} session(s), repaired {result.RepairedFiles} orphaned WAV file(s)");
                    ui.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                        Say(L.F("检测到 {0} 个未完成的本地录音，已修复并保留至恢复目录", count)));
                }
            });
        }

        try
        {
            Inbox = new InboxController(this, preview);
            Inbox.Automation.ActivityChanged += () => Ui(RaiseNotesChanged);
        }
        catch { Log.Debug("inbox: queue unavailable"); }

        if (!preview)
        {
            Models.PreferChinaMirror = Settings.ChinaMirror;
            if (Ai.State == AiClient.KeyState.Unchecked) _ = Ai.Check();
            if (ModelsReady) _ = RunModelLoadingAsync(_ => { Load(); return Meeting != null; });
            ApplySpeakKey();
            _ = Task.Run(() => AudioArchive.PruneExpired(Store, Settings.AudioRetentionDays));
            Sync.RequestAutoSync(2500);
        }
    }

    public override void Ui(Action a)
    {
        if (ui.CheckAccess()) a();
        else ui.BeginInvoke(a);
    }

    protected override void OnSettingsDebounceTick()
    {
        if (!CanInvokeUi) return;
        try { ui.BeginInvoke(FlushPendingSettingsSave); }
        catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException or InvalidOperationException) { }
    }

    /// Loads the active speech recognizer and builds the engines that need it.
    private void Load()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var asrModel = ActiveAsrModel;
        var asrLang = Settings.AsrLanguage;
        var threads = AppSettings.ClampAsrThreads(Settings.AsrThreads);
        var useRemote = Settings.UseRemoteAsr && Settings.RemoteAsr.IsConfigured();
        var rec = CreateSpeechRecognizer(asrModel, asrLang, threads, useRemote);
        // Remote HTTP ASR runs once per completed sentence (or ~10 s acoustic energy valley) to avoid
        // 0.6 s draft request storms; Whisper uses 12 s max segments and paces drafts by model speed.
        TimeSpan? partialEvery = useRemote
            ? TimeSpan.Zero
            : asrModel switch
            {
                AsrModel.WhisperBase => TimeSpan.FromMilliseconds(1000),
                AsrModel.WhisperSmall => TimeSpan.FromMilliseconds(1800),
                _ => (TimeSpan?)null,
            };
        var maxSpeech = useRemote ? 10f : 12f;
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
        var speak = new SpeakEngine(Settings, rec, Translator, () => meeting.TheirLanguage, SystemLanguages, Ai, new WindowsSpeakPlatform());
        WireMeetingEvents(meeting, (id, paths) => WindowsAudioArchive.CompressToLocalArchive(Store.SessionFolder(id), paths), WindowsAudioArchive.ConcatToM4a);
        meeting.Redo = (slice, lines, step) => Prints() is { } vp ? MeetingRedo.Run(slice, lines, vp.Embed, rec.Recognize, step) : null;
        speak.MyMic = Routing.MyMicId;
        speak.StateChanged += () => Ui(() => SpeakChanged?.Invoke());
        speak.Problem += m => Ui(() => Say(m));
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
        ClearModelLoadingTask();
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
                try { await Models.EnsureVadAsync(); }
                catch (Exception ex)
                {
                    Log.Debug($"remote-asr: vad download failed ({ex.GetType().Name})");
                    Say(L.T("下载语音检测模型失败，请检查网络后重试"));
                    return false;
                }
            }

            await WaitPendingModelLoadingAsync();
            UnloadEngines();
            RaiseStateChanged();
            if (ModelsReady)
            {
                var ok = await EnsureEnginesCoreAsync();
                RaiseStateChanged();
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
            await WaitPendingModelLoadingAsync();
            UnloadEngines();
            RaiseStateChanged();
            if (Models.IsReady(nextModel))
            {
                var ok = await EnsureEnginesCoreAsync();
                RaiseStateChanged();
                return ok;
            }
            return true;
        }
        finally
        {
            engineGate.Release();
        }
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

    private Task<bool> EnsureEnginesCoreAsync()
    {
        if (Meeting != null) return Task.FromResult(true);
        if (!ModelsReady) return Task.FromResult(false);
        return RunModelLoadingAsync(_ =>
        {
            Load();
            return Meeting != null;
        }, e =>
        {
            Log.Debug($"app: recognizer failed ({e.GetType().Name})");
            Say(L.T("识别模型加载失败：") + e.Message);
        });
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
            RaiseStateChanged();
            return true;
        }
        finally
        {
            engineGate.Release();
        }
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

    /// The room's microphone: the one chosen, else my real one (never the cable, which is the
    /// system default while interpreting is on).
    public string? ListenMicId() =>
        Settings.ListenMicId is { } chosen && DefaultDevices.Active(chosen) ? chosen : Routing.MyMicId();

    public void StopListening()
    {
        Meeting?.Stop();
        RaiseStateChanged();
        // When post-meeting speaker redo is enabled, defer cloud auto-sync so we upload the refined record once.
        var delayMs = Meeting?.IsRedoing == true ? 25000 : 4000;
        Sync.RequestAutoSync(delayMs);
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
            ? SpeakerLabels.Format(speaker, names.GetValueOrDefault(speaker), mode, num => L.F("发言人 {0}", num)) : LineVM.Unconfirmed(line);
        if (number is { } index && names.ContainsKey(index) && LineVM.IsProposed(s, line, mode))
            label = L.F("{0}（待确认）", label);
        return (label, number);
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
                    Say(L.T("会议已保存，但自动导出失败。请检查分组绑定的文件夹。"));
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

    public override void RenameVoice(string sessionId, int voice, string name) =>
        UiWatch.Time("rename voice", () => base.RenameVoice(sessionId, voice, name));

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
        RaiseStateChanged();
        return true;
    }

    public override void SaveSettings()
    {
        SaveSettingsNowCore();
        if (micSwitch != null) micSwitch.On = Settings.ListenMic;
        // Checking the system mic asks Windows about every audio device (half a second or more): only
        // when 同声传译 or its routing changed, not for every switch flipped in settings (issue #1).
        ApplySpeakKey(route: routedFor != (Settings.SpeakEnabled, Settings.SpeakRouteMic));
        RaiseStateChanged();
    }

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
            catch (Exception e) { Log.Debug($"routing: ({e.GetType().Name})"); }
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
        if (!await EnsureEngines()) { Say(L.T("请先完成识别模型下载")); return; }
        if (!speakKeyDown) return;
        Speak?.Press();
    }

    /// One-click VB-CABLE (settings and setup share it). Returns what to tell the user, null when it just worked.
    public async Task<string?> InstallCable(IProgress<string>? progress = null)
    {
        var (result, error) = await VirtualCable.Install(progress);
        if (result == VirtualCable.InstallResult.Installed) ApplySpeakKey();
        RaiseStateChanged();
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
        if (Interlocked.Exchange(ref shutDown, 1) == 1) return;
        Inbox?.Dispose();
        keyWatch?.Dispose();
        try { Routing.Restore(); }
        catch (Exception e) { Log.Debug($"routing: restore failed ({e.GetType().Name})"); }
        ShutdownBase();
    }
}
