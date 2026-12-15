using System.Text;
using Android.Content;
using Flora.Localization;
using FileProvider = AndroidX.Core.Content.FileProvider;

namespace Flora.App.Platform;

/// Writes temporary export artifacts into CacheDir/exports and opens Android's share sheet via FileProvider.
public static class AndroidExportHelper
{
    private const int MaxStemLength = 60;
    private static readonly TimeSpan StaleExportAge = TimeSpan.FromHours(24);
    private static readonly HashSet<char> InvalidChars =
        ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    /// Produces a safe cross-platform filename capped at 60 stem characters with a normalized extension.
    public static string SanitizeFileName(string raw, string extension)
    {
        var stem = SanitizeSegment(raw, replaceInvalidWithUnderscore: true);
        if (stem.Length > MaxStemLength)
        {
            var cut = char.IsHighSurrogate(stem[MaxStemLength - 1]) ? MaxStemLength - 1 : MaxStemLength;
            stem = stem[..cut].Trim(' ', '.', '_');
        }
        if (stem.Length == 0 || stem.All(c => c == '_'))
            stem = "meeting";

        var ext = SanitizeSegment((extension ?? "").Trim().TrimStart('.'), replaceInvalidWithUnderscore: false)
            .Trim('.');
        return ext.Length > 0 ? $"{stem}.{ext}" : stem;
    }

    /// Writes `data` under CacheDir/exports and invokes Android's share chooser with FileProvider URI grants.
    public static void ShareBytes(Context context, string fileName, byte[] data, string mimeType)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(data);

        var cacheDir = context.CacheDir?.AbsolutePath
            ?? throw new InvalidOperationException("Android CacheDir is unavailable.");
        var exportDir = Path.Combine(cacheDir, "exports");

        CleanupStaleExports(exportDir);
        Directory.CreateDirectory(exportDir);

        var ext = Path.GetExtension(fileName ?? "");
        var rawStem = string.IsNullOrEmpty(ext)
            ? (fileName ?? "")
            : Path.GetFileNameWithoutExtension(fileName ?? "");
        var safeFileName = SanitizeFileName(rawStem, ext);
        var path = Path.Combine(exportDir, safeFileName);
        File.WriteAllBytes(path, data);

        ShareFile(context, path, mimeType);
    }

    public static string WriteExport(Context context, string title, string extension, Action<Stream> write)
    {
        var folder = Path.Combine(context.CacheDir!.AbsolutePath, "exports");
        CleanupStaleExports(folder);
        Directory.CreateDirectory(folder);
        var name = SanitizeFileName(title, "") + "-" + Guid.NewGuid().ToString("N")[..8] + "." + extension;
        var path = Path.Combine(folder, name);
        try
        {
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            write(output);
            return path;
        }
        catch
        {
            try { File.Delete(path); } catch { }
            throw;
        }
    }

    public static void ShareFile(Context context, string path, string mimeType)
    {
        var safeFileName = Path.GetFileName(path);
        using var javaFile = new Java.IO.File(path);
        var authority = context.PackageName + ".fileprovider";
        var uri = FileProvider.GetUriForFile(context, authority, javaFile);

        var resolvedMime = string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType;
        var shareIntent = new Intent(Intent.ActionSend);
        shareIntent.SetType(resolvedMime);
        shareIntent.PutExtra(Intent.ExtraStream, uri);
        shareIntent.PutExtra(Intent.ExtraSubject, Path.GetFileNameWithoutExtension(safeFileName));
        shareIntent.AddFlags(ActivityFlags.GrantReadUriPermission);
        shareIntent.ClipData = ClipData.NewUri(context.ContentResolver, safeFileName, uri);

        var chooser = Intent.CreateChooser(shareIntent, L.T("导出"))!;
        chooser.AddFlags(ActivityFlags.GrantReadUriPermission);
        if (context is not Android.App.Activity)
            chooser.AddFlags(ActivityFlags.NewTask);
        context.StartActivity(chooser);
    }

    /// Encodes UTF-8 text and shares it via FileProvider.
    public static void ShareTextFile(Context context, string fileName, string content, string mimeType = "text/plain")
    {
        ArgumentNullException.ThrowIfNull(content);
        ShareBytes(context, fileName, Encoding.UTF8.GetBytes(content), mimeType);
    }

    private static string SanitizeSegment(string? input, bool replaceInvalidWithUnderscore)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var extraInvalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (char.IsControl(ch)) continue;
            if (InvalidChars.Contains(ch) || Array.IndexOf(extraInvalid, ch) >= 0)
            {
                if (replaceInvalidWithUnderscore) sb.Append('_');
                continue;
            }
            sb.Append(ch);
        }
        return sb.ToString().Trim(' ', '.');
    }

    private static void CleanupStaleExports(string exportDir)
    {
        try
        {
            if (!Directory.Exists(exportDir)) return;
            var cutoff = DateTime.UtcNow - StaleExportAge;
            foreach (var file in Directory.EnumerateFiles(exportDir))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch
                {
                    // Best-effort cleanup of stale export artifacts.
                }
            }
        }
        catch
        {
            // Ignore cache cleanup errors so sharing always proceeds.
        }
    }
}
