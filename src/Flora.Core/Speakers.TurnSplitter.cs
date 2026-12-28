using Flora.Speech;

namespace Flora;

public static partial class TurnSplitter
{
    private static void Find(
        float[] s,
        int from,
        int to,
        Func<float[], float[]?> embed,
        float below,
        double window,
        List<int> points,
        Dictionary<(int Start, int Length), float[]?> cache)
    {
        var rate = Recognizer.SampleRate;
        if (to - from < MinLine * rate) return;
        int w = (int)(window * rate), hop = (int)(Hop * rate), minPiece = (int)(MinPiece * rate);
        var starts = new List<int>();
        for (var st = from; st + w <= to; st += hop) starts.Add(st);
        var embs = new float[]?[starts.Count];
        for (var i = 0; i < starts.Count; i++)
        {
            var st = starts[i];
            if (!cache.TryGetValue((st, w), out var emb))
            {
                emb = embed(s[st..(st + w)]);
                cache[(st, w)] = emb;
            }
            embs[i] = emb;
        }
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
        Find(s, from, best, embed, below, window, points, cache);
        Find(s, best, to, embed, below, window, points, cache);
    }
}
