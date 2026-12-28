using System.Collections.Concurrent;
using System.Text;
using Flora.Audio;
using Flora.Localization;
using SherpaOnnx;

namespace Flora.Speech
{
/// Optional batch speech-to-text contract for GPU offline importers (such as Qwen3-ASR) that
/// achieve higher throughput by decoding VAD-segmented length-bucketed micro-batches together.
public interface IBatchSpeechRecognizer : ISpeechRecognizer
{
    int PreferredBatchSize => 12;
    IReadOnlyList<Recognized> RecognizeBatch(IReadOnlyList<float[]> chunks, string language = "auto", CancellationToken ct = default);
}

public static class MediaImport
{
    internal sealed record VadSegment(double StartSeconds, double EndSeconds, bool Cut, float[] Samples);

    private const float BatchMaxSpeechSeconds = 12f;
    private const float BatchVadMaxSpeechSeconds = 24f;
    private const int BatchHistorySeconds = 40;

    /// Recognizes speech from a platform-provided finite 16 kHz mono audio source.
    /// When `saveAudioWavPath` is provided, side-taps the decoded 16 kHz mono PCM16 audio into that
    /// WAV file and keeps it only on successful recognition (incomplete files are deleted on error,
    /// cancellation, or empty recognition).
    public static async Task<Session> Recognize(string title, double duration, IFiniteAudioSource source,
        ISpeechRecognizer recognizer, ModelStore models, bool distinguishVoices, IProgress<double>? progress, CancellationToken token,
        string? saveAudioWavPath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(recognizer);
        token.ThrowIfCancellationRequested();
        if (duration <= 0) throw new InvalidOperationException(L.T("文件没有可识别的音轨"));
        using var prints = distinguishVoices ? new Voiceprints(models) : null;
        var tagger = new SpeakerTagger(() => prints);
        var result = new Session
        {
            Title = title, Renamed = true,
            StartedAt = DateTime.UtcNow, HasAudio = false
        };
        // Container metadata duration (e.g., Android MediaExtractor KeyDuration on VBR MP3/AAC/AMR)
        // can severely under-report the real audio length. Treat `duration` as a progress estimate only;
        // never drop recognized speech past it, and finalize EndedAt from the actual decoded audio length.
        var estimatedDuration = Math.Max(0, duration);
        result.EndedAt = result.StartedAt.AddSeconds(estimatedDuration);
        // Declare audioTap before engine so LIFO disposal stops the engine worker thread before
        // closing/deleting the WAV writer on failure or cancellation.
        using var audioTap = AudioTap.TryCreate(saveAudioWavPath);
        tagger.Merged += (from, into) =>
        {
            foreach (var line in result.Lines.Where(l => l.Voice == from)) line.Voice = into;
        };

        if (recognizer is IBatchSpeechRecognizer)
        {
            var (segments, fedSeconds) = await CollectVadSegmentsAsync(
                source, models, estimatedDuration, audioTap, progress, token).ConfigureAwait(false);
            await RecognizeSegmentsAsync(
                result, estimatedDuration, fedSeconds, segments, recognizer, tagger, prints, progress, token).ConfigureAwait(false);
            audioTap?.Complete();
            progress?.Report(1);
            return result;
        }

        using var engine = new ListenEngine(recognizer, models);
        string? failure = null;
        void OnFailed(string message) { failure = message; source.Stop(); engine.CancelInput(); }
        void OnAudio(int _, float[] samples)
        {
            audioTap?.Write(samples);
            if (estimatedDuration > 0)
                progress?.Report(Math.Min(0.99, engine.FedSeconds / estimatedDuration));
        }
        engine.Failed += OnFailed;
        source.Finished += engine.CompleteInput;
        engine.Audio += OnAudio;
        if (prints != null)
        {
            var finder = new TurnFinder(prints.Embed, tagger.Nearest, () => tagger.HasKnownVoices);
            engine.Turns = (samples, heard) => finder.Points(samples, heard.SentenceEnds());
        }
        engine.Final += segment =>
        {
            token.ThrowIfCancellationRequested();
            result.Lines.Add(new TranscriptLine
            {
                Id = Guid.NewGuid().ToString("N"),
                T = Math.Max(0, segment.Start),
                End = Math.Max(segment.Start, segment.End),
                Src = segment.Text, SrcLang = segment.Lang, Fixes = segment.Fixes?.ToList(),
                Voice = segment.Samples != null && SpeakerLabels.Substantive(segment.Text) ? tagger.Voice(segment.Samples) : null
            });
        };
        try
        {
            engine.Start(source);
            using var registration = token.Register(() => { source.Stop(); engine.CancelInput(); });
            await engine.Completion.ConfigureAwait(false);
        }
        finally
        {
            source.Finished -= engine.CompleteInput;
            engine.Failed -= OnFailed;
            engine.Audio -= OnAudio;
        }
        token.ThrowIfCancellationRequested();
        if (failure != null) throw new InvalidOperationException(failure);
        if (result.Lines.Count == 0) throw new InvalidOperationException(L.T("文件中未识别到语音"));
        // File sources append ~2 s of trailing silence for VAD flush; prefer actual decoded length over header estimate.
        var lastSegmentEnd = result.Lines.Max(l => l.End ?? l.T);
        var actualDuration = ResolveImportedDuration(estimatedDuration, engine.FedSeconds, lastSegmentEnd);
        result.EndedAt = result.StartedAt.AddSeconds(actualDuration);
        if (prints != null && recognizer.Model == AsrModel.Qwen3Import)
            VoiceSuggestions.Capture(result, tagger.CentroidOf);
        // Flush and close the RIFF header before returning so callers can immediately archive or read the WAV.
        audioTap?.Complete();
        progress?.Report(1);
        return result;
    }

