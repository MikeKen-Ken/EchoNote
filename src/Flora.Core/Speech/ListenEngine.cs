using Flora.Localization;
using System.Collections.Concurrent;
using System.Diagnostics;
using Flora.Audio;
using SherpaOnnx;

namespace Flora.Speech;

/// A finished stretch of speech. `Start`/`End`: seconds of audio since listening began. `Cut`: the
/// line was ended because it ran long, not at a pause, so the next one may carry it on.
/// `Samples`: the stretch's audio (16 kHz mono), for telling whose voice it is. `NewSpeaker`: it was
/// cut off the stretch before it because the voice changed there, so it never joins that line.
/// `Channel`: where it was heard (0: what the PC plays, 1: the microphone).
/// `Fixes`: what the user's glossary corrected in it (shown underlined in the transcript).
public sealed record HeardSegment(string Text, string Lang, double Start, double End, bool Cut, float[]? Samples = null,
    bool NewSpeaker = false, int Channel = 0, IReadOnlyList<LineFix>? Fixes = null);

/// Audio → Silero VAD → SenseVoice. A sentence ends at a pause (or after 12 s of unbroken speech);
/// while someone is talking, the speech so far is decoded again every ~0.6 s for the live (partial)
/// line. With `BothEnds`, what the PC plays and the microphone are heard as two channels, each
/// with its own VAD on its own thread, sharing the recognizer: two people talking at once (the far
/// side in the video, me in the room) are two lines, never one garbled one. Events fire on the
/// channels' threads.
public sealed class ListenEngine : IDisposable
{
    public event Action<string, string>? Partial;   // text, lang ("" clears)
    public event Action<HeardSegment>? Final;
    public event Action<string>? Failed;
    /// Every chunk heard, 16 kHz mono, per channel, on that channel's thread (for keeping the recording).
    public event Action<int, float[]>? Audio;
    internal event Action<int, float[]>? CapturedAudio;

    private volatile bool isRunning;
    private volatile bool eventsClosed;
    public bool IsRunning => isRunning;
    public bool IsPaused => isPaused;
    /// Where another person starts talking inside a stretch of speech (sample offsets; empty: one
    /// voice, or speakers aren't told apart). Each part becomes its own line: in a quick exchange
    /// with no pause the VAD hands over both people at once.
    /// Gets the stretch and its recognition (with sentence ends).
    public Func<float[], Recognized, IReadOnlyList<int>>? Turns { get; set; }
    /// Optional bypass for microphone text-LCS echo checks (defaults to IAudioEchoContext.IsHeadphoneOutput).
    public Func<bool>? BypassTextEcho { get; set; }
    /// Optional render endpoint latency in seconds for dynamic EchoCheck.CalibrateMaxLag.
    public Func<double>? RenderLatencySeconds { get; set; }
    /// Seconds of audio processed since Start (the first channel's clock).
    public double FedSeconds => channels.Count == 0 ? 0 : Interlocked.Read(ref channels[0].Fed) / (double)Recognizer.SampleRate;

    // Source time stays aligned with the saved WAV even if transcription falls behind.
    public double CapturedSeconds => channels.Count == 0 ? 0 :
        Interlocked.Read(ref channels[0].Captured) / (double)Recognizer.SampleRate;

    private const float MaxSpeech = 12f;
    private static readonly TimeSpan DefaultPartialEvery = TimeSpan.FromMilliseconds(600);
    private const int HistorySeconds = 40;
    /// The live line decodes only the last few seconds: a long stretch (a reverberant room has no
    /// pauses) would cost more on every refresh, and the finished line is decoded whole anyway.
    private const int PartialSeconds = 6;

    private readonly ISpeechRecognizer recognizer;
    private readonly ModelStore models;
    private readonly TimeSpan partialEvery;
    private readonly float vadThreshold;
    private readonly float maxSpeech;
    private List<Channel> channels = [];
    private TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource cancellation = new();
    private readonly object partialGate = new();
    private volatile bool isPaused;
    private static readonly float[] PauseFlushMarker = [];
    /// Completes after queued audio and the trailing sentence have been decoded.
    public Task Completion => completion.Task;
    /// File EOF closes input without dropping queued speech.
    public void CompleteInput() { foreach (var c in channels) c.CompleteQueue(); }
    public void CancelInput()
    {
        try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
        CompleteInput();
    }

    /// Pauses or resumes audio ingestion across all active channels without dropping the session.
    /// Pausing enqueues a flush marker so any in-progress utterance finishes cleanly and audio/VAD
    /// timestamps stay aligned with recorded audio when resumed.
    public void SetPaused(bool paused)
    {
        if (!isRunning || isPaused == paused) return;
        isPaused = paused;
        if (paused)
        {
            foreach (var c in channels)
            {
                try
                {
                    if (!c.Queue.IsAddingCompleted)
                        c.Queue.TryAdd(PauseFlushMarker);
                }
                catch (InvalidOperationException) { }
            }
        }
    }

