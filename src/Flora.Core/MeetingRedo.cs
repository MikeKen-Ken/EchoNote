using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Flora.Speech;

namespace Flora;

/// After a meeting, who said what is checked again over the whole recording. Live, a line is
/// labelled with the voices heard so far: early in a meeting there are none yet, so quick exchanges
/// then are only split by comparing neighbouring windows (~74% of turns found, against ~91% once the
/// voices are known). Afterwards the meeting's voices are grouped from all its lines at once
/// (`MeetingVoices`), lines still holding two people are cut (and recognized again), and each line
/// gets the voice it sounds most like. (A standard offline diarization, pyannote + global
/// clustering, was tried first: on a two-person Bilibili interview it put both people in one voice,
/// so it isn't used.)
/// A meeting's recording (16 kHz mono 16-bit WAV), read a stretch at a time. Seven hours of it are
/// 1.6 GB as floats: loading it whole made the after-meeting check page the machine for hours.
public sealed class RecordingReader : IDisposable
{
    private readonly FileStream stream;
    private readonly long dataOffset;
    private readonly long sampleCount;
    private readonly object gate = new();

    public RecordingReader(string path)
    {
        stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            Span<byte> riff = stackalloc byte[12];
            if (stream.ReadAtLeast(riff, riff.Length, throwOnEndOfStream: false) != riff.Length
                || !riff[0..4].SequenceEqual("RIFF"u8)
                || !riff[8..12].SequenceEqual("WAVE"u8))
            {
                throw new InvalidDataException("recording is not a RIFF/WAVE file");
            }

            var hasFmt = false;
            var hasData = false;
            long dataBytes = 0;
            Span<byte> chunkHeader = stackalloc byte[8];
            Span<byte> fmt = stackalloc byte[16];

            while (true)
            {
                var headerRead = stream.ReadAtLeast(chunkHeader, chunkHeader.Length, throwOnEndOfStream: false);
                if (headerRead == 0) break;
                if (headerRead < chunkHeader.Length)
                    throw new InvalidDataException("recording has a truncated chunk header");

                var size = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..8]);
                if (size > stream.Length - stream.Position)
                    throw new InvalidDataException("recording has a truncated chunk");

                var id = chunkHeader[0..4];
                if (id.SequenceEqual("fmt "u8))
                {
                    if (size < fmt.Length || stream.ReadAtLeast(fmt, fmt.Length, throwOnEndOfStream: false) != fmt.Length)
                        throw new InvalidDataException("recording has an invalid fmt chunk");

                    var audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(fmt[0..2]);
                    var channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..4]);
                    var sampleRate = BinaryPrimitives.ReadInt32LittleEndian(fmt[4..8]);
                    var bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..16]);
                    if (audioFormat != 1 || channels != 1 || sampleRate != Recognizer.SampleRate || bitsPerSample != 16)
                        throw new InvalidDataException($"recording is {sampleRate} Hz {channels} ch {bitsPerSample}-bit fmt={audioFormat}, not 16 kHz mono 16-bit");

                    hasFmt = true;
                    if (size > fmt.Length) stream.Seek(size - fmt.Length, SeekOrigin.Current);
                }
                else if (id.SequenceEqual("data"u8))
                {
                    dataOffset = stream.Position;
                    dataBytes = size;
                    hasData = true;
                    if (hasFmt) break;
                    stream.Seek(size, SeekOrigin.Current);
                }
                else
                {
                    stream.Seek(size, SeekOrigin.Current);
                }

                // RIFF chunks are word-aligned on disk.
                if ((size & 1) != 0 && stream.Position < stream.Length)
                    stream.Seek(1, SeekOrigin.Current);
            }

            if (!hasFmt || !hasData)
                throw new InvalidDataException("recording is missing required fmt or data chunk");

            sampleCount = dataBytes / 2;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public double Seconds => sampleCount / (double)Recognizer.SampleRate;

    /// The samples from `from` to `to` seconds (clipped to the recording).
    public float[] Slice(double from, double to)
    {
        lock (gate)
        {
            var a = Math.Clamp((long)(from * Recognizer.SampleRate), 0, sampleCount);
            var b = Math.Clamp((long)(to * Recognizer.SampleRate), a, sampleCount);
            var bytes = new byte[(b - a) * 2];
            if (bytes.Length == 0) return [];
            stream.Seek(dataOffset + a * 2, SeekOrigin.Begin);
            var read = 0;
            while (read < bytes.Length && stream.Read(bytes, read, bytes.Length - read) is var n and > 0) read += n;
            var samples = new float[read / 2];
            for (var i = 0; i < samples.Length; i++)
                samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 2, 2)) / 32768f;
            return samples;
        }
    }

    public void Dispose() => stream.Dispose();
}

