using Flora.Audio;
using Flora.Speech;

namespace Flora;

/// Wires one meeting together: listening → lines in the record → translation → notes, and the live
/// subtitle (last line + the line being said). UI-free: events fire on worker threads.
public sealed class MeetingController
{
    /// `LineId`: the finished line shown (for whose voice it is), nil while nothing is.
    /// Source and Translation are the running streams (recent lines and the one being said);
    /// Partial and PartialTranslation are only the line being said.
    public sealed record Subtitle(string Source, string Translation, bool Live, string? LineId = null,
        string Partial = "", string PartialTranslation = "");

    public event Action<string>? LineChanged;      // line id (added or updated)
    public event Action<Subtitle>? SubtitleChanged;
    public event Action? StateChanged;
    /// A non-empty meeting just ended and was saved to the store: passes its session id.
    public event Action? CaptureStopping;
    public event Action<string>? MeetingEnded;
    public event Action<string>? Error;
    public event Action<MeetingEndWatch.Pending?>? EndPending;
    /// The after-meeting check changed the record: session id, lines relabelled, lines split.
    public event Action<string, int, int>? Redone;

    /// Runs the after-meeting check (MeetingRedo with the app's models); null leaves records as heard.
    /// Its arguments: the recording read a stretch at a time, the lines, and a step callback.
    public Func<Func<double, double, float[]>, IReadOnlyList<TranscriptLine>, Action<int, int>, MeetingRedo.Plan?>? Redo { get; set; }
    /// Optional platform audio archiver invoked when `settings.KeepAudio` is enabled: receives (sessionId, channelWavPaths),
    /// writes a compressed local audio file inside the session folder, and returns its path (or null). Never synced.
    public Func<string, string?[], string?>? ArchiveAudio { get; set; }
    /// One after-meeting check at a time: two meetings ending close together queue up.
    private static readonly SemaphoreSlim RedoGate = new(1, 1);
    /// The glossary's AI check (off unless the user turns it on): corrections for a line just heard,
    /// or null. Runs in the background; the line is updated when it answers.
    public Func<string, Task<List<LineFix>?>>? CheckLine { get; set; }
    /// Optional background remote ASR refinement for finished local-ASR segments (off unless enabled in settings).
    /// Runs asynchronously without blocking local subtitles; when text improves, updates transcript, translation and notes.
    public Func<float[], CancellationToken, Task<Recognized?>>? RefineLine { get; set; }
    private readonly SemaphoreSlim refineSlots = new(2, 2);
    private int refinePending;
    private const int MaxRefinePending = 12;
    /// Meeting apps currently using a microphone (id → display name); overridden per platform.
    public static Func<Dictionary<string, string>> DefaultMeetingApps { get; set; } = () => new();
    /// Per-instance override for active meeting app detection; falls back to DefaultMeetingApps.
    public Func<Dictionary<string, string>>? ActiveMeetingApps { get; set; }
    /// One recording per channel (the PC, the microphone), checked separately after the meeting.
    private readonly Pcm16WavWriter?[] recording = new Pcm16WavWriter?[2];
    private readonly string?[] recordingPath = new string?[2];
    private readonly object recordingGate = new();
    /// Lines arrive from two channels' threads: one at a time.
    private readonly object finalGate = new();

    public string? SessionId { get; private set; }
    public bool IsListening => SessionId != null;
    public bool IsPaused { get; private set; }
    private float pcRms, micRms;
    private long audioLevelTicks;
    public AudioLevels CurrentAudioLevels => new(Volatile.Read(ref pcRms), Volatile.Read(ref micRms), Volatile.Read(ref audioLevelTicks));
    /// Active meeting duration in seconds, excluding any paused intervals.
    public double ElapsedSeconds
    {
        get
        {
            lock (gate)
            {
                if (SessionId == null) return 0;
                var now = IsPaused && pausedSinceUtc.HasValue ? pausedSinceUtc.Value : DateTime.UtcNow;
                return Math.Max(0, priorDurationSeconds + (now - startedAt - totalPausedDuration).TotalSeconds);
            }
        }
    }
    /// Capture the session and the same audio clock used for transcript timestamps together.
    public (string Id, double Seconds)? CapturePosition() { lock (gate) return SessionId is { } id ? (id, timeOffsetSeconds + listen.CapturedSeconds) : null; }

    /// The language the other side spoke last (for speak-back's "auto" target).
    public string? TheirLanguage { get; private set; }

    private readonly AppSettings settings;
    private readonly SessionStore store;
    private readonly TranslationService translator;
    private readonly NotesEngine notes;
    private readonly ListenEngine listen;
    private readonly Func<IReadOnlyList<string>> systemLanguages;
    private readonly SpeakerTagger? speakers;
    private readonly SpeakerNamer? namer;
    private readonly VoiceLibrary? voiceLibrary;
    private readonly Dictionary<int, int> voiceSampleCounts = [];
    private readonly object gate = new();
    private readonly object lifecycleGate = new();
    private readonly object postProcessGate = new();
    private readonly List<Task> postProcessTasks = [];
    private readonly Queue<(string Id, string?[] Paths, List<TranscriptLine> Lines, double AudioOffset)> deferredRedos = new();
    private readonly object sessionCtsGate = new();
    private readonly Dictionary<string, CancellationTokenSource> sessionCts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> refineDelayCts = new(StringComparer.Ordinal);

    private CancellationToken GetSessionToken(string sessionId)
    {
        lock (sessionCtsGate)
        {
            if (!sessionCts.TryGetValue(sessionId, out var cts) || cts.IsCancellationRequested)
            {
                cts?.Dispose();
                cts = new CancellationTokenSource();
                sessionCts[sessionId] = cts;
            }
            return cts.Token;
        }
    }

    public void CancelSessionWork(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        CancellationTokenSource? cts;
        CancellationTokenSource? delay;
        lock (sessionCtsGate)
        {
            sessionCts.Remove(sessionId, out cts);
            refineDelayCts.Remove(sessionId, out delay);
        }
        // Cancel without synchronous Dispose so in-flight async waiters cannot hit ObjectDisposedException.
        try { delay?.Cancel(); } catch { }
        try { cts?.Cancel(); } catch { }
    }

    private void ReleaseRefineDelayForSession(string sessionId)
    {
        CancellationTokenSource? delay;
        lock (sessionCtsGate)
        {
            if (!refineDelayCts.Remove(sessionId, out delay)) return;
        }
        try { delay.Cancel(); } catch { }
    }

    private CancellationToken GetRefineDelayToken(string sessionId)
    {
        lock (sessionCtsGate)
        {
            if (!refineDelayCts.TryGetValue(sessionId, out var delay) || delay.IsCancellationRequested)
            {
                delay?.Dispose();
                delay = new CancellationTokenSource();
                refineDelayCts[sessionId] = delay;
            }
            return delay.Token;
        }
    }

    public bool IsRedoing
    {
        get { lock (postProcessGate) return postProcessTasks.Count > 0; }
    }