    private sealed class Channel(int index, IAudioSource source)
    {
        public readonly int Index = index;
        public readonly IAudioSource Source = source;
        public readonly BlockingCollection<float[]> Queue = new(new ConcurrentQueue<float[]>(), 2000);
        /// The last 30 s heard, as a ring; the microphone channel reads the PC's to tell its echo.
        public readonly float[] History = new float[HistorySeconds * Recognizer.SampleRate];
        public readonly object FedGate = new();
        public long Fed;
        public long Captured;
        public long QueuedSamples;
        public long DroppedChunks;
        public Thread? Worker;
        public Action<float[]>? Feed;
        public Action<string>? FailedHandler;
        public string Partial = "", PartialLang = "";
        private int queueDisposed;
        public volatile bool WorkerExited;

        public void CompleteQueue()
        {
            if (Volatile.Read(ref queueDisposed) != 0) return;
            try { Queue.CompleteAdding(); } catch (ObjectDisposedException) { }
            lock (FedGate) Monitor.PulseAll(FedGate);
        }

        public void TryDisposeQueue()
        {
            if (Interlocked.Exchange(ref queueDisposed, 1) == 0)
            {
                try { Queue.Dispose(); } catch { }
            }
        }
    }

    public ListenEngine(ISpeechRecognizer recognizer, ModelStore models, TimeSpan? partialEvery = null, float vadThreshold = 0.5f, float maxSpeech = MaxSpeech)
    {
        this.recognizer = recognizer;
        this.models = models;
        this.partialEvery = partialEvery ?? DefaultPartialEvery;
        this.vadThreshold = Math.Clamp(vadThreshold, 0.1f, 0.9f);
        this.maxSpeech = Math.Clamp(maxSpeech, 4f, 25f);
    }

    public void Start(IAudioSource audio)
    {
        if (isRunning) Stop();
        isRunning = true;
        eventsClosed = false;
        isPaused = false;
        lock (pcTextGate) recentPcUtterances.Clear();
        completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var prevCts = cancellation;
        cancellation = new();
        try { prevCts.Cancel(); } catch { }
        prevCts.Dispose();
        var token = cancellation.Token;
        var both = audio as BothEnds;
        var list = new List<Channel> { new(0, both?.Pc ?? audio) };
        if (both?.Mic != null) list.Add(new Channel(1, both.Mic));
        // A meeting ended mid-sentence left its channel holding the live line: a new meeting's
        // channels are new, and that one would never let go (no subtitles in the second meeting).
        lock (partialGate)
        {
            showing = null;
            pcSaid = "";
        }
        channels = list;
        var running = list.Count;
        var done = completion;
        foreach (var c in list)
        {
            c.Worker = new Thread(() =>
            {
                try { Run(c, token, c.Source.CanWait); }
                finally
                {
                    c.CompleteQueue();
                    c.WorkerExited = true;
                    if (!isRunning) c.TryDisposeQueue();
                    if (Interlocked.Decrement(ref running) == 0) done.TrySetResult();
                }
            }) { IsBackground = true, Name = "listen-" + c.Index, Priority = ThreadPriority.AboveNormal };
            c.Worker.Start();
            var mute = c.Index == 1 ? both?.MuteMic : both?.MutePc;
            c.Feed = samples =>
            {
                if (isPaused) return;
                // Silence mic during push-to-talk (becomes a 我 line) and silence loopback/mic during
                // local speak-back monitor playback so translated audio isn't re-captured as a speaker.
                if (mute?.Invoke() == true) samples = new float[samples.Length];
                Interlocked.Add(ref c.Captured, samples.Length);
                if (!eventsClosed) CapturedAudio?.Invoke(c.Index, samples);
                Feed(c, samples);
            };
            c.Source.Samples += c.Feed;
            if (c.Index == 1)
            {
                // A missing or broken microphone must not stop the meeting: the PC's side carries on.
                c.FailedHandler = m => Log.Debug($"listen: microphone left out ({m})");
                c.Source.Failed += c.FailedHandler;
            }
            else
            {
                c.FailedHandler = OnFailed;
                c.Source.Failed += c.FailedHandler;
            }
        }
        foreach (var c in list)
        {
            c.Source.Start();
        }
    }

    private void OnFailed(string message)
    {
        if (!eventsClosed) Failed?.Invoke(message);
    }

    private void Feed(Channel c, float[] samples)
    {
        var q = c.Queue;
        try
        {
            if (q.IsAddingCompleted) return;
        }
        catch (ObjectDisposedException) { return; }
        // A stalled decoder must never back up live audio: drop rather than block. A file read
        // faster than real time waits instead, so tests hear all of it.
        if (c.Source.CanWait)
        {
            Interlocked.Add(ref c.QueuedSamples, samples.Length);
            try { q.Add(samples, cancellation.Token); }
            catch (InvalidOperationException) { Interlocked.Add(ref c.QueuedSamples, -samples.Length); }
            catch (OperationCanceledException) { Interlocked.Add(ref c.QueuedSamples, -samples.Length); }
        }
        else
        {
            Interlocked.Add(ref c.QueuedSamples, samples.Length);
            var added = false;
            try { added = q.TryAdd(samples); }
            catch (InvalidOperationException) { }
            if (!added)
            {
                Interlocked.Add(ref c.QueuedSamples, -samples.Length);
                var dropped = Interlocked.Increment(ref c.DroppedChunks);
                if (dropped == 1 || dropped % 50 == 0)
                    Log.Debug($"listen: [{c.Index}] queue full, dropped {dropped} chunk(s)");
            }
        }
    }