    internal static IReadOnlyList<IReadOnlyList<int>> BuildLengthSortedMicroBatches(
        IReadOnlyList<VadSegment> segments, int preferredBatchSize = 12)
    {
        if (segments.Count == 0) return [];
        var batchSize = Math.Clamp(preferredBatchSize, 8, 16);
        var orderedIndices = Enumerable.Range(0, segments.Count)
            .OrderBy(i => segments[i].Samples.Length)
            .ThenBy(i => i)
            .ToArray();
        var batches = new List<IReadOnlyList<int>>((orderedIndices.Length + batchSize - 1) / batchSize);
        for (var offset = 0; offset < orderedIndices.Length; offset += batchSize)
        {
            var count = Math.Min(batchSize, orderedIndices.Length - offset);
            var slice = new int[count];
            Array.Copy(orderedIndices, offset, slice, 0, count);
            batches.Add(slice);
        }
        return batches;
    }

    internal static async Task<Session> RecognizeSegmentsAsync(
        string title,
        double estimatedDuration,
        double fedSeconds,
        IReadOnlyList<VadSegment> segments,
        ISpeechRecognizer recognizer,
        SpeakerTagger? tagger,
        Voiceprints? prints,
        IProgress<double>? progress,
        CancellationToken token)
    {
        var result = new Session
        {
            Title = title, Renamed = true,
            StartedAt = DateTime.UtcNow, HasAudio = false,
            EndedAt = DateTime.UtcNow.AddSeconds(Math.Max(0, estimatedDuration))
        };
        if (tagger != null)
        {
            tagger.Merged += (from, into) =>
            {
                foreach (var line in result.Lines.Where(l => l.Voice == from)) line.Voice = into;
            };
        }
        await RecognizeSegmentsAsync(result, estimatedDuration, fedSeconds, segments, recognizer, tagger, prints, progress, token)
            .ConfigureAwait(false);
        return result;
    }

