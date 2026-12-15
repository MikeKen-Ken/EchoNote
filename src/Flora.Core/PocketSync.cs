using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Flora;

public sealed record PocketRecording(string Path, Guid Id, DateTime Recorded)
{
    public string? SessionId { get; init; }

    // Meeting audio is referenced in place. It never enters the automatic upload folder.
    public static IEnumerable<PocketRecording> Meetings(SessionStore store)
    {
        foreach (var s in store.All)
        {
            if (!s.HasAudio || s.EndedAt == null || store.LiveId == s.Id || System.IO.Path.GetFileName(s.Id) != s.Id ||
                s.Id is "" or "." or "..") continue;
            var path = System.IO.Path.Combine(store.SessionFolder(s.Id), "audio.wav");
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 44) continue;
            // A resumed meeting has new audio and must not reuse the receipt of its earlier take.
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"meeting:{s.Id}:{info.Length}")));
            yield return new(path, new Guid(hash.AsSpan(0, 16)), s.StartedAt.ToUniversalTime()) { SessionId = s.Id };
        }
    }
}
public sealed record PocketStatus(string Pair, string Hash, bool Received = false, InboxState? State = null,
    string? Revision = null, string? Meeting = null, DateTime Checked = default, bool Missing = false, string[]? Media = null);

