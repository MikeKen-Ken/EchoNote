namespace Flora;

/// Replays a meeting's local recording in the meeting records (AVAudioPlayer). The same members as
/// Windows' LocalAudioPlayer, so the records window reads the same on both. Use from the UI thread.
public sealed class MacAudioPlayer : IDisposable
{
    public static readonly float[] SupportedSpeeds = [0.75f, 1.0f, 1.25f, 1.5f, 2.0f];

    private IntPtr player;
    private string? loadedPath;
    private float playbackRate = 1.0f;

    public float PlaybackRate
    {
        get => playbackRate;
        set
        {
            playbackRate = (float)AppSettings.ClampPlaybackRate(value);
            if (player != IntPtr.Zero) MacNative.hy_player_set_rate(player, playbackRate);
        }
    }

    /// Loaded, played, paused or unloaded (not when playback reaches the end: poll IsPlaying).
    public event Action? StateChanged;

    public string? LoadedPath => loadedPath;
    public bool IsLoaded => player != IntPtr.Zero;
    public bool IsPlaying => player != IntPtr.Zero && MacNative.hy_player_is_playing(player) == 1;
    public double PositionSeconds => player == IntPtr.Zero ? 0 : MacNative.hy_player_position(player);
    public double DurationSeconds => player == IntPtr.Zero ? 0 : MacNative.hy_player_duration(player);

    public bool Load(string path)
    {
        if (player != IntPtr.Zero && string.Equals(loadedPath, path, StringComparison.Ordinal)) return true;
        Unload();
        if (!File.Exists(path)) return false;
        try { player = MacNative.hy_player_open(path); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Debug($"audio: player unavailable ({e.GetType().Name})");
            return false;
        }
        if (player == IntPtr.Zero)
        {
            Log.Debug("audio: load failed");
            return false;
        }
        loadedPath = path;
        if (Math.Abs(playbackRate - 1.0f) > 0.01f) MacNative.hy_player_set_rate(player, playbackRate);
        StateChanged?.Invoke();
        return true;
    }

    public void PlayFrom(string path, double seconds)
    {
        if (!Load(path)) return;
        Seek(seconds);
        Play();
    }

    public void Seek(double seconds)
    {
        if (player == IntPtr.Zero) return;
        MacNative.hy_player_seek(player, Math.Clamp(seconds, 0, Math.Max(0, DurationSeconds - 0.05)));
    }

    public void Play()
    {
        if (player == IntPtr.Zero) return;
        // Played to the end: start again from the top (scaled threshold avoids rewinding very short clips).
        var dur = DurationSeconds;
        var endThreshold = Math.Max(dur - 0.15, dur * 0.85);
        if (dur > 0 && PositionSeconds >= endThreshold) MacNative.hy_player_seek(player, 0);
        MacNative.hy_player_play(player);
        StateChanged?.Invoke();
    }

    public void Pause()
    {
        if (player == IntPtr.Zero) return;
        MacNative.hy_player_pause(player);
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
        if (player == IntPtr.Zero) return;
        MacNative.hy_player_close(player);
        player = IntPtr.Zero;
    }

    public void Dispose() => Unload();
}
