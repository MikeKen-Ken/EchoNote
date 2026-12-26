#if WINDOWS
using NAudio.Wave;
#endif
using Xunit;

namespace Flora.Tests;

public sealed class P1HardeningTests
{
#if WINDOWS
    private sealed class ArraySampleProvider : ISampleProvider
    {
        private readonly float[] data;

        public ArraySampleProvider(float[] data, int sampleRate, int channels = 1)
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

    private static float[] DrainAll(ISampleProvider provider, int chunkSamples = 512)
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

    [Theory]
    [InlineData(48000, 89, 2.5f)]
    [InlineData(48000, 119, 0.5f)]
    [InlineData(48000, 1000, 0.5f)]
    [InlineData(16000, 95, 2.0f)]
    public void TimeStretch_DrainsTailFramesWithoutSilentlyTruncatingEndBurst(int sampleRate, int durationMs, float rate)
    {
        var totalFrames = (int)Math.Round(sampleRate * (durationMs / 1000.0));
        var input = new float[totalFrames];
        // Put silence across the body and a distinct pulse in the final 12 ms so any tail truncation is caught immediately.
        var pulseStart = Math.Max(0, totalFrames - (int)Math.Round(sampleRate * 0.012));
        for (var i = pulseStart; i < totalFrames; i++)
            input[i] = 0.65f * MathF.Sin(2.0f * MathF.PI * 500.0f * i / sampleRate);

        var stretcher = new TimeStretchSampleProvider(new ArraySampleProvider(input, sampleRate), rate);
        var output = DrainAll(stretcher, chunkSamples: 480);

        Assert.True(output.Length > 0);
        Assert.All(output, s => Assert.True(float.IsFinite(s) && MathF.Abs(s) <= 0.70f));

        // The tail pulse must survive into the rendered output.
        var tailEnergy = output.Sum(s => (double)s * s);
        Assert.True(tailEnergy > 1.0, $"Tail pulse energy lost at {durationMs}ms @ {rate}x (energy={tailEnergy:F3}, outLen={output.Length})");

        // Output duration must preserve the full signal (1:1 tail drain avoids slow-rate rewind/duplication).
        var expectedSec = (durationMs / 1000.0) / rate;
        var actualSec = output.Length / (double)sampleRate;
        Assert.InRange(actualSec, Math.Min(expectedSec - 0.045, expectedSec), expectedSec + 0.030);
    }

    [Fact]
    public void TimeStretch_UnityTransitionAtEof_PreservesTailSamples()
    {
        const int sampleRate = 48000;
        var totalFrames = (int)Math.Round(sampleRate * 0.089);
        var input = new float[totalFrames];
        var pulseStart = totalFrames - (int)Math.Round(sampleRate * 0.010);
        for (var i = pulseStart; i < totalFrames; i++)
            input[i] = 0.7f * MathF.Sin(2.0f * MathF.PI * 440.0f * i / sampleRate);

        var stretcher = new TimeStretchSampleProvider(new ArraySampleProvider(input, sampleRate), 2.5f);
        var outList = new List<float>();
        var buf = new float[960];

        // Read first hop at 2.5x to enter overlap state, then switch back to 1.0x near EOF.
        var first = stretcher.Read(buf, 0, buf.Length);
        Assert.True(first > 0);
        outList.AddRange(buf.Take(first));

        stretcher.Rate = 1.0f;
        outList.AddRange(DrainAll(stretcher, chunkSamples: 480));

        var tailEnergy = outList.Sum(s => (double)s * s);
        Assert.True(tailEnergy > 1.0, $"Tail pulse energy dropped during 2.5x->1.0x EOF transition (energy={tailEnergy:F3})");
    }

