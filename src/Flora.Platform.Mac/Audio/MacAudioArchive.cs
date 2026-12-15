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
