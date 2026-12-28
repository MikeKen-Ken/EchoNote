namespace Flora;

/// Replays a meeting's local recording in the meeting records (AVAudioPlayer). The same members as
/// Windows' LocalAudioPlayer, so the records window reads the same on both. Use from the UI thread.
public sealed class MacAudioPlayer : IDisposable
{
    public static readonly float[] SupportedSpeeds = [0.75f, 1.0f, 1.25f, 1.5f, 2.0f];

    private IntPtr player;
    private string? loadedPath;
    private float playbackRate = 1.0f;
    private string[] playlistPaths = [];
    private double[] playlistDurations = [];
    private double[] playlistStarts = [];
    private int playlistIndex;
    private double playlistTotalDuration;
    private bool wantPlaying;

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

    public bool IsPlaying
    {
        get
        {
            if (player == IntPtr.Zero) return false;
            if (MacNative.hy_player_is_playing(player) == 1) return true;
            if (wantPlaying && playlistPaths.Length > 1 && playlistIndex + 1 < playlistPaths.Length)
            {
                var pos = MacNative.hy_player_position(player);
                var dur = playlistDurations[playlistIndex];
                if (dur <= 0 || pos >= Math.Max(0, dur - 0.25) || pos <= 0.01)
                {
                    if (SwitchToSegment(playlistIndex + 1, localOffsetSec: 0, autoPlay: true))
                        return true;
                }
            }
            wantPlaying = false;
            return false;
        }
    }

    public double PositionSeconds
    {
        get
        {
            if (player == IntPtr.Zero) return 0;
            var local = MacNative.hy_player_position(player);
            if (playlistPaths.Length <= 1 || playlistIndex < 0 || playlistIndex >= playlistStarts.Length)
                return local;
            return Math.Clamp(playlistStarts[playlistIndex] + local, 0, playlistTotalDuration);
        }
    }

    public double DurationSeconds
    {
        get
        {
            if (player == IntPtr.Zero) return 0;
            return playlistPaths.Length > 1 ? playlistTotalDuration : MacNative.hy_player_duration(player);
        }
    }

    public bool Load(string path)
    {
        if (player != IntPtr.Zero
            && (string.Equals(loadedPath, path, StringComparison.Ordinal)
                || (playlistPaths.Length > 1 && string.Equals(playlistPaths[0], path, StringComparison.Ordinal))))
        {
            return true;
        }
        Unload();
        if (!OpenPlayer(path, out var opened)) return false;
        player = opened;
        loadedPath = path;
        if (Math.Abs(playbackRate - 1.0f) > 0.01f) MacNative.hy_player_set_rate(player, playbackRate);
        StateChanged?.Invoke();
        return true;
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
        if (player != IntPtr.Zero
            && playlistPaths.Length == valid.Length
            && playlistPaths.SequenceEqual(valid, StringComparer.Ordinal))
        {
            return true;
        }

        Unload();

        var durations = new double[valid.Length];
        var starts = new double[valid.Length];
        double total = 0;
        IntPtr firstPlayer = IntPtr.Zero;
        for (var i = 0; i < valid.Length; i++)
        {
            if (!OpenPlayer(valid[i], out var segPlayer))
            {
                if (firstPlayer != IntPtr.Zero) MacNative.hy_player_close(firstPlayer);
                return false;
            }
            var dur = Math.Max(0, MacNative.hy_player_duration(segPlayer));
            durations[i] = dur;
            starts[i] = total;
            total += dur;
            if (i == 0) firstPlayer = segPlayer;
            else MacNative.hy_player_close(segPlayer);
        }

        playlistPaths = valid;
        playlistDurations = durations;
        playlistStarts = starts;
        playlistIndex = 0;
        playlistTotalDuration = total;
        player = firstPlayer;
        loadedPath = valid[0];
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

    public void PlayFrom(IReadOnlyList<string> paths, double seconds)
    {
        if (!LoadPlaylist(paths)) return;
        Seek(seconds);
        Play();
    }

    public void Seek(double seconds)
    {
        if (player == IntPtr.Zero || double.IsNaN(seconds)) return;
        if (playlistPaths.Length <= 1)
        {
            MacNative.hy_player_seek(player, Math.Clamp(seconds, 0, Math.Max(0, DurationSeconds - 0.05)));
            return;
        }

        var clampedGlobal = Math.Clamp(seconds, 0, Math.Max(0, playlistTotalDuration - 0.05));
        var targetIdx = 0;
        for (var i = 1; i < playlistStarts.Length; i++)
        {
            if (playlistStarts[i] <= clampedGlobal + 1e-6) targetIdx = i;
            else break;
        }
        var localOffset = Math.Clamp(clampedGlobal - playlistStarts[targetIdx], 0, Math.Max(0, playlistDurations[targetIdx] - 0.05));
        if (targetIdx == playlistIndex)
        {
            MacNative.hy_player_seek(player, localOffset);
            return;
        }

        var wasPlaying = MacNative.hy_player_is_playing(player) == 1 || wantPlaying;
        SwitchToSegment(targetIdx, localOffset, wasPlaying);
    }

    public void Play()
    {
        if (player == IntPtr.Zero) return;
        // Played to the end: start again from the top (scaled threshold avoids rewinding very short clips).
        var dur = DurationSeconds;
        var endThreshold = Math.Max(dur - 0.15, dur * 0.85);
        if (dur > 0 && PositionSeconds >= endThreshold)
        {
            if (playlistPaths.Length > 1 && playlistIndex > 0)
            {
                SwitchToSegment(0, 0, autoPlay: true);
                StateChanged?.Invoke();
                return;
            }
            MacNative.hy_player_seek(player, 0);
        }
        wantPlaying = true;
        MacNative.hy_player_play(player);
        StateChanged?.Invoke();
    }

    public void Pause()
    {
        wantPlaying = false;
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
        wantPlaying = false;
        playlistPaths = [];
        playlistDurations = [];
        playlistStarts = [];
        playlistIndex = 0;
        playlistTotalDuration = 0;
        loadedPath = null;
        if (player == IntPtr.Zero) return;
        MacNative.hy_player_close(player);
        player = IntPtr.Zero;
    }

    public void Dispose() => Unload();

    private bool SwitchToSegment(int targetIndex, double localOffsetSec, bool autoPlay)
    {
        if (targetIndex < 0 || targetIndex >= playlistPaths.Length) return false;
        var nextPath = playlistPaths[targetIndex];
        if (!OpenPlayer(nextPath, out var nextPlayer)) return false;

        if (player != IntPtr.Zero) MacNative.hy_player_close(player);
        player = nextPlayer;
        playlistIndex = targetIndex;
        loadedPath = nextPath;
        if (Math.Abs(playbackRate - 1.0f) > 0.01f) MacNative.hy_player_set_rate(player, playbackRate);
        if (localOffsetSec > 0) MacNative.hy_player_seek(player, localOffsetSec);
        wantPlaying = autoPlay;
        if (autoPlay) MacNative.hy_player_play(player);
        return true;
    }

    private static bool OpenPlayer(string path, out IntPtr handle)
    {
        handle = IntPtr.Zero;
        if (!File.Exists(path)) return false;
        try { handle = MacNative.hy_player_open(path); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Debug($"audio: player unavailable ({e.GetType().Name})");
            return false;
        }
        if (handle == IntPtr.Zero)
        {
            Log.Debug("audio: load failed");
            return false;
        }
        return true;
    }
}
