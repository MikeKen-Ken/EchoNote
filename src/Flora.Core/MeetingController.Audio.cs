using Flora.Audio;

namespace Flora;

public sealed partial class MeetingController
{
    /// Optional platform audio concatenator: takes ordered input audio paths (.m4a/.wav) and writes
    /// a single encoded `.m4a` at `outputM4aPath`. Returns true only when valid output (>128 bytes) exists.
    public Func<IReadOnlyList<string>, string, bool>? ConcatAudio { get; set; }

    private string? ArchiveTakeAudio(string id, string?[] audio, bool wasResumedTake)
    {
        var folder = store.SessionFolder(id);
        var existingFiles = AudioArchive.FindAudioFiles(folder);
        if (!wasResumedTake && existingFiles.Count == 0)
            return ArchiveAudio?.Invoke(id, audio);

        if (existingFiles.Count == 0)
            return ArchiveAudio?.Invoke(id, audio);

        if (existingFiles.Count == 1
            && string.Equals(Path.GetFileName(existingFiles[0]), "audio.wav", StringComparison.OrdinalIgnoreCase)
            && ConcatAudio == null
            && ArchiveAudio != null)
        {
            if (TryAppendWavResumeTake(id, folder, existingFiles[0], audio) is { } appendedPath)
                return appendedPath;
        }

        return ArchiveResumedTakeSafely(folder, existingFiles, audio);
    }

    private string? TryAppendWavResumeTake(string id, string folder, string existingWav, string?[] audio)
    {
        var tempMix = Path.Combine(folder, $"audio.resume-mix-{Guid.NewGuid():N}.tmp.wav");
        var tempCombined = Path.Combine(folder, $"audio.resume-all-{Guid.NewGuid():N}.tmp.wav");
        try
        {
            if (!AudioArchive.MixWavsToMonoPcm16(audio, tempMix)) return null;
            File.Copy(existingWav, tempCombined, overwrite: true);
            Pcm16WavWriter.TryRepairHeader(tempCombined);
            if (!AudioArchive.AppendWavSamples(tempCombined, tempMix)) return null;
            var archived = ArchiveAudio?.Invoke(id, [tempCombined, null]);
            if (!string.IsNullOrEmpty(archived)
                && !string.Equals(archived, existingWav, StringComparison.OrdinalIgnoreCase))
            {
                try { if (File.Exists(existingWav)) File.Delete(existingWav); } catch { }
            }
            return archived;
        }
        catch (Exception ex)
        {
            Log.Debug($"audio: wav append resume failed ({ex.GetType().Name})");
            return null;
        }
        finally
        {
            TryDeleteTempFile(tempMix);
            TryDeleteTempFile(tempCombined);
        }
    }

    private string? ArchiveResumedTakeSafely(string folder, IReadOnlyList<string> existingFiles, string?[] audio)
    {
        Directory.CreateDirectory(folder);
        var takeMix = Path.Combine(folder, $"audio.take-mix-{Guid.NewGuid():N}.tmp.wav");
        try
        {
            if (!AudioArchive.MixWavsToMonoPcm16(audio, takeMix)) return null;

            if (ConcatAudio != null)
            {
                var tempConcatM4a = Path.Combine(folder, $"audio.concat-{Guid.NewGuid():N}.tmp.m4a");
                try
                {
                    var inputs = new List<string>(existingFiles.Count + 1);
                    inputs.AddRange(existingFiles);
                    inputs.Add(takeMix);
                    if (ConcatAudio(inputs, tempConcatM4a) && IsValidM4a(tempConcatM4a))
                    {
                        var finalM4a = Path.Combine(folder, "audio.m4a");
                        File.Move(tempConcatM4a, finalM4a, overwrite: true);
                        foreach (var old in existingFiles)
                        {
                            if (!string.Equals(old, finalM4a, StringComparison.OrdinalIgnoreCase))
                                TryDeleteTempFile(old);
                        }
                        return finalM4a;
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug($"audio: concat on resume failed ({ex.GetType().Name})");
                }
                finally
                {
                    TryDeleteTempFile(tempConcatM4a);
                }
            }

            // Segmented fallback: never call ArchiveAudio(id, ...) (overwrites audio.m4a) or subfolder ID (throws).
            var nextIndex = AudioArchive.NextSegmentIndex(folder);
            if (ConcatAudio != null)
            {
                var tempPartM4a = Path.Combine(folder, $"audio.part-tmp-{Guid.NewGuid():N}.tmp.m4a");
                try
                {
                    if (ConcatAudio([takeMix], tempPartM4a) && IsValidM4a(tempPartM4a))
                    {
                        var partM4a = NextFreeSegmentPath(folder, ".m4a", ref nextIndex);
                        File.Move(tempPartM4a, partM4a, overwrite: false);
                        return partM4a;
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug($"audio: fallback segment encode failed ({ex.GetType().Name})");
                }
                finally
                {
                    TryDeleteTempFile(tempPartM4a);
                }
            }

            var partWav = NextFreeSegmentPath(folder, ".wav", ref nextIndex);
            File.Move(takeMix, partWav, overwrite: false);
            return partWav;
        }
        finally
        {
            TryDeleteTempFile(takeMix);
        }
    }

    private static string NextFreeSegmentPath(string folder, string ext, ref int nextIndex)
    {
        while (true)
        {
            var candidate = Path.Combine(folder, $"audio.part-{nextIndex:D3}{ext}");
            nextIndex++;
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static bool IsValidM4a(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length > 128; }
        catch { return false; }
    }

    private static void TryDeleteTempFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
