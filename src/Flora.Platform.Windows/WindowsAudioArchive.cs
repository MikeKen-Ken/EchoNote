using NAudio.MediaFoundation;
using NAudio.Wave;

namespace Flora;

/// Windows compressed local audio archiver (AAC .m4a ~48 kbps, ~21 MB/hour via Windows Media Foundation)
/// and lightweight seekable playback engine for click-to-replay transcript verification.
public static partial class WindowsAudioArchive
{
    private static bool mfInitialized;
    private static readonly object MfGate = new();

    /// Mixes channel WAVs and compresses them into `<sessionFolder>/audio.m4a` (falls back to `audio.wav` if AAC unavailable).
    public static string? CompressToLocalArchive(string sessionFolder, string?[] wavPaths)
    {
        Directory.CreateDirectory(sessionFolder);
        var tempWav = Path.Combine(sessionFolder, "audio.tmp.wav");
        try
        {
            if (!AudioArchive.MixWavsToMonoPcm16(wavPaths, tempWav)) return null;
            var m4aPath = Path.Combine(sessionFolder, "audio.m4a");
            try
            {
                EnsureMediaFoundation();
                using var reader = new WaveFileReader(tempWav);
                // 48 kbps mono AAC gives crystal-clear voice quality at ~21 MB/hour.
                MediaFoundationEncoder.EncodeToAac(reader, m4aPath, desiredBitRate: 48_000);
                if (File.Exists(m4aPath) && new FileInfo(m4aPath).Length > 128)
                    return m4aPath;
                try { if (File.Exists(m4aPath)) File.Delete(m4aPath); } catch { }
            }
            catch (Exception ex)
            {
                Log.Debug($"audio: AAC encode unavailable ({ex.GetType().Name}), keeping WAV fallback");
                try { if (File.Exists(m4aPath)) File.Delete(m4aPath); } catch { }
            }

            var wavOut = Path.Combine(sessionFolder, "audio.wav");
            File.Move(tempWav, wavOut, overwrite: true);
            return wavOut;
        }
        finally
        {
            try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
        }
    }

    private static void EnsureMediaFoundation()
    {
        lock (MfGate)
        {
            if (mfInitialized) return;
            MediaFoundationApi.Startup();
            mfInitialized = true;
        }
    }
}

/// Pure-managed Hann-windowed WSOLA pitch-preserving time-stretch sample provider.
/// Supports arbitrary interleaved float PCM channel counts, dynamic runtime rate changes,
/// zero-copy pass-through at 1.0x, and clean state reset after seeks.
internal sealed class TimeStretchSampleProvider : ISampleProvider
{
    public const float MinRate = 0.5f;
    public const float MaxRate = 2.5f;
    private const float UnityRateTolerance = 0.001f;

    private readonly ISampleProvider source;
    private readonly Func<double>? getSourceSeconds;
    private readonly int channels;
    private readonly int sampleRate;
    private readonly int hopFrames;
    private readonly int winFrames;
    private readonly int searchFrames;
    private readonly int coarseStride;
    private readonly float[] hann;
    private readonly float[] outBuf;
    private readonly float[] overlapRaw;
    private readonly float[] prevNaturalMono;
    private readonly object gate = new();

    private float[] inBuf;
    private int inCount;
    private bool inEof;
    private int outPos;
    private int outCount;
    private bool hasPrev;
    private double nominalPos;
    private float rate = 1.0f;

    // Tracks source-time anchors keyed by cumulative output frames produced since Reset(),
    // allowing LocalAudioPlayer to report heard audio time instead of decoder read-ahead time.
    private long inputOriginFrame;
    private long outputFramesProduced;
    private readonly (long OutputFrame, double SourceSeconds)[] timeAnchors = new (long, double)[256];
    private int anchorHead;
    private int anchorCount;
    private double anchorBaseSourceSec;
    private double lastHopSourceStartSec;
    private double lastHopSourceEndSec;

    public TimeStretchSampleProvider(ISampleProvider source, float initialRate = 1.0f, Func<double>? getSourceSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.WaveFormat.Channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(source), "Channel count must be positive.");
        if (source.WaveFormat.SampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(source), "Sample rate must be positive.");

        this.source = source;
        this.getSourceSeconds = getSourceSeconds;
        channels = source.WaveFormat.Channels;
        sampleRate = source.WaveFormat.SampleRate;

