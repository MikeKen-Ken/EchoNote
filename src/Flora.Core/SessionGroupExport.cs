using System.Globalization;
using System.Text;

namespace Flora;

public sealed partial class SessionStore
{
    public string? GroupExportFolder(string groupId)
    {
        lock (gate) return organization.ExportFolders?.GetValueOrDefault(groupId);
    }

    public void SetGroupExportFolder(string groupId, string? folder) => ChangeOrganization(next =>
    {
        RequireGroup(next, groupId);
        if (folder == null) next.ExportFolders?.Remove(groupId);
        else (next.ExportFolders ??= [])[groupId] = Path.GetFullPath(folder);
    });
}

public static class SessionGroupExport
{
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*").Distinct().ToArray();

    public static string FileName(Session session)
    {
        var title = (session.Renamed ?? !session.Title.StartsWith("会议 "))
            ? session.Title : session.Notes?.Title ?? session.Title;
        var cleaned = string.Concat(title.Select(c => char.IsControl(c) || InvalidNameChars.Contains(c) ? '_' : c)).Trim().TrimEnd('.', ' ');
        if (cleaned.Length > 100)
            cleaned = cleaned[..(char.IsHighSurrogate(cleaned[99]) ? 99 : 100)].TrimEnd('.', ' ');
        return $"{DatePrefix(session)}{(cleaned.Length == 0 ? "会议" : cleaned)}.md";
    }

    private static string DatePrefix(Session session) =>
        session.StartedAt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " ";

    /// Export ownership is tracked in the local meeting folder, and the marker protects files
    /// users have put in place of a previously exported file. Neither is part of session.json.
    public static bool TryWrite(Session session, string meetingFolder, string folder, SpeakerDisplayMode speakerDisplay)
    {
        try
        {
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException();
            var indexPath = Path.Combine(meetingFolder, "group-export-paths.json");
            var exports = File.Exists(indexPath)
                ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(indexPath)) ?? []
                : [];
            var key = OperatingSystem.IsWindows() ? folder.ToUpperInvariant() : folder;
            var marker = $"<!-- Flora meeting {Convert.ToBase64String(Encoding.UTF8.GetBytes(session.Id))} -->";
            var oldName = exports.GetValueOrDefault(key);
            var oldPath = oldName != null && Path.GetFileName(oldName) == oldName && oldName.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(folder, oldName) : null;
            if (oldPath != null && !Owns(oldPath, marker)) oldPath = null;

            var name = FileName(session);
            var stem = Path.GetFileNameWithoutExtension(name);
            string target;
            if (oldPath != null && (oldName == name || IsNumberedName(oldName!, stem)))
                target = oldPath;
            else
            {
                target = Path.Combine(folder, name);
                for (var n = 2; File.Exists(target) || Directory.Exists(target); n++)
                    target = Path.Combine(folder, $"{stem} ({n}).md");
            }

            var markdown = marker + Environment.NewLine + Environment.NewLine + TranscriptExport.Markdown(session, speakerDisplay);
            // Rename in place first. A failure to write leaves the previous export intact.
            if (oldPath != null && oldPath != target)
            {
                File.Move(oldPath, target);
                try { SaveIndex(); }
                catch { File.Move(target, oldPath); throw; }
            }
            else if (oldPath == null) SaveIndex();
            AtomicWrite(target, markdown, replace: oldPath != null);
            return true;

            void SaveIndex()
            {
                exports[key] = Path.GetFileName(target);
                AtomicWrite(indexPath, System.Text.Json.JsonSerializer.Serialize(exports), replace: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Text.Json.JsonException or System.Security.SecurityException)
        {
            Log.Debug($"group export: {e.GetType().Name}");
            return false;
        }
    }

    private static bool IsNumberedName(string name, string stem)
    {
        var prefix = stem + " (";
        return name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(").md", StringComparison.Ordinal) &&
            name.Length > prefix.Length + 4 && int.TryParse(name.AsSpan(prefix.Length, name.Length - prefix.Length - 4), out var n) && n >= 2;
    }

    private static bool Owns(string path, string marker)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
        using var reader = File.OpenText(path);
        var first = new char[marker.Length];
        return reader.ReadBlock(first, 0, first.Length) == first.Length && first.AsSpan().SequenceEqual(marker) && reader.Peek() is '\r' or '\n';
    }

    private static void AtomicWrite(string path, string text, bool replace)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".flora-{Guid.NewGuid():N}.tmp");
        using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (var writer = new StreamWriter(stream)) writer.Write(text);
            File.Move(temporary, path, overwrite: replace);
        }
        finally
        {
            stream.Dispose();
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
