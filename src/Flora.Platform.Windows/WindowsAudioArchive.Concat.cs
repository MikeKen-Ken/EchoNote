using NAudio.MediaFoundation;
using NAudio.Wave;

namespace Flora;

public static partial class WindowsAudioArchive
{
    /// Decodes ordered input audio files (.m4a/.wav/.opus/.mp3), resamples to 16 kHz mono PCM16,
    /// and encodes them into a single AAC `.m4a` file at `outputM4aPath`. Returns false without touching inputs on failure.
    public static bool ConcatToM4a(IReadOnlyList<string> inputs, string outputM4aPath)
    {
        if (inputs == null || inputs.Count == 0 || string.IsNullOrWhiteSpace(outputM4aPath)) return false;
        foreach (var path in inputs)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 44) return false;
            }
            catch { return false; }
        }

        var outDir = Path.GetDirectoryName(outputM4aPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        var workDir = string.IsNullOrEmpty(outDir) ? Path.GetTempPath() : outDir;
        var nonce = Guid.NewGuid().ToString("N");
        var tempWav = Path.Combine(workDir, $"audio.concat-{nonce}.tmp.wav");
        var tempM4a = Path.Combine(workDir, $"audio.concat-{nonce}.tmp.m4a");

        try
        {
            EnsureMediaFoundation();
            var targetFormat = new WaveFormat(16000, 16, 1);
            using (var writer = new Flora.Audio.Pcm16WavWriter(tempWav, 16000))
            {
                foreach (var input in inputs)
                {
                    if (!AppendDecodedToPcm16(input, writer, targetFormat))
                        return false;
                }
                if (writer.DataBytes <= 0) return false;
            }

            using (var wavReader = new WaveFileReader(tempWav))
                MediaFoundationEncoder.EncodeToAac(wavReader, tempM4a, desiredBitRate: 48_000);

            if (File.Exists(tempM4a) && new FileInfo(tempM4a).Length > 128)
            {
                File.Move(tempM4a, outputM4aPath, overwrite: true);
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            Log.Debug($"audio: concat to m4a failed ({ex.GetType().Name})");
            return false;
        }
        finally
        {
            try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
            try { if (File.Exists(tempM4a)) File.Delete(tempM4a); } catch { }
        }
    }

    private static bool AppendDecodedToPcm16(string inputPath, Flora.Audio.Pcm16WavWriter writer, WaveFormat targetFormat)
    {
        using WaveStream reader = inputPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(inputPath)
            : new MediaFoundationReader(inputPath);
        var buf = new byte[16384];
        var wf = reader.WaveFormat;
        if (wf.Encoding == WaveFormatEncoding.Pcm && wf.SampleRate == 16000 && wf.BitsPerSample == 16 && wf.Channels == 1)
        {
            var wroteAny = false;
            while (true)
            {
                var n = reader.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                var even = n & ~1;
                if (even > 0)
                {
                    writer.WritePcm16Bytes(buf.AsSpan(0, even));
                    wroteAny = true;
                }
            }
            return wroteAny;
        }

        using var resampler = new MediaFoundationResampler(reader, targetFormat) { ResamplerQuality = 60 };
        var resampledAny = false;
        while (true)
        {
            var n = resampler.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            var even = n & ~1;
            if (even > 0)
            {
                writer.WritePcm16Bytes(buf.AsSpan(0, even));
                resampledAny = true;
            }
        }
        return resampledAny;
    }
}

public sealed partial class LocalAudioPlayer
{
    private string[] playlistPaths = [];
    private double[] playlistDurations = [];
    private double[] playlistStarts = [];
    private int playlistIndex;
    private double playlistTotalDuration;
    private int playlistGeneration;
    private bool suppressAutoAdvance;

    private bool IsSamePlaylistPrimaryLocked(string path) =>
        playlistPaths.Length > 1 && string.Equals(playlistPaths[0], path, StringComparison.OrdinalIgnoreCase);

    private double DurationSecondsWithPlaylistLocked() =>
        playlistPaths.Length > 1 ? playlistTotalDuration : (reader?.TotalTime.TotalSeconds ?? 0);

    private double PositionSecondsWithPlaylistLocked()
    {
        var local = PositionSecondsLocked();
        if (playlistPaths.Length <= 1 || playlistIndex < 0 || playlistIndex >= playlistStarts.Length)
            return local;
        return Math.Clamp(playlistStarts[playlistIndex] + local, 0, playlistTotalDuration);
    }

    private void ClearPlaylistLocked()
    {
        playlistGeneration++;
        playlistPaths = [];
        playlistDurations = [];
        playlistStarts = [];
        playlistIndex = 0;
        playlistTotalDuration = 0;
    }

