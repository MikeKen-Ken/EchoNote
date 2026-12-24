using System.IO.Compression;
using System.Text.Json;

namespace Flora;

/// Cross-platform export and import of completed meeting records as `.zip` packages (containing a
/// single `session.json`) or bare `session.json` files.
public static class SessionPackage
{
    private const string EntryName = "session.json";
    internal const int MaxZipEntries = 1024;
    internal const long MaxSessionJsonBytes = 64L * 1024 * 1024;

    /// Exports a session as a `.zip` archive containing a single `session.json` entry.
    public static byte[] ExportZip(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(EntryName, CompressionLevel.Optimal);
            using var entryStream = entry.Open();
            JsonSerializer.Serialize(entryStream, session, Json.Options);
        }
        return ms.ToArray();
    }

    /// Reads and validates a completed session from a `.zip` package stream.
    public static Session ReadZip(Stream zipStream)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        try
        {
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count > MaxZipEntries)
                throw new InvalidDataException($"Archive exceeds maximum entry count of {MaxZipEntries}.");
            var entry = archive.GetEntry(EntryName)
                ?? archive.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), EntryName, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                var matches = archive.Entries.Where(e => string.Equals(e.Name, EntryName, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 1) entry = matches[0];
            }
            if (entry == null) throw new InvalidDataException($"Archive does not contain {EntryName}.");
            if (entry.Length < 0 || entry.Length > MaxSessionJsonBytes)
                throw new InvalidDataException($"Session entry exceeds maximum allowed size of {MaxSessionJsonBytes} bytes.");
            using var entryStream = entry.Open();
            return ReadJson(entryStream);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Invalid or truncated session archive.", ex);
        }
        catch (NotSupportedException ex)
        {
            throw new InvalidDataException("Unsupported session archive stream.", ex);
        }
    }

    /// Reads and validates a completed session from a `session.json` stream.
    public static Session ReadJson(Stream jsonStream)
    {
        ArgumentNullException.ThrowIfNull(jsonStream);
        if (jsonStream.CanSeek && jsonStream.Length - jsonStream.Position > MaxSessionJsonBytes)
            throw new InvalidDataException($"Session JSON exceeds maximum allowed size of {MaxSessionJsonBytes} bytes.");

        Session? session;
        try
        {
            using var bounded = new BoundedReadStream(jsonStream, MaxSessionJsonBytes);
            session = JsonSerializer.Deserialize<Session>(bounded, Json.Options);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentNullException or NotSupportedException)
        {
            throw new InvalidDataException("Invalid session JSON.", ex);
        }

        if (session == null || session.EndedAt == null || session.EndedAt < session.StartedAt || session.Lines is not { Count: > 0 } || session.Lines.Any(l => l == null))
            throw new InvalidDataException("Session must contain a completed transcript.");
        if (session.Snapshots != null && session.Snapshots.Any(s => s == null || !MeetingSnapshot.IsValidFileName(s.FileName)))
            throw new InvalidDataException("Session contains an invalid snapshot filename.");
        return session;
    }

    private sealed class BoundedReadStream(Stream inner, long maxBytes) : Stream
    {
        private long totalRead;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => totalRead; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            var remaining = maxBytes - totalRead;
            var allowed = remaining <= 0 ? 1 : (int)Math.Min(buffer.Length, remaining + 1);
            var n = inner.Read(buffer[..allowed]);
            totalRead += n;
            if (totalRead > maxBytes)
                throw new InvalidDataException($"Session JSON exceeds maximum allowed size of {maxBytes} bytes.");
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return 0;
            var remaining = maxBytes - totalRead;
            var allowed = remaining <= 0 ? 1 : (int)Math.Min(buffer.Length, remaining + 1);
            var n = await inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
            totalRead += n;
            if (totalRead > maxBytes)
                throw new InvalidDataException($"Session JSON exceeds maximum allowed size of {maxBytes} bytes.");
            return n;
        }
    }

    /// Imports a `.zip` package or bare `.json` file into `store` under a newly generated session ID.
    public static string ImportFromStream(SessionStore store, Stream stream, string fileName)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(fileName);

        var ext = Path.GetExtension(fileName);
        var session = ext.ToLowerInvariant() switch
        {
            ".zip" => ReadZip(stream),
            ".json" => ReadJson(stream),
            _ => throw new InvalidDataException($"Unsupported session package format: {ext}"),
        };
        return store.Import(session);
    }
}
