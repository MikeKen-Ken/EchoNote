using System.Text;
using System.Text.RegularExpressions;

namespace Flora;

// Only app-generated names cross the pairing boundary. Media stays separate from the transcript and AI.
public sealed record PocketMedia(string Path, int Second, string Kind)
{
    public const long Limit = 128L * 1024 * 1024;
    public const int MaxItems = 40;
    public string Name => System.IO.Path.GetFileName(Path);
    public string Time => $"{Second / 3600:00}:{Second / 60 % 60:00}:{Second % 60:00}";
    public static string Folder(string wav) => wav + ".media";

    public static PocketMedia Parse(string folder, string name)
    {
        if (name is not { Length: <= 50 } || !Regex.IsMatch(name, @"\A[0-9]{5,10}-[0-9a-f]{32}\.(jpg|mp4|txt)\z") ||
            !int.TryParse(name[..name.IndexOf('-')], out int second)) throw new InvalidDataException();
        return new(System.IO.Path.Combine(folder, name), second, name[^3..]);
    }

    public static PocketMedia[] List(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder).Where(p => !p.EndsWith(".tmp", StringComparison.Ordinal))
            .Select(p => Parse(folder, System.IO.Path.GetFileName(p)))
            .OrderBy(m => m.Second).ThenBy(m => m.Name, StringComparer.Ordinal).ToArray();
    }

    public static async Task<PocketMedia> AddAsync(string folder, int seconds, string kind, Stream input,
        CancellationToken ct = default)
    {
        var media = Parse(folder, $"{seconds:D5}-{Guid.NewGuid():N}.{kind}");
        Directory.CreateDirectory(folder);
        string temp = media.Path + ".tmp";
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536];
                int n;
                while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    if (file.Length + n > Limit) throw new InvalidDataException();
                    await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                }
                file.Flush(true);
                Check(file, kind);
            }
            ct.ThrowIfCancellationRequested();
            Publish(temp, media);
            return media;
        }
        finally { File.Delete(temp); }
    }

    internal static void Check(Stream file, string kind)
    {
        if (file.Length is <= 0 or > Limit) throw new InvalidDataException();
        file.Position = 0;
        Span<byte> header = stackalloc byte[12];
        file.ReadExactly(header[..(int)Math.Min(file.Length, header.Length)]);
        if (kind == "jpg" && file.Length >= 4 && header[0] == 255 && header[1] == 216 && header[2] == 255) return;
        if (kind == "mp4" && file.Length >= 12 && header[4..8].SequenceEqual("ftyp"u8) &&
            (header[8..11].SequenceEqual("iso"u8) || header[8..11].SequenceEqual("mp4"u8) ||
             header[8..].SequenceEqual("avc1"u8) || header[8..].SequenceEqual("M4V "u8))) return;
        if (kind == "txt" && file.Length <= 8192)
        {
            file.Position = 0;
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            string text = new UTF8Encoding(false, true).GetString(bytes);
            if (!string.IsNullOrWhiteSpace(text) && !text.Contains('\0')) return;
        }
        throw new InvalidDataException();
    }

    internal static void Publish(string staged, PocketMedia dest)
    {
        var dir = System.IO.Path.GetDirectoryName(dest.Path)!;
        Directory.CreateDirectory(dir);
        var list = List(dir);
        if ((!File.Exists(dest.Path) && list.Length >= MaxItems) ||
            list.Where(m => m.Path != dest.Path).Sum(m => new FileInfo(m.Path).Length) + new FileInfo(staged).Length > 4 * Limit)
            throw new InvalidDataException();
        File.Move(staged, dest.Path, true);
    }
}

public sealed partial class RecordingInbox
{
    private string PendingMedia(string id) => Path.Combine(root, id + ".media");
    private string PublishedMedia(string id) => Path.Combine(meetingFolder!(id), "pocket-media");
    public event Action<string>? MediaReceived;

    internal void AcceptMedia(LanPeer.Request req, string staged)
    {
        string id;
        lock (gate)
        {
            var item = FindPhoneRecording(req.Id, req.Hash, req.Token) ?? throw new InvalidDataException();
            id = item.Id;
            bool ready = item.State == InboxState.Complete && meetingFolder != null;
            if (ready && meetingExists?.Invoke(id) == false) throw new InvalidDataException();
            var target = PocketMedia.Parse(ready ? PublishedMedia(id) : PendingMedia(id), req.Media!.Name);
            PocketMedia.Publish(staged, target);
        }
        MediaReceived?.Invoke(id);
    }

    private void PublishMedia(string id)
    {
        if (meetingFolder == null || !Directory.Exists(PendingMedia(id))) return;
        foreach (var entry in PocketMedia.List(PendingMedia(id)))
            PocketMedia.Publish(entry.Path, PocketMedia.Parse(PublishedMedia(id), entry.Name));
        Directory.Delete(PendingMedia(id));
    }
}
