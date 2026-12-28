using System.Text.Json.Nodes;
using Flora.Speech;
using SherpaOnnx;

namespace Flora;

// Telling the other side's voices apart (发言人 1、发言人 2…). Each heard line's audio becomes a
// voiceprint (3D-Speaker CAM++, Chinese, through sherpa-onnx), voiceprints are grouped as they
// arrive, and a voice is numbered once it has a couple of lines. The model and threshold were
// chosen with `flora-cli speakers` on a two-host Chinese interview and a two-voice dialogue.

/// A name the AI found for a voice, and the line it is based on ("00:06 “Sure, Emma…”").
public sealed record VoiceGuess(string Name, string Evidence)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool FromLibrary => Evidence == "声纹库自动识别";
}

/// Voiceprints: unit length.
public sealed class Voiceprints : IDisposable
{
    public const double MinSeconds = 0.5;
    /// Longer lines are cut: 20 s is plenty to know a voice and bounds the work.
    public const double MaxSeconds = 20;
    private readonly SpeakerEmbeddingExtractor extractor;
    private readonly object gate = new();
    private bool disposed;

    public Voiceprints(ModelStore models, int threads = 4)
    {
        var config = new SpeakerEmbeddingExtractorConfig { Model = models.Speaker, NumThreads = threads, Provider = "cpu", Debug = 0 };
        extractor = new SpeakerEmbeddingExtractor(config);
    }

    public float[]? Embed(float[] samples)
    {
        if (samples.Length < MinSeconds * Recognizer.SampleRate) return null;
        var max = (int)(MaxSeconds * Recognizer.SampleRate);
        var clip = samples.Length > max ? samples[..max] : samples;
        lock (gate)
        {
            if (disposed) return null;
            using var stream = extractor.CreateStream();
            stream.AcceptWaveform(Recognizer.SampleRate, clip);
            stream.InputFinished();
            if (!extractor.IsReady(stream)) return null;
            var v = extractor.Compute(stream);
            double norm = 0;
            foreach (var x in v) norm += x * x;
            if (norm <= 0) return null;
            var n = (float)Math.Sqrt(norm);
            for (var i = 0; i < v.Length; i++) v[i] /= n;
            return v;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            extractor.Dispose();
        }
    }
}

/// Groups voiceprints as lines arrive, never revising a line already labelled. A line joins the
/// closest voice when similar enough; a long line unlike every voice starts a new one; anything else
/// stays unlabelled (对方).
public sealed class VoiceClusterer
{
    public const double NewSeconds = 2.0;
    /// For CAM++: one voice scores ~0.6–0.85 against itself, two voices ~0.3; at 0.5 the interview's
    /// guest stayed merged with the host, at 0.55 the switch fell where the words say it does.
    public const float Join = 0.55f;
    public const float StartNew = 0.55f;
    /// Minimum similarity lead over the second-best speaker before joining, preventing overlap drift.
    public const float JoinMargin = 0.06f;

    /// A stray voice: this few lines at most…
    public const int StrayLines = 3;
    /// …and none for this many lines since. A real newcomer keeps talking and outgrows it.
    public const int StrayQuiet = 10;
    /// How alike a stray voice's centre must be to a main voice to be folded into it. Centres of
    /// two real people come out 0.5–0.6 too (averaging pulls them together), which is why only stray
    /// voices are ever merged, never two main ones.
    public const float MergeAt = 0.55f;

    private readonly float mergeAt;

    /// `mergeAt`: tests use a lower value to exercise folding with exact vectors.
    public VoiceClusterer(float mergeAt = MergeAt) => this.mergeAt = mergeAt;

    public List<float[]> Sums { get; } = [];
    private readonly List<int> counts = [];
    private readonly List<int> lastLine = [];
    private int lineNo;

    /// Pre-populates existing speaker slots when resuming an ended meeting so previous speakers
    /// keep their voice IDs and new speakers never collide with them.
    public void Seed(int minSlots, IReadOnlyDictionary<int, float[]>? centroids = null)
    {
        Sums.Clear();
        counts.Clear();
        lastLine.Clear();
        lineNo = 0;

        var maxSlot = minSlots;
        if (centroids != null)
        {
            foreach (var key in centroids.Keys)
                if (key + 1 > maxSlot) maxSlot = key + 1;
        }
        if (maxSlot <= 0) return;

        var dim = centroids?.Values.FirstOrDefault(v => v is { Length: > 0 })?.Length ?? 0;
        for (var i = 0; i < maxSlot; i++)
        {
            if (centroids != null && centroids.TryGetValue(i, out var raw) && VoiceLibrary.Normalize(raw) is { } norm)
            {
                // Scale by 3 so seeded voices count as established speakers for FoldStrays / Nearest.
                var sum = new float[norm.Length];
                for (var k = 0; k < norm.Length; k++) sum[k] = norm[k] * 3f;
                Sums.Add(sum);
                counts.Add(3);
                lastLine.Add(0);
            }
            else
            {
                // Placeholder slot with zero vector: never matches incoming audio, reserves the ID.
                Sums.Add(dim > 0 ? new float[dim] : []);
                counts.Add(0);
                lastLine.Add(0);
            }
        }
    }

    /// The user said two voices are one: later lines like either go to `into`.
    public void Merge(int from, int into)
    {
        if (from == into || from < 0 || into < 0 || from >= Sums.Count || into >= Sums.Count) return;
        if (counts[into] == 0) Sums[into] = (float[])Sums[from].Clone();
        else if (Sums[into].Length == Sums[from].Length)
            for (var i = 0; i < Sums[into].Length; i++) Sums[into][i] += Sums[from][i];
        Sums[from] = new float[Sums[from].Length];   // never the closest again
        counts[into] += counts[from];
        counts[from] = 0;
    }

    /// Stray voices (a few lines, then silence) folded into the main voice they sound like; each
    /// (from, into) pair, for relabelling the lines already shown. Run after each line.
    public List<(int From, int Into)> FoldStrays(IReadOnlySet<int>? keep = null)
    {
        var merged = new List<(int, int)>();
        for (var s = 0; s < Sums.Count; s++)
        {
            if (keep?.Contains(s) == true || counts[s] == 0 || counts[s] > StrayLines || lineNo - lastLine[s] < StrayQuiet) continue;
            int best = -1;
            float bestSim = -1;
            for (var m = 0; m < Sums.Count; m++)
            {
                if (m == s || keep?.Contains(m) == true || counts[m] <= StrayLines || Sums[s].Length != Sums[m].Length) continue;
                var sim = Cosine(Sums[s], Sums[m]);
                if (sim > bestSim) { bestSim = sim; best = m; }
            }
            if (best < 0 || bestSim < mergeAt) continue;
            Merge(s, best);
            merged.Add((s, best));
        }
        return merged;
    }

    internal static bool Similar(float[]? a, float[]? b) =>
        a is { Length: > 0 } && b?.Length == a.Length && Cosine(a, b) >= Join;

    private static float Cosine(float[] a, float[] b)
    {
        float dot = 0, na = 0, nb = 0;
        for (var k = 0; k < a.Length; k++)
        {
            dot += a[k] * b[k];
            na += a[k] * a[k];
            nb += b[k] * b[k];
        }
        return dot / Math.Max(MathF.Sqrt(na) * MathF.Sqrt(nb), float.Epsilon);
    }

