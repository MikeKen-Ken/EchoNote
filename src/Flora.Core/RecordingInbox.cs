using System.Security.Cryptography;
using System.Text.Json;

namespace Flora;

public enum InboxState { Queued, Working, Waiting, Cancelled, Failed, Complete }
public sealed record InboxItem(string Id, string Hash, string Title, string Extension, DateTime Recorded,
    InboxState State = InboxState.Queued, string? Message = null, DateTime RetryAfter = default, string? PairId = null);
public sealed record InboxStateFile(string? Folder, bool Paused, Dictionary<string, string> Seen,
    List<InboxItem> Items, Dictionary<Guid, string> PhoneIds, Dictionary<Guid, string>? Owners = null);

// Every producer hands us a closed file. Publish an immutable private copy before acknowledging it.
// Readers only see a new queue state after the atomic rename succeeds.
public sealed partial class RecordingInbox
{
    private readonly object gate = new();
    private readonly string root, journal;
    private InboxStateFile state;
    private int watchVersion;
    private readonly Func<string, bool>? meetingExists;
    private readonly Dictionary<string, string> settling = new(StringComparer.OrdinalIgnoreCase);
    public const long Limit = 2L * 1024 * 1024 * 1024;
    public const string Formats = "*.wav;*.m4a;*.mp3;*.mp4;*.aac;*.wma;*.flac;*.mov;*.ogg;*.opus;*.amr";
    private static readonly HashSet<string> Extensions = new(Formats.Split(';').Select(f => f[1..]), StringComparer.OrdinalIgnoreCase);
    public string? Folder { get { lock (gate) return state.Folder; } }
    public bool Paused { get { lock (gate) return state.Paused; } }
    public InboxItem[] Items { get { lock (gate) return state.Items.ToArray(); } }
    public string Input(InboxItem item) => Path.Combine(root, item.Id + item.Extension);

    private readonly Func<string, string>? meetingFolder;
    public RecordingInbox(string root, Func<string, bool>? meetingExists = null, Func<string, string>? meetingFolder = null)
    {
        this.meetingFolder = meetingFolder;
        this.meetingExists = meetingExists;
        this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        journal = Path.Combine(this.root, "queue.json");
        state = File.Exists(journal)
            ? JsonSerializer.Deserialize<InboxStateFile>(File.ReadAllBytes(journal)) ?? throw new InvalidDataException()
            : new(null, false, new(), [], new());
        if (state.Items == null || state.Seen == null || state.PhoneIds == null ||
            state.Items.Any(i => i == null || !Guid.TryParseExact(i.Id, "N", out _) || string.IsNullOrEmpty(i.Extension) || !Extensions.Contains(i.Extension)))
            throw new InvalidDataException();
        foreach (var entry in state.Items.Where(i => i.State == InboxState.Working).ToArray())
            Change(entry.Id, InboxState.Queued);
    }

    private void Save(InboxStateFile next)
    {
        Directory.CreateDirectory(root);
        using (var file = File.Create(journal + ".tmp"))
        {
            JsonSerializer.Serialize(file, next);
            file.Flush(true);
        }
        File.Move(journal + ".tmp", journal, true);
        state = next;
    }

    internal InboxItem? FindPhoneRecording(Guid id, string hash, string token)
    {
        lock (gate)
        {
            if (!state.PhoneIds.TryGetValue(id, out var known) || known != hash) return null;
            if (state.Owners == null || !state.Owners.TryGetValue(id, out var owner) || owner != Owner(token)) return null;
            return state.Items.FirstOrDefault(i => i.Hash == known && i.PairId == owner);
        }
    }

    // Only a one-way pairing identifier belongs in the journal. V0.8 rows predate this field.
    private static string Owner(string token) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    public void Change(string id, InboxState status, string? message = null, DateTime retryAfter = default)
    {
        lock (gate)
        {
            var list = state.Items.ToList();
            int index = list.FindIndex(i => i.Id == id);
            if (index < 0 || list[index].State == InboxState.Complete) return;
            if (status == InboxState.Complete) PublishMedia(id);
            list[index] = list[index] with { State = status, Message = message, RetryAfter = retryAfter };
            Save(state with { Items = list });
        }
        if (status == InboxState.Complete && meetingFolder != null) MediaReceived?.Invoke(id);
    }

    public void Remove(string id)
    {
        lock (gate)
        {
            var item = state.Items.FirstOrDefault(i => i.Id == id);
            if (item is null || item.State == InboxState.Working) return;
            // Retain completed hashes as receipts even if the user clears the row.
            if (item.State == InboxState.Complete)
                Save(state with { Items = state.Items.Select(i => i == item ? i with { Title = "" } : i).ToList() });
            else
                Save(state with { Items = state.Items.Where(i => i != item).ToList() });
            File.Delete(Input(item));
            if (Directory.Exists(PendingMedia(id))) Directory.Delete(PendingMedia(id), true);
        }
    }

    public void Pause(bool paused) { lock (gate) Save(state with { Paused = paused }); }