    /// Loads an ordered multi-segment audio playlist mapped onto a single cumulative timeline.
    public bool LoadPlaylist(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0)
        {
            Unload();
            return false;
        }
        var valid = paths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).ToArray();
        if (valid.Length == 0)
        {
            Unload();
            return false;
        }
        if (valid.Length == 1) return Load(valid[0]);

        lock (gate)
        {
            if (playlistPaths.Length == valid.Length
                && playlistPaths.SequenceEqual(valid, StringComparer.OrdinalIgnoreCase)
                && reader != null)
            {
                return true;
            }
        }

        Unload();

        var durations = new double[valid.Length];
        var starts = new double[valid.Length];
        double total = 0;
        try
        {
            for (var i = 0; i < valid.Length; i++)
            {
                using var probe = new AudioFileReader(valid[i]);
                var dur = Math.Max(0, probe.TotalTime.TotalSeconds);
                durations[i] = dur;
                starts[i] = total;
                total += dur;
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"audio: playlist probe failed ({ex.GetType().Name})");
            return false;
        }

        if (!OpenSegment(valid[0], startOffsetSec: 0, out var newReader, out var newStretcher, out var newOutput))
            return false;

        lock (gate)
        {
            playlistPaths = valid;
            playlistDurations = durations;
            playlistStarts = starts;
            playlistIndex = 0;
            playlistTotalDuration = total;
            playlistGeneration++;
            suppressAutoAdvance = false;
            reader = newReader;
            stretcher = newStretcher;
            output = newOutput;
            loadedPath = valid[0];
            seekOutBytesBaseline = 0;
            seekStartSourceSec = 0;
        }
        StateChanged?.Invoke();
        return true;
    }

    public void PlayFrom(IReadOnlyList<string> paths, double seconds)
    {
        if (!LoadPlaylist(paths)) return;
        Seek(seconds);
        Play();
    }

    private bool OpenSegment(
        string path,
        double startOffsetSec,
        out AudioFileReader? newReader,
        out TimeStretchSampleProvider? newStretcher,
        out WaveOutEvent? newOutput)
    {
        newReader = null;
        newStretcher = null;
        newOutput = null;
        try
        {
            float initialRate;
            lock (gate) initialRate = playbackRate;

            newReader = new AudioFileReader(path);
            var localReader = newReader;
            var clampedOffset = Math.Clamp(startOffsetSec, 0, Math.Max(0, localReader.TotalTime.TotalSeconds - 0.05));
            if (clampedOffset > 0)
                localReader.CurrentTime = TimeSpan.FromSeconds(clampedOffset);

            newStretcher = new TimeStretchSampleProvider(localReader, initialRate, () => localReader.CurrentTime.TotalSeconds);
            if (clampedOffset > 0)
                newStretcher.ResetWith(() => localReader.CurrentTime = TimeSpan.FromSeconds(clampedOffset), clampedOffset);

            newOutput = new WaveOutEvent();
            var localOutput = newOutput;
            newOutput.PlaybackStopped += (_, args) => OnOutputPlaybackStopped(localOutput, args.Exception == null);
            newOutput.Init(newStretcher.ToWaveProvider());
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"audio: segment open failed ({ex.GetType().Name})");
            try { newOutput?.Dispose(); } catch { }
            try { newReader?.Dispose(); } catch { }
            newOutput = null;
            newStretcher = null;
            newReader = null;
            return false;
        }
    }

    private bool TrySeekPlaylist(double globalSeconds)
    {
        string[] paths;
        double[] starts;
        double[] durations;
        double total;
        int curIndex;
        bool wasPlaying;

        lock (gate)
        {
            if (playlistPaths.Length <= 1 || reader == null) return false;
            paths = playlistPaths;
            starts = playlistStarts;
            durations = playlistDurations;
            total = playlistTotalDuration;
            curIndex = playlistIndex;
            wasPlaying = output?.PlaybackState == PlaybackState.Playing;
        }

        var clampedGlobal = Math.Clamp(globalSeconds, 0, Math.Max(0, total - 0.05));
        var targetIdx = 0;
        for (var i = 1; i < starts.Length; i++)
        {
            if (starts[i] <= clampedGlobal + 1e-6) targetIdx = i;
            else break;
        }
        var localOffset = Math.Clamp(clampedGlobal - starts[targetIdx], 0, Math.Max(0, durations[targetIdx] - 0.05));

        if (targetIdx == curIndex)
        {
            lock (gate)
            {
                if (reader == null) return true;
                var targetReader = reader;
                var targetTime = TimeSpan.FromSeconds(localOffset);
                var curOutBytes = 0L;
                if (output != null) { try { curOutBytes = output.GetPosition(); } catch { curOutBytes = 0; } }
                seekOutBytesBaseline = curOutBytes;
                seekStartSourceSec = localOffset;
                if (stretcher != null) stretcher.ResetWith(() => targetReader.CurrentTime = targetTime, localOffset);
                else targetReader.CurrentTime = targetTime;
            }
            StateChanged?.Invoke();
            return true;
        }

        if (!OpenSegment(paths[targetIdx], localOffset, out var newReader, out var newStretcher, out var newOutput))
            return true;

        WaveOutEvent? oldOutput;
        AudioFileReader? oldReader;
        lock (gate)
        {
            if (!ReferenceEquals(playlistPaths, paths))
            {
                try { newOutput?.Dispose(); } catch { }
                try { newReader?.Dispose(); } catch { }
                return true;
            }
            suppressAutoAdvance = true;
            oldOutput = output;
            oldReader = reader;
            output = newOutput;
            reader = newReader;
            stretcher = newStretcher;
            playlistIndex = targetIdx;
            loadedPath = paths[targetIdx];
            seekOutBytesBaseline = 0;
            seekStartSourceSec = localOffset;
            suppressAutoAdvance = false;
            if (wasPlaying) newOutput!.Play();
        }
        try { oldOutput?.Stop(); } catch { }
        try { oldOutput?.Dispose(); } catch { }
        try { oldReader?.Dispose(); } catch { }
        StateChanged?.Invoke();
        return true;
    }

    private bool TryPlayPlaylistRewind()
    {
        string[] paths;
        lock (gate)
        {
            if (playlistPaths.Length <= 1 || output == null || reader == null) return false;
            suppressAutoAdvance = false;
            var isStopped = output.PlaybackState == PlaybackState.Stopped;
            var margin = Math.Min(0.05, playlistTotalDuration * 0.15);
            var atPlaylistEnd = isStopped && playlistIndex > 0 && PositionSecondsWithPlaylistLocked() >= playlistTotalDuration - margin;
            if (!atPlaylistEnd) return false;
            paths = playlistPaths;
        }

        if (!OpenSegment(paths[0], 0, out var newReader, out var newStretcher, out var newOutput))
            return true;

        WaveOutEvent? oldOutput;
        AudioFileReader? oldReader;
        lock (gate)
        {
            if (!ReferenceEquals(playlistPaths, paths))
            {
                try { newOutput?.Dispose(); } catch { }
                try { newReader?.Dispose(); } catch { }
                return true;
            }
            suppressAutoAdvance = true;
            oldOutput = output;
            oldReader = reader;
            output = newOutput;
            reader = newReader;
            stretcher = newStretcher;
            playlistIndex = 0;
            loadedPath = paths[0];
            seekOutBytesBaseline = 0;
            seekStartSourceSec = 0;
            suppressAutoAdvance = false;
            newOutput!.Play();
        }
        try { oldOutput?.Stop(); } catch { }
        try { oldOutput?.Dispose(); } catch { }
        try { oldReader?.Dispose(); } catch { }
        StateChanged?.Invoke();
        return true;
    }

    private void OnOutputPlaybackStopped(WaveOutEvent localOutput, bool cleanStop)
    {
        var shouldAdvance = false;
        var nextIdx = -1;
        var gen = 0;
        lock (gate)
        {
            if (!ReferenceEquals(output, localOutput)) return;
            var atSegEnd = stretcher?.IsEndOfStream == true
                || (reader != null && reader.CurrentTime >= reader.TotalTime - TimeSpan.FromMilliseconds(150));
            if (cleanStop && !suppressAutoAdvance && playlistPaths.Length > 1
                && playlistIndex + 1 < playlistPaths.Length && atSegEnd)
            {
                shouldAdvance = true;
                nextIdx = playlistIndex + 1;
                gen = playlistGeneration;
            }
        }
        if (shouldAdvance)
        {
            _ = Task.Run(() => AdvanceToSegment(gen, nextIdx));
            return;
        }
        StateChanged?.Invoke();
    }

    private void AdvanceToSegment(int expectedGen, int nextIndex)
    {
        string? nextPath;
        lock (gate)
        {
            if (expectedGen != playlistGeneration || nextIndex < 0 || nextIndex >= playlistPaths.Length)
                return;
            nextPath = playlistPaths[nextIndex];
        }

        if (!OpenSegment(nextPath, 0, out var newReader, out var newStretcher, out var newOutput))
            return;

        WaveOutEvent? oldOutput;
        AudioFileReader? oldReader;
        lock (gate)
        {
            if (expectedGen != playlistGeneration || nextIndex >= playlistPaths.Length)
            {
                try { newOutput?.Dispose(); } catch { }
                try { newReader?.Dispose(); } catch { }
                return;
            }
            suppressAutoAdvance = true;
            oldOutput = output;
            oldReader = reader;
            output = newOutput;
            reader = newReader;
            stretcher = newStretcher;
            playlistIndex = nextIndex;
            loadedPath = nextPath;
            seekOutBytesBaseline = 0;
            seekStartSourceSec = 0;
            suppressAutoAdvance = false;
            newOutput!.Play();
        }
        try { oldOutput?.Stop(); } catch { }
        try { oldOutput?.Dispose(); } catch { }
        try { oldReader?.Dispose(); } catch { }
        StateChanged?.Invoke();
    }
}