    /// The known voice `v` clearly sounds like, without counting it: one with a few lines behind it,
    /// at least `minSim` alike, and `margin` ahead of the next best. Null while unsure.
    public int? Nearest(float[] v, float minSim, float margin)
    {
        int best = -1;
        float bestSim = -1, second = -1;
        for (var i = 0; i < Sums.Count; i++)
        {
            if (counts[i] < 3 || v.Length != Sums[i].Length) continue;
            var sim = Cosine(v, Sums[i]);
            if (sim > bestSim) { second = bestSim; bestSim = sim; best = i; }
            else if (sim > second) second = sim;
        }
        return best >= 0 && bestSim >= minSim && bestSim - second >= margin ? best : null;
    }

    /// Voices with enough lines to compare against.
    public int Known => counts.Count(c => c >= 3);

    // Called under the store lock. Manual assignments can allocate IDs while inference runs,
    // and the next sentence may not have been appended when the user creates a new speaker.
    internal int? Label(float[] v, double seconds, Session session)
    {
        int slots = SpeakerLabels.NextVoiceId(session);
        while (Sums.Count < slots)
        {
            Sums.Add([]);
            counts.Add(0);
            lastLine.Add(0);
        }
        var result = Label(v, seconds);
        session.NextLiveVoice = Sums.Count;
        return result;
    }

    /// Duration-based centroid weight: short clips (<1s) contribute minimally while clear long monologues
    /// carry up to 4x baseline weight (capped at 8 s).
    internal static float CentroidWeight(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return 0f;
        return Math.Clamp((float)(seconds / 2.0), 0.15f, 4.0f);
    }

    public int? Label(float[] v, double seconds)
    {
        lineNo++;
        if (v == null || v.Length == 0) return null;
        float nv = 0;
        for (var k = 0; k < v.Length; k++)
        {
            if (!float.IsFinite(v[k])) return null;
            nv += v[k] * v[k];
        }
        if (nv <= 1e-12f) return null;
        var invNorm = 1f / MathF.Sqrt(nv);

        int best = -1;
        float bestSim = -1, secondSim = -1;
        for (var i = 0; i < Sums.Count; i++)
        {
            var s = Sums[i];
            if (s.Length != v.Length) continue;
            float dot = 0, sq = 0;
            for (var k = 0; k < v.Length; k++)
            {
                dot += v[k] * s[k];
                sq += s[k] * s[k];
            }
            if (sq <= 1e-12f) continue;
            var sim = (dot * invNorm) / Math.Max(MathF.Sqrt(sq), float.Epsilon);
            if (sim > bestSim) { secondSim = bestSim; bestSim = sim; best = i; }
            else if (sim > secondSim) secondSim = sim;
        }
        if (best >= 0 && bestSim >= Join)
        {
            // Second-best margin gate: abstain on ambiguous/overlapping speech instead of contaminating centroids.
            var hasSecond = secondSim > -1f;
            var margin = hasSecond ? bestSim - secondSim : float.PositiveInfinity;
            if (hasSecond && margin < JoinMargin)
                return null;

            // Duration-weighted centroid update: skip centroid drift on very short marginal clips.
            var skipCentroidUpdate = seconds < 1.0 && counts[best] >= 2 && (bestSim < 0.65f || margin < 0.12f);
            if (!skipCentroidUpdate)
            {
                var weight = CentroidWeight(seconds);
                if (weight > 0f)
                {
                    var scale = invNorm * weight;
                    for (var k = 0; k < v.Length; k++) Sums[best][k] += v[k] * scale;
                }
            }
            counts[best]++;
            lastLine[best] = lineNo;
            return best;
        }
        if (seconds >= NewSeconds && (Sums.Count == 0 || bestSim < StartNew))
        {
            var weight = Math.Max(1f, CentroidWeight(seconds));
            var scale = invNorm * weight;
            var seeded = new float[v.Length];
            for (var k = 0; k < v.Length; k++) seeded[k] = v[k] * scale;
            Sums.Add(seeded);
            counts.Add(1);
            lastLine.Add(lineNo);
            return Sums.Count - 1;
        }
        return null;
    }
}

/// Where the speaker changes inside one stretch of speech. Quick exchanges with no pause between
/// them come out of the VAD as one long line holding both people; its single voiceprint is a blend
/// that matches neither, so a whole interview could land on one voice. Long lines are scanned with
/// short windows instead: where the voice on the left stops matching the voice on the right, the
/// line is cut there, and each part is recognized and labelled on its own.
public static class TurnSplitter
{
    /// Shorter lines are left whole: one person, or too little to tell.
    public const double MinLine = 4.0;
    public const double Window = 2.0;
    public const double Hop = 0.5;
    /// Neither side of a cut may be shorter than this.
    public const double MinPiece = 1.5;
    /// Adjacent 2 s windows of one CAM++ voice score ~0.6–0.8; across a change of speaker, ~0.1–0.35.
    public const float ChangeBelow = 0.4f;

    /// Sample offsets in `samples` where another person starts talking, in order.
    public static List<int> Points(float[] samples, Func<float[], float[]?> embed, float changeBelow = ChangeBelow, double window = Window)
    {
        var points = new List<int>();
        Find(samples, 0, samples.Length, embed, changeBelow, window, points);
        points.Sort();
        return points;
    }

    private static void Find(float[] s, int from, int to, Func<float[], float[]?> embed, float below, double window, List<int> points)
    {
        var rate = Recognizer.SampleRate;
        if (to - from < MinLine * rate) return;
        int w = (int)(window * rate), hop = (int)(Hop * rate), minPiece = (int)(MinPiece * rate);
        var starts = new List<int>();
        for (var st = from; st + w <= to; st += hop) starts.Add(st);
        var embs = starts.Select(st => embed(s[st..(st + w)])).ToArray();
        var step = w / hop;   // the window right after window i, not overlapping it
        int best = -1;
        var bestSim = float.MaxValue;
        for (var i = 0; i + step < starts.Count; i++)
        {
            var cut = starts[i] + w;
            if (cut - from < minPiece || to - cut < minPiece) continue;
            if (embs[i] is not { } a || embs[i + step] is not { } b) continue;
            float dot = 0;
            for (var k = 0; k < a.Length; k++) dot += a[k] * b[k];
            if (dot < bestSim) { bestSim = dot; best = cut; }
        }
        if (best < 0 || bestSim >= below) return;
        points.Add(best);
        Find(s, from, best, embed, below, window, points);
        Find(s, best, to, embed, below, window, points);
    }
}

/// Where the speaker changes inside one stretch of speech, using three things at once:
/// 1. Sentence ends: a reply almost always starts after one ("…第二次了。没错呀"), so the clip is first
///    cut into sentences by the recognizer's punctuation and timestamps.
/// 2. Known voices: once the meeting has its voices, each sentence (or short window) is matched to
///    the voice it sounds like, instead of only comparing it with its neighbour.
/// 3. Long stretches with no sentence end: 1.5 s windows matched to known voices, where a voice must
///    hold for 1.5 s to count (a stray window doesn't flip it); with no known voices yet, the
///    neighbour comparison of TurnSplitter.
public sealed class TurnFinder(Func<float[], float[]?> embed, Func<float[], float, float, int?> nearest, Func<bool>? hasKnownVoices = null)
{
    private readonly Func<bool>? knownVoices = hasKnownVoices
        ?? (nearest?.Target is SpeakerTagger tagger ? () => tagger.HasKnownVoices : null);
    /// A sentence shorter than this is judged with its neighbour, not alone.
    public const double MinSentence = 0.7;
    /// Sentences without a known voice: cut when this unlike each other.
    public const float SentencesDiffer = 0.4f;
    public const double Window = 1.5;
    public const double Hop = 0.5;
    /// Known voices are checked window by window in any part at least this long…
    public const double MinPart = 2.5;
    /// …and a voice counts once it holds this long (a reply cutting in is often just a second).
    public const double Hold = 1.0;
    public const double MinPiece = 1.0;
    /// A cut this close to a sentence end moves onto it, so words aren't split.
    public const double Snap = 0.8;
    /// How sure a match to a known voice must be: whole sentences, then short windows.
    public const float SentenceSim = 0.5f, SentenceMargin = 0.05f;
    public const float WindowSim = 0.45f, WindowMargin = 0.08f;

