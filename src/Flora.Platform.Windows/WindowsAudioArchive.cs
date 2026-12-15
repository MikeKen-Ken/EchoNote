using NAudio.MediaFoundation;
using NAudio.Wave;

namespace Flora;

/// Windows compressed local audio archiver (AAC .m4a ~48 kbps, ~21 MB/hour via Windows Media Foundation)
/// and lightweight seekable playback engine for click-to-replay transcript verification.
public static class WindowsAudioArchive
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

/// Lightweight seekable local audio player backed by NAudio (supports .m4a and .wav).
public sealed class LocalAudioPlayer : IDisposable
{
    private WaveOutEvent? output;
    private AudioFileReader? reader;
    private string? loadedPath;

    public event Action? StateChanged;

    public string? LoadedPath => loadedPath;
    public bool IsLoaded => reader != null;
    public bool IsPlaying => output?.PlaybackState == PlaybackState.Playing;
    public double PositionSeconds => reader?.CurrentTime.TotalSeconds ?? 0;
    public double DurationSeconds => reader?.TotalTime.TotalSeconds ?? 0;

    public bool Load(string path)
    {
        if (string.Equals(loadedPath, path, StringComparison.OrdinalIgnoreCase) && reader != null)
            return true;
        Unload();
        if (!File.Exists(path)) return false;
        try
        {
            reader = new AudioFileReader(path);
            output = new WaveOutEvent();
            output.PlaybackStopped += (_, _) => StateChanged?.Invoke();
            output.Init(reader);
            loadedPath = path;
            StateChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"audio: load failed ({ex.GetType().Name})");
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
        if (reader == null) return;
        var clamped = Math.Clamp(seconds, 0, Math.Max(0, reader.TotalTime.TotalSeconds - 0.05));
        reader.CurrentTime = TimeSpan.FromSeconds(clamped);
    }

    public void Play()
    {
        if (output == null || reader == null) return;
        if (reader.CurrentTime >= reader.TotalTime - TimeSpan.FromMilliseconds(150))
            reader.CurrentTime = TimeSpan.Zero;
        output.Play();
        StateChanged?.Invoke();
    }

    public void Pause()
    {
        output?.Pause();
        StateChanged?.Invoke();
    }

    public void Toggle()
    {
        if (IsPlaying) Pause();
        else Play();
    }

    public void Unload()
    {
        loadedPath = null;
        try { output?.Stop(); } catch { }
        try { output?.Dispose(); } catch { }
        try { reader?.Dispose(); } catch { }
        output = null;
        reader = null;
    }

    public void Dispose() => Unload();
}
