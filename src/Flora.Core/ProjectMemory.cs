using System.Text.Json;

namespace Flora;

public enum MemoryKind { Requirement, Decision, Preference, Constraint }

public sealed record ProjectNote(string Id, string GroupId, MemoryKind Kind, string Text, string Source, DateTime UpdatedUtc)
{
    public string Customer { get; init; } = "";
}

/// Local copies explicitly saved by the user. Never include this file in meeting sync.
public sealed class ProjectMemory(string profile)
{
    private static readonly object Gate = new();
    private readonly string file = Path.Combine(profile, "project-memory.json");
    public static event Action? Changed;

    public ProjectNote[] Read(string groupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        lock (Gate) return Load().Where(n => n.GroupId == groupId).OrderByDescending(n => n.UpdatedUtc).ToArray();
    }

    public string[] GroupIds()
    {
        lock (Gate) return Load().Select(n => n.GroupId).Distinct().ToArray();
    }

    private static bool Valid(ProjectNote n) =>
        n != null && Guid.TryParseExact(n.Id, "N", out _) && !string.IsNullOrWhiteSpace(n.GroupId) &&
        Enum.IsDefined(n.Kind) && n.Text is { Length: > 0 and <= 400 } && !string.IsNullOrWhiteSpace(n.Text) &&
        n.Source is { Length: <= 180 } && n.Customer is { Length: <= 80 } &&
        n.UpdatedUtc.Kind == DateTimeKind.Utc && n.UpdatedUtc < DateTime.MaxValue;

    private ProjectNote[] Load()
    {
        ProjectNote[]? rows;
        try { rows = JsonSerializer.Deserialize<ProjectNote[]>(File.ReadAllBytes(file)); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (JsonException ex) { throw new InvalidDataException("Invalid project memory file.", ex); }
        if (rows == null || rows.Any(n => !Valid(n)) || rows.DistinctBy(n => n.Id).Count() != rows.Length)
            throw new InvalidDataException();
        return rows;
    }

    public ProjectNote Save(string groupId, MemoryKind kind, string text, string source, ProjectNote? original = null,
        string? customer = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentNullException.ThrowIfNull(source);
        if (original != null && original.GroupId != groupId) throw new InvalidOperationException();
        var note = new ProjectNote(original?.Id ?? Guid.NewGuid().ToString("N"), groupId, kind,
            text.Trim(), source.Trim(), original?.UpdatedUtc ?? DateTime.UtcNow)
            { Customer = (customer ?? original?.Customer ?? "").Trim() };
        if (!Valid(note)) throw new ArgumentException();
        return Mutate(original, note)!;
    }

    public void Remove(ProjectNote note)
    {
        ArgumentNullException.ThrowIfNull(note);
        Mutate(note, null);
    }

    private static readonly int[] LockBackoffMs = [10, 20, 30, 40, 50, 60, 70, 70, 75, 75];

    private static FileStream AcquireLockWithRetry(string lockPath)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (attempt < LockBackoffMs.Length)
            {
                Thread.Sleep(LockBackoffMs[attempt]);
            }
        }
    }

    private ProjectNote? Mutate(ProjectNote? original, ProjectNote? next)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(profile);
            // Serialize read-compare-replace between processes sharing a profile with bounded backoff retry.
            using var lease = AcquireLockWithRetry(file + ".lock");
            var rows = Load().ToList();
            if (original != null)
            {
                if (!rows.Remove(original)) throw new InvalidOperationException("Stale project note.");
                if (original == next) return original;
                if (next != null)
                {
                    var now = DateTime.UtcNow;
                    next = next with { UpdatedUtc = now > original.UpdatedUtc ? now : original.UpdatedUtc.AddTicks(1) };
                    if (!Valid(next)) throw new InvalidDataException();
                }
            }
            if (next != null)
            {
                var duplicate = rows.Find(n => n.GroupId == next.GroupId && n.Kind == next.Kind &&
                    n.Customer == next.Customer && n.Text == next.Text && n.Source == next.Source);
                if (duplicate != null)
                {
                    if (original == null) return duplicate;
                    throw new InvalidOperationException("Duplicate project note.");
                }
                rows.Add(next);
            }
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 16384))
                {
                    JsonSerializer.Serialize(fs, rows);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(temp, file, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        // A closing window must not prevent other consumers from revoking a stale context.
        foreach (Action subscriber in Changed?.GetInvocationList() ?? [])
            try { subscriber(); } catch (Exception) { Log.Debug("project memory: refresh failed"); }
        return next;
    }
}
