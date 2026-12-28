using System.Diagnostics;

namespace Flora.Audio;

/// The meeting's own recording kept on this Mac (never synced): the channels mixed and compressed to
/// AAC `.m4a` at 48 kbps (~21 MB an hour), as on Windows. macOS's own afconvert does the encoding.
public static class MacAudioArchive
{
    /// Mixes channel WAVs into `<sessionFolder>/audio.m4a` (`audio.wav` when encoding fails).
    public static string? CompressToLocalArchive(string sessionFolder, string?[] wavPaths)
    {
        Directory.CreateDirectory(sessionFolder);
        var tempWav = Path.Combine(sessionFolder, "audio.tmp.wav");
        try
        {
            if (!AudioArchive.MixWavsToMonoPcm16(wavPaths, tempWav)) return null;
            var m4a = Path.Combine(sessionFolder, "audio.m4a");
            if (Encode(tempWav, m4a)) return m4a;
            var wav = Path.Combine(sessionFolder, "audio.wav");
            File.Move(tempWav, wav, overwrite: true);
            return wav;
        }
        finally
        {
            try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
        }
    }

    /// Decodes ordered input audio files (.m4a/.wav/.opus) to 16 kHz mono PCM16 WAVs, concatenates them,
    /// and encodes a single AAC `.m4a` at `outputM4aPath`. Returns false without touching inputs on failure.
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
        var combinedWav = Path.Combine(workDir, $"audio.concat-{nonce}.tmp.wav");
        var tempM4a = Path.Combine(workDir, $"audio.concat-{nonce}.tmp.m4a");
        var partWav = Path.Combine(workDir, $"audio.concat-part-{nonce}.tmp.wav");

        try
        {
            var hasCombined = false;
            foreach (var input in inputs)
            {
                try { if (File.Exists(partWav)) File.Delete(partWav); } catch { }
                if (!DecodeToWav16k(input, partWav)) return false;
                if (!hasCombined)
                {
                    File.Move(partWav, combinedWav, overwrite: true);
                    hasCombined = true;
                }
                else if (!AudioArchive.AppendWavSamples(combinedWav, partWav))
                {
                    return false;
                }
            }
            if (!hasCombined || !File.Exists(combinedWav) || new FileInfo(combinedWav).Length <= 44) return false;
            if (!Encode(combinedWav, tempM4a)) return false;
            if (File.Exists(tempM4a) && new FileInfo(tempM4a).Length > 128)
            {
                File.Move(tempM4a, outputM4aPath, overwrite: true);
                return true;
            }
            return false;
        }
        catch (Exception e)
        {
            Log.Debug($"audio: concat to m4a failed ({e.GetType().Name})");
            return false;
        }
        finally
        {
            try { if (File.Exists(partWav)) File.Delete(partWav); } catch { }
            try { if (File.Exists(combinedWav)) File.Delete(combinedWav); } catch { }
            try { if (File.Exists(tempM4a)) File.Delete(tempM4a); } catch { }
        }
    }

    private static bool DecodeToWav16k(string sourcePath, string targetWavPath)
    {
        try
        {
            var native = MacNative.hy_media_to_wav16k(sourcePath, targetWavPath);
            if (native == 0 && File.Exists(targetWavPath) && new FileInfo(targetWavPath).Length > 44)
                return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }

        try
        {
            var start = new ProcessStartInfo("/usr/bin/afconvert")
            {
                ArgumentList = { "-f", "WAVE", "-d", "LEI16@16000", "-c", "1", sourcePath, targetWavPath },
                UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true,
            };
            using var p = Process.Start(start);
            if (p == null) return false;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 && File.Exists(targetWavPath) && new FileInfo(targetWavPath).Length > 44;
        }
        catch (Exception e)
        {
            Log.Debug($"audio: afconvert decode failed ({e.GetType().Name})");
            return false;
        }
    }

    private static bool Encode(string wav, string m4a)
    {
        try
        {
            var start = new ProcessStartInfo("/usr/bin/afconvert")
            {
                ArgumentList = { "-f", "m4af", "-d", "aac", "-b", "48000", wav, m4a },
                UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true,
            };
            using var p = Process.Start(start)!;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode == 0 && File.Exists(m4a) && new FileInfo(m4a).Length > 128) return true;
            Log.Debug($"audio: afconvert exit {p.ExitCode}, keeping WAV");
        }
        catch (Exception e)
        {
            Log.Debug($"audio: afconvert unavailable ({e.GetType().Name}), keeping WAV");
        }
        try { if (File.Exists(m4a)) File.Delete(m4a); } catch { }
        return false;
    }
}