/// A whole meeting's voices, grouped at once after it ends. Live, lines are grouped as they come:
/// early on every voice has a line or two, a line a little unlike them starts a voice of its own,
/// and a voice once started is never undone (issue #5: five people shown as twelve). With every line
/// at hand, lines are grouped by how alike they all are (average linkage on cosine similarity), and
/// the number of people follows from it. On five recordings with the number known (2, 4, about 7
/// and two of 8 people), this gave 2, 4, 8, 7 and 8; on the AMI meeting, whose speakers are
/// annotated, 95% of speech went to the right person against 88% live.
public sealed class MeetingVoices
{
    /// Groups merge while their lines are this alike on average. 0.45–0.55 all did about as well on
    /// those recordings; above, a meeting of eight came out as four or six, below 0.5 the interview
    /// of two came out as three.
    public const float MinSimilarity = 0.5f;
    /// Lines shorter than this are too unsteady to shape the groups; they take the closest one after.
    public const double MinLine = 1.0;
    /// A group with less speech than this in all is a stray (a laugh, a cough, music): its lines go to
    /// the closest group that is a person.
    public const double MinSeconds = 8.0;

    private readonly List<float[]> centroids;

    private MeetingVoices(List<float[]> centroids) => this.centroids = centroids;

    public int Known => centroids.Count;

    /// `prints`: each line's voiceprint (null: none) and its length in seconds.
    public static MeetingVoices Group(IReadOnlyList<(float[]? Print, double Seconds)> prints)
    {
        var used = Enumerable.Range(0, prints.Count)
            .Where(i => IsValidVector(prints[i].Print) && double.IsFinite(prints[i].Seconds) && prints[i].Seconds >= MinLine)
            .ToList();
        if (used.Count == 0) return new MeetingVoices([]);
        var dim = prints[used[0]].Print!.Length;
        used = used.Where(i => prints[i].Print!.Length == dim).ToList();
        if (used.Count == 0) return new MeetingVoices([]);
        var groups = AverageLink(used.Select(i => Unit(prints[i].Print!)).ToList(), MinSimilarity);
        var sums = new Dictionary<int, (float[] Sum, double Seconds)>();
        for (var j = 0; j < used.Count; j++)
        {
            var (p, s) = prints[used[j]];
            if (!sums.TryGetValue(groups[j], out var g)) sums[groups[j]] = g = (new float[dim], 0);
            var u = Unit(p!);
            for (var k = 0; k < dim; k++) g.Sum[k] += u[k] * (float)s;
            sums[groups[j]] = (g.Sum, g.Seconds + s);
        }
        var people = sums.Values.Where(g => g.Seconds >= MinSeconds).ToList();
        if (people.Count == 0) people = [sums.Values.MaxBy(g => g.Seconds)];
        return new MeetingVoices(people.OrderByDescending(g => g.Seconds).Select(g => Unit(g.Sum)).ToList());
    }

    /// The group `v` sounds most like (index), however little.
    public int? Closest(float[] v) => Nearest(v, -1, 0);

    /// The group `v` clearly sounds like: at least `minSim` alike and `margin` ahead of the next.
    public int? Nearest(float[] v, float minSim, float margin)
    {
        if (!IsValidVector(v)) return null;
        var u = Unit(v);
        int best = -1;
        float bestSim = -2, second = -2;
        for (var i = 0; i < centroids.Count; i++)
        {
            if (centroids[i].Length != u.Length) continue;
            var sim = Dot(u, centroids[i]);
            if (!float.IsFinite(sim)) continue;
            if (sim > bestSim) { second = bestSim; bestSim = sim; best = i; }
            else if (sim > second) second = sim;
        }
        return best >= 0 && bestSim >= minSim && (centroids.Count == 1 || bestSim - second >= margin) ? best : null;
    }

