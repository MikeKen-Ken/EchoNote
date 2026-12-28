using System.Globalization;
using Android.Content;
using Android.OS;
using Flora.App.Platform;
using Flora.Audio;
using Flora.Localization;
using Flora.Speech;

namespace Flora.App.Core;

/// Product identity shared across Android UI surfaces.
public static class Brand
{
    public static string Name => L.T("拾声 · EchoNote");
    public static string Tagline => L.T("会议实时字幕与纪要");
}

internal sealed record MeetingStart(string? ResumeId, MeetingUpdates Updates);

/// Coordinates Flora.Core engines on Android and marshals worker-thread events onto the main Looper.
public sealed partial class AndroidAppModel : AppModelBase
{
    public AndroidUpdater Updates { get; }

    public bool IsMicMuted { get; private set; }
    public bool IsMicSilenced { get; private set; }
    public MeetingController.Subtitle? CurrentSubtitle { get; private set; }
    public MeetingEndWatch.Pending? CurrentEndPending { get; private set; }

    /// Bound by MeetingForegroundService so idle memory cleanup and cold-start checks know when background work is active.
    public Func<bool> IsBackgroundServiceBusy { get; set; } = () => false;
    internal Func<Context, MeetingStart, Task>? OnStartMeetingRequested { get; set; }
    public Action<Context>? OnStopMeetingRequested { get; set; }

    public event Action<string>? MeetingEnded;
    public event Action<bool>? MicSilencedChanged;

    private readonly Handler mainHandler = new(Looper.MainLooper!);
    private readonly object engineLock = new();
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
            Ui(RaiseStateChanged);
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
        // Android always records locally and separates speakers, including existing installations.
        Settings.KeepAudio = true;
        Settings.SpeakerVoices = true;
        L.SetLanguage(L.Resolve(Settings.UiLanguage, SystemLanguages().FirstOrDefault()));

        Models.PreferChinaMirror = Settings.ChinaMirror;
        if (Settings.UseRemoteAsr && Models.IsVadReady) PrepareSpeakerModel();
        Updates = new AndroidUpdater(global::Android.App.Application.Context, Ui, () => Settings.ChinaMirror);