// One local receipt per recording. No SessionStore writes: a returned transcript is read-only,
// while personal edits and cloud conflict handling stay with the existing meeting.
public sealed class PocketSync(string folder)
{
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly object gate = new();
    private string Setting => Path.Combine(folder, "automatic.json");
    private sealed record Period(DateTime Start, DateTime End);
    private sealed record Preference(string Pair, DateTime? Since, List<Period> Previous);
    private static string Pair(LanPeer peer) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(peer.Fingerprint + "|" + peer.Token)));
    private static string Sidecar(PocketRecording clip) => clip.SessionId == null ? clip.Path : $"{clip.Path}.{clip.Id:N}";
    private static string Receipt(PocketRecording clip) => Sidecar(clip) + ".echo";
    private static string ResultPath(PocketRecording clip) => Sidecar(clip) + ".result";
    private long changes;
    public long Changes => Interlocked.Read(ref changes);

    private static T? Read<T>(string file) where T : class
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(file)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void Save<T>(string path, T value)
    {
        string tmp = path + ".tmp";
        using (var file = File.Create(tmp))
        {
            JsonSerializer.Serialize(file, value);
            file.Flush(true);
        }
        File.Move(tmp, path, true);
        Interlocked.Increment(ref changes);
    }

    public bool Enabled(LanPeer peer) =>
        Read<Preference>(Setting) is { Since: not null } pref && pref.Pair == Pair(peer);

    public void SetAutomatic(LanPeer peer, bool enabled)
    {
        lock (gate)
        {
            var pref = Read<Preference>(Setting);
            var pair = Pair(peer);
            if (pref?.Pair != pair) pref = new(pair, null, []);
            if (enabled && pref.Since == null)
            {
                Directory.CreateDirectory(folder);
                Save(Setting, pref with { Since = DateTime.UtcNow });
            }
            else if (!enabled && pref.Since is { } since)
            {
                pref.Previous.Add(new(since, DateTime.UtcNow));
                Save(Setting, pref with { Since = null });
            }
        }
    }

    public PocketRecording[] Files()
    {
        if (!Directory.Exists(folder)) return [];
        var clips = new List<PocketRecording>();
        foreach (var path in Directory.EnumerateFiles(folder, "*.wav"))
        {
            var fields = Path.GetFileNameWithoutExtension(path).Split('-');
            if (fields.Length != 2 || !long.TryParse(fields[0], out long ticks) || ticks < 0 ||
                ticks > DateTime.MaxValue.Ticks || !Guid.TryParseExact(fields[1], "N", out var id)) continue;
            clips.Add(new(path, id, new DateTime(ticks, DateTimeKind.Utc)));
        }
        return clips.OrderByDescending(c => c.Recorded).ToArray();
    }

    // Resolve the original recording again after returning from the system document picker.
    public async Task ExportWavAsync(Guid id, Stream destination, CancellationToken token = default, SessionStore? meetings = null)
    {
        token.ThrowIfCancellationRequested();
        var clip = Files().SingleOrDefault(c => c.Id == id)
            ?? (meetings == null ? null : PocketRecording.Meetings(meetings).SingleOrDefault(c => c.Id == id))
            ?? throw new FileNotFoundException();
        using var source = File.OpenRead(clip.Path);
        await source.CopyToAsync(destination, token).ConfigureAwait(false);
        await destination.FlushAsync(token).ConfigureAwait(false);
    }

    public PocketStatus? Status(PocketRecording clip, LanPeer peer)
    {
        var receipt = Read<PocketStatus>(Receipt(clip));
        return receipt?.Pair == Pair(peer) ? receipt : null;
    }

    public LanResult? Result(PocketRecording clip, LanPeer peer)
    {
        lock (gate)
        {
            var status = Status(clip, peer);
            if (status?.State != InboxState.Complete || status.Revision == null) return null;
            var result = Read<LanResult>(ResultPath(clip));
            return result?.Recording == clip.Id && result.Meeting == status.Meeting &&
                Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(result))) == status.Revision ? result : null;
        }
    }

    // This timestamp check only applies to new files. Already pending uploads survive a pause.
    public bool Eligible(PocketRecording clip, LanPeer peer)
    {
        var pref = Read<Preference>(Setting);
        if (clip.SessionId != null || pref?.Since == null || pref.Pair != Pair(peer) || File.Exists(clip.Path + ".interrupted")) return false;
        return clip.Recorded >= pref.Since || pref.Previous.Any(p => clip.Recorded >= p.Start && clip.Recorded < p.End);
    }

    public async Task RunAsync(LanPeer peer, CancellationToken token, bool refreshCompleted = false)
    {
        if (!Enabled(peer) || !await serial.WaitAsync(0, token).ConfigureAwait(false)) return;
        try
        {
            var files = Files().Where(f => Eligible(f, peer))
                .Select(c => (Clip: c, Status: Status(c, peer)))
                .OrderBy(p => p.Status?.Received == true).ThenBy(p => p.Status?.Checked).ThenBy(p => p.Clip.Recorded);
            foreach (var (clip, status) in files)
            {
                token.ThrowIfCancellationRequested();
                if (!Enabled(peer)) break;
                if (!refreshCompleted && status is { State: InboxState.Complete } &&
                    !PocketMedia.List(PocketMedia.Folder(clip.Path)).Any(m => status.Media?.Contains(m.Name) != true) &&
                    DateTime.UtcNow - status.Checked < TimeSpan.FromHours(1)) continue;
                if (status?.Missing == true) continue;
                try
                {
                    await SyncOne(clip, peer, status?.Received != true, true, null, token).ConfigureAwait(false);
                }
                catch (FileNotFoundException) { }
                catch (EndOfStreamException) { }
                catch (InvalidDataException) { }
            }
        }
        finally { serial.Release(); }
    }

    public async Task ManualAsync(PocketRecording clip, LanPeer peer, bool send, IProgress<double>? progress, CancellationToken token)
    {
        if (!await serial.WaitAsync(0, token).ConfigureAwait(false)) throw new InvalidOperationException();
        try { await SyncOne(clip, peer, send, false, progress, token).ConfigureAwait(false); }
        finally { serial.Release(); }
    }

    private async Task SyncOne(PocketRecording clip, LanPeer peer, bool send, bool automatic, IProgress<double>? progress, CancellationToken ct)
    {
        void Check()
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(clip.Path)) throw new FileNotFoundException();
            if (automatic && !Enabled(peer)) throw new OperationCanceledException();
        }
        Check();
        var status = Status(clip, peer);
        if (status == null)
        {
            await using var audio = File.OpenRead(clip.Path);
            if (audio.Length is <= 44 or > RecordingInbox.Limit) throw new InvalidDataException();
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(audio, ct).ConfigureAwait(false));
            status = new PocketStatus(Pair(peer), hash, !send);
            lock (gate) { Check(); Save(Receipt(clip), status); }
        }
        // A background upload can finish after the button was rendered but before we acquired serial.
        if (send && (!status.Received || status.Missing))
        {
            Check();
            await peer.SendAsync(clip.Path, clip.Id, clip.Recorded, progress, ct).ConfigureAwait(false);
            status = status with { Received = true, Missing = false, Media = [] };
            lock (gate) { Check(); Save(Receipt(clip), status); }
        }
        Check();
        string? revision = status.State == InboxState.Complete && Result(clip, peer) == null ? null : status.Revision;
        var reply = await peer.FetchAsync(clip.Id, status.Hash, revision, ct).ConfigureAwait(false);
        lock (gate)
        {
            Check();
            if (reply.Result is { } result)
            {
                if (result.State == InboxState.Complete) Save(ResultPath(clip), result);
                status = status with { Meeting = result.Meeting, State = result.State, Revision = reply.Revision,
                    Missing = result.State == null };
            }
            if (reply.Result != null || status.State == InboxState.Complete)
                Save(Receipt(clip), status with { Checked = DateTime.UtcNow });
        }
        if (clip.SessionId == null && status.Received && !status.Missing && (send || status.Meeting != null))
        {
            foreach (var entry in PocketMedia.List(PocketMedia.Folder(clip.Path)))
            {
                if (status.Media?.Contains(entry.Name) == true) continue;
                Check();
                await peer.SendMediaAsync(clip, status.Hash, entry, ct).ConfigureAwait(false);
                status = status with { Media = [.. status.Media ?? [], entry.Name] };
                lock (gate) { Check(); Save(Receipt(clip), status); }
            }
        }
    }

    public async Task DeleteAsync(PocketRecording clip)
    {
        if (clip.SessionId != null) throw new InvalidOperationException();
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (gate)
            {
                var mediaFolder = PocketMedia.Folder(clip.Path);
                if (Directory.Exists(mediaFolder)) Directory.Delete(mediaFolder, true);
                foreach (var suffix in new[] { ".sent", ".interrupted", ".result", ".result.tmp", ".echo", ".echo.tmp", "" })
                    File.Delete(clip.Path + suffix);
                Interlocked.Increment(ref changes);
            }
        }
        finally { serial.Release(); }
    }
}