    public void Stop()
    {
        if (!isRunning) return;
        isRunning = false;
        isPaused = false;
        lock (pcTextGate) recentPcUtterances.Clear();
        var currentChannels = channels;
        foreach (var c in currentChannels)
        {
            if (c.Feed != null) c.Source.Samples -= c.Feed;
            if (c.FailedHandler != null) c.Source.Failed -= c.FailedHandler;
            c.Source.Dispose();
            c.CompleteQueue();
        }
        // Each channel finishes its last sentence; the recognizer must outlive them.
        foreach (var c in currentChannels)
        {
            var exited = c.Worker == null || c.Worker.Join(10000);
            if (exited || c.WorkerExited) c.TryDisposeQueue();
        }
        // Guarantee no late events from a timed-out worker thread are delivered after Stop() returns.
        eventsClosed = true;
    }

    /// Text kept and text heard after it: a space between them unless they are written without one.
    private static string Glue(string kept, string next) =>
        kept.Length > 0 && kept[^1] < 128 && next.Length > 0 && !char.IsWhiteSpace(next[0]) ? kept + " " + next : kept + next;

    private static bool ClauseEnd(char ch) => ch is '。' or '？' or '！' or '，' or '、' or '；' or '?' or '!' or '.' or ',' or ';';
    private static bool SentenceEnd(char ch) => ch is '。' or '？' or '！' or '?' or '!' or '.';

    /// A line being said this long is ended at its last sentence end (else clause end):
    /// the live line stays a sentence or so, and only that much can still change on screen.
    internal static bool LongLine(string text) =>
        HeardText.IsCjk(text) ? text.Count(char.IsLetterOrDigit) >= 24 : text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 10;

    /// Where the live line may be cut for good: just after the last clause end heard before `before`
    /// seconds into the clip (the start of the word after it), and how much of the text that is.
    /// Null when there is none.
    internal static (int Chars, double Seconds)? KeepUpTo(Recognized r, double before, bool sentences = false)
    {
        if (r.Tokens == null || r.Times == null || r.Tokens.Length != r.Times.Length) return null;
        Func<char, bool> ClauseEnd = sentences ? SentenceEnd : ListenEngine.ClauseEnd;
        (int Chars, double Seconds)? best = null;
        var marks = 0;
        for (var i = 0; i + 1 < r.Tokens.Length; i++)
        {
            var t = r.Tokens[i].Trim();
            if (t.Length == 0 || !t.Any(ClauseEnd)) continue;
            marks += t.Count(ClauseEnd);
            var j = i + 1;
            while (j < r.Tokens.Length && r.Tokens[j].Trim().All(ch => char.IsPunctuation(ch) || char.IsWhiteSpace(ch)))
            {
                marks += r.Tokens[j].Count(ClauseEnd);
                j++;
            }
            if (j >= r.Tokens.Length || r.Times[j] > before) break;
            // The same number of clause ends into the text (its glossary fixes keep the punctuation).
            var seen = 0;
            for (var k = 0; k < r.Text.Length; k++)
                if (ClauseEnd(r.Text[k]) && ++seen == marks)
                {
                    best = (k + 1, r.Times[j]);
                    break;
                }
            i = j - 1;
        }
        return best;
    }

    /// Picks a clean sentence (else clause) boundary inside a long unbroken stretch so forced
    /// max-speech flushes never chop mid-word. Leaves at least 0.8 s of trailing audio so we do
    /// not trust an end-of-clip period placed right before the next word.
    internal static (int Chars, int CutSamples, bool IsSentence)? FindSmartCut(Recognized r, int sampleCount, int sampleRate)
    {
        if (r.Tokens == null || r.Times == null || r.Tokens.Length != r.Times.Length || sampleCount <= sampleRate)
            return null;
        var lenSec = sampleCount / (double)sampleRate;
        var minSec = Math.Min(4.0, lenSec * 0.4);
        var maxSec = lenSec - 0.8;
        if (maxSec <= minSec) return null;

        (int Chars, int CutSamples, bool IsSentence)? bestSent = null;
        (int Chars, int CutSamples, bool IsSentence)? bestClause = null;
        var clauseMarks = 0;
        var sentMarks = 0;

        for (var i = 0; i + 1 < r.Tokens.Length; i++)
        {
            var t = r.Tokens[i].Trim();
            if (t.Length == 0 || !t.Any(ClauseEnd)) continue;
            var isSent = t.Any(SentenceEnd);
            clauseMarks += t.Count(ClauseEnd);
            sentMarks += t.Count(SentenceEnd);
            var j = i + 1;
            while (j < r.Tokens.Length && r.Tokens[j].Trim().All(ch => char.IsPunctuation(ch) || char.IsWhiteSpace(ch)))
            {
                if (r.Tokens[j].Any(SentenceEnd)) isSent = true;
                clauseMarks += r.Tokens[j].Count(ClauseEnd);
                sentMarks += r.Tokens[j].Count(SentenceEnd);
                j++;
            }
            if (j >= r.Tokens.Length) break;
            var cutSec = Math.Clamp((r.Times[i] + r.Times[j]) / 2.0, r.Times[i], r.Times[j]);
            if (cutSec > maxSec) break;
            if (cutSec >= minSec)
            {
                var target = isSent ? sentMarks : clauseMarks;
                Func<char, bool> pred = isSent ? SentenceEnd : ClauseEnd;
                var seen = 0;
                for (var k = 0; k < r.Text.Length; k++)
                {
                    if (pred(r.Text[k]) && ++seen == target)
                    {
                        var cutSamples = Math.Clamp((int)Math.Round(cutSec * sampleRate), sampleRate, sampleCount - 1);
                        var candidate = (k + 1, cutSamples, isSent);
                        if (isSent) bestSent = candidate;
                        bestClause = candidate;
                        break;
                    }
                }
            }
            i = j - 1;
        }
        return bestSent ?? bestClause;
    }

