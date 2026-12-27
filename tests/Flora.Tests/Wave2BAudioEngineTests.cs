using System.Text.RegularExpressions;
using Flora.Audio;
#if WINDOWS
using NAudio;
using NAudio.Wave;
#endif

namespace Flora.Tests;

public sealed class Wave2BAudioEngineTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), $"flora-w2b-audio-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Flora", "Flora.csproj")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException("Cannot locate repository root.");
    }

    [Fact]
    public void SpeakersWindow_AndWindowsAudioArchive_MatchWave2BContracts()
    {
        var root = RepoRoot();
        var speakersCs = File.ReadAllText(Path.Combine(root, "src", "Flora", "SpeakersWindow.cs"));
        var audioCs = File.ReadAllText(Path.Combine(root, "src", "Flora.Platform.Windows", "WindowsAudioArchive.cs"));

        // LocalAudioPlayer exact cross-module contract + atomic ResetWith & tightened EOF threshold.
        Assert.Contains("public static readonly float[] SupportedSpeeds = [0.75f, 1.0f, 1.25f, 1.5f, 2.0f];", audioCs);
        Assert.Contains("public float PlaybackRate", audioCs);
        Assert.Contains("public void Skip(double deltaSeconds)", audioCs);
        Assert.Contains("public static int FindLineIndexAtTime(IReadOnlyList<double> lineTimes, double positionSeconds)", audioCs);
        Assert.Contains("internal sealed class TimeStretchSampleProvider : ISampleProvider", audioCs);
        Assert.Contains("public void ResetWith(Action onResetLocked)", audioCs);
        Assert.Contains("stretcher.ResetWith(() => targetReader.CurrentTime = targetTime);", audioCs);
        Assert.Contains("stretcher.ResetWith(() => targetReader.CurrentTime = TimeSpan.Zero);", audioCs);
        Assert.Contains("TimeSpan.FromMilliseconds(50)", audioCs);
        Assert.DoesNotContain("TimeSpan.FromMilliseconds(150)", audioCs);

        // SpeakersWindow independent previewPlayer lifecycle, handle-releasing Unload, exception guard & onPreviewStarting contract.
        Assert.Contains("public SpeakersWindow(AppModel model, string sessionId, Action? onPreviewStarting = null)", speakersCs);
        Assert.Contains("onPreviewStarting?.Invoke();", speakersCs);
        Assert.Contains("private readonly LocalAudioPlayer previewPlayer = new();", speakersCs);
        Assert.Contains("previewPlayer.StateChanged += OnPreviewStateChanged;", speakersCs);
        Assert.Contains("previewPlayer.StateChanged -= OnPreviewStateChanged;", speakersCs);
        Assert.Contains("previewPlayer.Unload();", speakersCs);
        Assert.Contains("previewPlayer.Dispose();", speakersCs);
        Assert.Contains("previewStopTimer.Stop();", speakersCs);
        Assert.Contains("AudioArchive.FindAudioFile(model.Store.SessionFolder(SessionId))", speakersCs);
        Assert.Contains("!model.IsListening", speakersCs);
        Assert.Contains("public Button Preview = preview;", speakersCs);
        Assert.Contains("FloraIcons.Play", speakersCs);
        Assert.Contains("FloraIcons.Stop", speakersCs);
        Assert.Contains("L.T(\"试听\")", speakersCs);
        Assert.Contains("L.T(\"停止\")", speakersCs);
        Assert.Contains("SelectPreviewLine(", speakersCs);
        Assert.Contains("len is >= 8 and <= 40", speakersCs);
        Assert.Contains("HasSpeakerOverlap(", speakersCs);
        Assert.Contains("PreviewMaxSeconds = 6.0", speakersCs);

        // StopPreview & ModelStateChanged must always Unload() (never leave file handles locked via Pause()).
        var stopPreviewMatch = Regex.Match(speakersCs, @"(?s)private void StopPreview\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(stopPreviewMatch.Success, "Could not locate StopPreview().");
        Assert.Contains("previewPlayer.Unload();", stopPreviewMatch.Groups["body"].Value);
        Assert.DoesNotContain("previewPlayer.Pause()", stopPreviewMatch.Groups["body"].Value);

        var modelStateMatch = Regex.Match(speakersCs, @"(?s)private void ModelStateChanged\(\).*?\{(?<body>.*?)\r?\n    \}\)\);");
        Assert.True(modelStateMatch.Success, "Could not locate ModelStateChanged().");
        var modelStateBody = modelStateMatch.Groups["body"].Value;
        Assert.Contains("if (model.IsListening)", modelStateBody);
        Assert.DoesNotContain("model.IsListening && previewPlayer.IsPlaying", modelStateBody);
        Assert.Contains("previewPlayer.Unload();", modelStateBody);

        var onPreviewStateMatch = Regex.Match(speakersCs, @"(?s)private void OnPreviewStateChanged\(\).*?\{(?<body>.*?)\r?\n    \}\)\);");
        Assert.True(onPreviewStateMatch.Success, "Could not locate OnPreviewStateChanged().");
        Assert.Contains("previewPlayer.Unload();", onPreviewStateMatch.Groups["body"].Value);

        // TogglePreview must guard PlayFrom with try/catch and Unload() on failure.
        var toggleMatch = Regex.Match(speakersCs, @"(?s)private void TogglePreview\(SpeakerRow row\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(toggleMatch.Success, "Could not locate TogglePreview().");
        var toggleBody = toggleMatch.Groups["body"].Value;
        Assert.Matches(@"(?s)try\s*\{.*previewPlayer\.PlayFrom\(.*\}\s*catch\s*\(Exception", toggleBody);
        Assert.Contains("previewPlayer.Unload();", toggleBody);
    }

#if WINDOWS
    private sealed class ArraySampleProvider : ISampleProvider
    {
        private readonly float[] data;

        public ArraySampleProvider(float[] data, int sampleRate = 16000, int channels = 1)
        {
            this.data = data;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public WaveFormat WaveFormat { get; }
        public int Position { get; set; }

        public int Read(float[] buffer, int offset, int count)
        {
            var available = data.Length - Position;
            if (available <= 0) return 0;
            var toCopy = Math.Min(available, count);
            Array.Copy(data, Position, buffer, offset, toCopy);
            Position += toCopy;
            return toCopy;
        }
    }

    private static float[] GenerateHarmonicSignal(int sampleRate, double seconds, int channels = 1, double fundamentalHz = 200.0, float amplitude = 0.7f)
    {
        var frames = (int)Math.Round(sampleRate * seconds);
        var pcm = new float[frames * channels];
        for (var f = 0; f < frames; f++)
        {
            var t = f / (double)sampleRate;
            var s = amplitude * (float)(
                0.70 * Math.Sin(2.0 * Math.PI * fundamentalHz * t) +
                0.20 * Math.Sin(2.0 * Math.PI * fundamentalHz * 2.0 * t) +
                0.10 * Math.Sin(2.0 * Math.PI * fundamentalHz * 3.0 * t));
            for (var c = 0; c < channels; c++)
                pcm[f * channels + c] = c == 0 ? s : s * 0.85f;
        }
        return pcm;
    }

    private static float[] GeneratePureSine(int sampleRate, double seconds, double freqHz = 200.0, float amplitude = 0.6f)
    {
        var frames = (int)Math.Round(sampleRate * seconds);
        var pcm = new float[frames];
        for (var f = 0; f < frames; f++)
            pcm[f] = amplitude * (float)Math.Sin(2.0 * Math.PI * freqHz * f / sampleRate);
        return pcm;
    }

    private static float[] DrainAll(ISampleProvider provider, int chunkSamples = 1024)
    {
        var output = new List<float>();
        var chunk = new float[chunkSamples];
        while (true)
        {
            var read = provider.Read(chunk, 0, chunk.Length);
            if (read <= 0) break;
            for (var i = 0; i < read; i++) output.Add(chunk[i]);
        }
        return output.ToArray();
    }

    private static double EstimatePitchZeroCrossingHz(float[] mono, int sampleRate)
    {
        var start = mono.Length / 4;
        var end = (mono.Length * 3) / 4;
        var crossings = 0;
        for (var i = start + 1; i < end; i++)
        {
            if (mono[i - 1] <= 0f && mono[i] > 0f)
                crossings++;
        }
        var duration = (end - start) / (double)sampleRate;
        return crossings / duration;
    }

    private static bool CanOpenWaveOut(string wavPath)
    {
        try
        {
            using var reader = new AudioFileReader(wavPath);
            using var output = new WaveOutEvent();
            output.Init(reader);
            return true;
        }
        catch (MmException ex) when (ex.Result is MmResult.NoDriver or MmResult.BadDeviceId)
        {
            return false;
        }
    }

    private static void AssertFiniteAndBounded(float[] samples, float maxAbs, string context)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            var s = samples[i];
            Assert.True(float.IsFinite(s), $"{context}: non-finite sample at index {i}");
            Assert.True(MathF.Abs(s) <= maxAbs, $"{context}: sample {s} exceeded bound {maxAbs} at index {i}");
        }
    }

    private static double MiddleRms(float[] mono)
    {
        var start = mono.Length / 4;
        var end = (mono.Length * 3) / 4;
        double sumSq = 0;
        for (var i = start; i < end; i++) sumSq += (double)mono[i] * mono[i];
        return Math.Sqrt(sumSq / Math.Max(1, end - start));
    }

    [Theory]
    [InlineData(16000, 1, 1.0f)]
    [InlineData(44100, 2, 1.0f)]
    [InlineData(16000, 1, 1.0004f)]
    public void TimeStretch_UnityRate_PassesThroughSampleForSample(int sampleRate, int channels, float rate)
    {
        var input = GenerateHarmonicSignal(sampleRate, seconds: 0.6, channels: channels);
        var source = new ArraySampleProvider(input, sampleRate, channels);
        var stretcher = new TimeStretchSampleProvider(source, rate);

        var output = DrainAll(stretcher, chunkSamples: 512 * channels);

        Assert.Equal(input.Length, output.Length);
        Assert.Equal(input, output);
    }

    [Theory]
    [InlineData(16000, 1)]
    [InlineData(48000, 2)]
    public void TimeStretch_DoubleAndSlowRates_ScaleDurationAndKeepPeakBounded(int sampleRate, int channels)
    {
        var input = GenerateHarmonicSignal(sampleRate, seconds: 2.0, channels: channels, amplitude: 0.75f);
        var inputPeak = input.Max(MathF.Abs);

        // 2.0x speed -> output length roughly halved (~0.5x).
        var fastProvider = new TimeStretchSampleProvider(new ArraySampleProvider(input, sampleRate, channels), 2.0f);
        var fastOut = DrainAll(fastProvider, chunkSamples: 1024 * channels);
        var fastRatio = fastOut.Length / (double)input.Length;
        Assert.InRange(fastRatio, 0.45, 0.56);
        AssertFiniteAndBounded(fastOut, inputPeak + 1e-3f, $"rate 2.0x ({sampleRate}Hz/{channels}ch)");

        // 0.75x speed -> output length roughly stretched to 1.33x.
        var slowProvider = new TimeStretchSampleProvider(new ArraySampleProvider(input, sampleRate, channels), 0.75f);
        var slowOut = DrainAll(slowProvider, chunkSamples: 1024 * channels);
        var slowRatio = slowOut.Length / (double)input.Length;
        Assert.InRange(slowRatio, 1.25, 1.42);
        AssertFiniteAndBounded(slowOut, inputPeak + 1e-3f, $"rate 0.75x ({sampleRate}Hz/{channels}ch)");
    }

    [Theory]
    [InlineData(0.75f)]
    [InlineData(1.5f)]
    [InlineData(2.0f)]
    public void TimeStretch_PreservesPitchOfPeriodicSignal(float rate)
    {
        const int sampleRate = 16000;
        // Non-divisor of sampleRate forces WSOLA cross-correlation to actively align phase across hops.
        const double freqHz = 217.0;
        var input = GeneratePureSine(sampleRate, seconds: 2.0, freqHz: freqHz, amplitude: 0.6f);
        var stretcher = new TimeStretchSampleProvider(new ArraySampleProvider(input, sampleRate, 1), rate);

        var output = DrainAll(stretcher, chunkSamples: 1024);
        AssertFiniteAndBounded(output, 0.61f, $"pitch test {rate}x");

        var estimatedHz = EstimatePitchZeroCrossingHz(output, sampleRate);
        // Pitch must stay close to 217 Hz rather than shifting to 217 * rate.
        Assert.InRange(estimatedHz, 195.0, 240.0);
        // Phase-aligned overlap-add must preserve signal energy (no destructive cancellation).
        Assert.True(MiddleRms(output) > 0.35, $"Expected preserved RMS energy at {rate}x");
    }

    [Fact]
    public void TimeStretch_DynamicRateChangesAndReset_RemainFiniteAndPeakControlled()
    {
        const int sampleRate = 16000;
        const int channels = 2;
        var input = GenerateHarmonicSignal(sampleRate, seconds: 3.0, channels: channels, amplitude: 0.8f);
        var source = new ArraySampleProvider(input, sampleRate, channels);
        var stretcher = new TimeStretchSampleProvider(source, 1.0f);

        var rates = new[] { 1.0f, 1.5f, 0.75f, 2.0f, 1.0f, 1.25f, 0.5f, 2.5f };
        var chunk = new float[1600 * channels];
        var collected = new List<float>();

        foreach (var r in rates)
        {
            stretcher.Rate = r;
            var read = stretcher.Read(chunk, 0, chunk.Length);
            Assert.True(read > 0, $"Expected samples when reading at rate {r}");
            for (var i = 0; i < read; i++)
            {
                var s = chunk[i];
                Assert.True(float.IsFinite(s), $"Non-finite sample at rate {r}");
                Assert.True(MathF.Abs(s) <= 0.85f, $"Peak exceeded bound at rate {r}: {s}");
                collected.Add(s);
            }
        }

        // Simulate Seek back to start with Reset() while at 1.5x, then verify clean output.
        stretcher.Rate = 1.5f;
        source.Position = 0;
        stretcher.Reset();
        var afterResetStretched = DrainAll(stretcher, chunkSamples: 1024 * channels);
        Assert.InRange(afterResetStretched.Length / (double)input.Length, 0.60, 0.74);
        AssertFiniteAndBounded(afterResetStretched, 0.85f, "after reset at 1.5x");

        // After EOF, Reset() + rewind at 1.0x must restore exact zero-copy pass-through with no residual overlap.
        stretcher.Rate = 1.0f;
        source.Position = 0;
        stretcher.Reset();
        var unityAgain = DrainAll(stretcher, chunkSamples: 1024 * channels);
        Assert.Equal(input, unityAgain);
    }

    private sealed class ConstantEpochSampleProvider(int sampleRate = 16000, int channels = 1) : ISampleProvider
    {
        private float epochValue = 0.5f;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

        public void FlipEpoch() => epochValue = -epochValue;

        public int Read(float[] buffer, int offset, int count)
        {
            var v = epochValue;
            Array.Fill(buffer, v, offset, count);
            return count;
        }
    }

    [Fact]
    public async Task TimeStretch_ResetWith_IsAtomicAgainstConcurrentReads()
    {
        var source = new ConstantEpochSampleProvider(sampleRate: 16000, channels: 2);
        var stretcher = new TimeStretchSampleProvider(source, initialRate: 1.5f);

        Assert.Throws<ArgumentNullException>(() => stretcher.ResetWith(null!));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var readerReady = new ManualResetEventSlim(false);
        var done = 0;
        var sawPositive = 0;
        var sawNegative = 0;
        var mixedReads = 0;
        var intermediateSamples = 0;

        var readerTask = Task.Run(() =>
        {
            var buf = new float[1024 * 2];
            readerReady.Set();
            while (Volatile.Read(ref done) == 0 && !cts.IsCancellationRequested)
            {
                var read = stretcher.Read(buf, 0, buf.Length);
                if (read <= 0) continue;

                var hasPos = false;
                var hasNeg = false;
                for (var i = 0; i < read; i++)
                {
                    var s = buf[i];
                    if (s > 0.49f && s < 0.51f) hasPos = true;
                    else if (s < -0.49f && s > -0.51f) hasNeg = true;
                    else Interlocked.Increment(ref intermediateSamples);
                }

                if (hasPos && hasNeg) Interlocked.Increment(ref mixedReads);
                else if (hasPos) Interlocked.Increment(ref sawPositive);
                else if (hasNeg) Interlocked.Increment(ref sawNegative);
            }
        }, cts.Token);

        var resetTask = Task.Run(() =>
        {
            readerReady.Wait(cts.Token);
            var resets = 0;
            while (!cts.IsCancellationRequested &&
                   (resets < 200 || Volatile.Read(ref sawPositive) == 0 || Volatile.Read(ref sawNegative) == 0))
            {
                stretcher.ResetWith(() =>
                {
                    source.FlipEpoch();
                    Thread.SpinWait(50);
                });
                resets++;
                Thread.Yield();
            }
            Volatile.Write(ref done, 1);
        }, cts.Token);

        await Task.WhenAll(readerTask, resetTask);

        // Every Read() call must see strictly one coherent epoch with zero old/new blending or split reads.
        Assert.Equal(0, mixedReads);
        Assert.Equal(0, intermediateSamples);
        Assert.True(sawPositive > 0 && sawNegative > 0, $"Expected reads from both epochs (pos={sawPositive}, neg={sawNegative}).");
    }

    [Fact]
    public void FindLineIndexAtTime_CoversEmptyBeforeExactBetweenPastAndDuplicates()
    {
        // Empty
        Assert.Equal(-1, LocalAudioPlayer.FindLineIndexAtTime([], 0.0));
        Assert.Equal(-1, LocalAudioPlayer.FindLineIndexAtTime([], 12.5));

        // Single line
        double[] single = [3.0];
        Assert.Equal(0, LocalAudioPlayer.FindLineIndexAtTime(single, 0.0));
        Assert.Equal(0, LocalAudioPlayer.FindLineIndexAtTime(single, 3.0));
        Assert.Equal(0, LocalAudioPlayer.FindLineIndexAtTime(single, 20.0));

        // Sorted distinct timestamps
        double[] times = [2.0, 5.0, 10.0, 18.5];
        Assert.Equal(0, LocalAudioPlayer.FindLineIndexAtTime(times, -1.0));
        Assert.Equal(0, LocalAudioPlayer.FindLineIndexAtTime(times, 0.0));
        Assert.Equal(0, LocalAudioPlayer.FindLineIndexAtTime(times, 1.5));
        Assert.Equal(0, LocalAudioPlayer.FindLineIndexAtTime(times, 2.0));
        Assert.Equal(0, LocalAudioPlayer.FindLineIndexAtTime(times, 4.94));
        Assert.Equal(1, LocalAudioPlayer.FindLineIndexAtTime(times, 4.96)); // within +0.05 tolerance
        Assert.Equal(1, LocalAudioPlayer.FindLineIndexAtTime(times, 5.0));
        Assert.Equal(1, LocalAudioPlayer.FindLineIndexAtTime(times, 7.25));
        Assert.Equal(2, LocalAudioPlayer.FindLineIndexAtTime(times, 10.0));
        Assert.Equal(3, LocalAudioPlayer.FindLineIndexAtTime(times, 18.5));
        Assert.Equal(3, LocalAudioPlayer.FindLineIndexAtTime(times, 99.0));
        Assert.Equal(0, LocalAudioPlayer.FindLineIndexAtTime(times, double.NaN));

        // Duplicate timestamps: returns the maximum matching index
        double[] duplicates = [1.0, 5.0, 5.0, 5.0, 9.0];
        Assert.Equal(0, LocalAudioPlayer.FindLineIndexAtTime(duplicates, 4.90));
        Assert.Equal(3, LocalAudioPlayer.FindLineIndexAtTime(duplicates, 4.96));
        Assert.Equal(3, LocalAudioPlayer.FindLineIndexAtTime(duplicates, 5.0));
        Assert.Equal(3, LocalAudioPlayer.FindLineIndexAtTime(duplicates, 8.5));
        Assert.Equal(4, LocalAudioPlayer.FindLineIndexAtTime(duplicates, 9.0));

        // Duplicates at index 0 when position is before the first line -> 0
        double[] dupStart = [5.0, 5.0, 9.0];
        Assert.Equal(0, LocalAudioPlayer.FindLineIndexAtTime(dupStart, 0.5));
    }

    [Fact]
    public void LocalAudioPlayer_LoadPlaybackRateClampSeekSkipAndDispose()
    {
        Assert.Equal(new[] { 0.75f, 1.0f, 1.25f, 1.5f, 2.0f }, LocalAudioPlayer.SupportedSpeeds);

        Directory.CreateDirectory(tempDir);
        var wavPath = Path.Combine(tempDir, "audio.wav");
        var samples = GenerateHarmonicSignal(16000, seconds: 3.0, channels: 1, amplitude: 0.2f);
        using (var writer = new Pcm16WavWriter(wavPath, 16000))
            writer.Write(samples);

        using var player = new LocalAudioPlayer();

        // Default speed & clamping (including non-finite guards).
        Assert.Equal(1.0f, player.PlaybackRate);
        player.PlaybackRate = 0.1f;
        Assert.Equal(0.5f, player.PlaybackRate);
        player.PlaybackRate = 5.0f;
        Assert.Equal(2.5f, player.PlaybackRate);
        player.PlaybackRate = float.NaN;
        Assert.Equal(1.0f, player.PlaybackRate);
        player.PlaybackRate = float.PositiveInfinity;
        Assert.Equal(1.0f, player.PlaybackRate);

        // Set rate before Load; Load must inherit it.
        player.PlaybackRate = 1.5f;
        Assert.Equal(1.5f, player.PlaybackRate);

        // Missing file fails cleanly.
        Assert.False(player.Load(Path.Combine(tempDir, "missing.wav")));
        Assert.False(player.IsLoaded);

        var loaded = player.Load(wavPath);
        if (CanOpenWaveOut(wavPath))
        {
            Assert.True(loaded);
            Assert.True(player.IsLoaded);
            Assert.Equal(wavPath, player.LoadedPath);
            Assert.InRange(player.DurationSeconds, 2.9, 3.1);
            Assert.Equal(1.5f, player.PlaybackRate);

            var stateEvents = 0;
            player.StateChanged += () => Interlocked.Increment(ref stateEvents);

            player.Seek(1.2);
            Assert.InRange(player.PositionSeconds, 1.1, 1.3);

            player.Skip(0.5);
            Assert.InRange(player.PositionSeconds, 1.6, 1.8);

            player.Skip(-10.0);
            Assert.InRange(player.PositionSeconds, 0.0, 0.05);

            player.Skip(100.0);
            Assert.InRange(player.PositionSeconds, 2.8, 3.05);

            // Runtime rate change updates cleanly and survives Unload + reload.
            player.PlaybackRate = 2.0f;
            Assert.Equal(2.0f, player.PlaybackRate);
            Assert.True(stateEvents > 0);

            player.Unload();
            Assert.False(player.IsLoaded);
            Assert.True(player.Load(wavPath));
            Assert.Equal(2.0f, player.PlaybackRate);
        }

        // Safe Dispose and idempotent post-dispose operations.
        player.Dispose();
        Assert.False(player.IsLoaded);
        Assert.Null(player.LoadedPath);
        Assert.Equal(0.0, player.PositionSeconds);
        player.Seek(1.0);
        player.Skip(5.0);
        player.Pause();
        player.Dispose();
    }
#endif
}
