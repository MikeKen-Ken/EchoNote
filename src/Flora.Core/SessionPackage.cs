using System.IO.Compression;
using System.Text.Json;

namespace Flora;

/// Cross-platform export and import of completed meeting records as `.zip` packages (containing a
/// single `session.json`) or bare `session.json` files.
public static class SessionPackage
{
    private const string EntryName = "session.json";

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
            var entry = archive.GetEntry(EntryName)
                ?? archive.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), EntryName, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                var matches = archive.Entries.Where(e => string.Equals(e.Name, EntryName, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 1) entry = matches[0];
            }
            if (entry == null) throw new InvalidDataException($"Archive does not contain {EntryName}.");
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
        Session? session;
        try
        {
            session = JsonSerializer.Deserialize<Session>(jsonStream, Json.Options);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentNullException or NotSupportedException)
        {
            throw new InvalidDataException("Invalid session JSON.", ex);
        }

        if (session == null || session.EndedAt == null || session.EndedAt < session.StartedAt || session.Lines is not { Count: > 0 } || session.Lines.Any(l => l == null))
            throw new InvalidDataException("Session must contain a completed transcript.");
        return session;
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
