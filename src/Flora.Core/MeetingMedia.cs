using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Flora;

// Keep scratchpad text editable and readable by clients that predate timed notes.
public static partial class TimedNote
{
    [GeneratedRegex(@"^\[(\d{2}:[0-5]\d|\d{1,5}:[0-5]\d:[0-5]\d)\] ", RegexOptions.Multiline)]
    private static partial Regex Stamp();

    public static IEnumerable<(int Index, int Length, double Seconds)> Positions(string text)
    {
        foreach (Match m in Stamp().Matches(text))
            yield return (m.Index, m.Length - 1, TranscriptInsert.ParseTimestamp(m.Groups[1].Value, 0));
    }

    internal static string Shift(string text, double offset) => Stamp().Replace(text, m =>
        $"[{TranscriptExport.Clock(offset + TranscriptInsert.ParseTimestamp(m.Groups[1].Value, 0))}] ");
}

public sealed partial class SessionStore
{
    public PocketMedia[] Videos(string id) => Get(id) == null ? [] :
        PocketMedia.List(Path.Combine(Folder(id), "pocket-media")).Where(x => x.Kind == "mp4").ToArray();

    public async Task AddVideoAsync(string id, double seconds, Stream source)
    {
        if (Get(id) == null) throw new InvalidOperationException();
        // Stage outside the meeting. A delayed camera result must never recreate a deleted session.
        var stage = Directory.CreateTempSubdirectory("echonote-video-");
        PocketMedia? video = null;
        try
        {
            video = await PocketMedia.AddAsync(stage.FullName, checked((int)seconds), "mp4", source).ConfigureAwait(false);
            lock (saveGate)
            lock (gate)
            {
                if (Get(id) == null) throw new InvalidOperationException();
                PocketMedia.Publish(video.Path, PocketMedia.Parse(Path.Combine(Folder(id), "pocket-media"), video.Name));
            }
            Changed?.Invoke();
        }
        finally
        {
            if (video != null) File.Delete(video.Path);
            stage.Delete();
        }
    }
}

public static partial class TranscriptExport
{
    // Session metadata may have been imported. Only read single, ordinary image filenames.
    private static string PhotoPath(string folder, string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 128 ||
            !Regex.IsMatch(name, @"\A[a-zA-Z0-9_-]+\.(?:jpe?g|png)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidDataException();
        var path = Path.Combine(folder, "snapshots", name);
        return path;
    }

    // Reference definitions keep base64 out of the readable body. Stream rather than assembling
    // all photos or videos into a single in-memory byte array on mobile.
    public static void WriteMarkdown(Stream output, Session s, string folder, SpeakerDisplayMode display, PocketMedia[] videos, bool bundle)
    {
        if (!bundle && videos.Length != 0) throw new InvalidOperationException("Videos require a Markdown bundle.");
        using var archive = bundle ? new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true) : null;
        var photos = (s.Snapshots ?? []).Select(x => x.FileName).Distinct()
            .Where(name => new FileInfo(PhotoPath(folder, name)) is { Exists: true, Length: > 0 })
            .ToHashSet(StringComparer.Ordinal);
        using (var document = archive?.CreateEntry("meeting.md").Open())
        using (var writer = new StreamWriter(document ?? output, new UTF8Encoding(false), leaveOpen: true))
        {
            writer.Write(Markdown(s, display, !bundle, videos, photos));
            if (!bundle)
            {
                var buffer = new byte[3 * 16384];
                foreach (var name in photos)
                {
                    using var image = File.OpenRead(PhotoPath(folder, name));
                    var type = name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "png" : "jpeg";
                    writer.Write($"\n[photo-{name}]: data:image/{type};base64,");
                    int count;
                    while ((count = image.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)) > 0)
                        writer.Write(Convert.ToBase64String(buffer, 0, count));
                    writer.WriteLine();
                }
            }
        }
        if (archive == null) return;
        void Add(string path, string entry)
        {
            using var file = File.OpenRead(path);
            using var dest = archive.CreateEntry(entry, CompressionLevel.NoCompression).Open();
            file.CopyTo(dest);
        }
        foreach (var name in photos) Add(PhotoPath(folder, name), $"snapshots/{name}");
        foreach (var video in videos)
        {
            var local = PocketMedia.Parse(Path.Combine(folder, "pocket-media"), video.Name);
            if (local.Kind != "mp4") throw new InvalidDataException();
            Add(local.Path, $"pocket-media/{local.Name}");
        }
    }
}
