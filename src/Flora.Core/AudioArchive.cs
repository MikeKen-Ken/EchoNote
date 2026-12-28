namespace Flora;

/// Local-only meeting audio archival helpers (mixes dual-channel recordings, resolves audio files,
/// and enforces automatic retention cleanup). Audio files are strictly local and never uploaded by cloud sync.
public static class AudioArchive
{
    private static readonly string[] Candidates = ["audio.m4a", "audio.opus", "audio.wav"];
    private static readonly HashSet<string> ValidPartExts = new([".m4a", ".opus", ".wav"], StringComparer.OrdinalIgnoreCase);

    /// Returns the primary local archived audio file path inside `sessionFolder`, or null if none exists.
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
        return FindAudioFiles(sessionFolder).FirstOrDefault();
    }

    /// Returns all locally archived audio segment paths inside `sessionFolder` in chronological playback order.
    public static IReadOnlyList<string> FindAudioFiles(string sessionFolder)
    {
        if (string.IsNullOrWhiteSpace(sessionFolder) || !Directory.Exists(sessionFolder)) return [];
        var list = new List<string>();
        foreach (var name in Candidates)
        {
            try
            {
                var file = new FileInfo(Path.Combine(sessionFolder, name));
                if (file.Exists && file.Length > 44)
                {
                    list.Add(file.FullName);
                    break;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var parts = new List<(int Index, string Path)>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(sessionFolder, "audio.part-*"))
            {
                try
                {
                    if (!TryParseSegmentPart(Path.GetFileName(path), out var index, requireAudioExt: true)) continue;
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > 44) parts.Add((index, info.FullName));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        if (parts.Count > 0)
        {
            parts.Sort((a, b) =>
            {
                var cmp = a.Index.CompareTo(b.Index);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
            });
            foreach (var (_, path) in parts) list.Add(path);
        }
        return list;
    }

    /// Returns the next unused segment index (>= 2) for `audio.part-NNN.<ext>` inside `folder`.
    public static int NextSegmentIndex(string folder)
    {
        var max = 1;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return 2;
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, "audio.part-*"))
            {
                if (TryParseSegmentPart(Path.GetFileName(path), out var index, requireAudioExt: false) && index > max)
                    max = index;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return Math.Max(2, max + 1);
    }

    /// Preserves ordered source audio files inside `targetFolder` without overwriting any existing audio files.
    public static bool SaveSegmentedFallback(string targetFolder, IReadOnlyList<string> sourceAudioPaths)
    {
        if (string.IsNullOrWhiteSpace(targetFolder) || sourceAudioPaths == null || sourceAudioPaths.Count == 0) return false;
        var validSources = new List<string>(sourceAudioPaths.Count);
        foreach (var src in sourceAudioPaths)
        {
            if (string.IsNullOrWhiteSpace(src)) continue;
            try
            {
                var info = new FileInfo(src);
                if (info.Exists && info.Length > 44) validSources.Add(info.FullName);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (validSources.Count == 0) return false;

        Directory.CreateDirectory(targetFolder);
        var hasPrimary = Candidates.Any(name =>
        {
            try
            {
                var f = new FileInfo(Path.Combine(targetFolder, name));
                return f.Exists && f.Length > 44;
            }
            catch { return false; }
        });

        var nextIdx = NextSegmentIndex(targetFolder);
        var saved = 0;
        foreach (var src in validSources)
        {
            var ext = Path.GetExtension(src);
            ext = ValidPartExts.Contains(ext) ? ext.ToLowerInvariant() : (string.IsNullOrWhiteSpace(ext) ? ".wav" : ext.ToLowerInvariant());

            string dest;
            if (!hasPrimary)
            {
                var candidate = Path.Combine(targetFolder, "audio" + ext);
                if (!File.Exists(candidate))
                {
                    dest = candidate;
                    hasPrimary = true;
                }
                else
                {
                    dest = NextFreeSegmentPath(targetFolder, ext, ref nextIdx);
                }
            }
            else
            {
                dest = NextFreeSegmentPath(targetFolder, ext, ref nextIdx);
            }

            var tmp = $"{dest}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var srcStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan))
                using (var dstStream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                {
                    srcStream.CopyTo(dstStream);
                    dstStream.Flush(flushToDisk: true);
                }
                File.Move(tmp, dest, overwrite: false);
                saved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"audio: segment copy skipped ({ex.GetType().Name})");
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        return saved > 0;
    }

    private static string NextFreeSegmentPath(string folder, string ext, ref int nextIdx)
    {
        while (true)
        {
            var candidate = Path.Combine(folder, $"audio.part-{nextIdx:D3}{ext}");
            nextIdx++;
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static bool TryParseSegmentPart(string? fileName, out int index, bool requireAudioExt)
    {
        index = 0;
        if (string.IsNullOrEmpty(fileName) || !fileName.StartsWith("audio.part-", StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = fileName.AsSpan("audio.part-".Length);
        var dot = rest.IndexOf('.');
        if (dot < 3) return false;
        var digits = rest[..dot];
        for (var i = 0; i < digits.Length; i++)
            if (!char.IsAsciiDigit(digits[i])) return false;
        if (!int.TryParse(digits, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out index) || index < 1)
            return false;
        var ext = rest[dot..];
        if (requireAudioExt && !ValidPartExts.Contains(ext.ToString()))
            return false;
        return true;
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
        try
        {
            foreach (var path in Directory.EnumerateFiles(sessionFolder, "audio.part-*"))
            {
                try { File.Delete(path); deleted = true; } catch { }
            }
        }
        catch { }
        if (deleted)
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(sessionFolder, "audio.wav.*"))
                {
                    var parts = Path.GetFileName(path).Split('.');
                    if (parts.Length == 4 && Guid.TryParseExact(parts[2], "N", out _) && parts[3] is "echo" or "result")
                        try { File.Delete(path); } catch { }
                }
            }
            catch { }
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
    public static bool AppendWavSamples(string targetWavPath, string sourceWavPath, int sampleRate = 16000)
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