        CleanupOrphanedRecordings();
        if (Ai.State == AiClient.KeyState.Unchecked) _ = Ai.Check();
        Sync.RequestAutoSync(2500);
    }

    protected override IReadOnlyList<string> GetPlatformLanguages() => SystemLanguages();
    protected override bool IsLiveNotesActive() => LiveNotes;
    protected override int GetNotesIntervalSeconds() => NotesInterval;
    protected override int GetFocusIntervalSeconds() => FocusInterval;
    protected override bool ShouldEmitLineChangedOnRenameVoice => true;

    protected override MeetingController? ActiveMeeting
    {
        get { lock (engineLock) return Meeting; }
    }

    protected override string MachineLimitedNoAiMessage(string who) =>
        L.F("{0}暂时连不上，字幕先只显示原文。可在「{1}」切换翻译源。", who,
            $"{L.T("设置")} › {L.T("字幕与翻译")} › {L.T("翻译源")}");

    protected override void OnSnapshotAttached(double secondsIn)
    {
        Ui(RaiseNotesChanged);
        Say(L.T("已保存会议截图") + " · " + TranscriptExport.Clock(secondsIn));
    }

    protected override bool CanAutoDescribeSnapshot(string sessionId) =>
        base.CanAutoDescribeSnapshot(sessionId) && Store.Get(sessionId)?.AutomaticNotesDisabled == false;

    public override void Ui(Action action)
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

    // Remote-only installations may have downloaded only VAD. Keep recording available while
    // the shared speaker model downloads, and allow retry after a failed download.
    private void PrepareSpeakerModel()
    {
        lock (engineLock)
        {
            if (speakerDownload is { IsCompleted: false } ||
                (File.Exists(Models.Speaker) && File.Exists(Models.Speaker + ".ok"))) return;
            speakerDownload = Task.Run(async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                    await Models.EnsureSpeakerAsync(timeout.Token);
                    lock (engineLock) printsFailed = false;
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
        if (Meeting != null) return true;
        if (!ModelsReady) return false;
        return await RunModelLoadingAsync(_ => LoadCore(), e =>
        {
            Log.Debug($"app: recognizer failed ({e.GetType().Name})");
            Say(L.T("识别模型加载失败：") + e.Message);
        });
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
            rec = CreateSpeechRecognizer(asrModel, asrLang, threads, useRemote);
            TimeSpan partialInterval = useRemote
                ? TimeSpan.Zero
                : asrModel switch
                {
                    AsrModel.WhisperBase => TimeSpan.FromMilliseconds(1400),
                    AsrModel.WhisperSmall => TimeSpan.Zero,
                    _ => TimeSpan.FromMilliseconds(600),
                };
            var maxSpeech = useRemote ? 10f : (AsrModels.IsWhisper(asrModel) ? 10f : 12f);
            listen = new ListenEngine(rec, Models, partialInterval, maxSpeech: maxSpeech);
            // Voiceprints load lazily on first use; without the model, lines stay unlabelled.
            Voiceprints? Prints()
            {
                lock (engineLock)
                {
                    if (voiceprints != null || printsFailed || speakerDownload is { IsCompleted: false }) return voiceprints;
                    try { voiceprints = new Voiceprints(Models, threads: threads); }
                    catch (Exception e)
                    {
                        printsFailed = true;
                        Say(L.T("声纹模型不可用，本次仅转写。"));
                        Log.Debug($"voiceprint model failed to load ({e.GetType().Name})");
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
            WireMeetingEvents(meeting);
            meeting.Redo = (slice, lines, step) => Prints() is { } vp
                ? MeetingRedo.Run(slice, lines, vp.Embed, rec.Recognize, step)
                : null;

            lock (engineLock)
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
    }

    protected override void OnMeetingSubtitle(MeetingController.Subtitle s)
    {
        CurrentSubtitle = s.Live ? s : null;
        RaiseSubtitle(s);
    }

    protected override void OnMeetingStateChanged()
    {
        if (!IsListening)
        {
            CurrentSubtitle = null;
            CurrentEndPending = null;
            lock (speakerCacheGate) speakerCache = null;
        }
        RaiseStateChanged();
    }

    protected override void OnMeetingEndPending(MeetingEndWatch.Pending? p)
    {
        CurrentEndPending = p;
        RaiseEndPending(p);
    }

    protected override void OnMeetingEnded(string sessionId) => MeetingEnded?.Invoke(sessionId);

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
        DisposeCachedEngines();
        Ui(RaiseStateChanged);
        if (ModelsReady)
        {
            var ok = await EnsureEnginesAsync();
            Ui(RaiseStateChanged);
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
        SaveSettingsNowCore();
        await WaitPendingModelLoadingAsync();
        DisposeCachedEngines();
        Ui(RaiseStateChanged);
        if (Models.IsReady(nextModel))
        {
            var ok = await EnsureEnginesAsync();
            Ui(RaiseStateChanged);
            return ok;
        }
        return true;
    }

    private void DisposeCachedEngines()
    {
        ISpeechRecognizer? rec;
        Voiceprints? prints;
        ListenEngine? listen;
        lock (engineLock)
        {
            rec = Recognizer;
            prints = voiceprints;
            listen = listenEngine;
            Recognizer = null;
            voiceprints = null;
            printsFailed = false;
            listenEngine = null;
            Meeting = null;
        }
        ClearModelLoadingTask();
        try { listen?.Dispose(); } catch { }
        try { prints?.Dispose(); } catch { }
        try { rec?.Dispose(); } catch { }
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

    public void SetMicMuted(bool muted)
    {
        if (IsMicMuted == muted) return;
        IsMicMuted = muted;
        Log.Debug($"mic: user mute {(muted ? "on" : "off")}");
        Ui(RaiseStateChanged);
    }

    public void ToggleMicMuted() => SetMicMuted(!IsMicMuted);

    /// Loads engines if needed and begins listening on the supplied audio source.
    internal async Task<bool> StartListeningInternalAsync(IAudioSource source, MeetingStart request)
    {
        ArgumentNullException.ThrowIfNull(source);
        long myEpoch;
        lock (engineLock)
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
            lock (engineLock)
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
            lock (engineLock)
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
            BeginCoach(resumeId, allowAutoCoach: false);
            activeUpdates = request.Updates;
            meeting.Start(source, resumeId, activeUpdates.AutomaticNotes(Settings));

            var stoppedDuringStart = false;
            lock (engineLock)
            {
                if (stopEpoch != myEpoch) stoppedDuringStart = true;
            }
            if (stoppedDuringStart)
            {
                EndCoach();
                meeting.Stop();
                ReportMicSilenced(false);
                Ui(RaiseStateChanged);
                return false;
            }

            var startedId = meeting.SessionId;
            Ui(() =>
            {
                var approved = ReferenceEquals(Preparation, request.Updates) ? request.Updates.ApprovedTarget : null;
                Preparation = MeetingUpdates.Defaults;
                RaiseStateChanged();
                if (approved != null && startedId != null) EnableFocus(startedId, approved);
            });
            return true;
        }
        finally
        {
            if (gateAcquired) listenGate.Release();
            lock (engineLock) startingCount--;
        }
    }

    /// Stops active capture immediately and notifies observers.
    public void StopListeningInternal()
    {
        MeetingController? meeting;
        lock (engineLock)
        {
            stopEpoch++;
            meeting = Meeting;
        }
        EndCoach();
        meeting?.Stop();
        lock (speakerCacheGate) speakerCache = null;
        IsMicMuted = false;
        ReportMicSilenced(false);
        Ui(() =>
        {
            CurrentSubtitle = null;
            CurrentEndPending = null;
            RaiseStateChanged();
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
                lock (engineLock) meeting = Meeting;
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
            if (waited) Ui(RaiseStateChanged);
        }
    }

    public void ReportMicSilenced(bool silenced)
    {
        if (IsMicSilenced == silenced) return;
        IsMicSilenced = silenced;
        Ui(() => MicSilencedChanged?.Invoke(silenced));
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

    /// Attaches a photo/screenshot to a meeting and optionally runs AI vision extraction in the background.
    public new MeetingSnapshot? AttachSnapshot(string sessionId, double secondsIn, byte[] imageBytes, string ext = ".jpg") =>
        base.AttachSnapshot(sessionId, secondsIn, imageBytes, ext);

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

    public override void SaveSettings()
    {
        Models.PreferChinaMirror = Settings.ChinaMirror;
        SaveSettingsNowCore();
        Ui(RaiseStateChanged);
    }

    /// Safely recovers orphaned crash recordings and deletes leftover temporary import WAV files when idle.
    public void CleanupOrphanedRecordings()
    {
        if (IsListening || IsBackgroundServiceBusy() || Meeting?.IsRedoing == true) return;
        try
        {
            var result = RecoverOrphanRecordings(Paths.Recordings, keepAudio: true);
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
        lock (engineLock)
        {
            if (IsListening || IsBackgroundServiceBusy() || Meeting?.IsRedoing == true || Notes.IsBusy || IsModelLoading || startingCount > 0)
                return;
            if (Recognizer == null && voiceprints == null && listenEngine == null && Meeting == null && !IsModelLoading)
                return;

            rec = Recognizer;
            prints = voiceprints;
            listen = listenEngine;

            Recognizer = null;
            voiceprints = null;
            printsFailed = false;
            listenEngine = null;
            Meeting = null;
        }
        ClearModelLoadingTask();

        try { listen?.Dispose(); } catch { }
        try { prints?.Dispose(); } catch { }
        try { rec?.Dispose(); } catch { }
        Log.Debug("app: released idle models");
    }

    public void Shutdown()
    {
        StopListeningInternal();
        ShutdownBase();
        ReleaseIdleModels();
    }
}