    private static Dictionary<string, string> Files(string folder)
    {
        var result = new Dictionary<string, string>();
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
        {
            if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.Temporary)) != 0
                || file.Name.StartsWith('.') || !Extensions.Contains(file.Extension) || file.Length == 0) continue;
            result[file.FullName] = $"{file.Length}-{file.LastWriteTimeUtc.Ticks}-{file.CreationTimeUtc.Ticks}";
        }
        return result;
    }

    public void Watch(string? directory)
    {
        string? folder = directory == null ? null : Path.GetFullPath(directory);
        if (folder != null && (string.Equals(Path.TrimEndingDirectorySeparator(folder), root, StringComparison.OrdinalIgnoreCase) ||
            new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException();
        var baseline = folder == null ? new() : Files(folder);
        lock (gate)
        {
            Save(state with { Folder = folder, Paused = false, Seen = baseline });
            watchVersion++;
            settling.Clear();
        }
    }

    // Polling also recovers files delivered while the tray application was closed.
    public async Task ScanAsync(CancellationToken token)
    {
        InboxStateFile initial;
        int version;
        lock (gate) { initial = state; version = watchVersion; }
        if (initial.Paused || initial.Folder is not { } folder) return;
        if (new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        var files = Files(folder);
        bool blocked = false;
        foreach (var (path, stamp) in files)
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (state.Paused || state.Folder != folder || version != watchVersion) return;
                if (state.Seen.GetValueOrDefault(path) == stamp) continue;
                if (settling.GetValueOrDefault(path) != stamp) { settling[path] = stamp; continue; }
            }
            try
            {
                await AddAsync(path, token, watch: version, stamp: stamp).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                blocked = true;
            }
        }
        lock (gate)
        {
            if (state.Folder == folder && version == watchVersion)
            {
                foreach (string gone in settling.Keys.Except(files.Keys).ToArray()) settling.Remove(gone);
                if (state.Seen.Keys.Except(files.Keys).Any())
                    Save(state with { Seen = state.Seen.Where(p => files.ContainsKey(p.Key)).ToDictionary() });
            }
        }
        if (blocked) throw new IOException();
    }

    public Task<InboxItem> AddAsync(string path, CancellationToken token = default, Guid? phoneId = null,
        DateTime? recorded = null, string? expectedHash = null, string? ownerToken = null) =>
        AddAsync(path, token, null, null, phoneId, recorded, expectedHash, ownerToken);

    private async Task<InboxItem> AddAsync(string path, CancellationToken token, int? watch, string? stamp,
        Guid? phoneId = null, DateTime? recorded = null, string? expectedHash = null, string? ownerToken = null)
    {
        var file = new FileInfo(path);
        if (!Extensions.Contains(file.Extension) || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            file.Length is <= 0 or > Limit) throw new InvalidDataException();
        Directory.CreateDirectory(root);
        string id = Guid.NewGuid().ToString("N");
        string stage = Path.Combine(root, id + ".part");
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            file.Refresh();
            if (input.Length is <= 0 or > Limit || (stamp != null &&
                $"{file.Length}-{file.LastWriteTimeUtc.Ticks}-{file.CreationTimeUtc.Ticks}" != stamp)) throw new IOException();
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                var block = new byte[131072];
                int n;
                while ((n = await input.ReadAsync(block, token).ConfigureAwait(false)) > 0)
                {
                    digest.AppendData(block, 0, n);
                    await output.WriteAsync(block.AsMemory(0, n), token).ConfigureAwait(false);
                }
                output.Flush(true);
            }
            string hash = Convert.ToHexString(digest.GetHashAndReset());
            if (expectedHash != null && hash != expectedHash) throw new InvalidDataException();
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (watch != null && (state.Paused || watch != watchVersion))
                    throw new IOException();
                var next = state;
                if (phoneId is Guid key)
                {
                    if (state.PhoneIds.TryGetValue(key, out var previous) && previous != hash) throw new InvalidDataException();
                    if (ownerToken != null)
                        next = next with { Owners = new Dictionary<Guid, string>(state.Owners ?? []) { [key] = Owner(ownerToken) } };
                    next = next with { PhoneIds = new(state.PhoneIds) { [key] = hash } };
                }
                if (stamp != null)
                    next = next with { Seen = new(state.Seen) { [path] = stamp } };
                // Never grant a new pairing access to the previous phone's meeting or to an
                // already published desktop meeting just because it has identical audio.
                var pair = ownerToken == null ? null : Owner(ownerToken);
                var existing = state.Items.FirstOrDefault(i => i.Hash == hash && (pair == null || i.PairId == pair));
                if (existing == null && pair != null && !state.PhoneIds.ContainsValue(hash))
                    existing = state.Items.FirstOrDefault(i => i.Hash == hash && i.PairId == null &&
                        i.State == InboxState.Queued);
                // A receipt is useful only while the meeting or private input still exists.
                if (existing != null && (existing.State == InboxState.Complete
                    ? meetingExists?.Invoke(existing.Id) == false
                    : existing.State != InboxState.Working && !File.Exists(Input(existing))))
                {
                    next = next with { Items = next.Items.Where(i => i != existing).ToList() };
                    existing = null;
                }
                if (existing != null)
                {
                    var result = existing;
                    if (existing.Title.Length == 0 || (pair != null && existing.PairId == null))
                    {
                        result = existing with { PairId = pair ?? existing.PairId, Title = existing.Title.Length != 0
                            ? existing.Title : phoneId == null ? Path.GetFileNameWithoutExtension(path) :
                            "Android " + existing.Recorded.ToLocalTime().ToString("yyyy-MM-dd HH.mm.ss") };
                        next = next with { Items = next.Items.Select(i => i == existing ? result : i).ToList() };
                    }
                    if (!ReferenceEquals(next, state)) Save(next);
                    return result;
                }
                var item = new InboxItem(id, hash, phoneId == null ? Path.GetFileNameWithoutExtension(path) :
                    "Android " + recorded?.ToLocalTime().ToString("yyyy-MM-dd HH.mm.ss"), file.Extension,
                    recorded ?? file.LastWriteTimeUtc, PairId: pair);
                File.Move(stage, Input(item));
                try { Save(next with { Items = [.. next.Items, item] }); }
                catch { File.Delete(Input(item)); throw; }
                return item;
            }
        }
        finally { File.Delete(stage); }
    }
}