    private static Task RecognizeSegmentsAsync(
        Session result,
        double estimatedDuration,
        double fedSeconds,
        IReadOnlyList<VadSegment> segments,
        ISpeechRecognizer recognizer,
        SpeakerTagger? tagger,
        Voiceprints? prints,
        IProgress<double>? progress,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (segments.Count == 0) throw new InvalidOperationException(L.T("文件中未识别到语音"));

        var decoded = new Recognized[segments.Count];
        if (recognizer is IBatchSpeechRecognizer batchRecognizer)
        {
            var batches = BuildLengthSortedMicroBatches(segments, batchRecognizer.PreferredBatchSize);
            var completed = 0;
            foreach (var batch in batches)
            {
                token.ThrowIfCancellationRequested();
                var chunks = new float[batch.Count][];
                for (var i = 0; i < batch.Count; i++)
                    chunks[i] = segments[batch[i]].Samples;

                IReadOnlyList<Recognized>? batchResults = null;
                try
                {
                    batchResults = batchRecognizer.RecognizeBatch(chunks, "auto", token);
                }
                catch (NotSupportedException)
                {
                    batchResults = null;
                }

                if (batchResults != null && batchResults.Count == batch.Count)
                {
                    for (var i = 0; i < batch.Count; i++)
                        decoded[batch[i]] = batchResults[i];
                }
                else
                {
                    for (var i = 0; i < batch.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        decoded[batch[i]] = recognizer.Recognize(chunks[i]);
                    }
                }
                completed += batch.Count;
                progress?.Report(Math.Min(0.95, 0.25 + 0.70 * (completed / (double)segments.Count)));
            }
        }
        else
        {
            for (var i = 0; i < segments.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                decoded[i] = recognizer.Recognize(segments[i].Samples);
                progress?.Report(Math.Min(0.95, 0.25 + 0.70 * ((i + 1) / (double)segments.Count)));
            }
        }

        for (var i = 0; i < segments.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var seg = segments[i];
            var r = decoded[i];
            var text = HeardText.Clean(r.Text);
            if (!text.Any(char.IsLetter)) continue;
            result.Lines.Add(new TranscriptLine
            {
                Id = Guid.NewGuid().ToString("N"),
                T = Math.Max(0, seg.StartSeconds),
                End = Math.Max(seg.StartSeconds, seg.EndSeconds),
                Src = text,
                SrcLang = r.Lang,
                Fixes = LineFix.Kept(r.Fixes, text)?.ToList(),
                Voice = tagger != null && SpeakerLabels.Substantive(text) ? tagger.Voice(seg.Samples) : null
            });
        }

        if (result.Lines.Count == 0) throw new InvalidOperationException(L.T("文件中未识别到语音"));
        var lastSegmentEnd = result.Lines.Max(l => l.End ?? l.T);
        var actualDuration = ResolveImportedDuration(estimatedDuration, fedSeconds, lastSegmentEnd);
        result.EndedAt = result.StartedAt.AddSeconds(actualDuration);
        if (prints != null && tagger != null && recognizer.Model == AsrModel.Qwen3Import)
            VoiceSuggestions.Capture(result, tagger.CentroidOf);
        return Task.CompletedTask;
    }

    private static async Task<(List<VadSegment> Segments, double FedSeconds)> CollectVadSegmentsAsync(
        IFiniteAudioSource source,
        ModelStore models,
        double estimatedDuration,
        AudioTap? audioTap,
        IProgress<double>? progress,
        CancellationToken token)
    {
        using var queue = new BlockingCollection<float[]>(new ConcurrentQueue<float[]>(), 2000);
        string? failure = null;
        void OnFailed(string message)
        {
            failure = message;
            source.Stop();
            try { queue.CompleteAdding(); } catch (ObjectDisposedException) { }
        }
        void OnFinished()
        {
            try { queue.CompleteAdding(); } catch (ObjectDisposedException) { }
        }
        void OnSamples(float[] samples)
        {
            try { queue.Add(samples, token); }
            catch (InvalidOperationException) { }
            catch (OperationCanceledException) { }
        }

        source.Failed += OnFailed;
        source.Finished += OnFinished;
        source.Samples += OnSamples;

        try
        {
            using var reg = token.Register(() =>
            {
                source.Stop();
                try { queue.CompleteAdding(); } catch (ObjectDisposedException) { }
            });

            var worker = Task.Run(
                () => RunVadSegmentation(queue, source, models, estimatedDuration, audioTap, progress, token),
                token);
            source.Start();
            var outcome = await worker.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (failure != null) throw new InvalidOperationException(failure);
            return outcome;
        }
        finally
        {
            source.Failed -= OnFailed;
            source.Finished -= OnFinished;
            source.Samples -= OnSamples;
        }
    }

