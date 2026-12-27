using System.Buffers.Binary;
using System.Diagnostics;

namespace Flora.Audio;

/// Result of scanning and recovering orphaned WAV recordings left behind after a crash.
public sealed record OrphanRecoveryResult(int RecoveredSessions, int RepairedFiles, int DeletedFiles);

/// Writes 16-bit mono PCM WAV audio directly without third-party audio dependencies.
/// Periodically flushes RIFF/data headers to disk so unexpected power loss or process crashes
/// leave valid, recoverable WAV files.
public sealed class Pcm16WavWriter : IDisposable
{
    private const int HeaderBytes = 44;
    /// Flush RIFF/data chunk sizes every ~5s at 16 kHz mono PCM16 (160,000 bytes) or 5s wall-clock.
    internal const long DefaultHeaderFlushIntervalBytes = 160_000;
    private static readonly double DefaultHeaderFlushIntervalSeconds = 5.0;

    private readonly Stream stream;
    private long bytesSinceHeaderFlush;
    private long lastHeaderFlushTimestamp;
    private bool disposed;

    internal Pcm16WavWriter(Stream targetStream, int sampleRate = 16000)
    {
        ArgumentNullException.ThrowIfNull(targetStream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        stream = targetStream;
        Span<byte> header = stackalloc byte[HeaderBytes];
        "RIFF"u8.CopyTo(header[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], 36);
        "WAVE"u8.CopyTo(header[8..12]);
        "fmt "u8.CopyTo(header[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], (uint)(sampleRate * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], 16);
        "data"u8.CopyTo(header[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], 0);
        stream.Write(header);
        lastHeaderFlushTimestamp = Stopwatch.GetTimestamp();
    }

    public Pcm16WavWriter(string path, int sampleRate = 16000, bool append = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        stream = new FileStream(path, append ? FileMode.OpenOrCreate : FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Span<byte> header = stackalloc byte[HeaderBytes];
            "RIFF"u8.CopyTo(header[0..4]);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], 36);
            "WAVE"u8.CopyTo(header[8..12]);
            "fmt "u8.CopyTo(header[12..16]);
            BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16);
            BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], (uint)(sampleRate * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], 2);
            BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], 16);
            "data"u8.CopyTo(header[36..40]);
            BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], 0);
            if (append && stream.Length > 0)
            {
                // Only append to our own fixed-format mono WAV. Never truncate an incompatible file.
                if (stream.Length < HeaderBytes) throw new InvalidDataException();
                Span<byte> existing = stackalloc byte[HeaderBytes];
                stream.ReadExactly(existing);
                if (!existing[..4].SequenceEqual(header[..4]) || !existing[8..40].SequenceEqual(header[8..40]))
                    throw new InvalidDataException();

                // Crash mid-sample can leave an odd trailing byte; align cleanly to 2-byte PCM16 frame boundary.
                var rawDataBytes = stream.Length - HeaderBytes;
                var alignedDataBytes = rawDataBytes & ~1L;
                var repaired = alignedDataBytes != rawDataBytes;
                if (repaired)
                    stream.SetLength(HeaderBytes + alignedDataBytes);

                DataBytes = alignedDataBytes;
                var existingRiff = BinaryPrimitives.ReadUInt32LittleEndian(existing[4..8]);
                var existingData = BinaryPrimitives.ReadUInt32LittleEndian(existing[40..44]);
                var expectedRiff = (uint)Math.Min(uint.MaxValue, 36 + DataBytes);
                var expectedData = (uint)Math.Min(uint.MaxValue, DataBytes);
                if (repaired || existingRiff != expectedRiff || existingData != expectedData)
                    WriteHeaderSizesLocked(flushToDisk: true);
                stream.Position = stream.Length;
            }
            else
            {
                stream.Write(header);
                stream.Flush();
            }
            lastHeaderFlushTimestamp = Stopwatch.GetTimestamp();
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public long DataBytes { get; private set; }
    internal int HeaderFlushCount { get; private set; }

    internal (uint RiffSize, uint DataSize) ReadHeaderSizesForTest()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var pos = stream.Position;
        Span<byte> size = stackalloc byte[4];
        stream.Seek(4, SeekOrigin.Begin);
        stream.ReadExactly(size);
        var riff = BinaryPrimitives.ReadUInt32LittleEndian(size);
        stream.Seek(40, SeekOrigin.Begin);
        stream.ReadExactly(size);
        var data = BinaryPrimitives.ReadUInt32LittleEndian(size);
        stream.Position = pos;
        return (riff, data);
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (samples.IsEmpty) return;

        Span<byte> buffer = stackalloc byte[2048];
        var offset = 0;
        long written = 0;
        while (offset < samples.Length)
        {
            var count = Math.Min(1024, samples.Length - offset);
            for (var i = 0; i < count; i++)
            {
                var pcm = (short)Math.Clamp(samples[offset + i] * 32767f, short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(buffer.Slice(i * 2, 2), pcm);
            }
            var byteCount = count * 2;
            stream.Write(buffer[..byteCount]);
            DataBytes += byteCount;
            written += byteCount;
            offset += count;
        }

        MaybeFlushHeader(written);
    }

    internal void WritePcm16Bytes(ReadOnlySpan<byte> pcm16Bytes)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var even = pcm16Bytes.Length & ~1;
        if (even <= 0) return;
        stream.Write(pcm16Bytes[..even]);
        DataBytes += even;
        MaybeFlushHeader(even);
    }

    /// Explicitly updates the RIFF/data chunk sizes on disk and flushes pending audio bytes.
    public void FlushHeader(bool flushToDisk = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var endPos = stream.Position;
        WriteHeaderSizesLocked(flushToDisk);
        stream.Position = endPos;
        bytesSinceHeaderFlush = 0;
        lastHeaderFlushTimestamp = Stopwatch.GetTimestamp();
    }

    private void MaybeFlushHeader(long newlyWrittenBytes)
    {
        bytesSinceHeaderFlush += newlyWrittenBytes;
        if (bytesSinceHeaderFlush >= DefaultHeaderFlushIntervalBytes
            || Stopwatch.GetElapsedTime(lastHeaderFlushTimestamp).TotalSeconds >= DefaultHeaderFlushIntervalSeconds)
        {
            FlushHeader(flushToDisk: true);
        }
    }

    private void WriteHeaderSizesLocked(bool flushToDisk)
    {
        Span<byte> size = stackalloc byte[4];
        stream.Seek(4, SeekOrigin.Begin);
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)Math.Min(uint.MaxValue, 36 + DataBytes));
        stream.Write(size);

        stream.Seek(40, SeekOrigin.Begin);
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)Math.Min(uint.MaxValue, DataBytes));
        stream.Write(size);

        if (stream is FileStream fs) fs.Flush(flushToDisk);
        else stream.Flush();
        HeaderFlushCount++;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            WriteHeaderSizesLocked(flushToDisk: true);
        }
        finally
        {
            stream.Dispose();
        }
    }

    /// Repairs a crashed or truncated PCM16 WAV file in place: validates the RIFF/WAVE/fmt/data header,
    /// trims any incomplete trailing sample byte to frame alignment, rewrites accurate RIFF/data chunk sizes,
    /// and flushes to disk. Returns true if the file contains valid playable audio (> 0 samples).
    public static bool TryRepairHeader(string wavPath)
    {
        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath)) return false;
        try
        {
            using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (fs.Length <= HeaderBytes) return false;

            Span<byte> header = stackalloc byte[HeaderBytes];
            fs.ReadExactly(header);

            if (!header[0..4].SequenceEqual("RIFF"u8)
                || !header[8..12].SequenceEqual("WAVE"u8)
                || !header[12..16].SequenceEqual("fmt "u8)
                || !header[36..40].SequenceEqual("data"u8))
                return false;

            var fmtSize = BinaryPrimitives.ReadUInt32LittleEndian(header[16..20]);
            var audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(header[20..22]);
            var channels = BinaryPrimitives.ReadUInt16LittleEndian(header[22..24]);
            var sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(header[24..28]);
            var bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(header[34..36]);
            if (fmtSize != 16 || audioFormat != 1 || channels is < 1 or > 2 || sampleRate == 0 || bitsPerSample != 16)
                return false;

            var blockAlign = channels * 2L;
            var rawDataBytes = fs.Length - HeaderBytes;
            var alignedDataBytes = rawDataBytes - (rawDataBytes % blockAlign);
            if (alignedDataBytes <= 0) return false;

            var truncated = alignedDataBytes != rawDataBytes;
            if (truncated)
                fs.SetLength(HeaderBytes + alignedDataBytes);

            var expectedRiff = (uint)Math.Min(uint.MaxValue, 36 + alignedDataBytes);
            var expectedData = (uint)Math.Min(uint.MaxValue, alignedDataBytes);
            var currentRiff = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            var currentData = BinaryPrimitives.ReadUInt32LittleEndian(header[40..44]);

            if (truncated || currentRiff != expectedRiff || currentData != expectedData)
            {
                Span<byte> size = stackalloc byte[4];
                fs.Seek(4, SeekOrigin.Begin);
                BinaryPrimitives.WriteUInt32LittleEndian(size, expectedRiff);
                fs.Write(size);

                fs.Seek(40, SeekOrigin.Begin);
                BinaryPrimitives.WriteUInt32LittleEndian(size, expectedData);
                fs.Write(size);

                fs.Flush(flushToDisk: true);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.Debug($"wav: header repair failed ({ex.GetType().Name})");
            return false;
        }
    }

    /// Safely recovers orphaned WAV recordings left in `recordingsDir` (and any unfinalized `audio.wav` inside
    /// session folders when `store` is provided) after a desktop/mobile crash, instead of blindly deleting them.
    public static OrphanRecoveryResult RecoverOrphanRecordings(
        string recordingsDir,
        SessionStore? store = null,
        Func<string, string?[], string?>? archiveAudio = null,
        bool keepAudio = true)
    {
        var recoveredSessions = 0;
        var repairedFiles = 0;
        var deletedFiles = 0;

        // 1. Repair any unfinalized local session audio.wav files whose HasAudio stayed false due to a crash.
        if (store != null)
        {
            foreach (var s in store.All)
            {
                if (s.Id == store.LiveId || s.HasAudio) continue;
                try
                {
                    var wavPath = Path.Combine(store.SessionFolder(s.Id), "audio.wav");
                    if (!File.Exists(wavPath)) continue;
                    if (TryRepairHeader(wavPath))
                    {
                        repairedFiles++;
                        store.SetHasAudio(s.Id, true);
                        recoveredSessions++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Log.Debug($"wav: session audio repair skipped for {s.Id} ({ex.GetType().Name})");
                }
            }
        }

        // 2. Scan recordingsDir for orphaned channel WAVs (<sessionId>.wav / <sessionId>-mic.wav / <sessionId>.take-<tag>.wav).
        if (string.IsNullOrWhiteSpace(recordingsDir) || !Directory.Exists(recordingsDir))
            return new OrphanRecoveryResult(recoveredSessions, repairedFiles, deletedFiles);

        var groups = new Dictionary<string, List<(int Channel, string Path)>>(StringComparer.Ordinal);
        IEnumerable<string> wavFiles;
        try { wavFiles = Directory.EnumerateFiles(recordingsDir, "*.wav").ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new OrphanRecoveryResult(recoveredSessions, repairedFiles, deletedFiles);
        }

        foreach (var path in wavFiles)
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrWhiteSpace(stem)) continue;

            var channel = 0;
            if (stem.EndsWith("-mic", StringComparison.OrdinalIgnoreCase))
            {
                channel = 1;
                stem = stem[..^4];
            }
            var takeIdx = stem.IndexOf(".take-", StringComparison.OrdinalIgnoreCase);
            var sessionId = takeIdx > 0 ? stem[..takeIdx] : stem;
            if (!MeetingAccess.Valid(sessionId)) continue;

            if (!groups.TryGetValue(sessionId, out var list))
                groups[sessionId] = list = [];
            list.Add((channel, path));
        }

        foreach (var (sessionId, entries) in groups)
        {
            if (store != null && store.LiveId == sessionId) continue;

            var validByChannel = new List<string>[2];
            validByChannel[0] = [];
            validByChannel[1] = [];

            foreach (var (ch, path) in entries.OrderBy(e => File.GetCreationTimeUtc(e.Path)).ThenBy(e => e.Path, StringComparer.Ordinal))
            {
                if (TryRepairHeader(path))
                {
                    repairedFiles++;
                    validByChannel[ch].Add(path);
                }
                else
                {
                    // Empty (<=44B header only) or unrecoverable file: safe to clean up if not locked.
                    try
                    {
                        var info = new FileInfo(path);
                        if (info.Exists && info.Length <= HeaderBytes)
                        {
                            File.Delete(path);
                            deletedFiles++;
                        }
                    }
                    catch { }
                }
            }

            var allValid = validByChannel[0].Concat(validByChannel[1]).ToArray();
            if (allValid.Length == 0) continue;

            if (store == null) continue;

            if (!store.HasSession(sessionId))
            {
                // Orphan recording without any session metadata: remove only when user does not keep audio.
                if (!keepAudio)
                {
                    foreach (var p in allValid)
                    {
                        try { File.Delete(p); deletedFiles++; } catch { }
                    }
                }
                continue;
            }

            if (!keepAudio)
            {
                foreach (var p in allValid)
                {
                    try { File.Delete(p); deletedFiles++; } catch { }
                }
                continue;
            }

            // Recover valid audio into the meeting folder (combining channels & preserving any prior take).
            try
            {
                var ch0 = validByChannel[0].FirstOrDefault();
                var ch1 = validByChannel[1].FirstOrDefault();
                string?[] channelPaths = [ch0, ch1];

                // If multiple takes exist for the same channel, concatenate them in order first.
                var tempCleanup = new List<string>();
                try
                {
                    for (var ch = 0; ch < 2; ch++)
                    {
                        if (validByChannel[ch].Count <= 1) continue;
                        var combinedCh = Path.Combine(recordingsDir, $"{sessionId}.recover-ch{ch}-{Guid.NewGuid():N}.tmp.wav");
                        tempCleanup.Add(combinedCh);
                        File.Copy(validByChannel[ch][0], combinedCh, overwrite: true);
                        for (var i = 1; i < validByChannel[ch].Count; i++)
                            AudioArchive.AppendWavSamples(combinedCh, validByChannel[ch][i]);
                        channelPaths[ch] = combinedCh;
                    }

                    var sessionFolder = store.SessionFolder(sessionId);
                    var existingWav = Path.Combine(sessionFolder, "audio.wav");
                    var recovered = false;

                    if (File.Exists(existingWav) && new FileInfo(existingWav).Length > HeaderBytes)
                    {
                        // Existing local WAV (e.g. crash during a resumed take): mix orphan channels and append without losing earlier audio.
                        TryRepairHeader(existingWav);
                        var mixedTake = Path.Combine(recordingsDir, $"{sessionId}.recover-mix-{Guid.NewGuid():N}.tmp.wav");
                        tempCleanup.Add(mixedTake);
                        if (AudioArchive.MixWavsToMonoPcm16(channelPaths, mixedTake)
                            && AudioArchive.AppendWavSamples(existingWav, mixedTake))
                        {
                            store.SetHasAudio(sessionId, true);
                            recovered = true;
                        }
                    }
                    else if (archiveAudio != null)
                    {
                        var archived = archiveAudio(sessionId, channelPaths);
                        if (!string.IsNullOrEmpty(archived))
                        {
                            store.SetHasAudio(sessionId, true);
                            recovered = true;
                        }
                    }
                    else
                    {
                        var targetWav = Path.Combine(sessionFolder, "audio.wav");
                        if (AudioArchive.MixWavsToMonoPcm16(channelPaths, targetWav))
                        {
                            store.SetHasAudio(sessionId, true);
                            recovered = true;
                        }
                    }

                    if (recovered)
                    {
                        recoveredSessions++;
                        foreach (var p in allValid)
                        {
                            try { File.Delete(p); deletedFiles++; } catch { }
                        }
                    }
                }
                finally
                {
                    foreach (var tmp in tempCleanup)
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Log.Debug($"wav: orphan recovery failed for {sessionId} ({ex.GetType().Name})");
            }
        }

        return new OrphanRecoveryResult(recoveredSessions, repairedFiles, deletedFiles);
    }
}
