using System.Text.Json;

namespace Flora;

public sealed partial class SessionStore
{
    private sealed class StoreIndexFile
    {
        public int Version { get; set; } = 1;
        public List<StoreIndexEntry> Entries { get; set; } = [];
    }

    private sealed class StoreIndexEntry
    {
        public string Id { get; set; } = "";
        public long FileLength { get; set; }
        public long FileWriteTicksUtc { get; set; }
        public string Title { get; set; } = "";
        public string DisplayTitle { get; set; } = "";
        public bool Renamed { get; set; }
        public DateTime StartedAt { get; set; }
        public DateTime? EndedAt { get; set; }
        public int LineCount { get; set; }
        public int SpeakerCount { get; set; }
        public bool HasAudio { get; set; }
        public bool HasNotes { get; set; }
        public bool HasUserNotes { get; set; }
        public string? Preview { get; set; }
    }

    private readonly record struct IndexSnapshotItem(
        SessionSummary Summary,
        string SessionJsonPath,
        long CachedLength,
        long CachedWriteTicksUtc);

    private readonly object indexIoGate = new();
    private readonly Dictionary<string, (long FileLength, long FileWriteTicksUtc)> sessionFileStats = new(StringComparer.Ordinal);
    private long lastIndexedMutationVersion = -1;

    /// Lightweight summary list read from `index.json` during constructor warm-up (null when absent/corrupt).
    public IReadOnlyList<SessionSummary>? InitialIndexSummaries { get; private set; }

    /// Reads the lightweight summary index (`index.json`) directly from disk in O(summaries) without
    /// loading transcript lines, returning null when absent or unreadable.
    public static IReadOnlyList<SessionSummary>? TryReadIndex(string rootFolder)
    {
        if (string.IsNullOrWhiteSpace(rootFolder)) return null;
        return TryReadIndexPayload(Path.Combine(rootFolder, IndexFileName))?.Summaries.AsReadOnly();
    }

    /// Persists the lightweight summary index (`index.json`) atomically with `Flush(true)`.
    /// Snapshots in-memory state briefly under `gate` and performs all disk stats and I/O under `indexIoGate`.
    public void SaveIndex()
    {
        lock (indexIoGate)
        {
            List<IndexSnapshotItem> snapshot;
            long snapshotMutationVersion;
            lock (gate)
            {
                snapshotMutationVersion = Volatile.Read(ref storeMutationVersion);
                snapshot = new List<IndexSnapshotItem>(sessions.Count);
                for (var i = 0; i < sessions.Count; i++)
                {
                    var s = sessions[i];
                    var summary = ToSummaryLocked(s);
                    sessionFileStats.TryGetValue(s.Id, out var stats);
                    snapshot.Add(new IndexSnapshotItem(
                        summary,
                        Path.Combine(Folder(s.Id), "session.json"),
                        stats.FileLength,
                        stats.FileWriteTicksUtc));
                }
            }

            var entries = new List<StoreIndexEntry>(snapshot.Count);
            List<(string Id, long FileLength, long WriteTicksUtc)>? resolvedStats = null;
            for (var i = 0; i < snapshot.Count; i++)
            {
                var item = snapshot[i];
                var fileLen = item.CachedLength;
                var writeTicks = item.CachedWriteTicksUtc;
                if (fileLen <= 0 || writeTicks <= 0)
                {
                    try
                    {
                        var info = new FileInfo(item.SessionJsonPath);
                        if (info.Exists)
                        {
                            fileLen = info.Length;
                            writeTicks = info.LastWriteTimeUtc.Ticks;
                            (resolvedStats ??= []).Add((item.Summary.Id, fileLen, writeTicks));
                        }
                    }
                    catch { }
                }

                var summary = item.Summary;
                entries.Add(new StoreIndexEntry
                {
                    Id = summary.Id,
                    FileLength = fileLen,
                    FileWriteTicksUtc = writeTicks,
                    Title = summary.Title,
                    DisplayTitle = summary.DisplayTitle,
                    Renamed = summary.Renamed,
                    StartedAt = summary.StartedAt,
                    EndedAt = summary.EndedAt,
                    LineCount = summary.LineCount,
                    SpeakerCount = summary.SpeakerCount,
                    HasAudio = summary.HasAudio,
                    HasNotes = summary.HasNotes,
                    HasUserNotes = summary.HasUserNotes,
                    Preview = summary.Preview,
                });
            }

            if (resolvedStats != null)
            {
                lock (gate)
                {
                    foreach (var (id, len, ticks) in resolvedStats)
                    {
                        if (byId.ContainsKey(id) && !sessionFileStats.ContainsKey(id))
                            sessionFileStats[id] = (len, ticks);
                    }
                }
            }

            try
            {
                if (!Directory.Exists(root)) return;
                var indexPath = Path.Combine(root, IndexFileName);
                var tmp = indexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                    {
                        JsonSerializer.Serialize(fs, new StoreIndexFile { Version = 1, Entries = entries }, Json.Options);
                        fs.Flush(flushToDisk: true);
                    }
                    File.Move(tmp, indexPath, overwrite: true);
                    Volatile.Write(ref lastIndexedMutationVersion, snapshotMutationVersion);
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"store: index save failed ({ex.GetType().Name})");
            }
        }
    }

    private bool IsIndexStale() =>
        Volatile.Read(ref lastIndexedMutationVersion) != Volatile.Read(ref storeMutationVersion)
        || (Directory.Exists(root) && !File.Exists(Path.Combine(root, IndexFileName)));

    private (List<SessionSummary> Summaries, Dictionary<string, StoreIndexEntry> Map, bool HadInvalidEntries)? ReadIndexPayload() =>
        TryReadIndexPayload(Path.Combine(root, IndexFileName));

    private static (List<SessionSummary> Summaries, Dictionary<string, StoreIndexEntry> Map, bool HadInvalidEntries)? TryReadIndexPayload(string indexPath)
    {
        if (!File.Exists(indexPath)) return null;
        try
        {
            using var fs = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.SequentialScan);
            if (fs.Length == 0) return null;
            var idx = JsonSerializer.Deserialize<StoreIndexFile>(fs, Json.Options);
            if (idx == null || idx.Version != 1 || idx.Entries == null) return null;

            var summaries = new List<SessionSummary>(idx.Entries.Count);
            var map = new Dictionary<string, StoreIndexEntry>(idx.Entries.Count, StringComparer.Ordinal);
            var hadInvalid = false;
            var nowUtc = DateTime.UtcNow;

            foreach (var e in idx.Entries)
            {
                if (e == null || !MeetingAccess.Valid(e.Id) || e.Title == null || e.DisplayTitle == null || e.StartedAt == default)
                {
                    hadInvalid = true;
                    continue;
                }
                if (!map.TryAdd(e.Id, e))
                {
                    hadInvalid = true;
                    continue;
                }
                var duration = (e.EndedAt ?? nowUtc).ToUniversalTime() - e.StartedAt.ToUniversalTime();
                summaries.Add(new SessionSummary(
                    e.Id, e.Title, e.DisplayTitle, e.Renamed, e.StartedAt, e.EndedAt, duration,
                    e.LineCount, e.SpeakerCount, e.HasAudio, e.HasNotes, e.HasUserNotes, e.Preview, 0, 1));
            }
            return (summaries, map, hadInvalid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
        {
            Log.Debug($"store: index read skipped ({ex.GetType().Name})");
            return null;
        }
    }

    internal void NotifyMergeCommitted()
    {
        SaveIndex();
        Changed?.Invoke();
    }
}