    private static (List<VadSegment> Segments, double FedSeconds) RunVadSegmentation(
        BlockingCollection<float[]> queue,
        IFiniteAudioSource source,
        ModelStore models,
        double estimatedDuration,
        AudioTap? audioTap,
        IProgress<double>? progress,
        CancellationToken token)
    {
        var rate = Recognizer.SampleRate;
        var history = new float[BatchHistorySeconds * rate];
        var segments = new List<VadSegment>();
        long fed = 0;
        long consumed = 0;
        long runStart = -1;
        VoiceActivityDetector? vad = null;

        try
        {
            foreach (var rawChunk in queue.GetConsumingEnumerable(token))
            {
                token.ThrowIfCancellationRequested();
                var chunk = EchoCheck.SanitizeSamples(rawChunk);
                audioTap?.Write(chunk);
                if (chunk.Length == 0) continue;
                vad ??= CreateVadDetector(models, rate);

                for (var i = 0; i < chunk.Length; i++) history[(fed + i) % history.Length] = chunk[i];
                fed += chunk.Length;
                if (estimatedDuration > 0)
                    progress?.Report(Math.Min(0.24, 0.24 * (fed / (double)rate / estimatedDuration)));

                vad.AcceptWaveform(chunk);
                if (DrainVadSegments(vad, segments, ref consumed, rate, flush: false))
                    runStart = vad.IsSpeechDetected() ? consumed : -1;

                if (vad.IsSpeechDetected())
                {
                    if (runStart < 0) runStart = Math.Max(consumed, fed - (long)(0.6 * rate));
                    if (fed - runStart >= (long)(BatchMaxSpeechSeconds * rate))
                    {
                        var full = EchoCheck.SliceRing(history, runStart, fed);
                        var cutSamples = ListenEngine.FindEnergyValley(full, rate);
                        var head = cutSamples < full.Length ? full[..cutSamples] : full;
                        segments.Add(new VadSegment(runStart / (double)rate, (runStart + head.Length) / (double)rate, true, head));
                        consumed = Math.Max(consumed, runStart + head.Length);
                        runStart = consumed;
                    }
                }
                else runStart = -1;
            }

            if (vad != null)
            {
                vad.Flush();
                DrainVadSegments(vad, segments, ref consumed, rate, flush: true);
            }
        }
        finally
        {
            vad?.Dispose();
            source.Stop();
            try { queue.CompleteAdding(); } catch (ObjectDisposedException) { }
        }

        return (segments, fed / (double)rate);
    }

    private static VoiceActivityDetector CreateVadDetector(ModelStore models, int rate)
    {
        var config = new VadModelConfig();
        config.SileroVad.Model = models.Vad;
        config.SileroVad.Threshold = 0.5f;
        config.SileroVad.MinSilenceDuration = 0.4f;
        config.SileroVad.MinSpeechDuration = 0.25f;
        config.SileroVad.MaxSpeechDuration = BatchVadMaxSpeechSeconds;
        config.SileroVad.WindowSize = 512;
        config.SampleRate = rate;
        config.NumThreads = 1;
        config.Provider = "cpu";
        try { return new VoiceActivityDetector(config, 60); }
        catch (Exception e)
        {
            Log.Debug($"media-import: VAD failed ({e.GetType().Name})");
            throw new InvalidOperationException(L.T("语音检测模型加载失败"));
        }
    }

    private static bool DrainVadSegments(
        VoiceActivityDetector vad,
        List<VadSegment> segments,
        ref long consumed,
        int rate,
        bool flush)
    {
        var drained = false;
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
            var cut = !flush && samples.Length >= (BatchVadMaxSpeechSeconds - 0.5f) * rate;
            segments.Add(new VadSegment(start / (double)rate, (start + samples.Length) / (double)rate, cut, samples));
            consumed = Math.Max(consumed, start + samples.Length);
            drained = true;
        }
        return drained;
    }