    /// Average-linkage grouping of unit vectors: two groups merge while the mean similarity of their
    /// members, pair by pair, is at least `minSim`. For unit vectors that mean is the dot product of
    /// the two groups' sums over the product of their sizes, so a group is kept as its sum and size,
    /// and the nearest-neighbour chain finds the merges in O(n²) time and O(n) memory (a seven-hour
    /// meeting has thousands of lines; their pairwise table alone would be hundreds of MB).
    /// Returns a group number per vector.
    public static int[] AverageLink(IReadOnlyList<float[]> unitVectors, float minSim)
    {
        var n = unitVectors.Count;
        if (n == 0) return [];
        if (n == 1) return [0];

        var dim = unitVectors[0].Length;
        var uniformDim = dim > 0;
        if (uniformDim)
        {
            for (var i = 1; i < n; i++)
            {
                if (unitVectors[i].Length != dim)
                {
                    uniformDim = false;
                    break;
                }
            }
        }

        var size = new int[n];
        var parent = new int[n];
        // Dense active group array with O(1) swap-remove and position lookup replaces HashSet traversal.
        var active = new int[n];
        var pos = new int[n];
        for (var i = 0; i < n; i++)
        {
            size[i] = 1;
            parent[i] = i;
            active[i] = i;
            pos[i] = i;
        }
        var activeCount = n;

        void RemoveActive(int g)
        {
            var idx = pos[g];
            var last = active[--activeCount];
            active[idx] = last;
            pos[last] = idx;
        }

        int MinActive()
        {
            var m = active[0];
            for (var i = 1; i < activeCount; i++)
                if (active[i] < m) m = active[i];
            return m;
        }

        var chain = new List<int>(Math.Min(n, 64));

        if (uniformDim)
        {
            // Flat contiguous buffer maximizes cache locality and enables zero-allocation SIMD Vector<float> dot products.
            var flat = new float[n * dim];
            for (var i = 0; i < n; i++)
                unitVectors[i].CopyTo(flat, i * dim);

            while (activeCount > 1)
            {
                if (chain.Count == 0) chain.Add(MinActive());
                var top = chain[^1];
                var prev = chain.Count > 1 ? chain[^2] : -1;
                var topSpan = flat.AsSpan(top * dim, dim);
                var topSize = (float)size[top];
                int nearest = -1;
                var bestSim = float.NegativeInfinity;

                for (var idx = 0; idx < activeCount; idx++)
                {
                    var g = active[idx];
                    if (g == top) continue;
                    var s = Dot(topSpan, flat.AsSpan(g * dim, dim)) / (topSize * size[g]);
                    if (!float.IsFinite(s)) continue;
                    // Ties go to the one before it on the chain, else the lower number: no cycles.
                    if (s > bestSim || (s == bestSim && (g == prev || (nearest != prev && g < nearest))))
                    {
                        bestSim = s;
                        nearest = g;
                    }
                }
                if (nearest < 0)
                {
                    chain.RemoveAt(chain.Count - 1);
                    RemoveActive(top);
                    continue;
                }
                if (nearest == prev)
                {
                    chain.RemoveAt(chain.Count - 1);
                    chain.RemoveAt(chain.Count - 1);
                    if (bestSim < minSim)
                    {
                        // The closest pair left for both of them is too far apart: both are done.
                        RemoveActive(top);
                        RemoveActive(nearest);
                        continue;
                    }
                    AddInPlace(flat.AsSpan(nearest * dim, dim), topSpan);
                    size[nearest] += size[top];
                    parent[top] = nearest;
                    RemoveActive(top);
                }
                else chain.Add(nearest);
            }
        }
        else
        {
            var sum = new float[n][];
            for (var i = 0; i < n; i++) sum[i] = (float[])unitVectors[i].Clone();

            while (activeCount > 1)
            {
                if (chain.Count == 0) chain.Add(MinActive());
                var top = chain[^1];
                var prev = chain.Count > 1 ? chain[^2] : -1;
                var sumTop = sum[top];
                var topLen = sumTop.Length;
                var topSize = (float)size[top];
                int nearest = -1;
                var bestSim = float.NegativeInfinity;

                for (var idx = 0; idx < activeCount; idx++)
                {
                    var g = active[idx];
                    if (g == top) continue;
                    var sumG = sum[g];
                    if (sumG.Length != topLen) continue;
                    var s = Dot(sumTop, sumG) / (topSize * size[g]);
                    if (!float.IsFinite(s)) continue;
                    if (s > bestSim || (s == bestSim && (g == prev || (nearest != prev && g < nearest))))
                    {
                        bestSim = s;
                        nearest = g;
                    }
                }
                if (nearest < 0)
                {
                    chain.RemoveAt(chain.Count - 1);
                    RemoveActive(top);
                    continue;
                }
                if (nearest == prev)
                {
                    chain.RemoveAt(chain.Count - 1);
                    chain.RemoveAt(chain.Count - 1);
                    if (bestSim < minSim)
                    {
                        RemoveActive(top);
                        RemoveActive(nearest);
                        continue;
                    }
                    AddInPlace(sum[nearest], sumTop);
                    size[nearest] += size[top];
                    parent[top] = nearest;
                    RemoveActive(top);
                }
                else chain.Add(nearest);
            }
        }

        int Root(int i)
        {
            var r = i;
            while (parent[r] != r) r = parent[r];
            while (parent[i] != r)
            {
                var next = parent[i];
                parent[i] = r;
                i = next;
            }
            return r;
        }

        var numbers = new Dictionary<int, int>();
        var result = new int[n];
        for (var i = 0; i < n; i++)
        {
            var r = Root(i);
            if (!numbers.TryGetValue(r, out var g))
                numbers[r] = g = numbers.Count;
            result[i] = g;
        }
        return result;
    }