    /// Finds the center of the quietest 100 ms acoustic energy valley in the trailing ~3.5 s of a
    /// long clip (stopping 0.35 s before the end), so Whisper or unpunctuated speech cuts at a
    /// natural breath/word gap instead of slicing mid-syllable.
    internal static int FindEnergyValley(float[] samples, int sampleRate)
    {
        var win = Math.Max(1, sampleRate / 10); // 100 ms
        var hop = Math.Max(1, sampleRate / 50); // 20 ms
        var minCut = Math.Min(samples.Length, sampleRate * 4);
        var searchStart = Math.Max(minCut, samples.Length - (int)(sampleRate * 3.5));
        var searchEnd = samples.Length - (int)(sampleRate * 0.35);
        if (searchStart + win > searchEnd) return samples.Length;

        var bestEnergy = double.MaxValue;
        var bestMid = samples.Length - sampleRate / 2;
        for (var i = searchStart; i + win <= searchEnd; i += hop)
        {
            double energy = 0;
            for (var j = 0; j < win; j++)
            {
                var v = samples[i + j];
                energy += v * v;
            }
            if (energy < bestEnergy)
            {
                bestEnergy = energy;
                bestMid = i + win / 2;
            }
        }
        return Math.Clamp(bestMid, sampleRate, samples.Length);
    }

    /// Slices an already-decoded result down to its leading `chars` / `cutSec` without running the
    /// recognizer a second time.
    internal static Recognized TrimRecognizedHead(Recognized whole, int chars, double cutSec)
    {
        var text = whole.Text[..Math.Clamp(chars, 0, whole.Text.Length)].Trim();
        string[]? tokens = null;
        float[]? times = null;
        if (whole.Tokens != null && whole.Times != null && whole.Tokens.Length == whole.Times.Length)
        {
            var count = 0;
            while (count < whole.Times.Length && whole.Times[count] <= cutSec) count++;
            tokens = whole.Tokens[..count];
            times = whole.Times[..count];
        }
        return new Recognized(text, whole.Lang, tokens, times, whole.Fixes);
    }

    /// Reuses an already-decoded result for an energy-valley cut when it accurately covers `head`,
    /// avoiding a redundant ASR pass after `FindSmartCut` finds no punctuation boundary.
    internal static Recognized? TryReuseForEnergyCut(Recognized whole, int cutSamples, int fullLength, int sampleRate)
    {
        if (cutSamples >= fullLength) return whole;
        if (string.IsNullOrWhiteSpace(whole.Text) && (whole.Tokens == null || whole.Tokens.Length == 0))
            return whole;
        if (whole.Tokens == null || whole.Times == null || whole.Tokens.Length != whole.Times.Length || whole.Tokens.Length == 0)
            return null;
        var cutSec = cutSamples / (double)sampleRate;
        var count = 0;
        while (count < whole.Times.Length && whole.Times[count] <= cutSec) count++;
        if (count == whole.Tokens.Length) return whole;
        if (count == 0 || whole.Fixes != null) return null;
        if (!string.Equals(string.Concat(whole.Tokens).Trim(), whole.Text, StringComparison.Ordinal))
            return null;
        var headText = string.Concat(whole.Tokens[..count]).Trim();
        return new Recognized(headText, whole.Lang, whole.Tokens[..count], whole.Times[..count], null);
    }

    /// The channel whose words the live line shows, and what the PC said last (its echo comes in on the
    /// microphone a moment later, heard a little differently).
    private Channel? showing;
    private string pcSaid = "";

    /// The live line: the channel that started talking keeps it until it goes quiet; then the other's
    /// shows, unless it is only the PC's words coming back through the microphone. Each partial taking
    /// the line as it came, the two versions of one sentence (speakers and their echo) took turns on
    /// screen, a different sentence every moment.
    private void SetPartial(Channel c, string text, string lang)
    {
        lock (partialGate)
        {
            c.Partial = text;
            c.PartialLang = lang;
            // What the PC said lately, not only its line now: the microphone hears the speakers a moment
            // late, still on words the PC's line has already handed to the transcript.
            if (c.Index == 0 && text.Length > 0)
            {
                pcSaid = pcSaid.EndsWith(text, StringComparison.Ordinal) ? pcSaid : pcSaid + " " + text;
                // A sentence or two: longer, my own words would share enough letters with it to pass for echo.
                if (pcSaid.Length > 150) pcSaid = pcSaid[^150..];
            }
            // The PC's words back through the microphone are not someone talking: they never hold the line.
            var bypassEcho = EchoCheck.ShouldBypass(PcSource, BypassTextEcho);
            bool Talking(Channel o) => o.Partial.Length > 0 && !(o.Index == 1 && !bypassEcho && EchoCheck.IsEcho(o.Partial, pcSaid));
            if (showing != null && !channels.Contains(showing)) showing = null;
            var was = showing;
            if (showing == null || !Talking(showing)) showing = Talking(c) ? c : channels.FirstOrDefault(Talking);
            if (showing == null)
            {
                if (!eventsClosed) Partial?.Invoke("", "");
            }
            else if (showing == c || showing != was)
            {
                if (!eventsClosed) Partial?.Invoke(showing.Partial, showing.PartialLang);
            }
        }
    }