    /// Computes final imported meeting duration from actual decoded audio and speech timestamps
    /// rather than trusting container header metadata (which can under-report VBR MP3/AAC/AMR files).
    internal static double ResolveImportedDuration(double estimatedDuration, double fedSeconds, double lastSegmentEnd)
    {
        var decodedSeconds = fedSeconds > 2.2 ? fedSeconds - 2.0 : fedSeconds;
        var baseDuration = decodedSeconds > 0 ? decodedSeconds : Math.Max(0, estimatedDuration);
        return Math.Max(Math.Max(0, lastSegmentEnd), baseDuration);
    }

    /// Detects partially-cached streaming videos (such as WeChat sparse MP4 caches where only the
    /// initial ~1 min was buffered and the remaining tail decodes as pure digital silence).
    public static bool LooksPartiallyCached(double totalSeconds, double activeSeconds, double lastActiveSeconds) =>
        totalSeconds >= 90.0
        && activeSeconds > 0.5
        && totalSeconds - lastActiveSeconds >= 60.0
        && activeSeconds / totalSeconds < 0.60;

    /// Side-taps 16 kHz mono samples into a PCM16 WAV file during media import.
    /// Keeps the finalized file only after `Complete()`; otherwise closes the handle and deletes it.
    internal sealed class AudioTap : IDisposable
    {
        private readonly object gate = new();
        private readonly string path;
        private readonly Pcm16WavWriter writer;
        private bool completed;
        private bool disposed;

        private AudioTap(string path, int sampleRate)
        {
            this.path = path;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            try
            {
                writer = new Pcm16WavWriter(path, sampleRate);
            }
            catch
            {
                TryDelete(path);
                throw;
            }
        }

        public static AudioTap? TryCreate(string? saveAudioWavPath, int sampleRate = Recognizer.SampleRate) =>
            string.IsNullOrWhiteSpace(saveAudioWavPath) ? null : new AudioTap(saveAudioWavPath, sampleRate);

        public void Write(float[] samples)
        {
            if (samples == null || samples.Length == 0) return;
            lock (gate)
            {
                if (disposed || completed) return;
                writer.Write(samples);
            }
        }

        public void Complete()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                try
                {
                    writer.Dispose();
                    completed = true;
                }
                catch
                {
                    TryDelete(path);
                    throw;
                }
            }
        }

        public void Dispose()
        {
            var shouldDelete = false;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                shouldDelete = !completed;
                try { writer.Dispose(); }
                catch { }
            }
            if (shouldDelete) TryDelete(path);
        }

        private static void TryDelete(string filePath)
        {
            try
            {
                if (File.Exists(filePath)) File.Delete(filePath);
            }
            catch { }
        }
    }
}
}

namespace Flora
{
    /// Bounded Glossary context formatter for ASR engines that accept biasing prompt strings.
    public static class GlossaryContextExtensions
    {
        public const int DefaultMaxPromptTerms = 40;
        public const int DefaultMaxPromptChars = 600;

        public static string ContextPrompt(this Glossary glossary, string? template = null,
            int maxTerms = DefaultMaxPromptTerms, int maxChars = DefaultMaxPromptChars)
        {
            ArgumentNullException.ThrowIfNull(glossary);
            if (maxTerms <= 0 || maxChars <= 0) return "";
            var terms = glossary.ActivePromptTerms(template, maxTerms);
            if (terms.Count == 0) return "";

            var sb = new StringBuilder(Math.Min(maxChars, 512));
            foreach (var raw in terms)
            {
                var clean = SanitizeTerm(raw);
                if (clean.Length == 0) continue;
                var sep = sb.Length > 0 ? ", " : "";
                if (sb.Length + sep.Length + clean.Length > maxChars)
                {
                    if (sb.Length == 0)
                        sb.Append(clean.AsSpan(0, maxChars));
                    break;
                }
                sb.Append(sep).Append(clean);
            }
            return sb.ToString();
        }

        private static string SanitizeTerm(string term)
        {
            if (string.IsNullOrWhiteSpace(term)) return "";
            return string.Concat(term.Trim().Select(c => char.IsControl(c) ? ' ' : c)).Trim();
        }
    }
}