    private static bool IsValidVector(float[]? v)
    {
        if (v == null || v.Length == 0) return false;
        double sq = 0;
        for (var k = 0; k < v.Length; k++)
        {
            if (!float.IsFinite(v[k])) return false;
            sq += (double)v[k] * v[k];
        }
        return double.IsFinite(sq) && sq > 1e-12;
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var len = a.Length;
        var k = 0;
        float d = 0f;
        if (Vector.IsHardwareAccelerated && len >= Vector<float>.Count)
        {
            var va = MemoryMarshal.Cast<float, Vector<float>>(a);
            var vb = MemoryMarshal.Cast<float, Vector<float>>(b);
            var vCount = va.Length;
            var j = 0;
            var acc0 = Vector<float>.Zero;
            var acc1 = Vector<float>.Zero;
            var acc2 = Vector<float>.Zero;
            var acc3 = Vector<float>.Zero;
            for (; j <= vCount - 4; j += 4)
            {
                acc0 += va[j] * vb[j];
                acc1 += va[j + 1] * vb[j + 1];
                acc2 += va[j + 2] * vb[j + 2];
                acc3 += va[j + 3] * vb[j + 3];
            }
            acc0 += acc1;
            acc2 += acc3;
            acc0 += acc2;
            for (; j < vCount; j++)
                acc0 += va[j] * vb[j];
            d = Vector.Sum(acc0);
            k = vCount * Vector<float>.Count;
        }
        for (; k < len; k++) d += a[k] * b[k];
        return d;
    }

    private static void AddInPlace(Span<float> dst, ReadOnlySpan<float> src)
    {
        var len = dst.Length;
        var k = 0;
        if (Vector.IsHardwareAccelerated && len >= Vector<float>.Count)
        {
            var vd = MemoryMarshal.Cast<float, Vector<float>>(dst);
            var vs = MemoryMarshal.Cast<float, Vector<float>>(src);
            for (var j = 0; j < vd.Length; j++)
                vd[j] += vs[j];
            k = vd.Length * Vector<float>.Count;
        }
        for (; k < len; k++) dst[k] += src[k];
    }

    private static float[] Unit(float[] v)
    {
        double sq = 0;
        for (var k = 0; k < v.Length; k++)
        {
            if (!float.IsFinite(v[k])) return new float[v.Length];
            sq += (double)v[k] * v[k];
        }
        if (!double.IsFinite(sq) || sq <= 0) return new float[v.Length];
        var norm = (float)Math.Sqrt(sq);
        var res = new float[v.Length];
        for (var k = 0; k < v.Length; k++) res[k] = v[k] / norm;
        return res;
    }
}

public static class MeetingRedo
{
    public sealed record Piece(double Start, double End, string Text, string Lang, int? Voice);

    /// Per line id, what it becomes: one piece (maybe a new voice) or several (it held two people).
    public sealed record Plan(Dictionary<string, List<Piece>> Lines, int Relabelled, int Split);

    private const int Rate = Recognizer.SampleRate;

    public static Plan Run(float[] audio, IReadOnlyList<TranscriptLine> lines, Func<float[], float[]?> embed,
        Func<float[], Recognized> recognize) =>
        Run((from, to) =>
        {
            var a = Math.Clamp((int)(from * Rate), 0, audio.Length);
            var b = Math.Clamp((int)(to * Rate), a, audio.Length);
            return audio[a..b];
        }, lines, embed, recognize);

