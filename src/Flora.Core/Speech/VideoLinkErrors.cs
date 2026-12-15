using System.Text.RegularExpressions;
using Flora.Localization;

namespace Flora.Speech;

/// What both desktop apps make of yt-dlp's failures when importing a video link.
public static class VideoLinkErrors
{
    /// Some Bilibili proxy exits get 412 while the same public video works directly: try once without the proxy.
    public static bool ShouldRetryDirect(Uri uri, string error) =>
        (uri.Host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase)
         || uri.Host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase)
         || uri.Host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase))
        && Regex.IsMatch(error, @"\b(?:HTTP Error|HTTP|server)\D{0,8}412\b", RegexOptions.IgnoreCase);

    /// A message for the user that never repeats the (possibly private) link.
    public static string FailureMessage(string error)
    {
        var status = Regex.Match(error, @"\bHTTP(?: Error)?\s+(\d{3})\b", RegexOptions.IgnoreCase);
        if (status.Success) return L.F("网站下载请求失败（HTTP {0}），请稍后重试或下载文件后导入", status.Groups[1].Value);
        if (error.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase) || error.Contains("ffprobe", StringComparison.OrdinalIgnoreCase))
            return L.T("音轨转换失败，请检查 FFmpeg 是否安装完整");
        return L.T("视频下载失败，请检查链接或网络");
    }
}