    private const int Rate = Recognizer.SampleRate;

    /// Sample offsets where another person starts talking. `sentenceEnds`: seconds into the clip.
    public List<int> Points(float[] samples, IReadOnlyList<double> sentenceEnds)
    {
        // 1–2: sentence by sentence.
        var edges = new List<int> { 0 };
        foreach (var e in sentenceEnds)
        {
            var at = (int)(e * Rate);
            if (at - edges[^1] >= MinSentence * Rate && samples.Length - at >= MinSentence * Rate) edges.Add(at);
        }
        edges.Add(samples.Length);
        var cuts = new List<int>();
        if (edges.Count > 2)
        {
            var prints = new float[]?[edges.Count - 1];
            var voices = new int?[edges.Count - 1];
            var checkVoices = knownVoices?.Invoke() != false;
            for (var i = 0; i + 1 < edges.Count; i++)
            {
                prints[i] = embed(samples[edges[i]..edges[i + 1]]);
                voices[i] = checkVoices && prints[i] is { } p ? nearest(p, SentenceSim, SentenceMargin) : null;
            }
            for (var i = 0; i + 1 < prints.Length; i++)
            {
                bool change;
                if (voices[i] is { } a && voices[i + 1] is { } b) change = a != b;
                else if (prints[i] is { } x && prints[i + 1] is { } y) change = Dot(x, y) < SentencesDiffer;
                else change = false;
                if (change) cuts.Add(edges[i + 1]);
            }
        }
        // 3: inside each part, where the known voice changes (or, before any voice is known, where
        // neighbouring windows stop sounding alike). A reply often follows with no pause and no
        // punctuation between, so this finds what the sentence ends miss.
        var bounds = new List<int> { 0 };
        bounds.AddRange(cuts);
        bounds.Add(samples.Length);
        var all = new List<int>(cuts);
        var ends = sentenceEnds.Select(e => (int)(e * Rate)).ToList();
        for (var i = 0; i + 1 < bounds.Count; i++)
        {
            int from = bounds[i], to = bounds[i + 1];
            if (to - from < MinPart * Rate) continue;
            var inner = ByVoices(samples, from, to);
            if (inner == null)
            {
                if (to - from < TurnSplitter.MinLine * Rate) continue;
                inner = TurnSplitter.Points(samples[from..to], embed).Select(p => p + from).ToList();
            }
            foreach (var cut in inner)
            {
                // Onto a nearby sentence end, if one is close and inside this part.
                var near = ends.Where(e => e > from + MinPiece * Rate && e < to - MinPiece * Rate)
                               .OrderBy(e => Math.Abs(e - cut)).FirstOrDefault(-1);
                all.Add(near >= 0 && Math.Abs(near - cut) <= Snap * Rate ? near : cut);
            }
        }
        all = all.Distinct().ToList();
        all.Sort();
        return all;
    }

    /// Windows matched to known voices; null when no window could be matched (no voices known yet).
    private List<int>? ByVoices(float[] s, int from, int to)
    {
        if (knownVoices?.Invoke() == false) return null;
        int w = (int)(Window * Rate), hop = (int)(Hop * Rate), hold = (int)(Hold * Rate);
        var runs = new List<(int Voice, int Start, int End)>();   // sample range each run covers
        var anyKnown = false;
        for (var st = from; st + w <= to; st += hop)
        {
            if (embed(s[st..(st + w)]) is not { } p || nearest(p, WindowSim, WindowMargin) is not { } v) continue;
            anyKnown = true;
            if (runs.Count > 0 && runs[^1].Voice == v) runs[^1] = (v, runs[^1].Start, st + w);
            else runs.Add((v, st, st + w));
        }
        if (!anyKnown) return null;
        // A voice that doesn't hold for long enough is noise: it joins the run before it.
        for (var i = runs.Count - 1; i >= 0 && runs.Count > 1; i--)
        {
            if (runs[i].End - runs[i].Start >= hold) continue;
            var j = i > 0 ? i - 1 : i + 1;
            runs[j] = (runs[j].Voice, Math.Min(runs[i].Start, runs[j].Start), Math.Max(runs[i].End, runs[j].End));
            runs.RemoveAt(i);
        }
        for (var i = runs.Count - 1; i > 0; i--)
            if (runs[i].Voice == runs[i - 1].Voice)
            {
                runs[i - 1] = (runs[i].Voice, runs[i - 1].Start, runs[i].End);
                runs.RemoveAt(i);
            }
        var points = new List<int>();
        int minPiece = (int)(MinPiece * Rate);
        for (var i = 1; i < runs.Count; i++)
        {
            // The windows overlap: the change is in the middle of where the two runs meet.
            var cut = (runs[i - 1].End + runs[i].Start) / 2;
            if (cut - from >= minPiece && to - cut >= minPiece) points.Add(cut);
        }
        return points;
    }

    private static float Dot(float[] a, float[] b)
    {
        float d = 0;
        for (var k = 0; k < a.Length; k++) d += a[k] * b[k];
        return d;
    }
}

/// Runs voiceprints and hands back a voice per line, for one meeting at a time.
public sealed class SpeakerTagger(Func<Voiceprints?> model)
{
    private VoiceClusterer clusterer = new();
    private readonly object gate = new();

    /// A stray voice was folded into a main one: lines with `from` now belong to `into`.
    public event Action<int, int>? Merged;

    /// A new meeting: forget the voices of the last one.
    public void Reset()
    {
        lock (gate) clusterer = new VoiceClusterer();
    }

    /// Resuming an existing ended meeting: reserve existing speaker IDs and preload saved voiceprints.
    public void Seed(Session session)
    {
        var nextId = SpeakerLabels.NextVoiceId(session);
        Dictionary<int, float[]>? centroids = null;
        if (session.VoiceVectors is { Count: > 0 })
        {
            centroids = new Dictionary<int, float[]>();
            foreach (var (k, vec) in session.VoiceVectors)
                if (int.TryParse(k, out var id) && id >= 0 && vec is { Length: > 0 })
                    centroids[id] = vec;
        }
        lock (gate)
        {
            clusterer = new VoiceClusterer();
            clusterer.Seed(nextId, centroids);
        }
    }

    public void Merge(int from, int into)
    {
        lock (gate) clusterer.Merge(from, into);
    }

    /// Returns the unit-normalized voiceprint centroid for `voice` in the active meeting, if available.
    public float[]? CentroidOf(int voice)
    {
        lock (gate)
        {
            if (voice < 0 || voice >= clusterer.Sums.Count) return null;
            return VoiceLibrary.Normalize(clusterer.Sums[voice]);
        }
    }