        // ~40 ms Hann window with exact 50% overlap (hop = 20 ms) guarantees exact COLA sum == 1.0.
        hopFrames = Math.Max(64, (int)Math.Round(sampleRate * 0.020));
        winFrames = hopFrames * 2;
        // ±10 ms search radius spans more than a full human vocal pitch period (~4–12 ms).
        searchFrames = Math.Max(16, (int)Math.Round(sampleRate * 0.010));
        coarseStride = Math.Max(1, sampleRate / 8000);

        hann = new float[winFrames];
        for (var i = 0; i < winFrames; i++)
            hann[i] = 0.5f * (1.0f - MathF.Cos(2.0f * MathF.PI * i / winFrames));

        inBuf = new float[(winFrames + searchFrames * 2 + hopFrames * 4) * channels];
        outBuf = new float[hopFrames * channels];
        overlapRaw = new float[hopFrames * channels];
        prevNaturalMono = new float[hopFrames];
        Rate = initialRate;
    }

    public WaveFormat WaveFormat => source.WaveFormat;

    public float Rate
    {
        get => Volatile.Read(ref rate);
        set => Volatile.Write(ref rate, ClampRate(value));
    }

    internal bool IsEndOfStream
    {
        get
        {
            lock (gate)
                return inEof && outCount == 0 && !hasPrev && inCount == 0;
        }
    }

    internal static float ClampRate(float value) =>
        float.IsFinite(value) ? Math.Clamp(value, MinRate, MaxRate) : 1.0f;

    private static bool IsUnityRate(float value) => MathF.Abs(value - 1.0f) < UnityRateTolerance;

    public void Reset()
    {
        lock (gate) ResetCore(anchorBaseSourceSec);
    }

    private double ReadSourceSecondsSafe(double fallback)
    {
        if (getSourceSeconds == null) return fallback;
        try
        {
            var value = getSourceSeconds();
            return double.IsFinite(value) ? Math.Max(0.0, value) : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    /// Atomically executes `onResetLocked` (e.g. repositioning the underlying stream) and clears
    /// all WSOLA/overlap buffers under the same lock held by `Read`, preventing mixed old/new audio.
    public void ResetWith(Action onResetLocked)
    {
        ArgumentNullException.ThrowIfNull(onResetLocked);
        lock (gate)
        {
            try { onResetLocked(); }
            finally { ResetCore(ReadSourceSecondsSafe(0.0)); }
        }
    }

    public void ResetWith(Action onResetLocked, double newSourceSeconds)
    {
        ArgumentNullException.ThrowIfNull(onResetLocked);
        lock (gate)
        {
            try { onResetLocked(); }
            finally { ResetCore(double.IsFinite(newSourceSeconds) ? Math.Max(0.0, newSourceSeconds) : 0.0); }
        }
    }

    internal double LookupSourceSeconds(long renderedOutputFrames, double fallbackSeconds)
    {
        lock (gate)
        {
            if (renderedOutputFrames < 0 || anchorCount == 0) return fallbackSeconds;
            var firstIdx = anchorHead;
            var first = timeAnchors[firstIdx];
            if (renderedOutputFrames <= first.OutputFrame)
            {
                if (first.OutputFrame <= 0) return first.SourceSeconds;
                var frac = renderedOutputFrames / (double)first.OutputFrame;
                return anchorBaseSourceSec + (first.SourceSeconds - anchorBaseSourceSec) * Math.Clamp(frac, 0.0, 1.0);
            }

            var prev = first;
            for (var i = 1; i < anchorCount; i++)
            {
                var cur = timeAnchors[(anchorHead + i) % timeAnchors.Length];
                if (renderedOutputFrames <= cur.OutputFrame)
                {
                    var span = cur.OutputFrame - prev.OutputFrame;
                    if (span <= 0) return cur.SourceSeconds;
                    var frac = (renderedOutputFrames - prev.OutputFrame) / (double)span;
                    return prev.SourceSeconds + (cur.SourceSeconds - prev.SourceSeconds) * frac;
                }
                prev = cur;
            }
            return prev.SourceSeconds;
        }
    }

    private void RecordTimeAnchor(long outFrameEnd, double sourceSeconds)
    {
        if (!double.IsFinite(sourceSeconds)) return;
        if (sourceSeconds < 0) sourceSeconds = 0;
        var lastIdx = (anchorHead + anchorCount - 1) % timeAnchors.Length;
        if (anchorCount > 0 && outFrameEnd <= timeAnchors[lastIdx].OutputFrame)
        {
            timeAnchors[lastIdx] = (outFrameEnd, sourceSeconds);
            return;
        }
        if (anchorCount < timeAnchors.Length)
        {
            timeAnchors[(anchorHead + anchorCount) % timeAnchors.Length] = (outFrameEnd, sourceSeconds);
            anchorCount++;
        }
        else
        {
            timeAnchors[anchorHead] = (outFrameEnd, sourceSeconds);
            anchorHead = (anchorHead + 1) % timeAnchors.Length;
        }
    }

    private void ResetCore(double baseSourceSec)
    {
        inCount = 0;
        inEof = false;
        outPos = 0;
        outCount = 0;
        hasPrev = false;
        nominalPos = 0;
        inputOriginFrame = (long)Math.Round(baseSourceSec * sampleRate);
        outputFramesProduced = 0;
        anchorHead = 0;
        anchorCount = 0;
        anchorBaseSourceSec = baseSourceSec;
        lastHopSourceStartSec = baseSourceSec;
        lastHopSourceEndSec = baseSourceSec;
        Array.Clear(overlapRaw);
        Array.Clear(prevNaturalMono);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (offset < 0 || count < 0 || offset + count > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(count));

        var wanted = count - (count % channels);
        if (wanted == 0) return 0;

        lock (gate)
        {
            var currentRate = Volatile.Read(ref rate);
            if (IsUnityRate(currentRate))
            {
                if (outCount == 0 && !hasPrev && inCount == 0)
                {
                    var direct = source.Read(buffer, offset, wanted);
                    if (direct <= 0)
                    {
                        inEof = true;
                        return 0;
                    }
                    var directFrames = direct / channels;
                    inputOriginFrame += directFrames;
                    outputFramesProduced += directFrames;
                    lastHopSourceStartSec = lastHopSourceEndSec;
                    lastHopSourceEndSec = inputOriginFrame / (double)sampleRate;
                    RecordTimeAnchor(outputFramesProduced, lastHopSourceEndSec);
                    return direct;
                }

                return ReadUnityTransition(buffer, offset, wanted);
            }

            var written = 0;
            while (written < wanted)
            {
                if (outCount > 0)
                {
                    var take = Math.Min(outCount, wanted - written);
                    var beforeFrames = outCount / channels;
                    var takeFrames = take / channels;
                    Array.Copy(outBuf, outPos, buffer, offset + written, take);
                    outPos += take;
                    outCount -= take;
                    written += take;
                    outputFramesProduced += takeFrames;
                    var hopTotalFrames = Math.Max(1, (outPos + outCount) / channels);
                    var consumedFrames = Math.Clamp(outPos / channels, 0, hopTotalFrames);
                    var anchorSec = outCount == 0
                        ? lastHopSourceEndSec
                        : lastHopSourceStartSec + (lastHopSourceEndSec - lastHopSourceStartSec) * (consumedFrames / (double)hopTotalFrames);
                    _ = beforeFrames;
                    RecordTimeAnchor(outputFramesProduced, anchorSec);
                    continue;
                }

                if (!SynthesizeNextHop(currentRate))
                    break;
            }
            return written;
        }
    }

    private int ReadUnityTransition(float[] buffer, int offset, int wanted)
    {
        var written = 0;

        if (outCount > 0)
        {
            var take = Math.Min(outCount, wanted - written);
            var takeFrames = take / channels;
            Array.Copy(outBuf, outPos, buffer, offset + written, take);
            outPos += take;
            outCount -= take;
            written += take;
            outputFramesProduced += takeFrames;
            if (outCount == 0) RecordTimeAnchor(outputFramesProduced, lastHopSourceEndSec);
            if (written >= wanted) return written;
        }

        if (hasPrev)
        {
            var start = Math.Max(0, (int)Math.Round(nominalPos));
            EnsureInput(start + hopFrames);
            if (start + hopFrames <= inCount)
            {
                for (var f = 0; f < hopFrames; f++)
                {
                    var wOut = hann[hopFrames + f];
                    var wIn = hann[f];
                    var outBase = f * channels;
                    var inBase = (start + f) * channels;
                    for (var c = 0; c < channels; c++)
                    {
                        var s = overlapRaw[outBase + c] * wOut + inBuf[inBase + c] * wIn;
                        outBuf[outBase + c] = float.IsFinite(s) ? s : 0f;
                    }
                }
                outPos = 0;
                outCount = hopFrames * channels;
                lastHopSourceStartSec = lastHopSourceEndSec;
                lastHopSourceEndSec = (inputOriginFrame + start + hopFrames) / (double)sampleRate;
                DiscardInput(start + hopFrames);
            }
            else if (start < inCount)
            {
                // Drain remaining tail frames instead of truncating them when switching back to 1.0x at EOF.
                var tailFrames = inCount - start;
                for (var f = 0; f < hopFrames; f++)
                {
                    var wOut = hann[hopFrames + f];
                    var wIn = hann[f];
                    var outBase = f * channels;
                    var hasSample = f < tailFrames;
                    var inBase = (start + f) * channels;
                    for (var c = 0; c < channels; c++)
                    {
                        var incoming = hasSample ? inBuf[inBase + c] : 0f;
                        var s = overlapRaw[outBase + c] * wOut + incoming * wIn;
                        outBuf[outBase + c] = float.IsFinite(s) ? s : 0f;
                    }
                }
                outPos = 0;
                outCount = hopFrames * channels;
                lastHopSourceStartSec = lastHopSourceEndSec;
                lastHopSourceEndSec = (inputOriginFrame + inCount) / (double)sampleRate;
                DiscardInput(inCount);
            }
            else
            {
                FadeOutOverlap();
                DiscardInput(inCount);
            }
            hasPrev = false;
            nominalPos = 0;

            var take = Math.Min(outCount, wanted - written);
            var takeFrames = take / channels;
            Array.Copy(outBuf, outPos, buffer, offset + written, take);
            outPos += take;
            outCount -= take;
            written += take;
            outputFramesProduced += takeFrames;
            if (outCount == 0) RecordTimeAnchor(outputFramesProduced, lastHopSourceEndSec);
            if (written >= wanted) return written;
        }

        if (inCount > 0)
        {
            var availSamples = inCount * channels;
            var take = Math.Min(availSamples, wanted - written);
            take -= take % channels;
            if (take > 0)
            {
                var takeFrames = take / channels;
                Array.Copy(inBuf, 0, buffer, offset + written, take);
                DiscardInput(takeFrames);
                written += take;
                outputFramesProduced += takeFrames;
                lastHopSourceEndSec = inputOriginFrame / (double)sampleRate;
                RecordTimeAnchor(outputFramesProduced, lastHopSourceEndSec);
            }
            if (written >= wanted) return written;
        }

        if (!inEof && written < wanted)
        {
            var read = source.Read(buffer, offset + written, wanted - written);
            if (read <= 0) inEof = true;
            else
            {
                var readFrames = read / channels;
                written += read;
                inputOriginFrame += readFrames;
                outputFramesProduced += readFrames;
                lastHopSourceEndSec = inputOriginFrame / (double)sampleRate;
                RecordTimeAnchor(outputFramesProduced, lastHopSourceEndSec);
            }
        }

        return written;
    }

    private bool SynthesizeNextHop(float currentRate)
    {
        if (!hasPrev)
        {
            EnsureInput(winFrames);
            if (inCount == 0)
                return false;

            if (inCount < winFrames)
            {
                var frames = Math.Min(inCount, hopFrames);
                var samples = frames * channels;
                for (var i = 0; i < samples; i++)
                    outBuf[i] = float.IsFinite(inBuf[i]) ? inBuf[i] : 0f;
                outPos = 0;
                outCount = samples;
                lastHopSourceStartSec = lastHopSourceEndSec;
                lastHopSourceEndSec = (inputOriginFrame + frames) / (double)sampleRate;
                DiscardInput(frames);
                return true;
            }

            var hopSamples = hopFrames * channels;
            for (var i = 0; i < hopSamples; i++)
                outBuf[i] = float.IsFinite(inBuf[i]) ? inBuf[i] : 0f;
            outPos = 0;
            outCount = hopSamples;
            lastHopSourceStartSec = lastHopSourceEndSec;
            lastHopSourceEndSec = (inputOriginFrame + hopFrames) / (double)sampleRate;

            CaptureOverlapFrom(hopFrames);
            hasPrev = true;
            nominalPos = hopFrames * (double)currentRate;
            CompactInput();
            return true;
        }

        var target = Math.Max(0, (int)Math.Round(nominalPos));
        var minPos = Math.Max(0, target - searchFrames);
        var maxPos = target + searchFrames;

        EnsureInput(maxPos + winFrames);

        if (target + winFrames > inCount)
        {
            if (target >= inCount)
            {
                FadeOutOverlap();
                hasPrev = false;
                DiscardInput(inCount);
                nominalPos = 0;
                return true;
            }

            // Zero-padded tail drain: preserve all remaining [target, inCount) frames instead of dropping them.
            var tailStart = target;
            for (var f = 0; f < hopFrames; f++)
            {
                var wOut = hann[hopFrames + f];
                var wIn = hann[f];
                var outBase = f * channels;
                var srcFrame = tailStart + f;
                var inBase = srcFrame * channels;
                var inBounds = srcFrame < inCount;
                for (var c = 0; c < channels; c++)
                {
                    var incoming = inBounds ? inBuf[inBase + c] : 0f;
                    var s = overlapRaw[outBase + c] * wOut + incoming * wIn;
                    outBuf[outBase + c] = float.IsFinite(s) ? s : 0f;
                }
            }
            outPos = 0;
            outCount = hopFrames * channels;
            var coveredEnd = Math.Min(inCount, tailStart + hopFrames);
            lastHopSourceStartSec = lastHopSourceEndSec;
            lastHopSourceEndSec = (inputOriginFrame + coveredEnd) / (double)sampleRate;

            if (tailStart + hopFrames < inCount)
            {
                CaptureOverlapFrom(tailStart + hopFrames);
                // Drain remaining tail frames 1:1 so slow rates (<1.0x) never rewind over already-consumed samples.
                nominalPos = tailStart + hopFrames;
                CompactInput();
            }
            else
            {
                hasPrev = false;
                DiscardInput(inCount);
                nominalPos = 0;
            }
            return true;
        }

        maxPos = Math.Min(maxPos, inCount - winFrames);
        minPos = Math.Clamp(minPos, 0, maxPos);

        var bestPos = FindBestOverlapPos(minPos, maxPos, Math.Clamp(target, minPos, maxPos));

        for (var f = 0; f < hopFrames; f++)
        {
            var wOut = hann[hopFrames + f];
            var wIn = hann[f];
            var outBase = f * channels;
            var inBase = (bestPos + f) * channels;
            for (var c = 0; c < channels; c++)
            {
                var s = overlapRaw[outBase + c] * wOut + inBuf[inBase + c] * wIn;
                outBuf[outBase + c] = float.IsFinite(s) ? s : 0f;
            }
        }
        outPos = 0;
        outCount = hopFrames * channels;
        lastHopSourceStartSec = lastHopSourceEndSec;
        lastHopSourceEndSec = (inputOriginFrame + bestPos + hopFrames) / (double)sampleRate;

        CaptureOverlapFrom(bestPos + hopFrames);
        nominalPos += hopFrames * (double)currentRate;
        CompactInput();
        return true;
    }

    private void FadeOutOverlap()
    {
        for (var f = 0; f < hopFrames; f++)
        {
            var wOut = hann[hopFrames + f];
            var b = f * channels;
            for (var c = 0; c < channels; c++)
            {
                var s = overlapRaw[b + c] * wOut;
                outBuf[b + c] = float.IsFinite(s) ? s : 0f;
            }
        }
        outPos = 0;
        outCount = hopFrames * channels;
    }

    private void CaptureOverlapFrom(int startFrame)
    {
        for (var f = 0; f < hopFrames; f++)
        {
            var srcFrame = startFrame + f;
            var dstBase = f * channels;
            if (srcFrame < inCount)
            {
                var srcBase = srcFrame * channels;
                for (var c = 0; c < channels; c++)
                {
                    var s = inBuf[srcBase + c];
                    overlapRaw[dstBase + c] = float.IsFinite(s) ? s : 0f;
                }
            }
            else
            {
                for (var c = 0; c < channels; c++)
                    overlapRaw[dstBase + c] = 0f;
            }
        }

        if (channels == 1)
        {
            Array.Copy(overlapRaw, 0, prevNaturalMono, 0, hopFrames);
        }
        else if (channels == 2)
        {
            for (var f = 0; f < hopFrames; f++)
                prevNaturalMono[f] = 0.5f * (overlapRaw[f * 2] + overlapRaw[f * 2 + 1]);
        }
        else
        {
            var inv = 1.0f / channels;
            for (var f = 0; f < hopFrames; f++)
            {
                var sum = 0f;
                var b = f * channels;
                for (var c = 0; c < channels; c++) sum += overlapRaw[b + c];
                prevNaturalMono[f] = sum * inv;
            }
        }
    }

    private int FindBestOverlapPos(int minPos, int maxPos, int target)
    {
        if (minPos >= maxPos) return minPos;

        double refEnergy = 0;
        for (var i = 0; i < hopFrames; i += coarseStride)
        {
            double r = prevNaturalMono[i];
            refEnergy += r * r;
        }
        if (refEnergy <= 1e-10) return target;

        var bestPos = target;
        var bestScore = ScoreCandidate(target, coarseStride);

        for (var dist = coarseStride; ; dist += coarseStride)
        {
            var lo = target - dist;
            var hi = target + dist;
            var inBounds = false;
            if (hi <= maxPos)
            {
                inBounds = true;
                var s = ScoreCandidate(hi, coarseStride);
                if (s > bestScore + 1e-5f) { bestScore = s; bestPos = hi; }
            }
            if (lo >= minPos)
            {
                inBounds = true;
                var s = ScoreCandidate(lo, coarseStride);
                if (s > bestScore + 1e-5f) { bestScore = s; bestPos = lo; }
            }
            if (!inBounds) break;
        }

        if (coarseStride > 1)
        {
            var fineMin = Math.Max(minPos, bestPos - coarseStride);
            var fineMax = Math.Min(maxPos, bestPos + coarseStride);
            var fineCenter = bestPos;
            var fineBestPos = fineCenter;
            var fineBestScore = ScoreCandidate(fineCenter, 1);
            for (var dist = 1; dist <= coarseStride; dist++)
            {
                var hi = fineCenter + dist;
                if (hi <= fineMax)
                {
                    var s = ScoreCandidate(hi, 1);
                    if (s > fineBestScore + 1e-6f) { fineBestScore = s; fineBestPos = hi; }
                }
                var lo = fineCenter - dist;
                if (lo >= fineMin)
                {
                    var s = ScoreCandidate(lo, 1);
                    if (s > fineBestScore + 1e-6f) { fineBestScore = s; fineBestPos = lo; }
                }
            }
            bestPos = fineBestPos;
        }

        return bestPos;
    }

    private float ScoreCandidate(int pos, int step)
    {
        double dot = 0;
        double energy = 0;
        if (channels == 1)
        {
            for (var i = 0; i < hopFrames; i += step)
            {
                double r = prevNaturalMono[i];
                double x = inBuf[pos + i];
                dot += r * x;
                energy += x * x;
            }
        }
        else if (channels == 2)
        {
            for (var i = 0; i < hopFrames; i += step)
            {
                double r = prevNaturalMono[i];
                var b = (pos + i) * 2;
                double x = 0.5 * (inBuf[b] + inBuf[b + 1]);
                dot += r * x;
                energy += x * x;
            }
        }
        else
        {
            double invCh = 1.0 / channels;
            for (var i = 0; i < hopFrames; i += step)
            {
                double r = prevNaturalMono[i];
                var b = (pos + i) * channels;
                double sum = 0;
                for (var c = 0; c < channels; c++) sum += inBuf[b + c];
                double x = sum * invCh;
                dot += r * x;
                energy += x * x;
            }
        }

        if (energy <= 1e-12 || !double.IsFinite(dot) || !double.IsFinite(energy))
            return float.NegativeInfinity;
        return (float)(dot / Math.Sqrt(energy));
    }

    private void EnsureInput(int neededFrames)
    {
        if (inEof || inCount >= neededFrames) return;

        var neededSamples = neededFrames * channels;
        if (inBuf.Length < neededSamples)
        {
            var newLen = inBuf.Length;
            while (newLen < neededSamples) newLen *= 2;
            Array.Resize(ref inBuf, newLen);
        }

        while (!inEof && inCount < neededFrames)
        {
            var freeSamples = inBuf.Length - inCount * channels;
            freeSamples -= freeSamples % channels;
            if (freeSamples <= 0) break;

            var toRead = Math.Min(freeSamples, Math.Max((neededFrames - inCount) * channels, hopFrames * channels));
            toRead -= toRead % channels;
            var read = source.Read(inBuf, inCount * channels, toRead);
            var readFrames = read / channels;
            if (readFrames <= 0)
            {
                inEof = true;
                break;
            }
            inCount += readFrames;
        }
    }

    private void CompactInput()
    {
        var desiredShift = (int)Math.Floor(nominalPos) - searchFrames;
        if (desiredShift <= 0) return;
        var shift = Math.Min(desiredShift, inCount);
        if (shift <= 0) return;
        DiscardInput(shift);
        nominalPos -= shift;
    }

    private void DiscardInput(int frames)
    {
        if (frames <= 0) return;
        if (frames >= inCount)
        {
            inputOriginFrame += inCount;
            inCount = 0;
            return;
        }
        inputOriginFrame += frames;
        var remaining = inCount - frames;
        Array.Copy(inBuf, frames * channels, inBuf, 0, remaining * channels);
        inCount = remaining;
    }
}

/// Lightweight seekable local audio player backed by NAudio (supports .m4a and .wav)
/// with pitch-preserving variable playback speed.
public sealed partial class LocalAudioPlayer : IDisposable
{
    public static readonly float[] SupportedSpeeds = [0.75f, 1.0f, 1.25f, 1.5f, 2.0f];

    private readonly object gate = new();
    private WaveOutEvent? output;
    private AudioFileReader? reader;
    private TimeStretchSampleProvider? stretcher;
    private string? loadedPath;
    private float playbackRate = 1.0f;
    private long seekOutBytesBaseline;
    private double seekStartSourceSec;

    public event Action? StateChanged;

    public string? LoadedPath { get { lock (gate) return loadedPath; } }
    public bool IsLoaded { get { lock (gate) return reader != null; } }
    public bool IsPlaying { get { lock (gate) return output?.PlaybackState == PlaybackState.Playing; } }
    public double PositionSeconds { get { lock (gate) return PositionSecondsWithPlaylistLocked(); } }
    public double DurationSeconds { get { lock (gate) return DurationSecondsWithPlaylistLocked(); } }

    private double PositionSecondsLocked()
    {
        if (reader == null) return 0;
        var total = reader.TotalTime.TotalSeconds;
        var decoded = reader.CurrentTime.TotalSeconds;
        if (output == null) return Math.Clamp(decoded, 0, total);
        if (output.PlaybackState == PlaybackState.Stopped)
            return stretcher?.IsEndOfStream == true ? total : Math.Clamp(seekStartSourceSec > 0 && decoded == 0 ? seekStartSourceSec : decoded, 0, total);

        if (stretcher != null && output.OutputWaveFormat.BlockAlign > 0)
        {
            try
            {
                var posBytes = output.GetPosition();
                var deltaBytes = posBytes - seekOutBytesBaseline;
                if (deltaBytes >= 0)
                {
                    var playedFrames = deltaBytes / output.OutputWaveFormat.BlockAlign;
                    return Math.Clamp(stretcher.LookupSourceSeconds(playedFrames, seekStartSourceSec), 0, total);
                }
            }
            catch { }
        }
        return Math.Clamp(decoded, 0, total);
    }

    internal static bool ShouldRewindOnPlay(bool isStopped, bool isEndOfStream, double logicalPositionSeconds, double decodedPositionSeconds, double totalSeconds)
    {
        if (totalSeconds <= 0) return false;
        var margin = Math.Min(0.05, totalSeconds * 0.15);
        if (isStopped && (isEndOfStream || decodedPositionSeconds >= totalSeconds - margin))
            return true;
        return logicalPositionSeconds >= totalSeconds - margin;
    }

    public float PlaybackRate
    {
        get { lock (gate) return playbackRate; }
        set
        {
            var clamped = TimeStretchSampleProvider.ClampRate(value);
            bool changed;
            lock (gate)
            {
                changed = MathF.Abs(playbackRate - clamped) > 1e-6f;
                playbackRate = clamped;
                if (stretcher != null) stretcher.Rate = clamped;
            }
            if (changed) StateChanged?.Invoke();
        }
    }

    /// Binary-searches sorted transcript line timestamps and returns the highest index where
    /// `lineTimes[i] <= positionSeconds + 0.05` (-1 when empty, 0 when before the first line).
    public static int FindLineIndexAtTime(IReadOnlyList<double> lineTimes, double positionSeconds)
    {
        if (lineTimes == null || lineTimes.Count == 0) return -1;
        if (double.IsNaN(positionSeconds)) return 0;

        var target = positionSeconds + 0.05;
        if (target < lineTimes[0]) return 0;

        var lo = 0;
        var hi = lineTimes.Count - 1;
        while (lo < hi)
        {
            var mid = lo + (int)(((uint)(hi - lo) + 1) >> 1);
            if (lineTimes[mid] <= target) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }

    public bool Load(string path)
    {
        lock (gate)
        {
            if ((IsSamePlaylistPrimaryLocked(path) || string.Equals(loadedPath, path, StringComparison.OrdinalIgnoreCase)) && reader != null)
                return true;
        }

        Unload();
        if (!File.Exists(path)) return false;

        AudioFileReader? newReader = null;
        TimeStretchSampleProvider? newStretcher = null;
        WaveOutEvent? newOutput = null;
        try
        {
            float initialRate;
            lock (gate) initialRate = playbackRate;

            newReader = new AudioFileReader(path);
            var localReader = newReader;
            newStretcher = new TimeStretchSampleProvider(newReader, initialRate, () => localReader.CurrentTime.TotalSeconds);
            newOutput = new WaveOutEvent();
            var localOutput = newOutput;
            newOutput.PlaybackStopped += (_, args) => OnOutputPlaybackStopped(localOutput, args.Exception == null);
            newOutput.Init(newStretcher.ToWaveProvider());

            lock (gate)
            {
                newStretcher.Rate = playbackRate;
                reader = newReader;
                stretcher = newStretcher;
                output = newOutput;
                loadedPath = path;
                seekOutBytesBaseline = 0;
                seekStartSourceSec = 0;
                newReader = null;
                newStretcher = null;
                newOutput = null;
            }
            StateChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"audio: load failed ({ex.GetType().Name})");
            try { newOutput?.Dispose(); } catch { }
            try { newReader?.Dispose(); } catch { }
            Unload();
            return false;
        }
    }

    public void PlayFrom(string path, double seconds)
    {
        if (!Load(path)) return;
        Seek(seconds);
        Play();
    }

    public void Seek(double seconds)
    {
        if (double.IsNaN(seconds)) return;
        if (TrySeekPlaylist(seconds)) return;
        bool sought;
        lock (gate)
        {
            if (reader == null) return;
            var targetReader = reader;
            var clamped = Math.Clamp(seconds, 0, Math.Max(0, targetReader.TotalTime.TotalSeconds - 0.05));
            var targetTime = TimeSpan.FromSeconds(clamped);
            var curOutBytes = 0L;
            if (output != null)
            {
                try { curOutBytes = output.GetPosition(); } catch { curOutBytes = 0; }
            }
            seekOutBytesBaseline = curOutBytes;
            seekStartSourceSec = clamped;
            if (stretcher != null)
                stretcher.ResetWith(() => targetReader.CurrentTime = targetTime);
            else
                targetReader.CurrentTime = targetTime;
            sought = true;
        }
        if (sought) StateChanged?.Invoke();
    }

    public void Skip(double deltaSeconds)
    {
        if (double.IsNaN(deltaSeconds)) return;
        Seek(PositionSeconds + deltaSeconds);
    }

    public void Play()
    {
        if (TryPlayPlaylistRewind()) return;
        bool started;
        lock (gate)
        {
            if (output == null || reader == null) return;
            var targetReader = reader;
            var isStopped = output.PlaybackState == PlaybackState.Stopped;
            var logicalPos = PositionSecondsLocked();
            var shouldRewind = ShouldRewindOnPlay(
                isStopped,
                stretcher?.IsEndOfStream == true,
                logicalPos,
                targetReader.CurrentTime.TotalSeconds,
                targetReader.TotalTime.TotalSeconds)
                || (isStopped && targetReader.CurrentTime >= targetReader.TotalTime - TimeSpan.FromMilliseconds(50));
            if (shouldRewind)
            {
                seekOutBytesBaseline = 0;
                seekStartSourceSec = 0;
                if (stretcher != null)
                    stretcher.ResetWith(() => targetReader.CurrentTime = TimeSpan.Zero);
                else
                    targetReader.CurrentTime = TimeSpan.Zero;
            }
            else if (isStopped)
            {
                // WaveOutEvent resets GetPosition() back to 0 when stopped; re-anchor baseline to current logical position.
                seekOutBytesBaseline = 0;
                seekStartSourceSec = logicalPos;
                var targetTime = TimeSpan.FromSeconds(logicalPos);
                if (stretcher != null)
                    stretcher.ResetWith(() => targetReader.CurrentTime = targetTime);
            }
            output.Play();
            started = true;
        }
        if (started) StateChanged?.Invoke();
    }

    public void Pause()
    {
        bool hadOutput;
        lock (gate)
        {
            suppressAutoAdvance = true;
            hadOutput = output != null;
            output?.Pause();
        }
        if (hadOutput) StateChanged?.Invoke();
    }

    public void Toggle()
    {
        if (IsPlaying) Pause();
        else Play();
    }

    public void Unload()
    {
        WaveOutEvent? oldOutput;
        AudioFileReader? oldReader;
        lock (gate)
        {
            suppressAutoAdvance = true;
            ClearPlaylistLocked();
            loadedPath = null;
            oldOutput = output;
            oldReader = reader;
            output = null;
            stretcher = null;
            reader = null;
            seekOutBytesBaseline = 0;
            seekStartSourceSec = 0;
        }
        try { oldOutput?.Stop(); } catch { }
        try { oldOutput?.Dispose(); } catch { }
        try { oldReader?.Dispose(); } catch { }
    }

    public void Dispose() => Unload();
}
