using System.Text.Json;

namespace Flora;

public sealed partial class SessionStore
{
    public string Import(Session session) => Import(session, Guid.NewGuid(), null);

    public string Import(Session session, Guid receipt, Action<string>? prepareAudio)
    {
        if (session.EndedAt == null || session.EndedAt < session.StartedAt || session.Lines.Count == 0)
            throw new ArgumentException("A completed transcript is required", nameof(session));
        // Copy before publishing so the decoder cannot keep changing the saved record.
        var copy = JsonSerializer.Deserialize<Session>(JsonSerializer.Serialize(session, Json.Options), Json.Options)!;
        MeetingSnapshot.Sanitize(copy);
        copy.Id = receipt.ToString("N");
        var folder = Folder(copy.Id);
        var file = Path.Combine(folder, "session.json");
        if (File.Exists(file) && Get(copy.Id) != null) return copy.Id;
        // Prepare in a private sibling. A competing import can never lose its existing folder.
        var staging = folder + ".pending-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            prepareAudio?.Invoke(staging);
            file = Path.Combine(staging, "session.json");
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(copy, Json.Options));
            File.Move(file + ".tmp", file);
            Directory.Move(staging, folder);
        }
        catch
        {
            try { Directory.Delete(staging, true); } catch { }
            throw;
        }
        lock (gate)
        {
            sessions.Add(copy);
            sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
        }
        Changed?.Invoke();
        return copy.Id;
    }
}