    /// Waits until any active or queued after-meeting speaker check completes.
    public async Task WaitPostProcessAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        while (true)
        {
            Task[] snapshot;
            lock (postProcessGate)
            {
                if (postProcessTasks.Count == 0) return;
                snapshot = [.. postProcessTasks];
            }
            await Task.WhenAll(snapshot).WaitAsync(ct);
        }
    }

    private DateTime startedAt;
    private DateTime? pausedSinceUtc;
    private TimeSpan totalPausedDuration;
    private double timeOffsetSeconds;
    private double priorDurationSeconds;
    /// Single-input mobile capture writes straight into the meeting folder, including on resume.
    public bool KeepLocalWav { get; init; }
    private bool isResumedSession;
    private double takeAudioOffset;
    private readonly HashSet<string> currentTakeLineIds = new(StringComparer.Ordinal);
    private bool recordingErrorNotified;
    /// Per channel: the line a following piece may join, how it ended.
    private readonly string?[] lastThemId = new string?[2];
    // At most one unassigned introductory clause per input. No recording or library entry.
    private readonly float[]?[] introPrint = new float[]?[2];
    private readonly bool[] lastCut = new bool[2];
    private readonly double[] lastEnd = new double[2];
    /// The line heard last on either channel: the subtitle shows it.
    private string? lastShownId;
    private string partial = "";
    private string partialLang = "";
    private string partialTranslation = "";
    /// The text partialTranslation was made from (the line goes on while it is out).
    private string partialTranslatedFrom = "";
    /// The ended sentences of the line being said, translated once and kept: the next drafts translate
    /// only what follows, so a sentence already read isn't reworded every second.
    private string frozenSrc = "", frozenDst = "";
    /// A line just finished whose own translation hasn't come yet: the subtitle keeps showing the
    /// draft of it meanwhile, instead of dropping it for a second.
    internal const int MaxStandIns = 64;
    private readonly Dictionary<string, string> standIns = [];
    private readonly Queue<string> standInOrder = new();
    /// Lines whose translation on screen stays (the draft, with any words it lacked translated and
    /// added on). Their own translation, a second later, goes into the record but not on screen:
    /// swapped in, the sentence just read turned into other words saying the same thing.
    private readonly HashSet<string> settled = [];
    private int partialEpoch;
    private bool draftInFlight;
    private string lastDraftSent = "";
    private DateTime lastDraftAt = DateTime.MinValue;
    internal TimeSpan DraftMinInterval { get; set; } = TimeSpan.FromSeconds(1);
    internal TimeSpan DraftTimeout { get; set; } = TimeSpan.FromMilliseconds(2500);
    private volatile MeetingEndWatch? endWatch;
    private Timer? endTimer;
    private int endTickInFlight;
    private int stopping;

    internal int StandInCount { get { lock (gate) return standIns.Count; } }
    internal int SettledCount { get { lock (gate) return settled.Count; } }
    internal bool DraftInFlight { get { lock (gate) return draftInFlight; } }

    private void SetStandInLocked(string lineId, string value)
    {
        if (!standIns.ContainsKey(lineId))
            standInOrder.Enqueue(lineId);
        standIns[lineId] = value;
        PruneStandInsLocked();
    }

    private void PruneStandInsLocked()
    {
        while (standIns.Count > MaxStandIns && standInOrder.Count > 0)
        {
            var oldest = standInOrder.Dequeue();
            if (oldest == lastShownId)
            {
                standInOrder.Enqueue(oldest);
                if (standInOrder.Count <= 1) break;
                continue;
            }
            standIns.Remove(oldest);
            settled.Remove(oldest);
        }
        if (standInOrder.Count > MaxStandIns * 2)
        {
            var kept = new HashSet<string>(standIns.Keys);
            var n = standInOrder.Count;
            for (var i = 0; i < n; i++)
            {
                var id = standInOrder.Dequeue();
                if (kept.Remove(id)) standInOrder.Enqueue(id);
            }
        }
        if (settled.Count > MaxStandIns)
            settled.IntersectWith(standIns.Keys);
    }

    public MeetingController(AppSettings settings, SessionStore store, TranslationService translator, NotesEngine notes,
        ListenEngine listen, Func<IReadOnlyList<string>> systemLanguages, SpeakerTagger? speakers = null, SpeakerNamer? namer = null,
        VoiceLibrary? voiceLibrary = null)
    {
        this.speakers = speakers;
        this.namer = namer;
        this.voiceLibrary = voiceLibrary;
        if (namer != null) { namer.Keywords = () => settings.SpeakerNameKeywords; namer.Guessed += id => { if (id == SessionId) LineChanged?.Invoke(""); }; }
        if (speakers != null) speakers.Merged += Relabel;
        this.settings = settings;
        this.store = store;
        store.SessionDeleted += CancelSessionWork;
        this.translator = translator;
        this.notes = notes;
        this.listen = listen;
        this.systemLanguages = systemLanguages;
        listen.Partial += OnPartial;
        listen.Final += OnFinal;
        listen.Failed += m => Error?.Invoke(m);
        listen.Audio += (channel, samples) => { if (!KeepLocalWav) Record(channel, samples); };
        listen.CapturedAudio += (channel, samples) => { UpdateAudioLevel(channel, samples); if (KeepLocalWav) Record(channel, samples); };
        translator.Glossary = () => notes.Glossary;
    }
    internal void UpdateAudioLevel(int channel, float[] samples)
    {
        var rms = AudioLevels.ComputeRms(samples);
        if (channel == 0) Volatile.Write(ref pcRms, rms);
        else if (channel == 1) Volatile.Write(ref micRms, rms);
        Volatile.Write(ref audioLevelTicks, Environment.TickCount64);
    }
    private void ResetAudioLevels() { Volatile.Write(ref pcRms, 0f); Volatile.Write(ref micRms, 0f); Volatile.Write(ref audioLevelTicks, 0L); }

    /// The language subtitles go into for speech in `source`.
    public string TargetFor(string? source) => settings.Target == "auto" ? Languages.FollowSystemTarget(source, systemLanguages()) : settings.Target;

    /// The language the notes are written in.
    public string NotesLanguage() =>
        Languages.EnglishName(settings.NotesLanguage != "auto" ? settings.NotesLanguage
            : settings.Target != "auto" ? settings.Target : Languages.MyLanguage(systemLanguages()));

    /// Returns the live normalized voiceprint centroid for `voice` in the current meeting, if available.
    public float[]? VoiceCentroid(int voice) => speakers?.CentroidOf(voice);

    public void Start(IAudioSource source, string? resumeSessionId = null, bool automaticNotes = true)
    {
        string? startError = null;
        try
        {
            lock (lifecycleGate)
            {
                if (IsListening) return;
                var resuming = !string.IsNullOrWhiteSpace(resumeSessionId);
                Session s;
                double offsetSec = 0;
                double priorSec = 0;
                if (resuming)
                {
                    var before = store.Snapshot(resumeSessionId!)
                        ?? throw new ArgumentException("Unknown meeting.", nameof(resumeSessionId));
                    var lastLineEnd = before.Lines.Count > 0
                        ? Math.Max(0, before.Lines[^1].End ?? before.Lines[^1].T)
                        : 0;
                    var wallOffset = Math.Max(0, (DateTime.UtcNow - before.StartedAt.ToUniversalTime()).TotalSeconds);
                    offsetSec = Math.Round(Math.Max(wallOffset, lastLineEnd + 1.0), 2);
                    priorSec = Math.Max(0, ((before.EndedAt ?? DateTime.UtcNow).ToUniversalTime() - before.StartedAt.ToUniversalTime()).TotalSeconds);
                    s = store.Resume(resumeSessionId!);
                    if (!automaticNotes) store.Mutate(s.Id, current => current.AutomaticNotesDisabled = true);
                }
                else
                {
                    s = store.Begin(automaticNotes);
                }
                if (KeepLocalWav)
                {
                    try
                    {
                        var path = Path.Combine(store.SessionFolder(s.Id), "audio.wav");
                        var writer = new Pcm16WavWriter(path, Recognizer.SampleRate, append: true);
                        lock (recordingGate)
                        {
                            recording[0] = writer;
                            recordingPath[0] = path;
                        }
                        if (resuming)
                        {
                            // Concatenate takes without adding the time spent away from the meeting.
                            var recorded = writer.DataBytes / (2d * Recognizer.SampleRate);
                            double audioStart;
                            if (recorded == 0)
                            {
                                var lastLine = store.LinesOf(s.Id).LastOrDefault();
                                audioStart = Math.Max(0, lastLine?.End ?? lastLine?.T ?? 0);
                                store.Mutate(s.Id, current => current.AudioStart = audioStart);
                            }
                            else
                            {
                                audioStart = store.Snapshot(s.Id)?.AudioStart ?? 0;
                            }
                            priorSec = offsetSec = audioStart + recorded;
                        }
                        store.SaveNow(s.Id);
                    }
                    catch
                    {
                        lock (recordingGate)
                        {
                            recording[0]?.Dispose();
                            recording[0] = null;
                        }
                        store.End();
                        startError = Flora.Localization.L.T("录音中断，请检查麦克风和存储空间。");
                        throw;
                    }
                }
                lock (gate)
                {
                    SessionId = s.Id;
                    startedAt = resuming ? DateTime.UtcNow : s.StartedAt;
                    timeOffsetSeconds = offsetSec;
                    priorDurationSeconds = priorSec;
                    isResumedSession = resuming;
                    takeAudioOffset = resuming && !KeepLocalWav ? offsetSec : 0;
                    currentTakeLineIds.Clear();
                    IsPaused = false;
                    pausedSinceUtc = null;
                    totalPausedDuration = TimeSpan.Zero;
                    TheirLanguage = null;
                    Array.Clear(lastThemId);
                    Array.Clear(introPrint);
                    lastShownId = null;
                    standIns.Clear();
                    standInOrder.Clear();
                    settled.Clear();
                    voiceSampleCounts.Clear();
                    partial = partialTranslation = partialTranslatedFrom = frozenSrc = frozenDst = "";
                    lastDraftSent = "";
                    lastDraftAt = DateTime.MinValue;
                    partialEpoch++;
                }
                ResetAudioLevels();
                lock (recordingGate) recordingErrorNotified = false;
                if (resuming) speakers?.Seed(store.Snapshot(s.Id, freezeLines: true) ?? s);
                else speakers?.Reset();
                if (!KeepLocalWav) StartRecording(s.Id, resuming);
                notes.Language = NotesLanguage;
                notes.Begin(s.Id);
                listen.Start(source);
                endWatch = new MeetingEndWatch(EndConfig(), DateTime.Now);
                endTimer = new Timer(_ => TickEnd(), null, 5000, 5000);
                Log.Debug(resuming ? $"meeting: resumed {s.Id} (+{offsetSec:0.0}s)" : $"meeting: started {s.Id}");
            }
        }
        catch when (startError != null)
        {
            Error?.Invoke(startError);
            throw;
        }
        StateChanged?.Invoke();
    }

    public void Stop(DateTime? at = null)
    {
        TaskCompletionSource? stopSentinel = null;
        Task? sentinelTask = null;
        lock (lifecycleGate)
        {
            if (!IsListening || stopping != 0) return;
            stopping = 1;
            // Keep WaitPostProcessAsync() / IsRedoing active before clearing SessionId so callers
            // never observe a false idle gap while Stop() drains audio and queues RedoSpeakers.
            stopSentinel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            sentinelTask = stopSentinel.Task;
            lock (postProcessGate) postProcessTasks.Add(sentinelTask);

            endTimer?.Dispose();
            endTimer = null;
            endWatch = null;
        }

        var emitted = false;
        string? savedSessionId = null;
        string? recordingError = null;
        try
        {
            // Cancel live-only consumers before draining the last audio, including auto-stop.
            // Invoked outside lifecycleGate to prevent lock-inversion deadlocks.
            try { CaptureStopping?.Invoke(); }
            catch (Exception ex) { Log.Debug($"meeting: CaptureStopping handler failed ({ex.GetType().Name})"); }

            lock (lifecycleGate)
            {
                if (!IsListening) return;
                listen.Stop();
                var id = SessionId;
                if (id != null && speakers != null)
                {
                    int[] seenVoices;
                    lock (gate) seenVoices = [.. voiceSampleCounts.Keys];
                    foreach (var v in seenVoices)
                    {
                        if (speakers.CentroidOf(v) is { } vec)
                            store.SetVoiceVector(id, v, vec);
                    }
                }
                bool wasResumedTake;
                double audioOffset;
                HashSet<string>? takeLineIdsSnapshot;
                lock (gate)
                {
                    wasResumedTake = isResumedSession;
                    audioOffset = takeAudioOffset;
                    takeLineIdsSnapshot = wasResumedTake && !KeepLocalWav ? new HashSet<string>(currentTakeLineIds, StringComparer.Ordinal) : null;
                    currentTakeLineIds.Clear();
                    takeAudioOffset = 0;
                    SessionId = null;
                    Array.Clear(introPrint);
                    IsPaused = false;
                    pausedSinceUtc = null;
                    totalPausedDuration = TimeSpan.Zero;
                }
                var (audio, stopErr) = StopRecording();
                recordingError = stopErr;
                var preserveAudio = (KeepLocalWav || settings.KeepAudio && ArchiveAudio != null) && audio.Any(a => a != null);
                if (KeepLocalWav && preserveAudio && id != null) store.SetHasAudio(id, true);
                store.End(at, keepRecording: preserveAudio);
                if (id != null && store.Get(id) != null)
                {
                    savedSessionId = id;
                    namer?.Guess(id, force: true);
                }
                if (id != null) ReleaseRefineDelayForSession(id);
                notes.Finish();
                Log.Debug($"meeting: ended {id}");
                var startedPostProcess = false;
                if (id != null && audio.Any(a => a != null))
                {
                    var keepAudio = !KeepLocalWav && preserveAudio && savedSessionId != null;
                    var wantRedo = Redo != null && settings.RedoSpeakers && settings.SpeakerVoices &&
                        savedSessionId != null && (!KeepLocalWav || store.Snapshot(id)?.AudioStart == 0);
                    // Freeze the ended meeting before archival can overlap another start or
                    // a resume. Both the channel and the original wording belong to this take.
                    var endedLines = wantRedo ? store.Snapshot(id, freezeLines: true)?.Lines : null;
                    if (endedLines != null && takeLineIdsSnapshot != null)
                        endedLines = endedLines.Where(l => takeLineIdsSnapshot.Contains(l.Id)).ToList();
                    if (!keepAudio && !wantRedo)
                    {
                        if (!KeepLocalWav) foreach (var p in audio) if (p != null) { try { File.Delete(p); } catch { } }
                    }
                    else
                    {
                        startedPostProcess = true;
                        lock (postProcessGate)
                        {
                            Task? redoTask = null;
                            redoTask = Task.Run(() =>
                            {
                                try
                                {
                                    if (keepAudio)
                                    {
                                        try
                                        {
                                            var archived = ArchiveTakeAudio(id, audio, wasResumedTake);
                                            if (!string.IsNullOrEmpty(archived))
                                            {
                                                store.SetHasAudio(id, true);
                                                Log.Debug($"audio: archived local recording for {id}");
                                            }
                                        }
                                        catch (Exception ex)
                                        {
                                            Log.Debug($"audio: archive failed ({ex.GetType().Name})");
                                        }
                                    }
                                    if (endedLines != null) RedoSpeakers(id, audio, endedLines, audioOffset);
                                    else if (!KeepLocalWav) foreach (var p in audio) if (p != null) { try { File.Delete(p); } catch { } }
                                    FlushDeferredRedos();
                                }
                                finally
                                {
                                    bool idle;
                                    lock (postProcessGate)
                                    {
                                        postProcessTasks.Remove(redoTask!);
                                        idle = postProcessTasks.Count == 0;
                                    }
                                    if (idle) StateChanged?.Invoke();
                                }
                            });
                            postProcessTasks.Add(redoTask);
                        }
                    }
                }
                if (!startedPostProcess)
                {
                    bool hasDeferred;
                    lock (postProcessGate) hasDeferred = deferredRedos.Count > 0;
                    if (hasDeferred)
                    {
                        lock (postProcessGate)
                        {
                            Task? flushTask = null;
                            flushTask = Task.Run(() =>
                            {
                                try { FlushDeferredRedos(); }
                                finally
                                {
                                    bool idle;
                                    lock (postProcessGate)
                                    {
                                        postProcessTasks.Remove(flushTask!);
                                        idle = postProcessTasks.Count == 0;
                                    }
                                    if (idle) StateChanged?.Invoke();
                                }
                            });
                            postProcessTasks.Add(flushTask);
                        }
                    }
                }
                emitted = true;
            }
        }
        finally
        {
            lock (lifecycleGate) stopping = 0;
            if (sentinelTask != null)
            {
                lock (postProcessGate) postProcessTasks.Remove(sentinelTask);
                stopSentinel!.TrySetResult();
            }
        }
        if (recordingError != null) Error?.Invoke(recordingError);
        if (emitted)
        {
            SubtitleChanged?.Invoke(new Subtitle("", "", false));
            StateChanged?.Invoke();
            EndPending?.Invoke(null);
            if (savedSessionId != null) MeetingEnded?.Invoke(savedSessionId);
        }
    }

    private string? ArchiveTakeAudio(string id, string?[] audio, bool wasResumedTake)
    {
        if (wasResumedTake)
        {
            var folder = store.SessionFolder(id);
            var existingWav = Path.Combine(folder, "audio.wav");
            if (File.Exists(existingWav) && new FileInfo(existingWav).Length > 44)
            {
                var tempMix = Path.Combine(folder, $"audio.resume-mix-{Guid.NewGuid():N}.tmp.wav");
                var tempCombined = Path.Combine(folder, $"audio.resume-all-{Guid.NewGuid():N}.tmp.wav");
                try
                {
                    if (AudioArchive.MixWavsToMonoPcm16(audio, tempMix))
                    {
                        File.Copy(existingWav, tempCombined, overwrite: true);
                        Pcm16WavWriter.TryRepairHeader(tempCombined);
                        if (AudioArchive.AppendWavSamples(tempCombined, tempMix))
                            return ArchiveAudio!(id, [tempCombined, null]);
                    }
                }
                finally
                {
                    try { if (File.Exists(tempMix)) File.Delete(tempMix); } catch { }
                    try { if (File.Exists(tempCombined)) File.Delete(tempCombined); } catch { }
                }
            }
        }
        return ArchiveAudio!(id, audio);
    }

    // MARK: The recording for the after-meeting check

    private void StartRecording(string id, bool resuming = false)
    {
        var wantRedo = Redo != null && settings.RedoSpeakers && settings.SpeakerVoices;
        var wantKeep = settings.KeepAudio && ArchiveAudio != null;
        if (!wantRedo && !wantKeep) return;
        try
        {
            Directory.CreateDirectory(Paths.Recordings);
            var prefix = resuming ? $"{id}.take-{Guid.NewGuid().ToString("N")[..8]}" : id;
            lock (recordingGate)
                for (var ch = 0; ch < 2; ch++)
                {
                    recordingPath[ch] = Path.Combine(Paths.Recordings, prefix + (ch == 0 ? ".wav" : "-mic.wav"));
                    recording[ch] = new Pcm16WavWriter(recordingPath[ch]!, Recognizer.SampleRate);
                }
        }
        catch (Exception e)
        {
            Log.Debug($"meeting: can't keep the recording {e.Message}");
            lock (recordingGate) for (var ch = 0; ch < 2; ch++) { recording[ch]?.Dispose(); recording[ch] = null; }
        }
    }

    internal void Record(int channel, float[] chunk)
    {
        string? error = null;
        lock (recordingGate)
        {
            if (channel is < 0 or > 1 || recording[channel] is not { } writer) return;
            try { writer.Write(chunk); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                Log.Debug($"meeting: recording write failed ch={channel} ({ex.GetType().Name})");
                recording[channel] = null;
                try { writer.Dispose(); } catch (Exception) { }
                if (!recordingErrorNotified)
                {
                    recordingErrorNotified = true;
                    error = Flora.Localization.L.T("录音中断，请检查麦克风和存储空间。");
                }
            }
        }
        if (error != null) Error?.Invoke(error);
    }

    /// Closes the recordings; per channel its path, or null when none was kept (or nothing was heard
    /// there: an empty microphone file is deleted at once).
    private (string?[] Paths, string? Error) StopRecording()
    {
        ResetAudioLevels();
        string? error = null;
        lock (recordingGate)
        {
            var paths = new string?[2];
            for (var ch = 0; ch < 2; ch++)
            {
                if (recording[ch] is not { } writer)
                {
                    if (recordingPath[ch] is { } partial && File.Exists(partial) && new FileInfo(partial).Length > 44)
                    {
                        if (Pcm16WavWriter.TryRepairHeader(partial) && (KeepLocalWav || settings.KeepAudio))
                            paths[ch] = partial;
                        else if (!KeepLocalWav)
                            try { File.Delete(partial); } catch { }
                    }
                    continue;
                }
                var empty = writer.DataBytes == 0;
                try { writer.Dispose(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    Log.Debug($"meeting: recording close failed ch={ch} ({ex.GetType().Name})");
                    if (!recordingErrorNotified)
                    {
                        recordingErrorNotified = true;
                        error = Flora.Localization.L.T("录音中断，请检查麦克风和存储空间。");
                    }
                }
                recording[ch] = null;
                if (empty) { try { File.Delete(recordingPath[ch]!); } catch { } }
                else paths[ch] = recordingPath[ch];
            }
            return (paths, error);
        }
    }

    private void FlushDeferredRedos()
    {
        while (!IsListening)
        {
            (string Id, string?[] Paths, List<TranscriptLine> Lines, double AudioOffset) next;
            lock (postProcessGate)
            {
                if (deferredRedos.Count == 0) return;
                next = deferredRedos.Dequeue();
            }
            RedoSpeakers(next.Id, next.Paths, next.Lines, next.AudioOffset);
        }
    }

    /// Who said what, checked again over the whole meeting, each channel against its own
    /// recording (so my words are never re-heard as the video's); then the recordings are deleted.
    private void RedoSpeakers(string id, string?[] paths, List<TranscriptLine> endedLines, double audioOffset = 0)
    {
        if (IsListening)
        {
            lock (postProcessGate) deferredRedos.Enqueue((id, paths, endedLines, audioOffset));
            Log.Debug($"redo: deferred {id} until current meeting ends");
            return;
        }
        if (!RedoGate.Wait(0))
        {
            if (IsListening)
            {
                lock (postProcessGate) deferredRedos.Enqueue((id, paths, endedLines, audioOffset));
                return;
            }
            RedoGate.Wait();
        }
        var thread = Thread.CurrentThread;
        var priority = thread.Priority;
        var deferred = false;
        try
        {
            // Background work: whatever the user does meanwhile comes first.
            thread.Priority = ThreadPriority.BelowNormal;
            for (var ch = 0; ch < paths.Length; ch++)
            {
                if (paths[ch] is not { } path) continue;
                if (IsListening)
                {
                    var remainingPaths = paths.Select((p, idx) => idx >= ch ? p : null).ToArray();
                    lock (postProcessGate) deferredRedos.Enqueue((id, remainingPaths, endedLines, audioOffset));
                    deferred = true;
                    Log.Debug($"redo: paused and released gate for {id} ch={ch} while a new meeting is heard");
                    break;
                }
                RedoSpeakers(id, path, endedLines.Where(l => l.ViaMicrophone == (ch == 1)).ToList(), audioOffset);
            }
        }
        finally
        {
            thread.Priority = priority;
            RedoGate.Release();
            if (deferred) Log.Debug($"redo: gate released for deferred {id}");
        }
    }

    internal static bool CanApplyRedo(Session session, TranscriptLine current, TranscriptLine before) =>
        current.Speaker == "them" && !current.ManualSpeaker && !current.ManualText && current.Id == before.Id &&
        current.Voice == before.Voice && current.Speaker == before.Speaker &&
        current.Src == before.Src && current.Dst == before.Dst && current.T == before.T && current.End == before.End &&
        (current.Voice == null || session.VoiceNames?.ContainsKey(current.Voice.Value.ToString()) != true);

    // Redo plans number new clusters relative to ONE channel. Map them at commit time
    // under the store lock so neither a second channel nor a recent manual edit can collide.
    internal static (int Relabelled, int Split) ApplyRedo(Session s,
        Dictionary<string, TranscriptLine> originals, MeetingRedo.Plan plan,
        Func<string, string> translateTo, List<string> added)
    {
        var known = originals.Values.Where(l => l.Voice != null).Select(l => l.Voice!.Value).ToHashSet();
        var assigned = new Dictionary<int, int>();
        int next = SpeakerLabels.NextVoiceId(s);
        int? Resolve(int? voice)
        {
            if (voice is not { } v || known.Contains(v)) return voice;
            if (!assigned.TryGetValue(v, out var target)) assigned[v] = target = next++;
            return target;
        }

        int relabelled = 0, split = 0;
        var rebuilt = new List<TranscriptLine>();
        foreach (var l in s.Lines)
        {
            if (!plan.Lines.TryGetValue(l.Id, out var pieces) || pieces.Count == 0 ||
                !originals.TryGetValue(l.Id, out var before) || !CanApplyRedo(s, l, before))
            {
                rebuilt.Add(l);
                continue;
            }
            if (pieces.Count == 1)
            {
                var target = Resolve(pieces[0].Voice);
                if (l.Voice != target) relabelled++;
                l.Voice = target;
                rebuilt.Add(l);
                continue;
            }
            split++;
            // The line held two people: one line each, translated again.
            for (var k = 0; k < pieces.Count; k++)
            {
                var p = pieces[k];
                var line = k == 0 ? l : new TranscriptLine { Id = Guid.NewGuid().ToString("N")[..12], Speaker = "them", ViaMicrophone = l.ViaMicrophone };
                line.T = p.Start;
                line.End = p.End;
                line.Src = p.Text;
                line.SrcLang = p.Lang;
                line.DstLang = translateTo(p.Lang);
                line.Dst = null;
                line.Voice = Resolve(p.Voice);
                rebuilt.Add(line);
                added.Add(line.Id);
            }
        }
        if (split > 0) s.Lines = rebuilt.OrderBy(line => line.T).ToList();
        return (relabelled, split);
    }

    private void RedoSpeakers(string id, string path, List<TranscriptLine> lines, double audioOffset)
    {
        var interrupted = false;
        try
        {
            if (store.Get(id) == null || Redo == null || lines.Count(l => l.Speaker == "them") < 4) return;
            using var recording = new RecordingReader(path);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var said = watch.Elapsed;
            void Step(int done, int total)
            {
                // Never hold RedoGate or RecordingReader while waiting for a new meeting; abort cleanly so the caller re-queues.
                if (IsListening)
                {
                    interrupted = true;
                    throw new OperationCanceledException("Meeting started during redo.");
                }
                if (watch.Elapsed - said < TimeSpan.FromSeconds(60)) return;
                said = watch.Elapsed;
                Log.Debug($"redo: {done}/{total} steps, {watch.Elapsed.TotalSeconds:F0} s");
            }
            var originals = lines.ToDictionary(l => l.Id);
            MeetingRedo.Plan? plan;
            Func<double, double, float[]> slice = audioOffset > 0
                ? (from, to) => recording.Slice(from - audioOffset, to - audioOffset)
                : recording.Slice;
            try
            {
                plan = Redo(slice, lines, Step);
            }
            catch (OperationCanceledException) when (interrupted)
            {
                lock (postProcessGate) deferredRedos.Enqueue((id, [path], lines, audioOffset));
                Log.Debug($"redo: yielded {id} cleanly without holding gate/file handle");
                return;
            }
            Log.Debug($"redo: {recording.Seconds:F0} s checked in {watch.ElapsedMilliseconds} ms" +
                      $", {plan?.Relabelled ?? 0} relabelled, {plan?.Split ?? 0} split");
            if (plan == null || plan.Lines.Count == 0) return;
            var added = new List<string>();
            (int Relabelled, int Split) applied = default;
            store.Mutate(id, s => applied = ApplyRedo(s, originals, plan, TargetFor, added));
            if (applied == default) return;
            if (settings.TranslationOn) foreach (var lineId in added) TranslateLine(id, lineId);
            namer?.Guess(id, force: true);
            notes.CompleteAutomatically(id);
            Redone?.Invoke(id, applied.Relabelled, applied.Split);
        }
        catch (Exception e)
        {
            Log.Debug($"redo: failed {e.Message}");
        }
        finally
        {
            if (!KeepLocalWav && !interrupted) try { File.Delete(path); } catch { }
        }
    }

    private MeetingEndWatch.Config EndConfig() => new()
    {
        FollowApps = settings.FollowMeetingApps,
        Silence = settings.SilenceEnd,
        SilenceAfter = TimeSpan.FromMinutes(Math.Max(1, settings.SilenceMinutes)),
    };

    /// Translation was switched on mid-meeting: translate the last few lines of the other side, so
    /// what is on screen reads in both languages at once.
    public void TranslationResumed()
    {
        if (SessionId is not { } id) return;
        foreach (var l in store.LinesOf(id).Where(l => l.Speaker == "them" && l.Dst == null).TakeLast(6))
        {
            // The target may have changed since the line was heard.
            var lineId = l.Id;
            var target = TargetFor(l.SrcLang);
            store.PatchLine(id, lineId, _ => new SessionStore.WalLinePatch(DstLang: target));
            TranslateLine(id, lineId);
        }
    }

    /// Pauses or resumes the active meeting without ending the session.
    public void SetPaused(bool paused)
    {
        string? id;
        var clearEndPending = false;
        lock (lifecycleGate)
        {
            if (!IsListening || stopping != 0 || IsPaused == paused) return;
            id = SessionId;
            if (paused)
            {
                lock (gate)
                {
                    IsPaused = true;
                    pausedSinceUtc = DateTime.UtcNow;
                    Array.Clear(lastThemId);
                    Array.Clear(introPrint);
                    partial = partialTranslation = partialTranslatedFrom = frozenSrc = frozenDst = "";
                    lastDraftSent = "";
                    partialEpoch++;
                }
                listen.SetPaused(true); ResetAudioLevels();
                clearEndPending = true;
                Log.Debug($"meeting: paused {id}");
            }
            else
            {
                lock (gate)
                {
                    if (pausedSinceUtc.HasValue)
                    {
                        var delta = DateTime.UtcNow - pausedSinceUtc.Value;
                        if (delta > TimeSpan.Zero) totalPausedDuration += delta;
                    }
                    pausedSinceUtc = null;
                    IsPaused = false;
                }
                endWatch?.Heard(DateTime.Now);
                listen.SetPaused(false);
                Log.Debug($"meeting: resumed {id}");
            }
        }
        if (clearEndPending) EndPending?.Invoke(null);
        Render();
        StateChanged?.Invoke();
    }

    public void TogglePaused() => SetPaused(!IsPaused);

    /// "继续记录": the end prompt was dismissed.
    public void KeepGoing()
    {
        endWatch?.KeepGoing(DateTime.Now);
        EndPending?.Invoke(null);
    }

    internal void TickEnd()
    {
        if (Interlocked.Exchange(ref endTickInFlight, 1) != 0) return;
        try
        {
            var w = endWatch;
            var id = SessionId;
            if (w == null || id == null || IsPaused) return;
            var said = store.GetLineCount(id) > 0;
            var calls = (ActiveMeetingApps ?? DefaultMeetingApps)();
            var (reason, before, after) = w.TickWithTransition(DateTime.Now, calls, said, EndConfig());
            if (reason != null)
            {
                Log.Debug($"meeting: ended by itself ({reason.GetType().Name})");
                Stop(reason is MeetingEndWatch.Reason.AppLeft ? DateTime.Now.AddSeconds(-30) : null);
                return;
            }
            if (!Equals(before, after)) EndPending?.Invoke(after);
        }
        catch (Exception ex)
        {
            Log.Debug($"meeting: end watch tick failed ({ex.GetType().Name})");
        }
        finally
        {
            Volatile.Write(ref endTickInFlight, 0);
        }
    }

    // MARK: Listening

    internal void OnPartial(string text, string lang)
    {
        int epoch;
        string shown;
        lock (gate)
        {
            partial = shown = HeardText.Stitch(partial, text);
            partialLang = lang;
            if (text.Length == 0) partialTranslation = partialTranslatedFrom = frozenSrc = frozenDst = "";
            epoch = partialEpoch;
        }
        if (text.Length > 0) endWatch?.Heard(DateTime.Now);
        Render();
        TranslateDraft(shown, lang, epoch);
    }

    private void TranslateDraft(string text, string lang, int epoch)
    {
        if (!settings.TranslationOn || text.Length < 2 || translator.MachineResting) return;
        var target = TargetFor(lang);
        if (Languages.SameLanguage(lang, target)) return;
        string keptSrc, keptDst, ended, going, nextSrc;
        lock (gate)
        {
            // One draft at a time, at most one a second: the free endpoint blocks eager clients.
            if (draftInFlight || text == lastDraftSent || DateTime.Now - lastDraftAt < DraftMinInterval) return;
            // Where the kept pieces end in the text now (its punctuation, a word or two, may have been
            // redone). Lost: what is on screen stays, and the line's end fills in the rest.
            var at = frozenSrc.Length == 0 ? 0 : StableDraft.After(frozenSrc, text);
            if (at < 0) return;
            keptSrc = frozenSrc;
            keptDst = frozenDst;
            var rest = text[at..];
            var cut = StableDraft.EndedUpTo(rest);
            ended = rest[..cut];
            going = rest[cut..];
            nextSrc = text[..(at + cut)];
            // Pieces that ended are translated once and kept; the piece being said is translated as it
            // goes, so the translation keeps up with the speaker (only its own words may still change).
            if (!rest.Any(char.IsLetterOrDigit)) return;
            draftInFlight = true;
            lastDraftSent = text;
            lastDraftAt = DateTime.Now;
        }
        _ = Task.Run(async () =>
        {
            string? endedOut = null;
            string? goingOut = null;
            var succeeded = false;
            var again = false;
            string nextPartial = "", nextLang = "";
            try
            {
                // Pieces that just ended and the one being said run concurrently under an independent
                // 2.5 s deadline so a stalling free endpoint never blocks live draft subtitles for 8 s.
                using var cts = new CancellationTokenSource(DraftTimeout);
                var endedTask = ended.Any(char.IsLetterOrDigit)
                    ? translator.Translate(ended, lang, target, TranslationService.Kind.Draft, ct: cts.Token)
                    : Task.FromResult<string?>("");
                var goingTask = going.Any(char.IsLetterOrDigit)
                    ? translator.Translate(going, lang, target, TranslationService.Kind.Draft, ct: cts.Token)
                    : Task.FromResult<string?>("");
                await Task.WhenAll(endedTask, goingTask).ConfigureAwait(false);
                endedOut = await endedTask.ConfigureAwait(false);
                goingOut = endedOut != null ? await goingTask.ConfigureAwait(false) : null;
                succeeded = true;
            }
            catch (OperationCanceledException)
            {
                Log.Debug("translate: draft timed out");
            }
            catch (Exception ex)
            {
                Log.Debug($"translate: draft failed ({ex.GetType().Name})");
            }
            finally
            {
                lock (gate)
                {
                    draftInFlight = false;
                    if (!succeeded && lastDraftSent == text) lastDraftSent = "";
                    if (succeeded && endedOut != null && epoch == partialEpoch && partial.Length > 0 && frozenSrc == keptSrc)
                    {
                        frozenSrc = nextSrc;
                        frozenDst = StableDraft.Join(keptDst, endedOut, target);
                        partialTranslation = StableDraft.Join(frozenDst, goingOut ?? "", target);
                        partialTranslatedFrom = goingOut != null ? text : frozenSrc;
                    }
                    // The line grew while this one was out: translate what is there now.
                    // Do not immediately spin-retry the exact same text that just failed or timed out.
                    again = partial.Length > 0 && partial != text && partial != lastDraftSent && epoch == partialEpoch;
                    nextPartial = partial;
                    nextLang = partialLang;
                }
            }
            if (succeeded)
            {
                try { Render(); }
                catch (Exception ex) { Log.Debug($"translate: draft render failed ({ex.GetType().Name})"); }
            }
            if (again) TranslateDraft(nextPartial, nextLang, epoch);
        });
    }

    internal void OnFinal(HeardSegment seg)
    {
        lock (finalGate) OnFinalOne(seg);
    }

    private void OnFinalOne(HeardSegment seg)
    {
        var id = SessionId;
        if (id == null) return;
        endWatch?.Heard(DateTime.Now);
        // Never store "auto" (returned by multilingual Whisper on pure Latin text) as TheirLanguage,
        // or speak-back's auto target would try to find a non-existent "auto" TTS voice (Issue #19).
        if (!string.IsNullOrWhiteSpace(seg.Lang) && !seg.Lang.Equals("auto", StringComparison.OrdinalIgnoreCase))
            TheirLanguage = seg.Lang;
        var target = TargetFor(seg.Lang);
        // Two voices never share a line: hear whose this is first (tens of milliseconds). A line with
        // hardly a letter (a breath, a click) gets no voiceprint.
        float[]? measurement = null;
        int? voice = settings.SpeakerVoices && speakers != null && seg.Samples != null && seg.Text.Count(char.IsLetter) >= 2
            ? speakers.Voice(seg.Samples, store, id, out measurement) : null;
        // Seconds since the meeting started, from the audio clock (plus resume offset when continuing an ended meeting).
        var t = timeOffsetSeconds + seg.Start;
        var segEnd = timeOffsetSeconds + seg.End;
        var ch = Math.Clamp(seg.Channel, 0, 1);
        string draft, draftFrom, endedSrc, endedDst;
        string? prevId;
        bool prevCut;
        double gap;
        float[]? prevIntro;
        lock (gate)
        {
            draft = partialTranslation;
            draftFrom = partialTranslatedFrom;
            endedSrc = frozenSrc;
            endedDst = frozenDst;
            partial = "";
            partialTranslation = partialTranslatedFrom = frozenSrc = frozenDst = "";
            lastDraftSent = "";
            partialEpoch++;
            // A piece joins only the line before it on its own channel: the PC and the microphone
            // are two people, never one line.
            prevId = lastThemId[ch];
            prevCut = lastCut[ch];
            gap = t - lastEnd[ch];
            prevIntro = introPrint[ch];
        }
        string lineId = "";
        bool joined = false;
        string? joinedBeforeDst = null;
        float[]? nextIntro = null;
        var mutated = store.MutateLiveLineWithWal(id, s =>
        {
            var prev = prevId == null ? null : s.Lines.FirstOrDefault(l => l.Id == prevId);
            var continuation = prev is { ManualSpeaker: false, ManualText: false, Speaker: "them" } && !seg.NewSpeaker &&
                prev.SrcLang == seg.Lang && (voice == null || prev.Voice == null || voice == prev.Voice);
            var repaired = continuation ? HeardText.JoinIntro(prev!, seg.Text, voice, gap, prevIntro, measurement) : null;
            joined = repaired != null || continuation && HeardText.Continues(prev!.Src, seg.Text, gap, prevCut);
            nextIntro = !joined && voice == null && HeardText.IntroCandidate(seg.Text) ? measurement : null;
            if (joined)
            {
                lineId = prev!.Id;
                joinedBeforeDst = prev.Dst;
                var text = repaired ?? HeardText.Join(prev.Src, seg.Text, stripEllipsis: prevCut);
                // A short opening can have no usable print. Keep the first voice identified
                // by the continuation instead of dropping it when the text is joined.
                if (prev.Speaker == "them" && !prev.ManualSpeaker) prev.Voice ??= voice;
                prev.Src = text;
                prev.End = Math.Round(segEnd, 2);
                prev.Fixes = LineFix.Merge(prev.Fixes, seg.Fixes);
                return SessionStore.WalEntry.ForPatch(prev.Id, new SessionStore.WalLinePatch(
                    Src: prev.Src,
                    End: prev.End,
                    Voice: prev.Voice,
                    Fixes: prev.Fixes));
            }
            else
            {
                lineId = Guid.NewGuid().ToString("N")[..12];
                var line = new TranscriptLine
                {
                    Id = lineId, T = Math.Round(t, 2), End = Math.Round(segEnd, 2), Speaker = "them",
                    ViaMicrophone = ch == 1,
                    Src = seg.Text, SrcLang = seg.Lang, DstLang = target, Voice = voice, Fixes = seg.Fixes?.ToList(),
                };
                // Two channels hand lines over out of order: keep the transcript in time order.
                var at = s.Lines.Count;
                while (at > 0 && s.Lines[at - 1].T > line.T) at--;
                s.Lines.Insert(at, line);
                return SessionStore.WalEntry.ForUpsert(line);
            }
        });
        if (!mutated) return;
        string? missing = null;
        string? expect = null;
        var needsTranslation = settings.TranslationOn && !Languages.SameLanguage(seg.Lang, target);
        lock (gate)
        {
            if (SessionId == id)
            {
                currentTakeLineIds.Add(lineId);
                if (!IsPaused)
                {
                    introPrint[ch] = nextIntro;
                    lastCut[ch] = seg.Cut;
                    lastEnd[ch] = segEnd;
                    if (!joined) lastThemId[ch] = lineId;
                }
            }
            lastShownId = lineId;
            if (!needsTranslation)
            {
                // Finalized line needs no translation (same language as target): never keep a stale
                // draft translation from a misdetected partial (e.g. "hat" -> "帽子" over a Chinese line).
                standIns.Remove(lineId);
                settled.Remove(lineId);
            }
            else
            {
                // What the draft lacks of the line, null when the recognizer heard it again differently.
                bool Within(string from) => from.Length > 0 && StableDraft.Letters(from) <= StableDraft.Letters(seg.Text) + StableDraft.MaxDrift;
                var rest = draft.Length > 0 && Within(draftFrom) ? StableDraft.Rest(draftFrom, seg.Text) ?? StableDraft.RestLoosely(draftFrom, seg.Text) : null;
                // The sentence being said came out differently once finished: keep the sentences that had
                // ended, and translate the rest of the line after them.
                if (rest == null && endedDst.Length > 0 && Within(endedSrc) && (StableDraft.Rest(endedSrc, seg.Text) ?? StableDraft.RestLoosely(endedSrc, seg.Text)) is { } afterEnded)
                {
                    draft = endedDst;
                    rest = afterEnded;
                }
                if (rest != null)
                {
                    // A piece joined on: the line's translation as on screen plus the draft of the piece.
                    // The earlier part must have words on screen that stay (kept, or its own translation).
                    var before = joined ? standIns.GetValueOrDefault(lineId) ?? joinedBeforeDst : null;
                    var stays = !joined || (before is { Length: > 0 } && (settled.Contains(lineId) || !standIns.ContainsKey(lineId)));
                    expect = StableDraft.Join(before ?? "", draft, target);
                    SetStandInLocked(lineId, expect);
                    if (stays)
                    {
                        settled.Add(lineId);
                        if (rest.Length > 0) missing = rest;
                    }
                    else settled.Remove(lineId);
                }
                else
                {
                    // No draft to keep: the line's own translation shows when it comes.
                    if (draft.Length > 0 && Within(draftFrom))
                    {
                        var before = joined ? standIns.GetValueOrDefault(lineId) ?? joinedBeforeDst : null;
                        SetStandInLocked(lineId, StableDraft.Join(before ?? "", draft, target));
                    }
                    settled.Remove(lineId);
                }
            }
        }
        LineChanged?.Invoke(lineId);
        Render();
        if (voice is { } v && speakers?.CentroidOf(v) is { } centroid)
            UpdateVoiceProfile(id, v, centroid);
        var deferForRefine = !settings.UseRemoteAsr && settings.RefineWithRemoteAsr && RefineLine is not null
            && seg.Samples is { Length: >= 4800 };
        if (missing != null) _ = AddMissing(id, lineId, missing, seg.Lang, target, expect!);
        TranslateLine(id, lineId, delayForRefine: deferForRefine);
        if (CheckLine is { } check) _ = Check(check, id, lineId, seg.Text);
        if (deferForRefine && RefineLine is { } refine)
            QueueRefine(refine, id, lineId, seg.Text, seg.Samples!, voice != null);
        // Trigger early name extraction when a cue keyword appears, else check every 20 lines.
        namer?.OnLine(id, seg.Text, voice != null);
    }

    private void UpdateVoiceProfile(string sessionId, int voice, float[] centroid)
    {
        int count;
        lock (gate)
        {
            voiceSampleCounts.TryGetValue(voice, out count);
            count++;
            voiceSampleCounts[voice] = count;
        }
        // Persist updated voiceprint centroid at powers of two so post-meeting enrollment has a clean centroid without disk churn.
        if ((count & (count - 1)) == 0)
            store.SetVoiceVector(sessionId, voice, centroid);

        if (voiceLibrary == null || voiceLibrary.Count == 0) return;
        // Require at least 2 utterances for stable recognition against the global voiceprint library.
        if (count < 2) return;
        if (store.HasVoiceNameOrGuess(sessionId, voice)) return;
        if (voiceLibrary.Match(centroid) is not { } hit) return;

        var snap = store.SnapshotNotesMetadata(sessionId);
        if (snap == null) return;
        // Avoid assigning the same person to two distinct voices automatically.
        var taken = (snap.VoiceNames?.Values ?? Enumerable.Empty<string>())
            .Concat(snap.VoiceGuesses?.Values.Select(g => g.Name) ?? Enumerable.Empty<string>())
            .Any(n => string.Equals(n, hit.Name, StringComparison.CurrentCultureIgnoreCase));
        if (taken) return;

        store.SetVoiceGuess(sessionId, voice, new VoiceGuess(hit.Name, "声纹库自动识别"));
        Log.Debug($"voices: auto-matched voice {voice} from global library");
        LineChanged?.Invoke("");
    }

    /// Asks the AI check about a piece just heard; its corrections go into the line (wherever the
    /// misheard words still are), marked like the glossary's own, and the line is translated again.
    private async Task Check(Func<string, Task<List<LineFix>?>> check, string sessionId, string lineId, string heard)
    {
        try
        {
            if (await check(heard) is not { Count: > 0 } fixes) return;
            var changed = store.PatchLine(sessionId, lineId, line =>
            {
                if (line.ManualText) return null;
                var nextSrc = line.Src;
                var nextFixes = line.Fixes;
                var modified = false;
                foreach (var f in fixes)
                {
                    if (!nextSrc.Contains(f.From)) continue;
                    nextSrc = nextSrc.Replace(f.From, f.To);
                    nextFixes = LineFix.Merge(nextFixes, [f]);
                    modified = true;
                }
                return modified ? new SessionStore.WalLinePatch(Src: nextSrc, Fixes: nextFixes) : null;
            });
            if (!changed) return;
            // Corrected words: the draft on screen says the old ones, the new translation must show.
            lock (gate) settled.Remove(lineId);
            Log.Debug($"glossary: the AI check corrected {fixes.Count} word(s) in a line");
            LineChanged?.Invoke(lineId);
            Render();
            TranslateLine(sessionId, lineId);
        }
        catch (Exception e) { Log.Debug($"glossary: AI check failed {e.Message}"); }
    }

    private void QueueRefine(Func<float[], CancellationToken, Task<Recognized?>> refine, string sessionId, string lineId,
        string localSegmentText, float[] samples, bool hasVoice)
    {
        // Cap queued audio segments so a slow network can never accumulate unbounded PCM buffers.
        if (Interlocked.Increment(ref refinePending) > MaxRefinePending)
        {
            Interlocked.Decrement(ref refinePending);
            Log.Debug("remote-asr: refine queue full, skipping segment");
            return;
        }
        var sessionToken = GetSessionToken(sessionId);
        _ = Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                await refineSlots.WaitAsync(sessionToken).ConfigureAwait(false);
                acquired = true;
                var refined = await refine(samples, sessionToken).ConfigureAwait(false);
                if (refined == null || string.IsNullOrWhiteSpace(refined.Text)) return;

                var cleanRefined = refined.Text.Trim();
                var cleanLocal = localSegmentText.Trim();
                if (cleanRefined.Length == 0 || string.Equals(cleanRefined, cleanLocal, StringComparison.Ordinal))
                    return;

                var refinedFixes = LineFix.Kept(refined.Fixes, cleanRefined);
                var langChanged = false;
                string? updatedSrc = null;
                var changed = store.PatchLine(sessionId, lineId, line =>
                {
                    if (line.ManualText) return null;
                    string nextSrc;
                    List<LineFix>? nextFixes;
                    bool clearFixes = false;
                    if (string.Equals(line.Src.Trim(), cleanLocal, StringComparison.Ordinal))
                    {
                        nextSrc = cleanRefined;
                        nextFixes = refinedFixes;
                        clearFixes = refinedFixes == null;
                    }
                    else
                    {
                        var idx = line.Src.IndexOf(localSegmentText, StringComparison.Ordinal);
                        if (idx < 0) idx = line.Src.IndexOf(cleanLocal, StringComparison.Ordinal);
                        if (idx < 0) return null;
                        var replaceLen = line.Src.IndexOf(localSegmentText, StringComparison.Ordinal) >= 0
                            ? localSegmentText.Length
                            : cleanLocal.Length;
                        nextSrc = string.Concat(line.Src.AsSpan(0, idx), cleanRefined, line.Src.AsSpan(idx + replaceLen));
                        nextFixes = LineFix.Merge(line.Fixes, refinedFixes);
                        clearFixes = nextFixes == null;
                    }
                    if (string.Equals(line.Src, nextSrc, StringComparison.Ordinal)) return null;
                    updatedSrc = nextSrc;
                    string? nextSrcLang = null;
                    string? nextDstLang = null;
                    var effectiveSrcLang = line.SrcLang;
                    var effectiveDstLang = line.DstLang;
                    if (!string.IsNullOrWhiteSpace(refined.Lang)
                        && !refined.Lang.Equals("auto", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(line.SrcLang, refined.Lang, StringComparison.OrdinalIgnoreCase))
                    {
                        nextSrcLang = effectiveSrcLang = refined.Lang;
                        nextDstLang = effectiveDstLang = TargetFor(refined.Lang);
                        langChanged = true;
                    }
                    var clearDst = Languages.SameLanguage(effectiveSrcLang, effectiveDstLang);
                    return new SessionStore.WalLinePatch(
                        Src: nextSrc,
                        ClearDst: clearDst,
                        SrcLang: nextSrcLang,
                        DstLang: nextDstLang,
                        Fixes: nextFixes,
                        ClearFixes: clearFixes);
                });

                if (!changed) return;
                lock (gate)
                {
                    settled.Remove(lineId);
                    standIns.Remove(lineId);
                }
                if (SessionId != sessionId) store.SaveNow(sessionId);
                Log.Debug($"remote-asr: refined line {lineId}{(langChanged ? " (lang updated)" : "")}");
                LineChanged?.Invoke(lineId);
                Render();
                TranslateLine(sessionId, lineId);
                if (!string.IsNullOrEmpty(updatedSrc)) namer?.OnLine(sessionId, updatedSrc, hasVoice);
            }
            catch (Exception ex)
            {
                Log.Debug($"remote-asr: background refine failed ({ex.GetType().Name})");
            }
            finally
            {
                if (acquired) refineSlots.Release();
                Interlocked.Decrement(ref refinePending);
            }
        });
    }

    /// The words the draft lacked when the line ended, translated and added after what is on screen.
    /// Failing, the line's own translation shows instead when it comes.
    private async Task AddMissing(string sessionId, string lineId, string missing, string lang, string target, string expect)
    {
        var outText = await translator.Translate(missing, lang, target, TranslationService.Kind.Draft);
        var checkRemoveStandIn = false;
        lock (gate)
        {
            if (!standIns.TryGetValue(lineId, out var now) || now != expect || !settled.Contains(lineId)) return;
            if (outText != null) SetStandInLocked(lineId, StableDraft.Join(now, outText, target));
            else
            {
                settled.Remove(lineId);
                checkRemoveStandIn = true;
            }
        }
        if (checkRemoveStandIn && store.TryGetLine(sessionId, lineId)?.Dst != null)
        {
            lock (gate)
            {
                if (!settled.Contains(lineId) && standIns.GetValueOrDefault(lineId) == expect)
                    standIns.Remove(lineId);
            }
        }
        LineChanged?.Invoke(lineId);
        Render();
    }

    /// The translation of a line as the live views show it while the meeting runs: what was on screen
    /// (the draft, grown), not the line's own translation that came later in other words. Null: the
    /// line's own.
    public string? Shown(string lineId)
    {
        lock (gate) return standIns.GetValueOrDefault(lineId);
    }

    internal void TranslateLine(string sessionId, string lineId, int attempt = 0, bool delayForRefine = false)
    {
        var line = store.TryGetLine(sessionId, lineId);
        if (line == null || line.ManualText || !settings.TranslationOn) return;
        var src = line.Src;
        var srcLang = line.SrcLang;
        var dstLang = line.DstLang;
        if (Languages.SameLanguage(srcLang, dstLang)) return;
        string? shown;
        lock (gate) shown = standIns.GetValueOrDefault(lineId);
        var sessionToken = GetSessionToken(sessionId);
        var delayToken = delayForRefine ? GetRefineDelayToken(sessionId) : CancellationToken.None;
        _ = Task.Run(async () =>
        {
            try
            {
                if (delayForRefine && attempt == 0)
                {
                    try { await Task.Delay(550, delayToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    if (sessionToken.IsCancellationRequested) return;
                    var latestAfterWait = store.TryGetLine(sessionId, lineId);
                    if (latestAfterWait == null || latestAfterWait.ManualText || latestAfterWait.Src != src)
                        return;
                }
                if (sessionToken.IsCancellationRequested) return;
                var outText = await translator.Translate(src, srcLang, dstLang, TranslationService.Kind.Sentence, shown);
                if (outText == null)
                {
                    // No translator answered: try again later so the record ends up bilingual.
                    if (attempt < 3 && !sessionToken.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(20 * (attempt + 1)), sessionToken).ConfigureAwait(false);
                        var latest = store.TryGetLine(sessionId, lineId);
                        if (latest != null && !latest.ManualText && latest.Dst == null && latest.Src == src
                            && latest.SrcLang == srcLang && latest.DstLang == dstLang)
                            TranslateLine(sessionId, lineId, attempt + 1);
                    }
                    return;
                }
                // Quick check before mutating so deleted/edited lines don't trigger dirty/Changed.
                var beforeWrite = store.TryGetLine(sessionId, lineId);
                if (beforeWrite == null || beforeWrite.ManualText || beforeWrite.Src != src || beforeWrite.DstLang != dstLang)
                    return;
                var updated = store.PatchLine(sessionId, lineId, current =>
                {
                    if (current.ManualText || current.Src != src || current.DstLang != dstLang) return null;
                    return new SessionStore.WalLinePatch(Dst: outText);
                });
                if (!updated) return;
                bool kept;
                lock (gate)
                {
                    kept = settled.Contains(lineId);
                    if (!kept) standIns.Remove(lineId);
                }
                LineChanged?.Invoke(lineId);
                if (!kept) Render();
            }
            catch (Exception ex)
            {
                Log.Debug($"translate: line failed ({ex.GetType().Name})");
            }
        });
    }

    /// A stray voice was folded into a main one: its lines (and a name given to it, if the main
    /// voice has none) move over, so the transcript shows one person where it showed two.
    private void Relabel(int from, int into)
    {
        if (SessionId is not { } id) return;
        store.MergeVoiceWal(id, from, into, checkProtected: true);
        LineChanged?.Invoke("");
    }

    /// The user said two voices are one person (gave them the same name). In the meeting being
    /// heard, what they say next goes to that one voice too.
    public void MergeVoices(string id, int from, int into)
    {
        if (from == into) return;
        if (id == SessionId) speakers?.Merge(from, into);
        store.MergeVoiceWal(id, from, into, checkProtected: false);
        Log.Debug($"speakers: voice {from} merged into {into} (same name)");
        LineChanged?.Invoke("");
    }

    /// Something I said into the room (speak-back), recorded as "me".
    public void AddMine(string src, string srcLang, string? dst, string dstLang)
    {
        var id = SessionId;
        if (id == null) return;
        var t = isResumedSession ? timeOffsetSeconds + listen.FedSeconds : ElapsedSeconds;
        var line = new TranscriptLine
        {
            Id = Guid.NewGuid().ToString("N")[..12], T = Math.Round(t, 2),
            Speaker = "me", Src = src, SrcLang = srcLang, Dst = dst, DstLang = dstLang,
        };
        store.UpsertLine(id, line);
        lock (gate) if (SessionId == id) currentTakeLineIds.Add(line.Id);
        endWatch?.Heard(DateTime.Now);
        LineChanged?.Invoke(line.Id);
    }

    /// The subtitle: two running streams, what was said and its translation — the last few lines
    /// heard plus the one being said. The subtitle window shows the end of each. The AI's translation
    /// of a line comes a second or so after the line: until then the translation stream keeps the
    /// lines before it rather than going blank, and the new translation is added on, not swapped in.
    internal void Render()
    {
        var id = SessionId;
        if (id == null) return;
        string? shownId;
        string p, pt, pl;
        lock (gate)
        {
            shownId = lastShownId;
            p = partial;
            pt = partialTranslation;
            pl = partialLang;
        }
        List<TranscriptLine> recent = [];
        if (shownId != null)
        {
            var lines = store.GetRecentLines(id, 3);
            recent = Recent(lines, shownId);
            if (lines.Count == 3 && recent.Count < 3)
            {
                // Expand slightly if interleaved "me" lines or out-of-order inserts pushed earlier
                // "them" lines (or shownId itself) outside the last 3 entries without a >10 s pause.
                var hitPause = false;
                if (recent.Count > 0)
                {
                    var firstId = recent[0].Id;
                    foreach (var l in lines)
                    {
                        if (l.Id == firstId) break;
                        if (l.Speaker == "them") { hitPause = true; break; }
                    }
                }
                if (!hitPause)
                    recent = Recent(store.GetRecentLines(id, 12), shownId);
            }
        }
        var last = recent.Count > 0 ? recent[^1] : null;
        var srcJoin = Languages.Joiner(pl.Length > 0 ? pl : last?.SrcLang ?? "en");
        var source = string.Join(srcJoin, recent.Select(l => l.Src).Append(p).Where(x => x.Length > 0));
        var tgtJoin = Languages.Joiner(TargetFor(pl.Length > 0 ? pl : last?.SrcLang));
        string translation;
        lock (gate)
            translation = string.Join(tgtJoin, recent.Select(l => standIns.GetValueOrDefault(l.Id) ?? l.Dst ?? "").Append(pt).Where(x => x.Length > 0));
        SubtitleChanged?.Invoke(new Subtitle(source, translation, p.Length > 0, last?.Id, p, pt));
    }


    /// The lines still on screen: the one last shown and up to two heard just before it, back to
    /// the first pause of more than ten seconds (after a pause the subtitle starts afresh).
    internal static List<TranscriptLine> Recent(IReadOnlyList<TranscriptLine> lines, string lastId)
    {
        var at = -1;
        for (var i = lines.Count - 1; i >= 0; i--)
            if (lines[i].Id == lastId) { at = i; break; }
        if (at < 0) return [];
        var recent = new List<TranscriptLine> { lines[at] };
        for (var i = at - 1; i >= 0 && recent.Count < 3; i--)
        {
            var l = lines[i];
            if (l.Speaker != "them") continue;
            var gap = recent[0].T - (l.End ?? l.T);
            if (gap > 10) break;
            recent.Insert(0, l);
        }
        return recent;
    }
}