    [Fact]
    public void TimeStretch_TracksOutputFrameToSourceTimeAnchorsAcrossRateChangesAndSeek()
    {
        const int sampleRate = 16000;
        var totalFrames = sampleRate * 6;
        var input = new float[totalFrames];
        for (var i = 0; i < totalFrames; i++)
            input[i] = 0.25f * MathF.Sin(2.0f * MathF.PI * 220.0f * i / sampleRate);

        var source = new ArraySampleProvider(input, sampleRate);
        var stretcher = new TimeStretchSampleProvider(source, 2.0f);

        // Produce 1.0 s of 2.0x output -> should correspond to ~2.0 s of source audio.
        var buf = new float[sampleRate];
        var read = stretcher.Read(buf, 0, buf.Length);
        Assert.Equal(sampleRate, read);
        var srcAt1s = stretcher.LookupSourceSeconds(sampleRate, 0.0);
        Assert.InRange(srcAt1s, 1.85, 2.15);

        // Halfway through the rendered buffer should map to ~1.0 s of source audio (fixes 600ms slider drift).
        var srcAtHalf = stretcher.LookupSourceSeconds(sampleRate / 2, 0.0);
        Assert.InRange(srcAtHalf, 0.85, 1.15);

        // Seek to 3.0 s, switch to 1.0x, and produce 0.5 s -> should map to ~3.5 s.
        stretcher.Rate = 1.0f;
        stretcher.ResetWith(() => source.Position = sampleRate * 3, 3.0);
        var halfBuf = new float[sampleRate / 2];
        var read2 = stretcher.Read(halfBuf, 0, halfBuf.Length);
        Assert.Equal(sampleRate / 2, read2);
        Assert.InRange(stretcher.LookupSourceSeconds(sampleRate / 2, 3.0), 3.45, 3.55);
    }

    [Fact]
    public void LocalAudioPlayer_ShouldRewindOnPlay_AvoidsFalseRewindWhenPausedNearEndWithBufferedAudio()
    {
        // Decoder reached TotalTime (10.0s), player is Paused (not Stopped), and heard position is 9.4s (600ms left in WaveOut buffer).
        Assert.False(LocalAudioPlayer.ShouldRewindOnPlay(
            isStopped: false,
            isEndOfStream: false,
            logicalPositionSeconds: 9.4,
            decodedPositionSeconds: 10.0,
            totalSeconds: 10.0));

        // Decoder reached TotalTime and player is Paused, heard position is 9.98s -> genuinely at the end.
        Assert.True(LocalAudioPlayer.ShouldRewindOnPlay(
            isStopped: false,
            isEndOfStream: false,
            logicalPositionSeconds: 9.98,
            decodedPositionSeconds: 10.0,
            totalSeconds: 10.0));

        // PlaybackStopped with EndOfStream -> rewind to 00:00.
        Assert.True(LocalAudioPlayer.ShouldRewindOnPlay(
            isStopped: true,
            isEndOfStream: true,
            logicalPositionSeconds: 10.0,
            decodedPositionSeconds: 10.0,
            totalSeconds: 10.0));

        // PlaybackStopped mid-file (not EOF) -> resume from logical position without jumping back.
        Assert.False(LocalAudioPlayer.ShouldRewindOnPlay(
            isStopped: true,
            isEndOfStream: false,
            logicalPositionSeconds: 4.0,
            decodedPositionSeconds: 4.2,
            totalSeconds: 10.0));

        // Very short clip (<= 50 ms) paused near start must NOT rewind to zero.
        Assert.False(LocalAudioPlayer.ShouldRewindOnPlay(
            isStopped: false,
            isEndOfStream: false,
            logicalPositionSeconds: 0.01,
            decodedPositionSeconds: 0.04,
            totalSeconds: 0.04));
    }

    [Fact]
    public void TimeStretch_SlowRateTailDrain_DoesNotRewindOrExceedNaturalDuration()
    {
        const int sampleRate = 48000;
        var totalFrames = (int)Math.Round(sampleRate * 0.145);
        var input = new float[totalFrames];
        for (var i = 0; i < totalFrames; i++)
            input[i] = 0.5f * MathF.Sin(2.0f * MathF.PI * 300.0f * i / sampleRate);

        var stretcher = new TimeStretchSampleProvider(new ArraySampleProvider(input, sampleRate), 0.5f);
        var output = DrainAll(stretcher, chunkSamples: 480);

        Assert.True(output.Length > 0);
        // 145 ms @ 0.5x = 290 ms nominal; with 1:1 tail drain it stays slightly below 290 ms without repeating tail reads.
        var actualSec = output.Length / (double)sampleRate;
        Assert.InRange(actualSec, 0.250, 0.315);

        // Source-time anchor must stay monotonically non-decreasing across the drained tail.
        double prev = 0;
        for (long f = 0; f <= output.Length; f += 480)
        {
            var cur = stretcher.LookupSourceSeconds(f, 0.0);
            Assert.True(cur + 1e-6 >= prev, $"Anchor went backwards at frame {f}: {cur:F4} < {prev:F4}");
            prev = cur;
        }
    }
#endif
}
