namespace Flora;

// Never persist a source path or hand it to a shell. Resolve only when the user opens a preview.
public sealed class WeChatMedia
{
    private readonly string root;
    private readonly string[] parts;
    private WeChatMedia(string folder, string[] segments) { root = folder; parts = segments; }

    internal static WeChatMedia? Create(string root, string kind, string relative)
    {
        if (kind is not ("image" or "video") || relative.Length is 0 or > 512 ||
            relative.Contains(':') || relative.Any(char.IsControl) || root.StartsWith(@"\\") || root.StartsWith("//")) return null;
        var parts = relative.Replace('\\', '/').Split('/');
        if (parts.Length > 12 || parts.Any(s => s is "" or "." or ".." || s.EndsWith('.') || s.Trim() != s ||
            s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return null;
        var ext = Path.GetExtension(parts[^1]).ToLowerInvariant();
        if (kind == "image" ? ext is not (".jpg" or ".jpeg" or ".png" or ".webp") : ext != ".mp4") return null;
        return new(root, parts);
    }

    public string Resolve()
    {
        var path = root;
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        foreach (var part in parts)
        {
            path = Path.Combine(path, part);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        }
        if (new FileInfo(path).Length is <= 0 or > PocketMedia.Limit) throw new InvalidDataException();
        return path;
    }

    public static IEnumerable<WeChatMessage> Nearby(WeChatMessage voice, IEnumerable<WeChatMessage> rows)
    {
        if (!voice.Transcribed || voice.Sender.Length == 0 || voice.ConversationId.Length == 0 ||
            voice.Time.Length < 16 || WeChatCoverage.Parse(voice.Time) is not { } time) return [];
        return rows.Where(row => row.Attachment != null &&
            (row.SenderId.Length != 0 && voice.SenderId.Length != 0 ? row.SenderId == voice.SenderId : row.Sender == voice.Sender) &&
            row.ConversationId == voice.ConversationId && row.Time.Length >= 16 &&
            WeChatCoverage.Parse(row.Time) is { } at && Math.Abs((at - time).TotalSeconds) <= 120)
            .OrderBy(row => Math.Abs((WeChatCoverage.Parse(row.Time)!.Value - time).TotalSeconds));
    }
}