    /// Whether at least two voices have enough lines to compare short windows against.
    public bool HasKnownVoices
    {
        get { lock (gate) return clusterer.Known >= 2; }
    }

    /// Creates a TurnFinder wired to this tagger's known-voice short-circuit.
    public TurnFinder CreateTurnFinder(Func<float[], float[]?> embed) => new(embed, Nearest, () => HasKnownVoices);

    /// Which known voice a stretch of audio sounds like, without counting it (for finding where the
    /// speaker changes inside a line). Null with fewer than two known voices or when unsure.
    public int? Nearest(float[] voiceprint, float minSim, float margin)
    {
        lock (gate) return clusterer.Known >= 2 ? clusterer.Nearest(voiceprint, minSim, margin) : null;
    }

    /// The voice of a line; nil when unsure. It counts towards that voice.
    public int? Voice(float[] samples) => Voice(samples, null, null, out _);

    internal int? Voice(float[] samples, SessionStore? store, string? sessionId, out float[]? measurement)
    {
        measurement = null;
        var m = model();
        if (m == null) return null;
        float[]? v;
        try { v = m.Embed(samples); }
        catch (Exception e)
        {
            Log.Debug($"voiceprint failed ({e.GetType().Name})");
            return null;
        }
        if (v == null) return null;
        measurement = v;
        List<(int From, int Into)> merged = [];
        int? Assign(Session? s)
        {
            lock (gate)
            {
                var seconds = samples.Length / (double)Recognizer.SampleRate;
                var index = s == null ? clusterer.Label(v, seconds) : clusterer.Label(v, seconds, s);
                merged = clusterer.FoldStrays(s == null ? null : SpeakerLabels.ProtectedVoices(s));
                return index;
            }
        }
        var voice = store != null && sessionId != null ? store.AssignLiveVoice(sessionId, Assign) : Assign(null);
        foreach (var (from, into) in merged)
        {
            Log.Debug($"speakers: stray voice {from} folded into {into}");
            Merged?.Invoke(from, into);
        }
        return voice;
    }
}

/// What the transcript shows for the other side's lines. A voice gets a number once it has
/// `ShownAfter` substantive lines, even when it is the only one: people want to see the feature at
/// work from the first minute. A stray voice from one short noise never reaches two real lines.
/// Numbers follow the order voices reached `ShownAfter` lines, so a number never moves once shown.
public static class SpeakerLabels
{
    public const int ShownAfter = 2;