    /// `slice`: the recording between two times (seconds), read when needed, so a meeting of many
    /// hours is never held in memory whole. `step`: called before each line of each pass with how far
    /// it is (done, total); it may block, to make way for a meeting being heard.
    public static Plan Run(Func<double, double, float[]> slice, IReadOnlyList<TranscriptLine> lines, Func<float[], float[]?> embed,
        Func<float[], Recognized> recognize, Action<int, int>? step = null)
    {
        float[] Slice(double from, double to) => slice(from, to);
        var theirs = lines.Where(l => l.Speaker == "them" && l.End is { } e && e > l.T).ToList();
        var total = theirs.Count * 2;
        var done = 0;

        // 1. The meeting's voices, from all its lines at once (`MeetingVoices`).
        var prints = new Dictionary<string, float[]?>();
        foreach (var l in theirs)
        {
            step?.Invoke(done++, total);
            prints[l.Id] = embed(Slice(l.T, l.End!.Value));
        }
        var voices = MeetingVoices.Group(theirs.Select(l => (prints[l.Id], l.End!.Value - l.T)).ToList());
        int? Who(float[]? p) => p == null ? null : voices.Closest(p);
        var finder = new TurnFinder(embed, (v, sim, margin) => voices.Known >= 2 ? voices.Nearest(v, sim, margin) : null, () => voices.Known >= 2);

        // 2. Each line again: cut where the voice changes, then whose each part is (cluster ids).
        var parts = new Dictionary<string, List<(double Start, double End, string Text, string Lang, int? Cluster)>>();
        foreach (var l in theirs)
        {
            step?.Invoke(done++, total);
            var start = l.T;
            var end = l.End!.Value;
            float[]? clip = null;
            IReadOnlyList<int> cuts = [];
            if (voices.Known >= 2 && end - start >= 2 * TurnFinder.MinSentence)
            {
                clip = Slice(start, end);
                if (clip.Length >= 2 * TurnFinder.MinSentence * Rate)
                    cuts = finder.Points(clip, []);
            }
            if (cuts.Count == 0)
            {
                parts[l.Id] = [(start, end, l.Src, l.SrcLang, Who(prints[l.Id]))];
                continue;
            }
            var edges = new List<int> { 0 };
            edges.AddRange(cuts);
            edges.Add(clip!.Length);
            var list = new List<(double, double, string, string, int?)>();
            for (var k = 0; k + 1 < edges.Count; k++)
            {
                var piece = clip[edges[k]..edges[k + 1]];
                var r = recognize(piece);
                var text = HeardText.Clean(r.Text);
                if (!text.Any(char.IsLetter)) continue;
                list.Add((start + edges[k] / (double)Rate, start + edges[k + 1] / (double)Rate, text, r.Lang, Who(embed(piece))));
            }
            parts[l.Id] = list.Count > 0 ? list : [(start, end, l.Src, l.SrcLang, Who(prints[l.Id]))];
        }

        // 3. Clusters onto the live voice numbers, so names given during the meeting stay put.
        var agree = new Dictionary<(int Cluster, int Live), double>();
        foreach (var l in theirs)
            if (l.Voice is { } live && parts[l.Id] is [var only] && only.Cluster is { } c)
                agree[(c, live)] = agree.GetValueOrDefault((c, live)) + (only.End - only.Start);
        var map = new Dictionary<int, int>();
        var used = new HashSet<int>();
        foreach (var ((c, live), _) in agree.OrderByDescending(kv => kv.Value))
        {
            if (map.ContainsKey(c) || used.Contains(live)) continue;
            map[c] = live;
            used.Add(live);
        }
        var next = lines.Select(l => l.Voice ?? -1).Append(-1).Max() + 1;

        var plan = new Dictionary<string, List<Piece>>();
        int relabelled = 0, split = 0;
        foreach (var l in theirs)
        {
            var ps = parts[l.Id].Select(p =>
            {
                int? v = l.Voice;
                if (p.Cluster is { } c)
                {
                    if (!map.TryGetValue(c, out var mapped)) map[c] = mapped = next++;
                    v = mapped;
                }
                return new Piece(p.Start, p.End, p.Text, p.Lang, v);
            }).ToList();
            if (ps.Count > 1) split++;
            else if (ps[0].Voice != l.Voice) relabelled++;
            if (ps.Count > 1 || ps[0].Voice != l.Voice) plan[l.Id] = ps;
        }
        return new Plan(plan, relabelled, split);
    }
}
