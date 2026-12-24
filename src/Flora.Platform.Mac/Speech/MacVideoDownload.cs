using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using Flora.Audio;
using Flora.Localization;

namespace Flora.Speech;

/// A video link's audio track by yt-dlp (the Windows VideoDownload): the user's own yt-dlp when
/// installed, else yt-dlp_macos downloaded once into Local/tools and checked against the release's
/// SHA-256 list. The best audio-only stream is kept as it comes (m4a on Bilibili and YouTube), so
/// AVFoundation reads it without FFmpeg; FFmpeg, when there, opens the rest (webm/opus).
public static class MacVideoDownload
{
    public sealed record DownloadedAudio(string Path, string Title);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly SemaphoreSlim InstallGate = new(1);
    private const string Asset = "yt-dlp_macos";

    public static async Task<DownloadedAudio> Download(string url, string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new ArgumentException(L.T("请输入有效的视频链接"));
        var executable = MacMediaDecoder.Tool("yt-dlp") ?? await Install(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        var workDir = Path.Combine(directory, $"dl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        var result = await Run(executable, url, workDir, direct: false, token).ConfigureAwait(false);
        if (result.Code != 0 && VideoLinkErrors.ShouldRetryDirect(uri, result.Error))
            result = await Run(executable, url, workDir, direct: true, token).ConfigureAwait(false);
        var output = Directory.EnumerateFiles(workDir, "media.*").FirstOrDefault(IsMediaOutputFile);
        if (result.Code != 0 || output == null)
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
            Log.Debug($"link: yt-dlp exit {result.Code}");
            throw new InvalidOperationException(VideoLinkErrors.FailureMessage(result.Error));
        }
        var title = uri.Host;
        var first = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (first != null)
            try { title = System.Text.Json.JsonSerializer.Deserialize<string>(first) ?? title; }
            catch (System.Text.Json.JsonException) { }
        return new(output, title);
    }

    internal static bool IsMediaOutputFile(string path)
    {
        var name = Path.GetFileName(path);
        return !name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(".info.json", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(".temp", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(int Code, string Output, string Error)> Run(string executable, string url, string directory, bool direct, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        if (direct)
        {
            start.ArgumentList.Add("--proxy");
            start.ArgumentList.Add("");
        }
        if (MacMediaDecoder.Ffmpeg() is { } ffmpeg)
        {
            start.ArgumentList.Add("--ffmpeg-location");
            start.ArgumentList.Add(ffmpeg);
        }
        foreach (var argument in new[] { "--ignore-config", "--no-playlist", "--no-progress", "--no-warnings", "--quiet",
            "--no-cache-dir", "--encoding", "utf-8", "--format", "bestaudio[ext=m4a]/bestaudio[acodec^=mp4a]/bestaudio/best[ext=mp4]/best",
            "--output", Path.Combine(directory, "media.%(ext)s"), "--print", "after_move:%(title)j", "--", url }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException(L.T("视频下载失败，请检查链接或网络"));
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            using var killWait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await process.WaitForExitAsync(killWait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { Log.Debug("link: yt-dlp did not exit within 5s after kill"); }
            throw;
        }
        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (process.ExitCode, await stdout, await stderr);
    }

    private static async Task<string> Install(CancellationToken token)
    {
        await InstallGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var directory = Path.Combine(Paths.Local, "tools");
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, Asset);
            if (File.Exists(target)) return target;
            const string release = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
            var sums = await Http.GetStringAsync(release + "SHA2-256SUMS", token).ConfigureAwait(false);
            var expected = sums.Split('\n').Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .First(parts => parts.Length == 2 && parts[1].TrimStart('*') == Asset)[0];
            var temporary = target + ".tmp";
            try
            {
                using var response = await Http.GetAsync(release + Asset, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using (var file = File.Create(temporary))
                    await response.Content.CopyToAsync(file, token).ConfigureAwait(false);
                await using (var file = File.OpenRead(temporary))
                {
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
                    if (!hash.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("yt-dlp checksum mismatch");
                }
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                File.Move(temporary, target, true);
                Log.Debug("link: yt-dlp installed");
                return target;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally { InstallGate.Release(); }
    }
}
