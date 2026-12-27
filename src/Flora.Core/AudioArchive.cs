namespace Flora;

/// Local-only meeting audio archival helpers (mixes dual-channel recordings, resolves audio files,
/// and enforces automatic retention cleanup). Audio files are strictly local and never uploaded by cloud sync.
public static class AudioArchive
{
    private static readonly string[] Candidates = ["audio.m4a", "audio.opus", "audio.wav"];

    /// Returns the local archived audio file path inside `sessionFolder`, or null if none exists.
    public static string? FindAudioFile(string sessionFolder)
    {
        if (string.IsNullOrWhiteSpace(sessionFolder) || !Directory.Exists(sessionFolder)) return null;
        foreach (var name in Candidates)
        {
            try
            {
                var file = new FileInfo(Path.Combine(sessionFolder, name));
                if (file.Exists && file.Length > 44) return file.FullName;
            }
            catch (IOException) { } // The recording may have been removed since the folder was opened.
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    /// Removes any locally archived audio files from `sessionFolder`.
    public static bool DeleteAudioFiles(string sessionFolder)
    {
        var deleted = false;
        if (string.IsNullOrWhiteSpace(sessionFolder) || !Directory.Exists(sessionFolder)) return false;
        foreach (var name in Candidates)
        {
            var full = Path.Combine(sessionFolder, name);
            if (!File.Exists(full)) continue;
            try { File.Delete(full); deleted = true; } catch { }
        }
        if (deleted)
        {
            foreach (var path in Directory.EnumerateFiles(sessionFolder, "audio.wav.*"))
            {
                var parts = Path.GetFileName(path).Split('.');
                if (parts.Length == 4 && Guid.TryParseExact(parts[2], "N", out _) && parts[3] is "echo" or "result")
                    try { File.Delete(path); } catch { }
            }
        }
        return deleted;
    }

    /// Mixes up to two mono 16-bit PCM WAV files (e.g. PC loopback + microphone) into one normalized PCM16 WAV.
    /// Returns true if a non-empty mixed file was written.
    public static bool MixWavsToMonoPcm16(string?[] wavPaths, string outputWavPath, int sampleRate = 16000, bool createDirectory = true)
    {
        var existing = wavPaths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) && new FileInfo(p!).Length > 44).ToArray();
        if (existing.Length == 0) return false;

        var dir = Path.GetDirectoryName(outputWavPath);
        // A post-meeting phone recording may finish after its meeting was deleted.
        if (!string.IsNullOrEmpty(dir))
        {
            if (createDirectory) Directory.CreateDirectory(dir);
            else if (!Directory.Exists(dir)) return false;
        }

        if (existing.Length == 1)
        {
            File.Copy(existing[0]!, outputWavPath, overwrite: true);
            return true;
        }

        // Stream-mix two 16-bit PCM WAV streams (44-byte RIFF header written by Pcm16WavWriter) with soft clipping guard.
        using var s0 = new FileStream(existing[0]!, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var s1 = new FileStream(existing[1]!, FileMode.Open, FileAccess.Read, FileShare.Read);
        const int HeaderBytes = 44;
        if (s0.Length <= HeaderBytes && s1.Length <= HeaderBytes) return false;
        s0.Position = Math.Min(HeaderBytes, s0.Length);
        s1.Position = Math.Min(HeaderBytes, s1.Length);

        var maxDataBytes = Math.Max(s0.Length - s0.Position, s1.Length - s1.Position);
        if (maxDataBytes <= 0) return false;

        using var writer = new Flora.Audio.Pcm16WavWriter(outputWavPath, sampleRate);
        const int chunkSamples = 4096;
        var b0 = new byte[chunkSamples * 2];
        var b1 = new byte[chunkSamples * 2];
        var mixed = new float[chunkSamples];

        while (true)
        {
            var r0 = ReadFull(s0, b0);
            var r1 = ReadFull(s1, b1);
            var bytes = Math.Max(r0, r1);
            if (bytes < 2) break;
            var count = bytes / 2;
            for (var i = 0; i < count; i++)
            {
                float v0 = i * 2 + 1 < r0 ? BitConverter.ToInt16(b0, i * 2) / 32768f : 0f;
                float v1 = i * 2 + 1 < r1 ? BitConverter.ToInt16(b1, i * 2) / 32768f : 0f;
                mixed[i] = Math.Clamp(v0 + v1, -0.98f, 0.98f);
            }
            writer.Write(mixed.AsSpan(0, count));
        }
        return writer.DataBytes > 0;
    }

    /// Deletes locally kept audio files older than `retentionDays` (0 = never auto-delete). Returns count pruned.
    public static int PruneExpired(SessionStore store, int retentionDays)
    {
        if (retentionDays <= 0) return 0;
        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
        var pruned = 0;
        foreach (var s in store.All)
        {
            if (s.Id == store.LiveId || !s.HasAudio) continue;
            var folder = store.SessionFolder(s.Id);
            var audio = FindAudioFile(folder);
            if (audio == null) continue;
            var fileDate = File.GetLastWriteTimeUtc(audio);
            if (fileDate < cutoff)
            {
                if (DeleteAudioFiles(folder))
                {
                    store.SetHasAudio(s.Id, false);
                    pruned++;
                }
            }
        }
        if (pruned > 0) Log.Debug($"audio: pruned {pruned} expired local recording(s) (> {retentionDays}d)");
        return pruned;
    }

    /// Appends raw 16-bit mono PCM data from `sourceWavPath` onto an existing PCM16 WAV at `targetWavPath`.
    internal static bool AppendWavSamples(string targetWavPath, string sourceWavPath, int sampleRate = 16000)
    {
        if (string.IsNullOrWhiteSpace(targetWavPath) || string.IsNullOrWhiteSpace(sourceWavPath)) return false;
        if (!File.Exists(sourceWavPath)) return false;
        const int HeaderBytes = 44;
        using var src = new FileStream(sourceWavPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        if (src.Length <= HeaderBytes) return false;
        var dataLen = (src.Length - HeaderBytes) & ~1L;
        if (dataLen <= 0) return false;
        src.Position = HeaderBytes;

        using var writer = new Flora.Audio.Pcm16WavWriter(targetWavPath, sampleRate, append: true);
        var buf = new byte[16384];
        var remaining = dataLen;
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buf.Length, remaining);
            var n = src.Read(buf, 0, toRead);
            if (n <= 0) break;
            var even = n & ~1;
            if (even > 0)
            {
                writer.WritePcm16Bytes(buf.AsSpan(0, even));
                remaining -= even;
            }
            if (even < n) break;
        }
        return writer.DataBytes > 0;
    }

    private static int ReadFull(Stream s, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = s.Read(buffer, total, buffer.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