    /// Safely snapshots partial state under `partialGate` to compute the next partial decode interval.
    private TimeSpan PartialRefreshInterval(Channel c)
    {
        lock (partialGate)
        {
            var otherTalking = channels.Count > 1 && channels.Any(o => o != c && o.Partial.Length > 0);
            var every = otherTalking ? partialEvery * 2 : partialEvery;
            if (c.Index == 1 && c.Partial.Length > 0 && !EchoCheck.ShouldBypass(PcSource, BypassTextEcho) && EchoCheck.IsEcho(c.Partial, pcSaid))
                every = partialEvery * 5;
            return every;
        }
    }

    /// Live partial refresh runs only when enough speech is buffered, the interval elapsed, and the
    /// worker is near the live edge (<= 250 ms queued). Skipping partials while backlogged lets slower
    /// mobile CPUs drain queued chunks into VAD instead of spiralling into higher latency.
    internal static bool ShouldDecodePartial(TimeSpan elapsed, TimeSpan every, long speechSamples, long queuedSamples, int sampleRate) =>
        elapsed >= every && speechSamples >= sampleRate / 2 && queuedSamples <= sampleRate / 4;

    private void Run(Channel c, CancellationToken token, bool offline)
    {
        var config = new VadModelConfig();
        config.SileroVad.Model = models.Vad;
        config.SileroVad.Threshold = vadThreshold;
        // 0.4 s of quiet ends a line without chopping English mid-breath or mid-phrase.
        config.SileroVad.MinSilenceDuration = 0.4f;
        config.SileroVad.MinSpeechDuration = 0.25f;
        // Keep Silero's hard ceiling well above maxSpeech so ListenEngine's smart-cut (sentence/clause
        // boundary or acoustic energy valley) runs first instead of Silero blindly slicing mid-word.
        var vadMaxSpeech = Math.Clamp(maxSpeech + 12f, 20f, 30f);
        config.SileroVad.MaxSpeechDuration = vadMaxSpeech;
        config.SileroVad.WindowSize = 512;
        config.SampleRate = Recognizer.SampleRate;
        config.NumThreads = 1;
        config.Provider = "cpu";
        VoiceActivityDetector vad;
        try { vad = new VoiceActivityDetector(config, 60); }
        catch (Exception e)
        {
            Log.Debug($"listen: VAD failed ({e.GetType().Name})");
            if (!eventsClosed) Failed?.Invoke(L.T("语音检测模型加载失败"));
            return;
        }

        var rate = Recognizer.SampleRate;
        var history = c.History;
        long fed = 0;
        long speechStart = -1;
        // Silero's own 12 s limit does not hold when there is never a pause (a reverberant room, a
        // video over music): a stretch running past it is handed on here, and what the VAD later
        // hands over up to `consumed` is left out.
        long consumed = 0, runStart = -1;
        var lastPartial = Stopwatch.StartNew();
        var partialShown = false;
        string lastPartialText = "";
        // The live line of a long stretch of talk: only its last PartialSeconds are decoded again each
        // time. Sliding that window anywhere cut a word in two and the line read differently every
        // time (another sentence on screen each second); it moves only to a clause end of what was
        // heard last, and the words before it stay as they were.
        long keptTo = -1;
        var kept = "";
        Recognized? lastHeard = null;
        long lastFrom = 0;

        try
        {
            foreach (var rawChunk in c.Queue.GetConsumingEnumerable(token))
            {
                if (ReferenceEquals(rawChunk, PauseFlushMarker))
                {
                    // Commit any buffered speech right at the pause boundary so nothing spoken
                    // just before pausing is lost, and clear partial drafts cleanly.
                    vad.Flush();
                    while (!vad.IsEmpty())
                    {
                        var seg = vad.Front();
                        var samples = seg.Samples;
                        long start = seg.Start;
                        vad.Pop();
                        if (start + samples.Length <= consumed + rate / 5) continue;
                        if (start < consumed)
                        {
                            samples = samples[(int)(consumed - start)..];
                            start = consumed;
                        }
                        Finish(c, samples, start, cut: false);
                        consumed = Math.Max(consumed, start + samples.Length);
                    }
                    speechStart = -1;
                    runStart = -1;
                    lastPartialText = "";
                    keptTo = -1;
                    kept = "";
                    lastHeard = null;
                    if (partialShown) SetPartial(c, "", "");
                    partialShown = false;
                    continue;
                }

                Interlocked.Add(ref c.QueuedSamples, -rawChunk.Length);
                var chunk = EchoCheck.SanitizeSamples(rawChunk);
                if (!eventsClosed) Audio?.Invoke(c.Index, chunk);
                for (var i = 0; i < chunk.Length; i++) history[(fed + i) % history.Length] = chunk[i];
                fed += chunk.Length;
                Interlocked.Exchange(ref c.Fed, fed);
                lock (c.FedGate) Monitor.PulseAll(c.FedGate);
                vad.AcceptWaveform(chunk);

                while (!vad.IsEmpty())
                {
                    var seg = vad.Front();
                    var samples = seg.Samples;
                    long start = seg.Start;
                    vad.Pop();
                    if (start + samples.Length <= consumed + rate / 5) continue;
                    if (start < consumed)
                    {
                        samples = samples[(int)(consumed - start)..];
                        start = consumed;
                    }
                    var cut = samples.Length >= (vadMaxSpeech - 0.5f) * rate;
                    var said = Finish(c, samples, start, cut);
                    consumed = Math.Max(consumed, start + samples.Length);
                    // The live line continues from where this piece ended.
                    speechStart = vad.IsSpeechDetected() ? start + samples.Length : -1;
                    runStart = speechStart;
                    lastPartialText = "";
                    keptTo = -1;
                    kept = "";
                    lastHeard = null;
                    if (!said && partialShown) SetPartial(c, "", "");
                    partialShown = false;
                }

                if (vad.IsSpeechDetected())
                {
                    if (runStart < 0) runStart = Math.Max(consumed, fed - (long)(0.6 * rate));
                    if (fed - runStart >= (long)(maxSpeech * rate))
                    {
                        var full = EchoCheck.SliceRing(history, runStart, fed);
                        long cutAt;
                        if (!recognizer.IsRemote && recognizer.CanDecodeSubsegments)
                        {
                            var whole = recognizer.Recognize(full);
                            if (FindSmartCut(whole, full.Length, rate) is { } smart)
                            {
                                var head = full[..smart.CutSamples];
                                var headRec = TrimRecognizedHead(whole, smart.Chars, smart.CutSamples / (double)rate);
                                Finish(c, head, runStart, cut: !smart.IsSentence, predecoded: headRec);
                                cutAt = runStart + smart.CutSamples;
                            }
                            else
                            {
                                var cutSamples = FindEnergyValley(full, rate);
                                var head = cutSamples < full.Length ? full[..cutSamples] : full;
                                var headRec = TryReuseForEnergyCut(whole, cutSamples, full.Length, rate);
                                Finish(c, head, runStart, cut: true, predecoded: headRec);
                                cutAt = runStart + head.Length;
                            }
                        }
                        else
                        {
                            var cutSamples = FindEnergyValley(full, rate);
                            var head = cutSamples < full.Length ? full[..cutSamples] : full;
                            Finish(c, head, runStart, cut: true);
                            cutAt = runStart + head.Length;
                        }
                        consumed = Math.Max(consumed, cutAt);
                        runStart = speechStart = cutAt;
                        lastPartialText = "";
                        keptTo = -1;
                        kept = "";
                        lastHeard = null;
                    }
                }
                else runStart = -1;

                if (!offline && partialEvery > TimeSpan.Zero && vad.IsSpeechDetected())
                {
                    // Silero needs ~0.3 s of speech to say so: start the live line a little earlier.
                    if (speechStart < 0) speechStart = Math.Max(0, fed - (long)(0.6 * rate));
                    // Safely read other channel partials and pcSaid under partialGate.
                    var every = PartialRefreshInterval(c);
                    if (ShouldDecodePartial(lastPartial.Elapsed, every, fed - speechStart, Interlocked.Read(ref c.QueuedSamples), rate))
                    {
                        try
                        {
                            var from = Math.Max(speechStart, keptTo);
                            // A clause that ended two seconds ago is done: kept as it reads now, so the words
                            // already read stop changing (decoded again, earlier words came out differently).
                            if (lastHeard != null
                                && KeepUpTo(lastHeard, (fed - 2 * rate - lastFrom) / (double)rate) is { } keep
                                && lastFrom + (long)(keep.Seconds * rate) > from)
                            {
                                kept = HeardText.Clean(Glue(kept, lastHeard.Text[..keep.Chars]));
                                keptTo = from = lastFrom + (long)(keep.Seconds * rate);
                            }
                            // No clause end to move to: slide as before.
                            if (fed - from > (PartialSeconds + 3) * rate)
                            {
                                Log.Debug($"listen: [{c.Index}] live line slid: {(fed - from) / (double)rate:0.0} s since {(keptTo > 0 ? "a clause end" : "it began")}, tokens {(lastHeard?.Tokens?.Length ?? -1)}");
                                from = fed - PartialSeconds * rate;
                            }
                            var slice = EchoCheck.SliceRing(history, from, fed);
                            var r = recognizer.Recognize(slice);
                            lastHeard = r;
                            lastFrom = from;
                            var text = HeardText.Clean(Glue(kept, r.Text));
                            // Long enough: commit completed sentences immediately; only fall back to a
                            // comma cut once unbroken speech has run >= 8 s so short English clauses
                            // are not sliced in half mid-sentence.
                            var heardFor = (fed - rate / 2 - from) / (double)rate;
                            var sentence = true;
                            var ending = LongLine(text) ? KeepUpTo(r, heardFor, sentences: true) : null;
                            if (ending == null && LongLine(text) && fed - speechStart >= 8 * rate)
                            {
                                ending = KeepUpTo(r, heardFor);
                                sentence = false;
                            }
                            if (ending is { } end && from + (long)(end.Seconds * rate) - speechStart >= rate)
                            {
                                // Back off 40 ms before the next token's onset so its initial consonant is not clipped.
                                var cutAt = Math.Max(speechStart + rate, from + (long)(end.Seconds * rate) - rate / 25);
                                var rest = HeardText.Clean(r.Text[end.Chars..]);
                                var predecoded = from == speechStart && kept.Length == 0
                                    ? TrimRecognizedHead(r, end.Chars, Math.Max(0, end.Seconds - 1e-4))
                                    : null;
                                Finish(c, EchoCheck.SliceRing(history, speechStart, cutAt), speechStart, cut: !sentence, predecoded: predecoded);
                                consumed = Math.Max(consumed, cutAt);
                                runStart = speechStart = cutAt;
                                keptTo = -1;
                                kept = "";
                                lastHeard = null;
                                lastPartialText = rest;
                                partialShown = rest.Length > 0;
                                SetPartial(c, rest, rest.Length > 0 ? r.Lang : "");
                                continue;
                            }
                            if (text.Length > 0 && text != lastPartialText)
                            {
                                lastPartialText = text;
                                partialShown = true;
                                SetPartial(c, text, r.Lang);
                            }
                        }
                        finally
                        {
                            // Measure the next refresh interval after decoding finishes so a slow mobile
                            // decode/Finish never immediately triggers another partial on the next chunk.
                            lastPartial.Restart();
                        }
                    }
                }
                else
                {
                    speechStart = -1;
                }
            }
            // Listening stopped: whatever was being said still counts (skip audio already flushed).
            vad.Flush();
            while (!vad.IsEmpty())
            {
                var seg = vad.Front();
                var samples = seg.Samples;
                long start = seg.Start;
                vad.Pop();
                if (start + samples.Length <= consumed + rate / 5) continue;
                if (start < consumed)
                {
                    samples = samples[(int)(consumed - start)..];
                    start = consumed;
                }
                Finish(c, samples, start, false);
                consumed = Math.Max(consumed, start + samples.Length);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Debug($"listen: worker {c.Index} failed ({e.GetType().Name})");
            if (!eventsClosed) Failed?.Invoke(L.T("识别出错：") + e.Message);
        }
        finally
        {
            vad.Dispose();
        }
    }

    private readonly object pcTextGate = new();
    private readonly List<(long From, long To, string Text)> recentPcUtterances = [];
    private const int MaxRecentPcUtterances = 24;

    private IAudioSource? PcSource => channels.Count > 0 ? channels[0].Source : null;
    internal double CurrentMaxLag() => EchoCheck.CalibrateMaxLag(PcSource, RenderLatencySeconds);

    private void RecordPcUtterance(long from, long to, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (pcTextGate)
        {
            recentPcUtterances.Add((from, to, text));
            var keepSeconds = Math.Max(EchoCheck.MaxDynamicLag, CurrentMaxLag()) * 2.5;
            var minKeep = to - (long)(keepSeconds * Recognizer.SampleRate);
            recentPcUtterances.RemoveAll(u => u.To < minKeep);
            if (recentPcUtterances.Count > MaxRecentPcUtterances)
                recentPcUtterances.RemoveRange(0, recentPcUtterances.Count - MaxRecentPcUtterances);
        }
    }

    private string? TryGetRecentPcText(long from, long to, long maxAllowedLagSamples)
    {
        lock (pcTextGate)
        {
            if (recentPcUtterances.Count == 0) return null;
            var parts = recentPcUtterances
                .Where(u =>
                {
                    var overlap = Math.Min(u.To, to) - Math.Max(u.From, from);
                    var dur = Math.Max(1, u.To - u.From);
                    return overlap > 0 && overlap * 2 >= Math.Min(dur, to - from);
                })
                .ToList();
            if (parts.Count == 0) return null;
            var latestEnd = parts.Max(u => u.To);
            // Only trust the cache when it covers close to the tail of the requested window.
            if (to - latestEnd > maxAllowedLagSamples) return null;
            return string.Join(" ", parts.Select(u => u.Text));
        }
    }

    /// The microphone hearing the speakers: the PC played the same words a moment before, so it is
    /// the far side again, not someone in the room.
    private bool IsEcho(Channel c, long start, int length, string heard)
    {
        if (c.Index == 0 || channels.Count < 2 || EchoCheck.ShouldBypass(PcSource, BypassTextEcho)) return false;
        var pc = channels[0];
        var rate = Recognizer.SampleRate;
        var maxLag = CurrentMaxLag();
        var from = Math.Max(0, start - (long)(maxLag * rate));
        var to = start + length + rate / 4;
        var maxAllowedLagSamples = Math.Max(rate / 2, (long)((maxLag + 0.35) * rate));
        // Guard short utterances (< 8 letters) against false echo suppression from text-cache fast path.
        var allowTextCache = StableDraft.Letters(heard) >= 8;
        if (allowTextCache && TryGetRecentPcText(from, to, maxAllowedLagSamples) is { } cachedText && EchoCheck.IsEcho(heard, cachedText))
        {
            Log.Debug($"listen: microphone {length / (double)rate:F1} s matched cached PC utterance, skipped duplicate ASR decode");
            return true;
        }
        // The PC's channel may be slightly behind on its own thread: wait on its feed signal with a
        // short bounded deadline (400 ms) rather than blocking mic decoding for 2 s when PC lags.
        const int maxWaitMs = 400;
        var deadline = Stopwatch.StartNew();
        lock (pc.FedGate)
        {
            while (isRunning && !pc.WorkerExited && Interlocked.Read(ref pc.Fed) < to)
            {
                var remaining = maxWaitMs - (int)deadline.ElapsedMilliseconds;
                if (remaining <= 0) break;
                Monitor.Wait(pc.FedGate, remaining);
            }
        }
        to = Math.Min(to, Interlocked.Read(ref pc.Fed));
        if (to - from > pc.History.Length || to - from < rate / 2) return false;
        // Re-check cached text after waiting for PC channel to catch up.
        if (allowTextCache && TryGetRecentPcText(from, to, maxAllowedLagSamples) is { } lateCachedText && EchoCheck.IsEcho(heard, lateCachedText))
        {
            Log.Debug($"listen: microphone {length / (double)rate:F1} s matched caught-up PC utterance, skipped duplicate ASR decode");
            return true;
        }
        var played = EchoCheck.SliceRing(pc.History, from, to);
        if (!EchoCheck.Playing(played)) return false;
        var said = HeardText.Clean(recognizer.Recognize(played).Text);
        var overlap = EchoCheck.Overlap(heard, said);
        Log.Debug($"listen: microphone {length / (double)rate:F1} s, {overlap:P0} of its words also played on the PC");
        return EchoCheck.IsEcho(heard, said);
    }

    /// Recognizes a stretch of speech, cut where the speaker changes, and hands on each part with
    /// words in it. True when anything was said.
    private bool Finish(Channel c, float[] samples, long start, bool cut, Recognized? predecoded = null)
    {
        var rate = Recognizer.SampleRate;
        var watch = Stopwatch.StartNew();
        var whole = predecoded ?? recognizer.Recognize(samples);
        IReadOnlyList<int> points = [];
        // For autoregressive ASR without word timestamps, or remote HTTP ASR, re-decoding sub-splits
        // multiplies latency and cloud billing (and makes 2 s fragments misdetect languages);
        // speaker tagging per utterance and post-meeting redo still apply.
        if (Turns != null && !recognizer.IsRemote && recognizer.CanDecodeSubsegments && samples.Length >= 2 * TurnFinder.MinSentence * rate)
        {
            try { points = Turns(samples, whole); }
            catch (Exception e) { Log.Debug($"listen: turn split failed ({e.GetType().Name})"); }
        }
        var edges = new List<int> { 0 };
        edges.AddRange(points);
        edges.Add(samples.Length);
        var said = false;
        for (var k = 0; k + 1 < edges.Count; k++)
        {
            var piece = points.Count == 0 ? samples : samples[edges[k]..edges[k + 1]];
            // One part: the whole decode serves; parts are decoded on their own.
            var r = points.Count == 0 ? whole : recognizer.Recognize(piece);
            var text = HeardText.Clean(r.Text);
            var last = k + 2 == edges.Count;
            Log.Debug($"listen: final [{c.Index}] {piece.Length / (double)rate:F1} s audio, {text.Length} chars, {r.Lang}" +
                      (points.Count > 0 ? $", part {k + 1}/{edges.Count - 1} (speaker changed)" : "") +
                      $", {watch.ElapsedMilliseconds} ms{(cut && last ? " (cut)" : "")}");
            if (!text.Any(char.IsLetter)) continue;
            // Each part on its own: one stretch on the microphone can be the speakers' echo and then
            // me answering over it.
            if (IsEcho(c, start + edges[k], piece.Length, text))
            {
                Log.Debug($"listen: {piece.Length / (double)rate:F1} s on the microphone is the speakers' echo, left out");
                continue;
            }
            if (c.Index == 0)
                RecordPcUtterance(start + edges[k], start + edges[k + 1], text);
            said = true;
            if (!eventsClosed)
            {
                Final?.Invoke(new HeardSegment(text, r.Lang, (start + edges[k]) / (double)rate, (start + edges[k + 1]) / (double)rate,
                    cut && last, piece, NewSpeaker: k > 0, Channel: c.Index, Fixes: LineFix.Kept(r.Fixes, text)));
            }
        }
        return said;
    }

    internal bool FinishForTest(float[] samples, Recognized? predecoded = null) =>
        Finish(new Channel(0, null!), samples, 0, cut: false, predecoded: predecoded);

    internal bool IsEchoForTest(IAudioSource pcSource, float[] pcHistorySamples, long pcFedSamples, long micStart, int micLength, string heard,
        (long From, long To, string Text)? cachedPcUtterance = null)
    {
        var pc = new Channel(0, pcSource) { WorkerExited = true };
        Array.Copy(pcHistorySamples, 0, pc.History, 0, Math.Min(pcHistorySamples.Length, pc.History.Length));
        Interlocked.Exchange(ref pc.Fed, pcFedSamples);
        var mic = new Channel(1, pcSource);
        channels = [pc, mic];
        lock (pcTextGate) recentPcUtterances.Clear();
        if (cachedPcUtterance is { } u) RecordPcUtterance(u.From, u.To, u.Text);
        return IsEcho(mic, micStart, micLength, heard);
    }

    public void Dispose()
    {
        Stop();
        try { cancellation.Cancel(); } catch { }
        cancellation.Dispose();
    }
}
