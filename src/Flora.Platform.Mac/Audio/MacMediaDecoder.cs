using System.Diagnostics;
using Flora.Localization;

namespace Flora.Audio;

/// Any audio or video file to a temporary 16 kHz mono 16-bit WAV: AVFoundation first (audio and the
/// usual videos: mp4, mov, m4v), then macOS's afconvert, then FFmpeg when installed (mkv, webm, opus…).
public static class MacMediaDecoder
{
    /// What the import's picker offers and a drop accepts.
    public static readonly string[] Kinds = [".wav", ".mp3", ".m4a", ".mp4", ".aac", ".flac", ".aiff", ".aif", ".caf", ".m4v", ".mov", ".mkv", ".webm", ".opus", ".ogg", ".wma", ".wmv", ".avi"];

    /// What macOS reads by itself; the rest needs FFmpeg.
    private static readonly HashSet<string> Apple = [".wav", ".mp3", ".m4a", ".mp4", ".aac", ".flac", ".aiff", ".aif", ".caf", ".m4v", ".mov"];

    /// The decoded WAV (the caller deletes it).
    public static string ToWav16k(string path)
    {
        var wav = Path.Combine(Path.GetTempPath(), $"flora-{Guid.NewGuid():N}.wav");
        try
        {
            int native;
            try { native = MacNative.hy_media_to_wav16k(path, wav); }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { native = 2; }
            if (native == 0 && HasAudio(wav)) return wav;
            if (Run("/usr/bin/afconvert", ["-f", "WAVE", "-d", "LEI16@16000", "-c", "1", path, wav]) && HasAudio(wav)) return wav;
            if (Ffmpeg() is { } ffmpeg && Run(ffmpeg, ["-nostdin", "-v", "error", "-y", "-i", path, "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wav]) && HasAudio(wav)) return wav;
            var apple = Apple.Contains(Path.GetExtension(path).ToLowerInvariant());
            throw new InvalidDataException(!apple && Ffmpeg() == null ? L.T("这种格式需要 FFmpeg 才能读取：在「终端」里运行 brew install ffmpeg 后再试")
                : native == 1 ? L.T("文件没有可识别的音轨")
                : L.T("无法读取这个音频文件：") + Path.GetExtension(path));
        }
        catch
        {
            try { File.Delete(wav); } catch { }
            throw;
        }
    }

    /// Seconds of audio in a WAV this class wrote.
    public static double Seconds(string wav) => Math.Max(0, new FileInfo(wav).Length - 44) / 32000.0;

    private static bool HasAudio(string wav) => File.Exists(wav) && new FileInfo(wav).Length > 44 + 3200;

    /// FFmpeg from Homebrew or MacPorts: an app opened from Finder doesn't get the shell's PATH.
    public static string? Ffmpeg() => Tool("ffmpeg");

    public static string? Tool(string name) => new[] { "/opt/homebrew/bin", "/usr/local/bin", "/opt/local/bin" }
        .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        .Select(dir => Path.Combine(dir, name)).FirstOrDefault(File.Exists);

    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(5);

    private static bool Run(string tool, string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = Process.Start(start);
            if (p == null) return false;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit((int)ProcessTimeout.TotalMilliseconds))
            {
                try { p.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                try { p.WaitForExit(5000); } catch { }
                Log.Debug($"decode: {Path.GetFileName(tool)} timed out after {ProcessTimeout.TotalMinutes:F0} min");
                return false;
            }
            Task.WaitAll([stdout, stderr], 5000);
            return p.ExitCode == 0;
        }
        catch (Exception e)
        {
            Log.Debug($"decode: {Path.GetFileName(tool)} unavailable ({e.GetType().Name})");
            return false;
        }
    }
}
