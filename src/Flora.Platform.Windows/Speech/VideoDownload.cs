using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using Flora.Localization;

namespace Flora.Speech;

public static class VideoDownload
{
    public sealed record DownloadedAudio(string Path, string Title);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly SemaphoreSlim InstallGate = new(1);

    public static async Task<DownloadedAudio> Download(string url, string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new ArgumentException(L.T("请输入有效的视频链接"));
        if (Find("ffmpeg.exe") == null)
            throw new InvalidOperationException(L.T("请先安装 FFmpeg 并将其加入 PATH，再导入视频链接"));
        var executable = Find("yt-dlp.exe") ?? await Install(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        var result = await Run(executable, url, directory, direct: false, token).ConfigureAwait(false);
        if (result.Code != 0 && ShouldRetryDirect(uri, result.Error))
            result = await Run(executable, url, directory, direct: true, token).ConfigureAwait(false);
        var output = Path.Combine(directory, "media.wav");
        if (result.Code != 0 || !File.Exists(output))
            throw new InvalidOperationException(FailureMessage(result.Error));
        var title = uri.Host;
        try { title = System.Text.Json.JsonSerializer.Deserialize<string>(result.Output.Trim()) ?? title; }
        catch (System.Text.Json.JsonException) { }
        return new(output, title);
    }

    internal static bool ShouldRetryDirect(Uri uri, string error) => VideoLinkErrors.ShouldRetryDirect(uri, error);

    internal static string FailureMessage(string error) => VideoLinkErrors.FailureMessage(error);

    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(12);

    private static async Task<(int Code, string Output, string Error)> Run(string executable, string url, string directory, bool direct, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        if (direct)
        {
            // Some Bilibili proxy exits receive 412 while the same public video works directly.
            start.ArgumentList.Add("--proxy");
            start.ArgumentList.Add("");
        }
        foreach (var argument in new[] { "--ignore-config", "--no-playlist", "--no-progress", "--no-warnings", "--quiet",
            "--no-cache-dir", "--encoding", "utf-8", "--format", "bestaudio/best", "--extract-audio", "--audio-format", "wav",
            "--output", Path.Combine(directory, "media.%(ext)s"), "--print", "after_move:%(title)j", "--", url }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException(L.T("视频下载失败，请检查链接或网络"));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(DownloadTimeout);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { }
            using var killWait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await process.WaitForExitAsync(killWait.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or ObjectDisposedException) { }
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException(L.T("视频下载超时，请稍后重试"));
        }
        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (process.ExitCode, await stdout, await stderr);
    }

    private static string ToolsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Flora", "tools");

    private static string? Find(string name) =>
        FindInPath(name, Environment.GetEnvironmentVariable("PATH"), ToolsDirectory);

    internal static string? FindInPath(string name, string? pathEnv, string? toolsDir = null)
    {
        if (!string.IsNullOrWhiteSpace(toolsDir) && Path.IsPathFullyQualified(toolsDir))
        {
            var toolPath = Path.Combine(toolsDir, name);
            if (File.Exists(toolPath)) return toolPath;
        }

        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        foreach (var rawEntry in pathEnv.Split(Path.PathSeparator))
        {
            var entry = rawEntry.Trim().Trim('"').Trim();
            if (string.IsNullOrWhiteSpace(entry) || !Path.IsPathFullyQualified(entry))
                continue;
            var candidate = Path.Combine(entry, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    internal static string? ParseSha256Sum(string? sums, string fileName)
    {
        if (string.IsNullOrWhiteSpace(sums) || string.IsNullOrWhiteSpace(fileName)) return null;
        var match = sums
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(parts => parts.Length == 2
                && parts[1].TrimStart('*').Equals(fileName, StringComparison.Ordinal));
        if (match == null) return null;
        var hex = match[0];
        if (hex.Length != 64 || !hex.All(Uri.IsHexDigit)) return null;
        return hex;
    }

    private static async Task<string> Install(CancellationToken token)
    {
        await InstallGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var directory = ToolsDirectory;
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, "yt-dlp.exe");
            if (File.Exists(target)) return target;
            const string release = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
            var sums = await Http.GetStringAsync(release + "SHA2-256SUMS", token).ConfigureAwait(false);
            var expected = ParseSha256Sum(sums, "yt-dlp.exe")
                ?? throw new InvalidDataException("Invalid or missing yt-dlp SHA-256 checksum");
            var temporary = target + ".tmp";
            try
            {
                using var response = await Http.GetAsync(release + "yt-dlp.exe", HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using (var file = File.Create(temporary))
                    await response.Content.CopyToAsync(file, token).ConfigureAwait(false);
                await using (var file = File.OpenRead(temporary))
                {
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
                    if (!hash.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("yt-dlp checksum mismatch");
                }
                File.Move(temporary, target, true);
                return target;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally { InstallGate.Release(); }
    }
}
