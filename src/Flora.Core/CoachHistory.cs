using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Flora;

// Local sidecars, never part of session.json or the sync payload. Only the verified
// cumulative focus can be carried forward, not the journal, quotes or suggested replies.
public sealed record CoachEntry(double At, string Quote, bool Room, string Focus, string Reply,
    string Need, string Risk, string Question, string? Scope, string? Acceptance, string? Missing, string? Difference)
{
    public string Id { get; init; } = "";
    public string? LineId { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    internal CoachCheckpoint? Checkpoint { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool FromMe { get; init; }

    public static CoachEntry From(CoachBrief b) => b.RestoredEntry ?? new(b.At, b.Quote, b.Room, b.Focus, b.Reply,
        b.Need, b.Risk, b.Question, b.Review?.Scope, b.Review?.Acceptance, b.Review?.Missing,
        b.Review?.Comparison?.Difference) { LineId = b.Source?.Id, FromMe = b.FromMe, Checkpoint = b.Checkpoint };

    public bool SameContent(CoachEntry other) => this with { Id = "" } == other with { Id = "" };

    // An ID survives edits. For pre-3.5 entries never play the nearest line or guess between
    // simultaneous speakers. Live prompts sometimes contained only a suffix of a long line.
    public TranscriptLine? Resolve(Session session)
    {
        TranscriptLine? found = null;
        foreach (var line in session.Lines)
        {
            if (!double.IsFinite(line.T) || Math.Abs(line.T - At) > .005 || string.IsNullOrEmpty(line.Id)) continue;
            if (!string.IsNullOrEmpty(LineId) ? line.Id != LineId : !MatchesQuote(line.Src)) continue;
            if (found != null) return null;
            found = line;
        }
        return found;
    }

    public bool MatchesQuote(string current)
    {
        current = current.Trim();
        if (current == Quote) return true;
        var head = Quote.TrimEnd('…', '.', '。', ' ');
        return head.Length >= 2 && (current.StartsWith(head, StringComparison.Ordinal)
            || current.Length > 900 && head.Length >= 20 && current.Contains(head, StringComparison.Ordinal));
    }
}

public sealed record CoachHistory(IReadOnlyList<CoachEntry> Entries, bool Pending = false, bool Partial = false)
{
    public static readonly CoachHistory Empty = new(Array.Empty<CoachEntry>());
    public IReadOnlySet<string> Favorites { get; init; } = FrozenSet<string>.Empty;
}

public sealed partial class SessionStore
{
    private readonly object coachIoGate = new();
    // Indexed by sessionId under coachIoGate so UpsertSynced never splits journals across Session instances.
    private readonly Dictionary<string, CoachJournal> coachLogs = new(StringComparer.Ordinal);
    public event Action<string>? CoachHistoryChanged;

    public CoachHistory GetCoachHistory(string id, bool retryPartial = false)
    {
        Session.SessionTombstone tombstone;
        string sessionId;
        string folder;
        lock (gate)
        {
            var session = string.IsNullOrEmpty(id) ? null : byId.GetValueOrDefault(id);
            if (session == null) return CoachHistory.Empty;
            tombstone = session.Tombstone;
            sessionId = session.Id;
            folder = Folder(sessionId);
        }
        lock (coachIoGate)
        {
            if (tombstone.Deleted) return CoachHistory.Empty;
            return EnsureJournalLocked(sessionId, folder, retryPartial).Snapshot;
        }
    }

    // Called by SessionStore partials while holding `gate` (strict lock order: saveGate -> gate -> coachIoGate).
    private CoachJournal? Journal(string id, bool retryPartial = false)
    {
        var session = string.IsNullOrEmpty(id) ? null : byId.GetValueOrDefault(id);
        if (session == null) return null;
        var sessionId = session.Id;
        var folder = Folder(sessionId);
        lock (coachIoGate)
            return EnsureJournalLocked(sessionId, folder, retryPartial);
    }

    // Caller holds coachIoGate (never acquires gate inside coachIoGate to keep lock order deadlock-free).
    private CoachJournal EnsureJournalLocked(string sessionId, string folder, bool retryPartial)
    {
        if (!coachLogs.TryGetValue(sessionId, out var journal))
        {
            journal = new CoachJournal(folder);
            coachLogs[sessionId] = journal;
        }
        if (!retryPartial || journal.Snapshot is not { Partial: true, Pending: false }) return journal;
        // A sharing violation on first read is recoverable. Keep unsaved or damaged data
        // intact, and never publish a less complete replacement on an unsuccessful retry.
        var recovered = new CoachJournal(folder);
        if (recovered.Snapshot.Partial || !journal.Snapshot.Entries.All(recovered.Snapshot.Entries.Contains) ||
            !journal.Snapshot.Favorites.IsSubsetOf(recovered.Snapshot.Favorites)) return journal;
        coachLogs[sessionId] = recovered;
        return recovered;
    }

    private bool HasCoachHistory(string id) => Journal(id)?.Snapshot is { Entries.Count: > 0 } or { Partial: true };

    public void RecordCoach(string id, CoachBrief brief) => WriteCoach(id, CoachEntry.From(brief));
    public void RetryCoachHistory(string id) => WriteCoach(id, null);

    private void WriteCoach(string id, CoachEntry? entry)
    {
        Session.SessionTombstone tombstone;
        string sessionId;
        string folder;
        lock (gate)
        {
            var session = string.IsNullOrEmpty(id) ? null : byId.GetValueOrDefault(id);
            if (session == null) return;
            tombstone = session.Tombstone;
            sessionId = session.Id;
            folder = Folder(sessionId);
        }
        lock (coachIoGate)
        {
            if (tombstone.Deleted) return;
            var journal = EnsureJournalLocked(sessionId, folder, retryPartial: false);
            journal.Write(entry);
            if (entry == null) EnsureJournalLocked(sessionId, folder, retryPartial: true);
        }
        CoachHistoryChanged?.Invoke(id);
    }

    public bool SetCoachFavorite(string id, string entryId, bool favorite)
    {
        Session.SessionTombstone tombstone;
        string sessionId;
        string folder;
        lock (gate)
        {
            var session = string.IsNullOrEmpty(id) ? null : byId.GetValueOrDefault(id);
            if (session == null) return false;
            tombstone = session.Tombstone;
            sessionId = session.Id;
            folder = Folder(sessionId);
        }
        lock (coachIoGate)
        {
            if (tombstone.Deleted) return false;
            var journal = EnsureJournalLocked(sessionId, folder, retryPartial: true);
            if (!journal.Toggle(entryId, favorite)) return false;
        }
        CoachHistoryChanged?.Invoke(id);
        return true;
    }

    private sealed class CoachJournal
    {
        private readonly string folder, file, favoritesFile;
        private readonly List<CoachEntry> entries = [];
        private FrozenSet<string> favorites = FrozenSet<string>.Empty;
        private int saved;
        private bool partial, favoritesUnreadable;
        private volatile CoachHistory snapshot = CoachHistory.Empty;
        public CoachHistory Snapshot => snapshot;

        public CoachJournal(string folder)
        {
            this.folder = folder;
            file = Path.Combine(folder, "coach-history.jsonl");
            favoritesFile = Path.Combine(folder, "coach-favorites.json");
            Load();
        }

        private static bool DataError(Exception e) => e is UnauthorizedAccessException or IOException or JsonException;

        private void Load()
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                int n = 0;
                foreach (var line in File.ReadLines(file))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    n++;
                    try
                    {
                        var entry = JsonSerializer.Deserialize<CoachEntry>(line, Json.Options);
                        if (entry == null || !double.IsFinite(entry.At) || entry.At < 0 || entry.At > int.MaxValue ||
                            string.IsNullOrWhiteSpace(entry.Focus) || string.IsNullOrWhiteSpace(entry.Quote))
                        {
                            partial = true;
                            continue;
                        }
                        // Legacy entries get a repeatable ID without rewriting any existing history.
                        if (string.IsNullOrWhiteSpace(entry.Id))
                        {
                            if (entries.LastOrDefault()?.SameContent(entry) == true) continue;
                            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line)));
                            entry = entry with { Id = FormattableString.Invariant($"v34-{n}-{hash}") };
                        }
                        if (keys.Add(entry.Id)) entries.Add(entry);
                        else if (entries.LastOrDefault() != entry) partial = true;
                    }
                    catch (JsonException) { partial = true; }
                }
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception e) when (DataError(e)) { partial = true; }
            try
            {
                var values = JsonSerializer.Deserialize<string[]>(File.ReadAllText(favoritesFile));
                if (values == null || values.Any(string.IsNullOrWhiteSpace)) throw new JsonException();
                favorites = values.ToFrozenSet(StringComparer.Ordinal);
                if (!favorites.IsSubsetOf(keys)) partial = true;
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception e) when (DataError(e)) { favoritesUnreadable = true; }
            saved = entries.Count;
            Publish();
        }

        public void Write(CoachEntry? entry)
        {
            if (entry != null && entries.LastOrDefault()?.SameContent(entry) != true)
                entries.Add(entry with { Id = Guid.NewGuid().ToString("N") });
            try
            {
                if (saved < entries.Count) Directory.CreateDirectory(folder);
                while (saved < entries.Count)
                {
                    // Separate a truncated last line from the next successful write.
                    var json = JsonSerializer.Serialize(entries[saved], Json.Options);
                    File.AppendAllText(file, "\n" + json + "\n");
                    saved++;
                }
            }
            catch (Exception e) when (DataError(e))
            {
                Log.Debug($"coach: history write failed ({e.GetType().Name})");
            }
            Publish();
        }

        public bool Toggle(string key, bool favorite)
        {
            if (favoritesUnreadable || !entries.Take(saved).Any(e => e.Id == key)) return false;
            if (favorites.Contains(key) == favorite) return true;
            var next = favorites.ToHashSet(StringComparer.Ordinal);
            if (favorite) next.Add(key); else next.Remove(key);
            try { SaveFavorites(next); }
            catch (Exception e) when (DataError(e)) { return false; }
            favorites = next.ToFrozenSet(StringComparer.Ordinal);
            Publish();
            return true;
        }

        private void SaveFavorites(IEnumerable<string> keys)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(favoritesFile + ".tmp", JsonSerializer.SerializeToUtf8Bytes(keys.Order().ToArray()));
            File.Move(favoritesFile + ".tmp", favoritesFile, true);
        }

        // Called only for a new, unpublished merged meeting.
        public void Import(List<CoachEntry> items, HashSet<string> stars)
        {
            if (items.Count == 0) return;
            Directory.CreateDirectory(folder);
            File.WriteAllLines(file, items.OrderBy(e => e.At).Select(e => JsonSerializer.Serialize(e, Json.Options)));
            if (stars.Count > 0) SaveFavorites(stars);
        }

        private void Publish() => snapshot = new CoachHistory(entries.ToArray(), saved < entries.Count, partial || favoritesUnreadable)
            { Favorites = favorites };
    }

    // The original folders are removed after a merge. Do not proceed if local material is
    // incomplete, locked, or has changed externally since the user opened it.
    // Caller holds saveGate -> gate -> coachIoGate so source deletion is atomic with coach history merge.
    private void MergeCoachHistoryLocked(List<Session> sources, Session merged, Dictionary<(string, string), string> mapped)
    {
        var items = new List<CoachEntry>();
        var stars = new HashSet<string>();
        foreach (var src in sources)
        {
            var srcFolder = Folder(src.Id);
            var history = EnsureJournalLocked(src.Id, srcFolder, retryPartial: true).Snapshot;
            var disk = new CoachJournal(srcFolder).Snapshot;
            if (history is not { Pending: false, Partial: false } || disk.Partial ||
                !history.Entries.SequenceEqual(disk.Entries) || !history.Favorites.SetEquals(disk.Favorites))
                throw new IOException("Coach history unavailable for merge.");
            var offset = (src.StartedAt.ToUniversalTime() - merged.StartedAt).TotalSeconds;
            foreach (var item in history.Entries)
            {
                var id = Guid.NewGuid().ToString("N");
                var line = item.Resolve(src);
                // Even an unresolved old quote must not silently acquire another meeting's line.
                var target = line != null && mapped.TryGetValue((src.Id, line.Id), out var key) ? key : "missing-" + id;
                items.Add(item with { Id = id, LineId = target, At = Math.Round(offset + item.At, 2), Checkpoint = null });
                if (history.Favorites.Contains(item.Id)) stars.Add(id);
            }
        }
        if (items.Count == 0) return;
        var folder = Folder(merged.Id);
        new CoachJournal(folder).Import(items, stars);
        var check = new CoachJournal(folder).Snapshot;
        if (check.Partial || !check.Entries.SequenceEqual(items.OrderBy(e => e.At)) || !check.Favorites.SetEquals(stars))
            throw new IOException("Merged coach history failed verification.");
    }
}