    /// A line long enough to say whose voice it is: three words, or four CJK characters.
    /// Zero-allocation single-pass scan over ReadOnlySpan&lt;char&gt;.
    public static bool Substantive(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var span = text.AsSpan();
        var words = 0;
        var cjk = 0;
        var inWord = false;
        var wordHasLetter = false;
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (c is >= '぀' and <= 'ヿ' or >= '一' and <= '鿿' or >= '가' and <= '힣')
            {
                if (++cjk >= 4) return true;
            }
            if (char.IsWhiteSpace(c))
            {
                if (inWord && wordHasLetter && ++words >= 3) return true;
                inWord = false;
                wordHasLetter = false;
            }
            else
            {
                inWord = true;
                if (!wordHasLetter && char.IsLetter(c)) wordHasLetter = true;
            }
        }
        if (inWord && wordHasLetter) words++;
        return words >= 3;
    }

    /// Voice id → 1-based speaker number, for the voices on show. Auto-detected voices appear once
    /// they have at least <see cref="ShownAfter"/> substantive lines; user-named voices appear from
    /// their very first line so manually created/reassigned speakers show up immediately.
    public static Dictionary<int, int> VoiceNumbers(IReadOnlyList<TranscriptLine> lines, IReadOnlyDictionary<string, string>? namedVoices = null)
    {
        var count = new Dictionary<int, int>();
        var firstSeen = new Dictionary<int, int>();
        var reached = new Dictionary<int, int>();
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.Speaker != "them" || l.Voice is not { } v) continue;
            firstSeen.TryAdd(v, i);
            if (!Substantive(l.Src)) continue;
            count[v] = count.GetValueOrDefault(v) + 1;
            if (count[v] == ShownAfter) reached[v] = i;
        }
        if (namedVoices != null)
        {
            foreach (var (v, idx) in firstSeen)
            {
                if (!reached.ContainsKey(v) && namedVoices.TryGetValue(v.ToString(), out var nm) && !string.IsNullOrWhiteSpace(nm))
                    reached[v] = idx;
            }
        }
        return reached.OrderBy(kv => kv.Value).Select((kv, i) => (kv.Key, i + 1)).ToDictionary(x => x.Key, x => x.Item2);
    }

    public static Dictionary<int, int> VoiceNumbers(Session s) => VoiceNumbers(s.Lines, s.VoiceNames);

    /// Line id → 1-based speaker number; lines without one show as 对方.
    public static Dictionary<string, int> Numbers(IReadOnlyList<TranscriptLine> lines, IReadOnlyDictionary<string, string>? namedVoices = null)
    {
        var number = VoiceNumbers(lines, namedVoices);
        var outp = new Dictionary<string, int>();
        foreach (var l in lines)
            if (l.Speaker == "them" && l.Voice is { } v && number.TryGetValue(v, out var n)) outp[l.Id] = n;
        return outp;
    }

    public static Dictionary<string, int> Numbers(Session s) => Numbers(s.Lines, s.VoiceNames);

    /// Allocates a fresh unused numeric voice id for a session (for creating a new speaker manually).
    public static int NextVoiceId(Session s)
    {
        var max = -1;
        foreach (var l in s.Lines)
            if (l.Voice is { } v && v > max) max = v;
        static void Scan<T>(Dictionary<string, T>? dict, ref int maxId)
        {
            if (dict == null) return;
            foreach (var key in dict.Keys)
                if (int.TryParse(key, out var v) && v > maxId) maxId = v;
        }
        Scan(s.VoiceNames, ref max);
        Scan(s.VoiceGuesses, ref max);
        Scan(s.VoiceVectors, ref max);
        return Math.Max(max + 1, s.NextLiveVoice);
    }

    internal static HashSet<int> ProtectedVoices(Session s)
    {
        var keep = new HashSet<int>();
        if (s.VoiceNames != null)
            foreach (var key in s.VoiceNames.Keys)
                if (int.TryParse(key, out var id)) keep.Add(id);
        if (s.VoiceGuesses != null)
            foreach (var (key, guess) in s.VoiceGuesses)
                if (guess.FromLibrary && int.TryParse(key, out var id)) keep.Add(id);
        foreach (var line in s.Lines)
            if (line.ManualSpeaker && line.Voice is { } v) keep.Add(v);
        return keep;
    }

    /// Speaker number → name: the user's, else the AI's guess (unless the user turned it down).
    public static Dictionary<int, string> Names(Session s)
    {
        var outp = new Dictionary<int, string>();
        if (s.VoiceNames == null && s.VoiceGuesses == null) return outp;
        var guessed = new Dictionary<int, (string Name, int Lines)>();
        foreach (var (v, n) in VoiceNumbers(s))
        {
            if (s.VoiceNames?.TryGetValue(v.ToString(), out var mine) == true)
            {
                if (mine.Length > 0) outp[n] = mine;
            }
            else if (s.VoiceGuesses?.TryGetValue(v.ToString(), out var g) == true)
            {
                guessed[n] = (g.Name, s.Lines.Count(l => l.Speaker == "them" && l.Voice == v));
            }
        }
        // The AI's guesses never name two voices alike (meetings saved before it was kept from doing
        // so): the voice with more lines keeps the name, and a name the user gave is never doubled.
        foreach (var (n, g) in guessed.OrderByDescending(kv => kv.Value.Lines).ThenBy(kv => kv.Key))
            if (!outp.Values.Any(x => string.Equals(x.Trim(), g.Name.Trim(), StringComparison.CurrentCultureIgnoreCase))) outp[n] = g.Name;
        return outp;
    }

    /// Resolves the effective speaker display mode for a meeting (its own override, else the global default).
    public static SpeakerDisplayMode DisplayModeOf(Session? s, SpeakerDisplayMode fallback) =>
        s?.SpeakerDisplay ?? fallback;

    /// Formats a speaker label under the requested display mode:
    /// Name -> "何同学", NameWithNumber -> "何同学（发言人 1）", NumberOnly -> "发言人 1".
    public static string Format(int number, string? name, SpeakerDisplayMode mode, Func<int, string>? numbered = null)
    {
        var numLabel = numbered != null ? numbered(number) : $"发言人 {number}";
        var trimmed = name?.Trim() ?? "";
        return mode switch
        {
            SpeakerDisplayMode.NumberOnly => numLabel,
            SpeakerDisplayMode.NameWithNumber => trimmed.Length > 0 ? $"{trimmed}（{numLabel}）" : numLabel,
            _ => trimmed.Length > 0 ? trimmed : numLabel,
        };
    }

    /// "George", "George（发言人 2）", or "发言人 2".
    public static string Label(int number, IReadOnlyDictionary<int, string> names, SpeakerDisplayMode mode = SpeakerDisplayMode.Name, Func<int, string>? numbered = null) =>
        Format(number, names.TryGetValue(number, out var n) ? n : null, mode, numbered);

    private static readonly System.Text.RegularExpressions.Regex NumberedSpeaker = new(@"发言人\s?(\d+)");
    private static readonly System.Text.RegularExpressions.Regex AnyNumberedSpeaker = new(@"(?:发言人|Speaker)\s*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// "发言人1 说…" with the name given since: "测试 说…". Unnamed speakers stay as they are.
    public static string WithNames(string text, IReadOnlyDictionary<int, string> names) =>
        FormatText(text, names, SpeakerDisplayMode.Name);

    /// Builds a reusable single-pass text formatter so regex compilation happens once per notes/search operation.
    internal static Func<string, string> BuildTextFormatter(IReadOnlyDictionary<int, string> names, SpeakerDisplayMode mode, Func<int, string>? numbered = null)
    {
        if (names.Count == 0 && mode != SpeakerDisplayMode.NumberOnly)
            return static s => s;

        var valid = names
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .Select(kv => (Number: kv.Key, Name: kv.Value.Trim()))
            .ToList();
        if (valid.Count == 0)
        {
            if (numbered == null) return static s => s;
            return text => text.Length == 0 ? text
                : NumberedSpeaker.Replace(text, m => int.TryParse(m.Groups[1].Value, out var n) ? numbered(n) : m.Value);
        }

        // Build one alternation ordered longest-first so compound forms ("何同学（发言人 1）") and longer names
        // always win over shorter substrings, preventing double-wrapping or partial replacement.
        var byNumber = valid.ToDictionary(x => x.Number, x => x.Name);
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>(valid.Count * 2 + 1);
        var ordered = valid.OrderByDescending(x => x.Name.Length).ToList();
        foreach (var (num, name) in ordered)
        {
            byName.TryAdd(name, num);
            var esc = System.Text.RegularExpressions.Regex.Escape(name);
            var asciiWord = name.All(c => c < 128 && (char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.'));
            var boundStart = asciiWord ? @"(?<![A-Za-z0-9_])" : "";
            var boundEnd = asciiWord ? @"(?![A-Za-z0-9_])" : "";
            parts.Add($@"{boundStart}{esc}\s*[（(]\s*(?:发言人|Speaker)\s*{num}\s*[）)]");
        }
        parts.Add(@"发言人\s?\d+");
        foreach (var (_, name) in ordered)
        {
            var esc = System.Text.RegularExpressions.Regex.Escape(name);
            var asciiWord = name.All(c => c < 128 && (char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.'));
            var boundStart = asciiWord ? @"(?<![A-Za-z0-9_])" : "";
            var boundEnd = asciiWord ? @"(?![A-Za-z0-9_])" : "";
            parts.Add($"{boundStart}{esc}{boundEnd}");
        }

        var pattern = new System.Text.RegularExpressions.Regex(string.Join("|", parts), System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return text =>
        {
            if (text.Length == 0) return text;
            return pattern.Replace(text, m =>
            {
                var val = m.Value;
                var numMatch = AnyNumberedSpeaker.Match(val);
                if (numMatch.Success && int.TryParse(numMatch.Groups[1].Value, out var n))
                {
                    if (byNumber.TryGetValue(n, out var mappedName))
                        return Format(n, mappedName, mode, numbered);
                    return numbered != null ? numbered(n) : val;
                }
                if (byName.TryGetValue(val.Trim(), out var matchedNum) && byNumber.TryGetValue(matchedNum, out var canonicalName))
                    return Format(matchedNum, canonicalName, mode, numbered);
                return val;
            });
        };
    }

    /// Rewrites speaker references in text to the chosen display mode in a single idempotent pass:
    /// handles "发言人1", "何同学", and "何同学（发言人 1）" cleanly in either direction (including anonymising to NumberOnly).
    public static string FormatText(string text, IReadOnlyDictionary<int, string> names, SpeakerDisplayMode mode, Func<int, string>? numbered = null)
    {
        if (text.Length == 0 || (names.Count == 0 && mode != SpeakerDisplayMode.NumberOnly)) return text;
        return BuildTextFormatter(names, mode, numbered)(text);
    }

    /// The notes as they should read now. The AI writes them with the labels of the moment ("发言人1" or
    /// a known name), and switching speaker names or display mode updates them everywhere without rewriting
    /// the stored notes. Returns a copy; the stored notes are left alone.
    public static MeetingNotes WithNames(MeetingNotes notes, IReadOnlyDictionary<int, string> names) =>
        FormatNotes(notes, names, SpeakerDisplayMode.Name);

    public static MeetingNotes FormatNotes(MeetingNotes notes, IReadOnlyDictionary<int, string> names, SpeakerDisplayMode mode, Func<int, string>? numbered = null)
    {
        if (names.Count == 0 && numbered == null && mode != SpeakerDisplayMode.NumberOnly) return notes;
        var format = BuildTextFormatter(names, mode, numbered);
        string R(string s) => format(s);
        string? Rn(string? s) => s == null ? null : format(s);
        List<NoteItem> CloneItems(List<NoteItem> items)
        {
            var copy = new List<NoteItem>(items.Count);
            foreach (var i in items)
            {
                copy.Add(new NoteItem
                {
                    Text = R(i.Text),
                    Owner = Rn(i.Owner),
                    Due = Rn(i.Due),
                    Support = i.Support,
                    T = i.T,
                    Done = i.Done,
                });
            }
            return copy;
        }

        var c = new MeetingNotes
        {
            Title = Rn(notes.Title),
            Summary = R(notes.Summary),
            TemplateId = notes.TemplateId,
            Covered = notes.Covered,
            UpdatedAt = notes.UpdatedAt,
            Final = notes.Final,
            Topics = new List<NoteTopic>(notes.Topics.Count),
            Conclusions = CloneItems(notes.Conclusions),
            Todos = CloneItems(notes.Todos),
            Terms = new List<NoteTerm>(notes.Terms.Count),
        };
        foreach (var t in notes.Topics)
        {
            Fishbone? fishbone = null;
            if (t.Fishbone is { } f)
            {
                fishbone = new Fishbone
                {
                    Question = R(f.Question),
                    Branches = f.Branches.Select(b => new FishboneBranch
                    {
                        Label = R(b.Label),
                        Detail = R(b.Detail),
                        T = b.T,
                        Support = b.Support,
                    }).ToList(),
                };
            }
            c.Topics.Add(new NoteTopic
            {
                Start = t.Start,
                Title = R(t.Title),
                Summary = R(t.Summary),
                Points = t.Points.Select(R).ToList(),
                PointTimes = t.PointTimes == null ? null : new List<double?>(t.PointTimes),
                Fishbone = fishbone,
            });
        }
        if (notes.Sections != null)
        {
            c.Sections = new List<NoteSection>(notes.Sections.Count);
            foreach (var s in notes.Sections)
            {
                c.Sections.Add(new NoteSection
                {
                    Key = s.Key,
                    Title = R(s.Title),
                    Style = s.Style,
                    Items = CloneItems(s.Items),
                });
            }
        }
        foreach (var term in notes.Terms)
        {
            var formattedName = R(term.Name);
            var redactedSpeakerTerm = mode == SpeakerDisplayMode.NumberOnly
                && !string.Equals(formattedName, term.Name, StringComparison.Ordinal);
            c.Terms.Add(new NoteTerm
            {
                Name = formattedName,
                Note = R(term.Note),
                Heard = redactedSpeakerTerm ? [] : term.Heard.Select(R).ToList(),
            });
        }
        return c;
    }

    /// The name a voice goes by: the user's, else the AI's guess; null when it has none.
    public static string? NameOf(Session s, int voice)
    {
        if (s.VoiceNames?.TryGetValue(voice.ToString(), out var mine) == true) return mine.Length > 0 ? mine : null;
        return s.VoiceGuesses?.TryGetValue(voice.ToString(), out var g) == true ? g.Name : null;
    }

    // Only two names given by a person are evidence for a destructive merge.
    public static int? ConfirmedTwin(Session s, int voice, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || s.VoiceNames == null) return null;
        foreach (var v in VoiceNumbers(s).OrderBy(p => p.Value).Select(p => p.Key))
            if (v != voice && string.Equals(s.VoiceNames.GetValueOrDefault(v.ToString())?.Trim(), name,
                StringComparison.CurrentCultureIgnoreCase)) return v;
        return null;
    }

    internal static void SetName(Session s, int voice, string name)
    {
        name = name.Trim();
        var key = voice.ToString();
        (s.VoiceNames ??= new())[key] = name;
        if (s.VoiceGuesses != null)
        {
            s.VoiceGuesses.Remove(key);
            if (name.Length > 0)
            {
                foreach (var (other, guess) in s.VoiceGuesses.ToArray())
                    if (!s.VoiceNames.ContainsKey(other) &&
                        string.Equals(guess.Name.Trim(), name, StringComparison.CurrentCultureIgnoreCase))
                    {
                        s.VoiceGuesses.Remove(other);
                        s.VoiceNames[other] = "";
                    }
            }
        }
        s.NotesVersion++;
    }

    /// Another voice on show that already goes by `name`: the user giving a second voice the same
    /// name says they are one person. Null when there is none.
    public static int? NamedAlike(Session s, int voice, string name)
    {
        name = name.Trim();
        if (name.Length == 0) return null;
        foreach (var v in VoiceNumbers(s).OrderBy(kv => kv.Value).Select(kv => kv.Key))
            if (v != voice && string.Equals(NameOf(s, v)?.Trim(), name, StringComparison.CurrentCultureIgnoreCase)) return v;
        return null;
    }

    /// Two voices are one person: `from`'s lines move to `into`, with its name if `into` has none.
    /// Speaker numbers are counted again (a later voice may move up one), so the notes, written with
    /// the numbers of the moment ("发言人3"), are renumbered to keep naming the same people.
    public static void MergeVoice(Session s, int from, int into)
    {
        if (from == into) return;
        var before = VoiceNumbers(s);
        foreach (var l in s.Lines)
            if (l.Speaker == "them" && l.Voice == from) l.Voice = into;
        static void Move<T>(Dictionary<string, T>? d, int from, int into)
        {
            if (d == null || !d.Remove(from.ToString(), out var v)) return;
            d.TryAdd(into.ToString(), v);
        }
        Move(s.VoiceNames, from, into);
        Move(s.VoiceGuesses, from, into);
        if (s.Notes != null)
        {
            var after = VoiceNumbers(s);
            var renumber = new Dictionary<int, string>();
            foreach (var (v, n) in before)
                if (after.TryGetValue(v == from ? into : v, out var now) && now != n) renumber[n] = $"发言人{now}";
            if (renumber.Count > 0) s.Notes = WithNames(s.Notes, renumber);
        }
        s.NotesVersion++;
    }

    /// What a line shows as its speaker: 我, a speaker's name/number under `mode`, or 发言人 while the voice has no number yet.
    public static string Who(TranscriptLine l, IReadOnlyDictionary<string, int> numbers, IReadOnlyDictionary<int, string> names,
        SpeakerDisplayMode mode = SpeakerDisplayMode.Name, Func<int, string>? numbered = null, string? meLabel = null, string? fallbackLabel = null) =>
        l.Speaker == "me" ? (meLabel ?? "我") : numbers.TryGetValue(l.Id, out var n) ? Label(n, names, mode, numbered) : (fallbackLabel ?? "发言人");

    public static int ShownCount(IReadOnlyList<TranscriptLine> lines) => Numbers(lines).Values.Distinct().Count();
}

/// Asks the AI who 发言人 1, 2… are, from how people address each other. Only text is sent; a guess is a
/// suggestion the user can change.
public static class SpeakerNameGuess
{
    public const int EvidenceReach = 2;
    /// Introductions ("下面有请…") often precede the guest's first turn by 3–4 lines of banter.
    public const int KeywordEvidenceReach = 4;

    /// Built-in cues that commonly introduce or address a speaker by name.
    public static readonly string[] DefaultKeywords =
    [
        "我是", "我叫", "有请", "介绍一下", "欢迎", "主持人", "嘉宾", "请教",
        "My name is", "This is", "Over to", "Thanks,",
    ];

    /// Effective keywords: built-in defaults when `custom` is null, otherwise the cleaned custom list.
    public static IReadOnlyList<string> EffectiveKeywords(IReadOnlyList<string>? custom)
    {
        if (custom == null) return DefaultKeywords;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>(custom.Count);
        foreach (var raw in custom)
        {
            var k = raw?.Trim() ?? "";
            if (k.Length == 0 || k.Length > 40 || !seen.Add(k)) continue;
            list.Add(k);
        }
        return list;
    }

    /// Parses user-edited keyword text separated by newlines, commas, Chinese commas or semicolons.
    public static List<string> ParseKeywords(string text)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var part in (text ?? "").Split(['\r', '\n', ',', '，', '、', ';', '；'], StringSplitOptions.RemoveEmptyEntries))
        {
            var k = part.Trim();
            if (k.Length == 0 || k.Length > 40 || !seen.Add(k)) continue;
            list.Add(k);
        }
        return list;
    }

    public static bool MatchesKeyword(string text, IReadOnlyList<string> keywords)
    {
        if (string.IsNullOrWhiteSpace(text) || keywords.Count == 0) return false;
        foreach (var kw in keywords)
            if (kw.Length > 0 && text.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// Builds the AI instruction, appending user/default trigger cues when present.
    public static string BuildInstruction(IReadOnlyList<string>? keywords = null)
    {
        var list = keywords ?? [];
        if (list.Count == 0) return Instruction;
        return Instruction + " Pay special attention to lines containing these cues where a speaker is often introduced or addressed: " +
               string.Join(", ", list.Take(40).Select(k => $"\"{k}\"")) + ".";
    }

    private const int CompactWindowThreshold = 30;
    private const int KeywordContextRadius = 6;
    private const int UnnamedSpeakerSampleLines = 5;

    /// Whether a voice already has a user-confirmed name or a voiceprint-library auto match
    /// (ordinary AI guesses stay unresolved so the `refuted` correction channel remains active).
    internal static bool IsResolvedVoice(Session s, int voice)
    {
        var key = voice.ToString();
        return s.VoiceNames?.ContainsKey(key) == true
            || (s.VoiceGuesses?.TryGetValue(key, out var guess) == true && guess.FromLibrary);
    }

    /// The transcript as the AI sees it (focused window around trigger cues + first 5 lines per
    /// unresolved speaker on longer meetings, keeping canonical L# indices within the latest 400 lines);
    /// nil when no voices are shown.
    public static string? Content(Session s) => Content(s, null);

    public static string? Content(Session s, IReadOnlyList<string>? keywords)
    {
        var numbers = SpeakerLabels.Numbers(s);
        if (numbers.Count == 0) return null;
        var lines = s.Lines.Skip(Math.Max(0, s.Lines.Count - 400)).ToList();
        var sb = new System.Text.StringBuilder("Meeting transcript. Speakers: 你 = the user; 发言人N = one person on the other side, told apart by voice; 对方 = someone on the other side, not identified.\n");

        List<int> indices;
        if (lines.Count <= CompactWindowThreshold)
        {
            indices = Enumerable.Range(0, lines.Count).ToList();
        }
        else
        {
            var selected = new SortedSet<int>();
            var cues = EffectiveKeywords(keywords);
            for (var i = 0; i < lines.Count; i++)
            {
                if (!MatchesKeyword(lines[i].Src, cues)) continue;
                var lo = Math.Max(0, i - KeywordContextRadius);
                var hi = Math.Min(lines.Count - 1, i + KeywordContextRadius);
                for (var j = lo; j <= hi; j++) selected.Add(j);
            }

            var voiceNumbers = SpeakerLabels.VoiceNumbers(s);
            var unresolvedCounts = new Dictionary<int, int>();
            foreach (var v in voiceNumbers.Keys)
            {
                if (!IsResolvedVoice(s, v)) unresolvedCounts[v] = 0;
            }
            if (unresolvedCounts.Count > 0)
            {
                for (var i = 0; i < lines.Count; i++)
                {
                    var l = lines[i];
                    if (l.Speaker != "them" || l.Voice is not { } v) continue;
                    if (!unresolvedCounts.TryGetValue(v, out var taken) || taken >= UnnamedSpeakerSampleLines) continue;
                    selected.Add(i);
                    unresolvedCounts[v] = taken + 1;
                }
            }

            if (selected.Count == 0)
            {
                var perVoice = new Dictionary<int, int>();
                for (var i = 0; i < lines.Count; i++)
                {
                    var l = lines[i];
                    if (l.Speaker != "them" || l.Voice is not { } v || !voiceNumbers.ContainsKey(v)) continue;
                    var taken = perVoice.GetValueOrDefault(v);
                    if (taken >= UnnamedSpeakerSampleLines) continue;
                    selected.Add(i);
                    perVoice[v] = taken + 1;
                }
            }
            indices = selected.ToList();
        }

        var prev = -1;
        foreach (var i in indices)
        {
            if (prev >= 0 && i > prev + 1) sb.Append("…\n");
            var l = lines[i];
            var who = l.Speaker == "me" ? "你" : numbers.TryGetValue(l.Id, out var n) ? $"发言人{n}" : "对方";
            sb.Append($"[L{i + 1} {TranscriptExport.Clock(l.T)} {who}] {l.Src}\n");
            prev = i;
        }
        return sb.ToString();
    }

    public const string Instruction =
        "Who are the people labelled 发言人N? Name one only when the transcript makes it clear: they " +
        "introduce themselves on a line labelled with their own 发言人N; someone addresses them by name just " +
        "before or after they speak (\"Thanks, George\" right after 发言人1's answer: 发言人1 is George); " +
        "or others name them as they speak. A name on a 对方 line, or far from any line of 发言人N (an advert, " +
        "a clip, people introducing themselves on another show), is not theirs. Speech recognition writes " +
        "names by ear and often misspells them: for a public figure (an official, an executive, a presenter) " +
        "recognisable from the name and what is said, write the name as the news spells it (\"Jensen Hwang\" " +
        "→ \"Jensen Huang\"); otherwise as written. Leave out anyone " +
        "you are unsure of. Reply as JSON: {\"speakers\": [{\"speaker\": 2, \"name\": \"George\", \"evidence\": \"L12\"}]}, " +
        "the evidence being the line with the name; an empty list if none. Check each name's spelling before replying.";

    public static Dictionary<int, VoiceGuess> Parse(string reply, Session s, IReadOnlyList<string>? keywords = null) => Read(reply, s, keywords).Found;

    /// A guess kept in the meeting. Two voices never share a name the AI gave (one person in two
    /// colours, both called the same, issue #5): a name another voice already goes by stays with the
    /// one with more lines, and a name the user gave is never taken. Whether two voices are one
    /// person is the user's to say (by naming them alike): a wrong merge could not be undone.
    public static void Put(Session s, int voice, VoiceGuess guess)
    {
        if (s.VoiceNames?.ContainsKey(voice.ToString()) == true ||
            s.VoiceGuesses?.GetValueOrDefault(voice.ToString())?.FromLibrary == true) return;
        s.VoiceGuesses ??= new();
        if (SpeakerLabels.NamedAlike(s, voice, guess.Name) is { } other)
        {
            int Count(int v) => s.Lines.Count(l => l.Speaker == "them" && l.Voice == v);
            if (s.VoiceNames?.ContainsKey(other.ToString()) == true ||
                s.VoiceGuesses.GetValueOrDefault(other.ToString())?.FromLibrary == true ||
                Count(other) >= Count(voice)) return;
            s.VoiceGuesses.Remove(other.ToString());
        }
        s.VoiceGuesses[voice.ToString()] = guess;
        s.NotesVersion++;
    }

    // New lines arriving while the service is thinking are fine. An edit to the
    // speaker assignments or evidence it actually saw invalidates its reply.
    internal static bool EvidenceCurrent(Session request, Session current)
    {
        if (current.Lines.Count < request.Lines.Count) return false;
        for (int i = Math.Max(0, request.Lines.Count - 400); i < request.Lines.Count; i++)
        {
            var a = request.Lines[i];
            var b = current.Lines[i];
            if (a.Id != b.Id || a.T != b.T || a.Src != b.Src || a.Speaker != b.Speaker || a.Voice != b.Voice)
                return false;
        }
        return true;
    }

    /// Voice id → guess. A name with no line of that voice near its evidence is refuted; a name given
    /// to two voices goes to the one with more lines.
    public static (Dictionary<int, VoiceGuess> Found, Dictionary<int, string> Refuted) Read(string reply, Session s, IReadOnlyList<string>? keywords = null)
    {
        var found = new Dictionary<int, VoiceGuess>();
        var refuted = new Dictionary<int, string>();
        var root = AiJson.ParseObject(reply);
        if (root?["speakers"] is not JsonArray list) return (found, refuted);
        var voiceOf = SpeakerLabels.VoiceNumbers(s).ToDictionary(kv => kv.Value, kv => kv.Key);
        var lines = s.Lines.Skip(Math.Max(0, s.Lines.Count - 400)).ToList();
        var cueList = keywords ?? [];
        int Count(int v) => s.Lines.Count(l => l.Voice == v);
        static string Text(JsonNode? n) => n is JsonValue jv ? jv.ToString() : "";
        foreach (var item in list.OfType<JsonObject>())
        {
            if (!AiJson.TryReadInt(item["speaker"], out var number) || !voiceOf.TryGetValue(number, out var v)) continue;
            if (!AiJson.TryCleanSingleLine(Text(item["name"]), 40, out var name) || name.Length == 0) continue;
            var e = Text(item["evidence"]);
            var digits = new string(e.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
            var ok = int.TryParse(digits, out var ln) && ln - 1 >= 0 && ln - 1 < lines.Count;
            var i = ln - 1;
            var reach = ok && MatchesKeyword(lines[i].Src, cueList) ? KeywordEvidenceReach : EvidenceReach;
            if (!ok || !lines.Skip(Math.Max(0, i - reach)).Take(Math.Min(lines.Count - 1, i + reach) - Math.Max(0, i - reach) + 1)
                    .Any(l => l.Speaker == "them" && l.Voice == v))
            {
                refuted[v] = name;
                continue;
            }
            var other = found.FirstOrDefault(kv => kv.Value.Name == name);
            if (other.Value != null)
            {
                if (Count(other.Key) >= Count(v)) continue;
                found.Remove(other.Key);
            }
            var l0 = lines[i];
            var quote = l0.Src.Length > 60 ? l0.Src[..60] + "…" : l0.Src;
            found[v] = new VoiceGuess(name, $"{TranscriptExport.Clock(l0.T)} “{quote}”");
        }
        return (found, refuted);
    }
}

/// Asks the AI for names on its own: on trigger keywords (shortly after the addressed person replies),
/// every 20 lines, and once more when the meeting ends. Guesses go into `Session.VoiceGuesses`.
public sealed class SpeakerNamer(AiClient ai, SessionStore store)
{
    private static readonly TimeSpan KeywordCooldown = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, int> askedAt = new();
    private readonly Dictionary<string, DateTime> lastAskedUtc = new();
    private readonly Dictionary<string, int> armedAtLine = new();
    private readonly HashSet<string> busy = [];

    /// Active trigger keywords (defaults when null). Wired to AppSettings.SpeakerNameKeywords.
    public Func<IReadOnlyList<string>?>? Keywords { get; set; }
    /// Raised after new or updated guesses are written into a session.
    public event Action<string>? Guessed;

    /// Called when a finished line lands: arms an early guess when a trigger keyword appears, else falls back to the 20-line cadence.
    public void OnLine(string id, string text, bool hasVoice)
    {
        if (!ai.HasKey || store.Get(id) is not { AutomaticNotesDisabled: false } s) return;
        var kw = SpeakerNameGuess.EffectiveKeywords(Keywords?.Invoke());
        var triggerNow = false;
        lock (busy)
        {
            var count = s.Lines.Count;
            if (SpeakerNameGuess.MatchesKeyword(text, kw))
            {
                // Wait 2 lines so the person introduced or addressed has a chance to speak and get a voice label.
                if (!armedAtLine.ContainsKey(id)) armedAtLine[id] = count + 2;
            }
            if (armedAtLine.TryGetValue(id, out var target) && count >= target)
            {
                var cooled = !lastAskedUtc.TryGetValue(id, out var last) || DateTime.UtcNow - last >= KeywordCooldown;
                if (cooled)
                {
                    armedAtLine.Remove(id);
                    triggerNow = true;
                }
            }
        }
        if (triggerNow) Guess(id, force: true);
        else if (hasVoice) Guess(id);
    }

    public void Guess(string id, bool force = false)
    {
        if (!ai.HasKey || store.Get(id) is not { AutomaticNotesDisabled: false } s) return;
        var kw = SpeakerNameGuess.EffectiveKeywords(Keywords?.Invoke());
        lock (busy)
        {
            if (busy.Contains(id)) return;
            if (!force && s.Lines.Count < askedAt.GetValueOrDefault(id, -1000) + 20) return;
            if (store.Snapshot(id) is not { } latest) return;
            var numbers = SpeakerLabels.VoiceNumbers(latest);
            // Skip voices already named by the user or auto-matched from the voiceprint library;
            // ordinary AI guesses remain eligible so the refuted correction channel stays active.
            if (numbers.Count == 0 || numbers.Keys.All(v => SpeakerNameGuess.IsResolvedVoice(latest, v))) return;
            busy.Add(id);
            askedAt[id] = s.Lines.Count;
            lastAskedUtc[id] = DateTime.UtcNow;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (store.Snapshot(id, freezeLines: true) is not { } snapshot ||
                    SpeakerNameGuess.Content(snapshot, kw) is not { } content) return;
                // No max_tokens cap and generous timeout so speaker name extraction never silently drops.
                var reply = await ai.ChatStructured(content, SpeakerNameGuess.BuildInstruction(kw), AiClient.Priority.Notes,
                    AiJsonSchemas.SpeakerNameGuess, timeout: TimeSpan.FromSeconds(60), reasoning: AiClient.ReasoningHint.Low);
                var (found, refuted) = SpeakerNameGuess.Read(reply, snapshot, kw);
                if (found.Count == 0 && refuted.Count == 0) return;
                store.Mutate(id, x =>
                {
                    if (!SpeakerNameGuess.EvidenceCurrent(snapshot, x)) return;
                    x.VoiceGuesses ??= new();
                    var removedAny = false;
                    foreach (var (v, name) in refuted)
                        if (x.VoiceGuesses.TryGetValue(v.ToString(), out var g) && !g.FromLibrary && g.Name == name)
                        {
                            x.VoiceGuesses.Remove(v.ToString());
                            removedAny = true;
                        }
                    if (removedAny) x.NotesVersion++;
                    foreach (var (v, g) in found) SpeakerNameGuess.Put(x, v, g);
                });
                Log.Debug($"speakers: {found.Count} names guessed");
                Guessed?.Invoke(id);
            }
            catch (Exception e)
            {
                Log.Debug($"speakers: name guess failed {(e as AiException)?.Failure.ToString() ?? e.GetType().Name}");
            }
            finally
            {
                lock (busy) busy.Remove(id);
            }
        });
    }
}
