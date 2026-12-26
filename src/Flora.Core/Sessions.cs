using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Flora;

/// One recognized line in session.json.
public sealed class TranscriptLine
{
    // Keep the text and metadata as they were at request start, even when the ASR joins the next phrase.
    internal TranscriptLine ForNotes()
    {
        var clone = (TranscriptLine)MemberwiseClone();
        if (clone.Fixes != null) clone.Fixes = clone.Fixes.ToList();
        return clone;
    }
    public string Id { get; set; } = "";
    /// Seconds from the start of the session.
    public double T { get; set; }
    /// "them" (system audio) or "me" (microphone).
    public string Speaker { get; set; } = "them";
    // Room audio can contain several voices. Keep its live channel separate from saved speaker labels.
    // A late whole-meeting diarization pass cannot undo a correction made while listening.
    [JsonIgnore] internal bool ManualSpeaker { get; set; }
    [JsonIgnore] internal bool ManualText { get; set; }
    [JsonIgnore] internal DateTime? ManualSpeakerAt { get; set; }
    [JsonIgnore] internal DateTime? ManualTextAt { get; set; }
    [JsonIgnore] public bool ViaMicrophone { get; internal set; }
    public string Src { get; set; } = "";
    public string? Dst { get; set; }
    public string SrcLang { get; set; } = "auto";
    public string DstLang { get; set; } = "zh-CN";
    public int? Voice { get; set; }
    /// Seconds from the start of the session at which the line ended (optional).
    public double? End { get; set; }
    /// Words the user's glossary corrected in `Src` (absent when none).
    public List<LineFix>? Fixes { get; set; }
    /// Marked by the user as a highlight during or after the meeting (omitted when false/null).
    public bool? Starred { get; set; }
}

/// A word the glossary corrected in a line: recognized as `From`, written `To`.
public sealed class LineFix
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";

    /// The corrections still visible in the final text (cleanup may have dropped a piece), one per pair.
    public static List<LineFix>? Kept(IReadOnlyList<TermFix>? fixes, string text)
    {
        if (fixes == null) return null;
        var kept = fixes.Where(f => f.To.Length > 0 && text.Contains(f.To))
            .Select(f => (f.From, f.To)).Distinct().Select(p => new LineFix { From = p.From, To = p.To }).ToList();
        return kept.Count > 0 ? kept : null;
    }

    /// Both lists together, without repeats.
    public static List<LineFix>? Merge(List<LineFix>? a, IReadOnlyList<LineFix>? b)
    {
        if (b == null || b.Count == 0) return a;
        var all = (a ?? []).Concat(b).GroupBy(f => (f.From, f.To)).Select(g => g.First()).ToList();
        return all.Count > 0 ? all : null;
    }
}

/// One screen capture attached to a meeting (stored locally under the meeting folder's snapshots/).
public sealed class MeetingSnapshot
{
    private static readonly Regex SafeFileNameRegex = new(
        @"\A[a-zA-Z0-9_-]+\.(?:jpe?g|png|webp)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string Id { get; set; } = "";
    /// Seconds since the start of the meeting when the screenshot was taken.
    public double T { get; set; }
    public string FileName { get; set; } = "";
    /// Optional AI vision description or user caption fused into AI meeting notes.
    public string? Caption { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    internal static bool IsValidFileName(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= 128 && SafeFileNameRegex.IsMatch(name);

    internal static string? NormalizeExtension(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return ".png";
        var clean = ext.Trim();
        if (!clean.StartsWith('.')) clean = "." + clean;
        clean = clean.ToLowerInvariant();
        return clean is ".png" or ".jpg" or ".jpeg" or ".webp" ? clean : null;
    }

    internal static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static string? TryResolvePath(string sessionFolder, string? fileName)
    {
        if (!IsValidFileName(fileName)) return null;
        if (IsReparsePoint(sessionFolder)) return null;
        var snapDir = Path.Combine(sessionFolder, "snapshots");
        if (IsReparsePoint(snapDir)) return null;
        var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapDir));
        var fullPath = Path.GetFullPath(Path.Combine(fullDir, fileName!));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(fullPath), fullDir, comparison)) return null;
        if (IsReparsePoint(fullPath)) return null;
        return fullPath;
    }

    internal static void Sanitize(Session session)
    {
        if (session.Snapshots == null) return;
        var valid = session.Snapshots.Where(x => x != null && IsValidFileName(x.FileName)).ToList();
        session.Snapshots = valid.Count > 0 ? valid : null;
    }
}

public sealed class Session
{
    internal sealed class SessionTombstone
    {
        public volatile bool Deleted;
    }

    private string title = "";
    private DateTime startedAt;
    private DateTime? endedAt;
    private List<TranscriptLine> lines = [];
    private bool hasAudio;
    private double audioStart;
    private bool automaticNotesDisabled;
    private MeetingNotes? notes;
    private bool? renamed;
    private string? templateId;
    private Dictionary<string, string>? voiceNames;
    private Dictionary<string, VoiceGuess>? voiceGuesses;
    private SpeakerDisplayMode? speakerDisplay;
    private string? userNotes;
    private Dictionary<string, float[]>? voiceVectors;
    private List<MeetingSnapshot>? snapshots;

    [JsonIgnore] internal int NextLiveVoice { get; set; }
    [JsonIgnore] internal bool TagsUnreadable { get; set; }
    [JsonIgnore] internal Dictionary<string, DateTime>? DeletedLines { get; set; }
    [JsonIgnore] internal long EditVersion { get; set; }
    [JsonIgnore] internal long NotesVersion { get; set; } = 1;
    [JsonIgnore] internal SessionTombstone Tombstone { get; set; } = new();
    [JsonIgnore] internal bool Deleted { get => Tombstone.Deleted; set => Tombstone.Deleted = value; }
    public string Id { get; set; } = "";
    public string Title { get => title; set { title = value; EditVersion++; NotesVersion++; } }
    public DateTime StartedAt { get => startedAt; set { startedAt = value; EditVersion++; NotesVersion++; } }
    public DateTime? EndedAt { get => endedAt; set { endedAt = value; EditVersion++; } }
    public List<TranscriptLine> Lines { get => lines; set { lines = value; EditVersion++; } }
    public bool HasAudio { get => hasAudio; set { hasAudio = value; EditVersion++; } }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double AudioStart { get => audioStart; set { audioStart = value; EditVersion++; } }
    // Bound to this meeting, including late speaker correction and resume.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutomaticNotesDisabled { get => automaticNotesDisabled; set { automaticNotesDisabled = value; EditVersion++; } }
    public MeetingNotes? Notes { get => notes; set { notes = value; EditVersion++; NotesVersion++; } }
    public bool? Renamed { get => renamed; set { renamed = value; EditVersion++; NotesVersion++; } }
    /// The notes template picked for this meeting; nil follows the default.
    public string? TemplateId { get => templateId; set { templateId = value; EditVersion++; NotesVersion++; } }
    /// Names the user gave voices, keyed by voice id. An empty name means "not the AI's guess": the
    /// voice shows as 发言人 N.
    public Dictionary<string, string>? VoiceNames { get => voiceNames; set { voiceNames = value; EditVersion++; NotesVersion++; } }
    /// Names the AI read from the conversation, keyed by voice id; shown until the user says otherwise.
    public Dictionary<string, VoiceGuess>? VoiceGuesses { get => voiceGuesses; set { voiceGuesses = value; EditVersion++; NotesVersion++; } }
    /// Per-meeting speaker display override; null follows AppSettings.SpeakerDisplay.
    public SpeakerDisplayMode? SpeakerDisplay { get => speakerDisplay; set { speakerDisplay = value; EditVersion++; NotesVersion++; } }
    /// Personal scratchpad notes jotted by the user during or after the meeting; prioritized by AI notes.
    public string? UserNotes { get => userNotes; set { userNotes = value; EditVersion++; NotesVersion++; } }
    /// Normalized speaker voiceprint centroids keyed by voice id (embedding vectors only, never audio),
    /// enabling post-meeting enrollment into the global VoiceLibrary.
    public Dictionary<string, float[]>? VoiceVectors { get => voiceVectors; set { voiceVectors = value; EditVersion++; } }
    /// Screen captures / PPT slides attached during or after the meeting (omitted when null).
    public List<MeetingSnapshot>? Snapshots { get => snapshots; set { snapshots = value; EditVersion++; } }

    /// Times are stored in UTC: a live meeting is measured against UtcNow (against local Now it ran 8 h long in China).
    [JsonIgnore] public TimeSpan Duration => (EndedAt ?? DateTime.UtcNow).ToUniversalTime() - StartedAt.ToUniversalTime();

    /// The user's own title, else the date and the name the notes gave the meeting, else "会议 11月1日 14:30".
    [JsonIgnore]
    public string DisplayTitle
    {
        get
        {
            if (Renamed ?? !Title.StartsWith("会议 ")) return Title;
            var name = Notes?.Title;
            if (string.IsNullOrEmpty(name)) return Title;
            var local = StartedAt.ToLocalTime();
            return (local.Year == DateTime.Now.Year ? local.ToString("M月d日") : local.ToString("yyyy年M月d日")) + " " + name;
        }
    }

    public static string DefaultTitle(DateTime date) => "会议 " + date.ToLocalTime().ToString("M月d日 HH:mm", CultureInfo.InvariantCulture);
}

/// Dates as Swift's `.iso8601` strategy writes and reads them: UTC, whole seconds, "Z".
public sealed class Iso8601Converter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        DateTime.Parse(reader.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new Iso8601Converter(), new JsonStringEnumConverter() },
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// One folder per meeting under %APPDATA%\Flora\Sessions\<id>\session.json. Thread-safe; the
/// live session is saved at most every 2 s.
public sealed partial class SessionStore
{
    private sealed class IndexedSessionList(Dictionary<string, Session> index) : IReadOnlyList<Session>
    {
        private readonly List<Session> items = [];

        public int Count => items.Count;
        public Session this[int i] => items[i];

        public void Add(Session s)
        {
            items.Add(s);
            index[s.Id] = s;
        }

        public void Insert(int position, Session s)
        {
            items.Insert(position, s);
            index[s.Id] = s;
        }

        public bool Remove(Session s)
        {
            if (!items.Remove(s)) return false;
            if (index.TryGetValue(s.Id, out var cur) && ReferenceEquals(cur, s))
            {
                index.Remove(s.Id);
                foreach (var other in items)
                {
                    if (string.Equals(other.Id, s.Id, StringComparison.Ordinal))
                    {
                        index[s.Id] = other;
                        break;
                    }
                }
            }
            return true;
        }

        public int RemoveAll(Predicate<Session> match)
        {
            var removed = 0;
            for (var i = items.Count - 1; i >= 0; i--)
            {
                var s = items[i];
                if (!match(s)) continue;
                items.RemoveAt(i);
                if (index.TryGetValue(s.Id, out var cur) && ReferenceEquals(cur, s))
                    index.Remove(s.Id);
                removed++;
            }
            if (removed > 0 && index.Count != items.Count)
            {
                for (var i = items.Count - 1; i >= 0; i--)
                    index[items[i].Id] = items[i];
            }
            return removed;
        }

        public void Sort(Comparison<Session> comparison) => items.Sort(comparison);
        public List<Session> ToList() => new(items);
        public List<Session>.Enumerator GetEnumerator() => items.GetEnumerator();
        IEnumerator<Session> IEnumerable<Session>.GetEnumerator() => items.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => items.GetEnumerator();
    }

    public sealed record SessionSummary(
        string Id,
        string Title,
        string DisplayTitle,
        bool Renamed,
        DateTime StartedAt,
        DateTime? EndedAt,
        TimeSpan Duration,
        int LineCount,
        int SpeakerCount,
        bool HasAudio,
        bool HasNotes,
        bool HasUserNotes,
        string? Preview,
        long EditVersion,
        long NotesVersion);

    private readonly object gate = new();
    private readonly Dictionary<string, Session> byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> lastSavedVersions = new(StringComparer.Ordinal);
    private readonly IndexedSessionList sessions;
    private readonly string root;
    private readonly string fullRoot;
    private Timer? saveTimer;
    private readonly HashSet<string> dirty = [];

    public string? LiveId { get; private set; }
    public event Action? Changed;
    public event Action<string>? SessionDeleted;

    public SessionStore(string? rootFolder = null)
    {
        sessions = new IndexedSessionList(byId);
        root = rootFolder ?? Paths.Sessions;
        fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        Directory.CreateDirectory(root);
        Load();
        LoadOrganization();
    }

    public string Folder(string id)
    {
        if (!MeetingAccess.Valid(id))
            throw new ArgumentException("Invalid meeting id.", nameof(id));
        var full = Path.GetFullPath(Path.Combine(fullRoot, id));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(full), fullRoot, comparison))
            throw new ArgumentException("Invalid meeting id.", nameof(id));
        return full;
    }

    public IReadOnlyList<Session> All
    {
        get { lock (gate) return sessions.ToList(); }
    }

    public Session? Get(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (gate) return byId.GetValueOrDefault(id);
    }

    public SessionSummary? GetSummary(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (gate)
            return byId.TryGetValue(id, out var s) ? ToSummaryLocked(s) : null;
    }

    public IReadOnlyList<SessionSummary> GetSummaries()
    {
        lock (gate)
        {
            var list = new List<SessionSummary>(sessions.Count);
            foreach (var s in sessions) list.Add(ToSummaryLocked(s));
            return list;
        }
    }

    private static SessionSummary ToSummaryLocked(Session s)
    {
        var preview = "";
        var names = s.Notes is { IsEmpty: false } ? SpeakerLabels.Names(s) : null;
        if (!string.IsNullOrWhiteSpace(s.Notes?.Summary))
        {
            preview = SpeakerLabels.WithNames(s.Notes.Summary.Trim(), names!);
        }
        else if (s.Notes?.Topics is { Count: > 0 } topics)
        {
            var firstTopic = topics.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Summary) || !string.IsNullOrWhiteSpace(t.Title));
            if (firstTopic != null)
            {
                var topicText = !string.IsNullOrWhiteSpace(firstTopic.Summary) ? firstTopic.Summary! : firstTopic.Title!;
                preview = SpeakerLabels.WithNames(topicText.Trim(), names!);
            }
        }
        if (preview.Length == 0)
        {
            var firstLine = s.Lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.Src));
            if (firstLine != null) preview = firstLine.Src.Trim();
        }
        return new SessionSummary(
            s.Id,
            s.Title,
            s.DisplayTitle,
            s.Renamed == true,
            s.StartedAt,
            s.EndedAt,
            s.Duration,
            s.Lines.Count,
            SpeakerLabels.ShownCount(s.Lines),
            s.HasAudio,
            s.Notes is { IsEmpty: false },
            !string.IsNullOrWhiteSpace(s.UserNotes),
            preview,
            s.EditVersion,
            s.NotesVersion);
    }

    public bool HasSession(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        lock (gate) return byId.ContainsKey(id);
    }

    public int GetLineCount(string id)
    {
        if (string.IsNullOrEmpty(id)) return 0;
        lock (gate) return byId.TryGetValue(id, out var s) ? s.Lines.Count : 0;
    }

    public long GetEditVersion(string id)
    {
        if (string.IsNullOrEmpty(id)) return 0;
        lock (gate) return byId.TryGetValue(id, out var s) ? s.EditVersion : 0;
    }

    public long GetNotesRevision(string id)
    {
        if (string.IsNullOrEmpty(id)) return 0;
        lock (gate) return byId.TryGetValue(id, out var s) ? s.NotesVersion : 0;
    }

    public List<TranscriptLine> GetRecentLines(string id, int count)
    {
        if (string.IsNullOrEmpty(id) || count <= 0) return [];
        lock (gate)
        {
            if (!byId.TryGetValue(id, out var s) || s.Lines.Count == 0) return [];
            var start = Math.Max(0, s.Lines.Count - count);
            var result = new List<TranscriptLine>(s.Lines.Count - start);
            for (var i = start; i < s.Lines.Count; i++)
                result.Add(s.Lines[i].ForNotes());
            return result;
        }
    }

    public TranscriptLine? TryGetLine(string id, string lineId)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(lineId)) return null;
        lock (gate)
        {
            if (!byId.TryGetValue(id, out var s)) return null;
            for (var i = s.Lines.Count - 1; i >= 0; i--)
            {
                if (string.Equals(s.Lines[i].Id, lineId, StringComparison.Ordinal))
                    return s.Lines[i].ForNotes();
            }
            return null;
        }
    }

    public bool HasVoiceNameOrGuess(string id, int voice)
    {
        if (string.IsNullOrEmpty(id)) return false;
        var key = voice.ToString(CultureInfo.InvariantCulture);
        lock (gate)
        {
            if (!byId.TryGetValue(id, out var s)) return false;
            return s.VoiceNames?.ContainsKey(key) == true || s.VoiceGuesses?.ContainsKey(key) == true;
        }
    }

    internal Session? SnapshotNotesMetadata(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (gate)
        {
            if (!byId.TryGetValue(id, out var s)) return null;
            return new Session
            {
                Id = s.Id,
                Title = s.Title,
                StartedAt = s.StartedAt,
                EndedAt = s.EndedAt,
                HasAudio = s.HasAudio,
                AudioStart = s.AudioStart,
                AutomaticNotesDisabled = s.AutomaticNotesDisabled,
                Notes = s.Notes,
                Renamed = s.Renamed,
                TemplateId = s.TemplateId,
                VoiceNames = s.VoiceNames == null ? null : new(s.VoiceNames),
                VoiceGuesses = s.VoiceGuesses == null ? null : new(s.VoiceGuesses),
                SpeakerDisplay = s.SpeakerDisplay,
                UserNotes = s.UserNotes,
            };
        }
    }

    internal bool TryGetSyncFingerprint(
        string id,
        out long editVersion,
        out long notesVersion,
        out int lineCount,
        out DateTime? endedAt,
        out DateTime startedAt)
    {
        editVersion = 0;
        notesVersion = 0;
        lineCount = 0;
        endedAt = null;
        startedAt = default;
        if (string.IsNullOrEmpty(id)) return false;
        lock (gate)
        {
            if (!byId.TryGetValue(id, out var s)) return false;
            editVersion = s.EditVersion;
            notesVersion = s.NotesVersion;
            lineCount = s.Lines.Count;
            endedAt = s.EndedAt;
            startedAt = s.StartedAt;
            return true;
        }
    }

    internal (Session Snapshot, long EditVersion, long NotesVersion)? SnapshotWithVersion(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (gate)
        {
            if (!byId.TryGetValue(id, out var s)) return null;
            return (SnapshotLocked(s, freezeLines: true), s.EditVersion, s.NotesVersion);
        }
    }

    /// A copy of a meeting's lines, safe to read while the live meeting keeps adding to it.
    public List<TranscriptLine> LinesOf(string id)
    {
        if (string.IsNullOrEmpty(id)) return [];
        lock (gate) return byId.TryGetValue(id, out var s) ? s.Lines.ToList() : [];
    }

    private void Load()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        LoadAll();
        Log.Debug($"store: {sessions.Count} meetings, {sessions.Sum(s => s.Lines.Count)} lines loaded in {watch.ElapsedMilliseconds} ms");
    }

    private void LoadAll()
    {
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            try
            {
                if (Path.GetFileName(dir).Split(".pending-") is [var receipt, var nonce] &&
                    Guid.TryParseExact(receipt, "N", out _) && Guid.TryParseExact(nonce, "N", out _)) continue;
                var file = Path.Combine(dir, "session.json");
                if (!File.Exists(file)) continue;
                var s = JsonSerializer.Deserialize<Session>(File.ReadAllText(file), Json.Options);
                if (s == null || !MeetingAccess.Valid(s.Id)) continue;
                s.EndedAt ??= s.Lines.Count > 0 ? s.StartedAt.AddSeconds(s.Lines[^1].T + 5) : s.StartedAt;
                LoadTags(dir, s);
                LoadDeletedLines(dir, s);
                sessions.Add(s);
            }
            catch (Exception e)
            {
                Log.Debug($"store: could not read {Path.GetFileName(dir)}: {e.GetType().Name}");
            }
        }
        sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
        byId.Clear();
        for (var i = sessions.Count - 1; i >= 0; i--)
            byId[sessions[i].Id] = sessions[i];
    }

    public Session Begin() => Begin(automaticNotes: true);

    public Session Begin(bool automaticNotes)
    {
        var now = DateTime.UtcNow;
        var s = new Session
        {
            // Include a 4-hex suffix so two devices starting a meeting in the same second never collide during cloud sync.
            Id = now.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..4],
            AutomaticNotesDisabled = !automaticNotes,
            Title = Session.DefaultTitle(now),
            StartedAt = now,
        };
        lock (gate)
        {
            // Two meetings in one second: keep ids unique.
            while (byId.ContainsKey(s.Id)) s.Id += "b";
            sessions.Insert(0, s);
            LiveId = s.Id;
        }
        Directory.CreateDirectory(Folder(s.Id));
        Changed?.Invoke();
        return s;
    }

    /// `at`: when the meeting really ended, for one that ended by itself after a hang-up or silence.
    public void End(DateTime? at = null, bool keepRecording = false)
    {
        string? id;
        var deletedEmpty = false;
        string? deletedEmptyId = null;
        lock (saveGate)
        lock (gate)
        {
            id = LiveId;
            LiveId = null;
            var s = string.IsNullOrEmpty(id) ? null : byId.GetValueOrDefault(id);
            if (s == null) return;
            var now = DateTime.UtcNow;
            s.EndedAt = at is { } a ? new DateTime(Math.Min(now.Ticks, Math.Max(s.StartedAt.Ticks, a.ToUniversalTime().Ticks)), DateTimeKind.Utc) : now;
            s.EditVersion++;
            if (!keepRecording && !s.HasAudio && s.Lines.Count == 0 && string.IsNullOrWhiteSpace(s.UserNotes) && s.Snapshots is not { Count: > 0 } && !HasCoachHistory(s.Id) &&
                !Directory.Exists(Path.Combine(Folder(s.Id), "pocket-media")))
            {
                // A silent capture can still contain material saved by the user.
                s.Deleted = true;
                deletedEmpty = true;
                deletedEmptyId = s.Id;
                sessions.Remove(s);
                dirty.Remove(s.Id);
                lastSavedVersions.Remove(s.Id);
                lock (coachIoGate)
                {
                    coachLogs.Remove(s.Id);
                    try { Directory.Delete(Folder(s.Id), true); } catch { }
                }
                id = null;
                try { RemoveOrganization(s.Id); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Ending capture must still notify listeners if sidecar cleanup needs a retry.
                    Log.Debug($"store: organization cleanup failed {error.GetType().Name}");
                }
            }
        }
        if (id != null) SaveNow(id);
        if (deletedEmpty && deletedEmptyId != null) SessionDeleted?.Invoke(deletedEmptyId);
        Changed?.Invoke();
    }

    public void Mutate(string id, Action<Session> change)
    {
        if (string.IsNullOrEmpty(id)) return;
        lock (gate)
        {
            if (!byId.TryGetValue(id, out var s)) return;
            change(s);
            s.EditVersion++;
            dirty.Add(id);
        }
        ScheduleSave();
        Changed?.Invoke();
    }

    public void SetNotes(string id, MeetingNotes notes) => Mutate(id, s => s.Notes = notes);

    /// The notes template for one meeting (nil: the default).
    public void SetTemplate(string id, string? templateId) => Mutate(id, s => s.TemplateId = templateId);

    /// Per-meeting speaker display mode override (null: follow AppSettings.SpeakerDisplay).
    public void SetSpeakerDisplay(string id, SpeakerDisplayMode? mode) => Mutate(id, s => s.SpeakerDisplay = mode);

    /// Toggles highlight star on a transcript line and persists the session immediately.
    public bool ToggleLineStar(string id, string lineId)
    {
        var nowStarred = false;
        var changed = false;
        Mutate(id, s =>
        {
            var line = s.Lines.FirstOrDefault(l => l.Id == lineId);
            if (line == null) return;
            nowStarred = line.Starred != true;
            line.Starred = nowStarred ? true : null;
            changed = true;
        });
        if (changed) SaveNow(id);
        return nowStarred;
    }

    /// Toggles completion state on a meeting's action item (syncing both Todos and todo-style Sections) and saves immediately.
    public bool ToggleTodoDone(string id, string text, string? owner, string? due)
    {
        var nowDone = false;
        var changed = false;
        bool Matches(NoteItem item) =>
            string.Equals(item.Text?.Trim(), text.Trim(), StringComparison.Ordinal)
            && string.Equals(item.Owner?.Trim() ?? "", owner?.Trim() ?? "", StringComparison.Ordinal)
            && string.Equals(item.Due?.Trim() ?? "", due?.Trim() ?? "", StringComparison.Ordinal);

        Mutate(id, s =>
        {
            if (s.Notes == null) return;
            // Copy-on-write clone prevents concurrent readers/off-lock serializers from seeing half-updated Notes.
            var nextNotes = CloneNotes(s.Notes)!;
            var targets = new List<NoteItem>();
            foreach (var t in nextNotes.Todos)
                if (Matches(t)) targets.Add(t);
            if (nextNotes.Sections != null)
            {
                foreach (var sec in nextNotes.Sections)
                {
                    if (!TodoCenter.IsTodoSection(sec)) continue;
                    foreach (var t in sec.Items)
                        if (Matches(t)) targets.Add(t);
                }
            }
            if (targets.Count == 0) return;
            nowDone = !targets.Any(t => t.Done == true);
            foreach (var t in targets) t.Done = nowDone ? true : null;
            s.Notes = nextNotes;
            changed = true;
        });
        if (changed) SaveNow(id);
        return nowDone;
    }

    /// Returns the local directory path for meeting `id` (for resolving attached snapshots or local recordings).
    public string SessionFolder(string id) => Folder(id);

    /// Saves a meeting screenshot image into `<session>/snapshots/<file>` and records metadata immediately.
    public MeetingSnapshot? AddSnapshot(string id, double t, byte[] imageBytes, string ext = ".png", string? caption = null)
    {
        if (imageBytes == null || imageBytes.Length == 0) return null;
        var cleanExt = MeetingSnapshot.NormalizeExtension(ext);
        if (cleanExt == null) return null;
        var snapId = Guid.NewGuid().ToString("N")[..10];
        var fileName = $"{snapId}{cleanExt}";
        if (!MeetingSnapshot.IsValidFileName(fileName)) return null;
        lock (saveGate)
        {
            if (Get(id) == null) return null;
            var folder = Folder(id);
            if (MeetingSnapshot.IsReparsePoint(folder)) return null;
            var dir = Path.Combine(folder, "snapshots");
            if (MeetingSnapshot.IsReparsePoint(dir)) return null;
            Directory.CreateDirectory(dir);
            var dest = MeetingSnapshot.TryResolvePath(folder, fileName);
            if (dest == null) return null;
            File.WriteAllBytes(dest, imageBytes);
        }

        var entry = new MeetingSnapshot
        {
            Id = snapId,
            T = Math.Max(0, Math.Round(t, 2)),
            FileName = fileName,
            Caption = string.IsNullOrWhiteSpace(caption) ? null : caption.Trim(),
            CreatedAt = DateTime.UtcNow,
        };
        var added = false;
        Mutate(id, s =>
        {
            s.Snapshots ??= [];
            s.Snapshots.Add(entry);
            added = true;
        });
        if (!added) return null;
        SaveNow(id);
        return entry;
    }

    public void SetSnapshotCaption(string id, string snapshotId, string? caption)
    {
        var changed = false;
        Mutate(id, s =>
        {
            var hit = s.Snapshots?.FirstOrDefault(x => x.Id == snapshotId);
            if (hit == null) return;
            hit.Caption = string.IsNullOrWhiteSpace(caption) ? null : caption.Trim();
            changed = true;
        });
        if (changed) SaveNow(id);
    }

    public void RemoveSnapshot(string id, string snapshotId)
    {
        string? fileName = null;
        Mutate(id, s =>
        {
            if (s.Snapshots == null) return;
            var hit = s.Snapshots.FirstOrDefault(x => x.Id == snapshotId);
            if (hit == null) return;
            fileName = hit.FileName;
            s.Snapshots.Remove(hit);
            if (s.Snapshots.Count == 0) s.Snapshots = null;
        });
        if (fileName != null)
        {
            SaveNow(id);
            if (MeetingSnapshot.TryResolvePath(Folder(id), fileName) is { } path)
                try { File.Delete(path); } catch { }
        }
    }

    /// Marks whether a locally archived audio file is available for click-to-replay verification.
    public void SetHasAudio(string id, bool hasAudio)
    {
        Mutate(id, s => s.HasAudio = hasAudio);
        SaveNow(id);
    }

    /// Saves personal scratchpad notes for a meeting (blank clears the field).
    public void SetUserNotes(string id, string? notes)
    {
        Mutate(id, s =>
        {
            var clean = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
            s.UserNotes = clean;
        });
        SaveNow(id);
    }

    public void AppendTimedNote(string id, double seconds, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var line = $"[{TranscriptExport.Clock(seconds)}] {text.Trim()}";
        Mutate(id, s => s.UserNotes = string.IsNullOrWhiteSpace(s.UserNotes)
            ? line : s.UserNotes.TrimEnd() + "\n" + line);
        SaveNow(id);
    }

    public void Rename(string id, string title) => Mutate(id, s =>
    {
        s.Title = title.Trim();
        s.Renamed = true;
    });

    internal int? AssignLiveVoice(string id, Func<Session, int?> assign)
    {
        lock (gate) return LiveId == id && Get(id) is { } session ? assign(session) : null;
    }

    /// The user named a voice ("" = plain 发言人 N, turning down the AI's guess).
    public void SetVoiceName(string id, int voice, string name) => Mutate(id, s =>
    {
        SpeakerLabels.SetName(s, voice, name);
        s.NotesVersion++;
    });

    /// Reassigns a single transcript line to another speaker ("me", an existing voice id, or a newly
    /// created named speaker when `voice` is null and `newSpeakerName` is provided). Returns true if changed.
    public bool ReassignLineSpeaker(string id, string lineId, string speaker, int? voice, string? newSpeakerName = null)
    {
        var changed = false;
        Mutate(id, s =>
        {
            var line = s.Lines.FirstOrDefault(l => l.Id == lineId);
            if (line == null) return;
            var targetSpeaker = string.Equals(speaker, "me", StringComparison.OrdinalIgnoreCase) ? "me" : "them";
            int? targetVoice = null;
            if (targetSpeaker == "them")
            {
                var trimmedName = newSpeakerName?.Trim() ?? "";
                if (voice is { } existingVoice)
                {
                    targetVoice = existingVoice;
                    if (trimmedName.Length > 0)
                    {
                        SpeakerLabels.SetName(s, existingVoice, trimmedName);
                    }
                }
                else if (trimmedName.Length > 0)
                {
                    // Reuse existing speaker if the typed name matches one already in this meeting.
                    if (SpeakerLabels.ConfirmedTwin(s, -1, trimmedName) is { } existing)
                    {
                        targetVoice = existing;
                    }
                    else
                    {
                        targetVoice = SpeakerLabels.NextVoiceId(s);
                        SpeakerLabels.SetName(s, targetVoice.Value, trimmedName);
                    }
                }
            }
            if (line.Speaker == targetSpeaker && line.Voice == targetVoice) return;
            line.ManualSpeaker = true;
            line.ManualSpeakerAt = DateTime.UtcNow;
            line.Speaker = targetSpeaker;
            line.Voice = targetVoice;
            s.NotesVersion++;
            changed = true;
        });
        if (changed) SaveNow(id);
        return changed;
    }

    /// Updates a single transcript line's source text (and optionally translation), clearing stale
    /// glossary highlight spans when `Src` changes. Rejects blank `Src` and skips disk writes on no-op.
    public bool UpdateLineText(string id, string lineId, string src, string? dst = null)
    {
        if (string.IsNullOrWhiteSpace(lineId)) return false;
        var cleanSrc = src?.Trim() ?? "";
        if (cleanSrc.Length == 0) return false;
        var changed = false;
        lock (gate)
        {
            var s = string.IsNullOrEmpty(id) ? null : byId.GetValueOrDefault(id);
            var line = s?.Lines.FirstOrDefault(l => l.Id == lineId);
            if (line == null) return false;
            if (!string.Equals(line.Src, cleanSrc, StringComparison.Ordinal))
            {
                line.Src = cleanSrc;
                // Source text was edited manually; old glossary fix spans no longer match.
                line.Fixes = null;
                changed = true;
            }
            if (dst != null)
            {
                var cleanDst = dst.Trim();
                var nextDst = cleanDst.Length == 0 ? null : cleanDst;
                if (!string.Equals(line.Dst, nextDst, StringComparison.Ordinal))
                {
                    line.Dst = nextDst;
                    changed = true;
                }
            }
            if (changed)
            {
                line.ManualText = true;
                line.ManualTextAt = DateTime.UtcNow;
                s!.EditVersion++;
                dirty.Add(id);
            }
        }
        if (!changed) return false;
        SaveNow(id);
        Changed?.Invoke();
        return true;
    }

    /// Removes a single transcript line by id and persists immediately when removed.
    public bool DeleteLine(string id, string lineId)
    {
        if (string.IsNullOrWhiteSpace(lineId) || string.IsNullOrEmpty(id)) return false;
        var removed = false;
        lock (gate)
        {
            if (!byId.TryGetValue(id, out var s)) return false;
            removed = s.Lines.RemoveAll(l => l.Id == lineId) > 0;
            if (removed)
            {
                (s.DeletedLines ??= new(StringComparer.Ordinal))[lineId] = DateTime.UtcNow;
                s.EditVersion++;
                dirty.Add(id);
            }
        }
        if (!removed) return false;
        SaveNow(id);
        Changed?.Invoke();
        return true;
    }

    /// Stores a guessed speaker name (e.g. from the global voiceprint library) unless overridden by user.
    public void SetVoiceGuess(string id, int voice, VoiceGuess guess) => Mutate(id, s =>
    {
        var key = voice.ToString();
        if (s.VoiceNames?.ContainsKey(key) == true || s.VoiceGuesses?.ContainsKey(key) == true ||
            SpeakerLabels.NamedAlike(s, voice, guess.Name) != null) return;
        (s.VoiceGuesses ??= new())[key] = guess;
        s.NotesVersion++;
    });

    /// Stores the latest normalized voiceprint centroid for `voice` (never raw audio).
    public void SetVoiceVector(string id, int voice, float[] vector)
    {
        var norm = VoiceLibrary.Normalize(vector);
        if (norm == null) return;
        Mutate(id, s =>
        {
            // A late analysis callback must not recreate a cleared meeting voiceprint.
            if (s.VoiceVectors is { Count: 0 }) return;
            s.VoiceVectors ??= new();
            s.VoiceVectors[voice.ToString()] = norm;
        });
    }

    /// A snapshot of a meeting safe to read on any thread (lines copied).
    public Session? Snapshot(string id) => Snapshot(id, freezeLines: false);

    public Session? Snapshot(string id, bool freezeLines)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (gate)
        {
            return byId.TryGetValue(id, out var s) ? SnapshotLocked(s, freezeLines) : null;
        }
    }

    private static List<NoteItem> CloneNoteItems(List<NoteItem> items)
    {
        var copy = new List<NoteItem>(items.Count);
        foreach (var i in items)
        {
            copy.Add(new NoteItem
            {
                Text = i.Text,
                Owner = i.Owner,
                Due = i.Due,
                Support = i.Support,
                T = i.T,
                Done = i.Done,
            });
        }
        return copy;
    }

    private static MeetingNotes? CloneNotes(MeetingNotes? notes)
    {
        if (notes == null) return null;
        var copy = new MeetingNotes
        {
            Title = notes.Title,
            Summary = notes.Summary,
            TemplateId = notes.TemplateId,
            Covered = notes.Covered,
            UpdatedAt = notes.UpdatedAt,
            Final = notes.Final,
            Topics = new List<NoteTopic>(notes.Topics.Count),
            Conclusions = CloneNoteItems(notes.Conclusions),
            Todos = CloneNoteItems(notes.Todos),
            Terms = new List<NoteTerm>(notes.Terms.Count),
        };
        foreach (var t in notes.Topics)
        {
            copy.Topics.Add(new NoteTopic
            {
                Start = t.Start,
                Title = t.Title,
                Summary = t.Summary,
                Points = new List<string>(t.Points),
                PointTimes = t.PointTimes == null ? null : new List<double?>(t.PointTimes),
                Fishbone = t.Fishbone == null ? null : new Fishbone
                {
                    Question = t.Fishbone.Question,
                    Branches = t.Fishbone.Branches.Select(b => new FishboneBranch
                    {
                        Label = b.Label,
                        Detail = b.Detail,
                        T = b.T,
                        Support = b.Support,
                    }).ToList(),
                },
            });
        }
        foreach (var term in notes.Terms)
        {
            copy.Terms.Add(new NoteTerm
            {
                Name = term.Name,
                Note = term.Note,
                Heard = new List<string>(term.Heard),
            });
        }
        if (notes.Sections != null)
        {
            copy.Sections = new List<NoteSection>(notes.Sections.Count);
            foreach (var sec in notes.Sections)
            {
                copy.Sections.Add(new NoteSection
                {
                    Key = sec.Key,
                    Title = sec.Title,
                    Style = sec.Style,
                    Items = CloneNoteItems(sec.Items),
                });
            }
        }
        return copy;
    }

    private static Session SnapshotLocked(Session s, bool freezeLines) => new()
    {
        Id = s.Id, Title = s.Title, StartedAt = s.StartedAt, EndedAt = s.EndedAt,
        Lines = freezeLines ? s.Lines.Select(l => l.ForNotes()).ToList() : s.Lines.ToList(),
        HasAudio = s.HasAudio, AudioStart = s.AudioStart, Notes = freezeLines ? CloneNotes(s.Notes) : s.Notes, Renamed = s.Renamed, TemplateId = s.TemplateId,
        VoiceNames = s.VoiceNames == null ? null : new(s.VoiceNames),
        VoiceGuesses = s.VoiceGuesses == null ? null : new(s.VoiceGuesses),
        SpeakerDisplay = s.SpeakerDisplay,
        AutomaticNotesDisabled = s.AutomaticNotesDisabled,
        UserNotes = s.UserNotes,
        VoiceVectors = s.VoiceVectors == null ? null : s.VoiceVectors.ToDictionary(kv => kv.Key, kv => (float[])kv.Value.Clone()),
        Snapshots = s.Snapshots?.Select(x => new MeetingSnapshot
        {
            Id = x.Id, T = x.T, FileName = x.FileName, Caption = x.Caption, CreatedAt = x.CreatedAt,
        }).ToList(),
        DeletedLines = s.DeletedLines == null ? null : new Dictionary<string, DateTime>(s.DeletedLines, StringComparer.Ordinal),
    };

    /// Lightweight thread-safe snapshot for search and todo scanning without O(S^2) lookup or voiceprint/snapshot clones.
    internal Session SnapshotForSearch(Session s)
    {
        lock (gate)
        {
            return new Session
            {
                Id = s.Id, Title = s.Title, StartedAt = s.StartedAt, EndedAt = s.EndedAt,
                Lines = s.Lines.ToList(),
                HasAudio = s.HasAudio, AudioStart = s.AudioStart, Notes = s.Notes, Renamed = s.Renamed, TemplateId = s.TemplateId,
                VoiceNames = s.VoiceNames == null ? null : new(s.VoiceNames),
                VoiceGuesses = s.VoiceGuesses == null ? null : new(s.VoiceGuesses),
                SpeakerDisplay = s.SpeakerDisplay,
                AutomaticNotesDisabled = s.AutomaticNotesDisabled,
                UserNotes = s.UserNotes,
            };
        }
    }

    public void Delete(string id)
    {
        var removed = false;
        try
        {
            // A buffered snapshot must finish before the folder is removed.
            lock (saveGate)
            lock (gate)
            {
                RequireSession(id);
                if (LiveId == id) throw new InvalidOperationException("The live meeting cannot be deleted.");
                // Resolve the known meeting before touching any path or sidecar entry.
                var folder = Folder(id);
                if (byId.TryGetValue(id, out var victim)) victim.Deleted = true;
                lock (coachIoGate)
                {
                    coachLogs.Remove(id);
                    if (Directory.Exists(folder)) Directory.Delete(folder, true);
                }
                sessions.RemoveAll(s => s.Id == id);
                dirty.Remove(id);
                lastSavedVersions.Remove(id);
                removed = true;
                RemoveOrganization(id);
            }
        }
        finally
        {
            if (removed)
            {
                SessionDeleted?.Invoke(id);
                Changed?.Invoke();
            }
        }
    }

    /// Inserts or replaces a completed meeting from cloud sync while preserving its exact ID.
    /// Never overwrites an active live meeting.
    public bool UpsertSynced(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.Id) || session.EndedAt == null || session.Lines.Count == 0)
            return false;
        if (!MeetingAccess.Valid(session.Id))
            return false;
        string folder;
        try { folder = Folder(session.Id); }
        catch (ArgumentException) { return false; }

        var json = JsonSerializer.Serialize(session, Json.Options);
        var copy = JsonSerializer.Deserialize<Session>(json, Json.Options)!;
        var incomingById = session.Lines
            .Where(l => !string.IsNullOrEmpty(l.Id))
            .GroupBy(l => l.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var l in copy.Lines)
        {
            if (incomingById.TryGetValue(l.Id, out var srcLine))
            {
                l.ManualText = srcLine.ManualText;
                l.ManualSpeaker = srcLine.ManualSpeaker;
                l.ManualTextAt = srcLine.ManualTextAt;
                l.ManualSpeakerAt = srcLine.ManualSpeakerAt;
                l.ViaMicrophone = srcLine.ViaMicrophone;
            }
        }
        copy.DeletedLines = session.DeletedLines == null || session.DeletedLines.Count == 0
            ? null
            : new Dictionary<string, DateTime>(session.DeletedLines, StringComparer.Ordinal);
        var beforeSnaps = copy.Snapshots;
        var beforeSnapCount = beforeSnaps?.Count ?? 0;
        MeetingSnapshot.Sanitize(copy);
        var sanitizedChanged = !ReferenceEquals(beforeSnaps, copy.Snapshots)
            || (copy.Snapshots?.Count ?? 0) != beforeSnapCount;
        var sanitizedJson = sanitizedChanged ? JsonSerializer.Serialize(copy, Json.Options) : json;
        lock (saveGate)
        lock (gate)
        {
            if (LiveId == copy.Id) return false;
            if (MeetingSnapshot.IsReparsePoint(folder)) return false;
            var prior = byId.GetValueOrDefault(copy.Id);
            // Deletion can occur while a remote download or conflict merge is in flight.
            if (prior?.VoiceVectors is { Count: 0 })
            {
                copy.VoiceVectors = new();
                sanitizedJson = JsonSerializer.Serialize(copy, Json.Options);
            }
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "session.json");
            File.WriteAllText(file + ".tmp", sanitizedJson);
            File.Move(file + ".tmp", file, true);
            if (prior != null)
            {
                copy.EditVersion = Math.Max(copy.EditVersion, prior.EditVersion) + 1;
                copy.NotesVersion = Math.Max(copy.NotesVersion, prior.NotesVersion) + 1;
                // Share the tombstone token so a subsequent Delete invalidates any pre-upsert Coach write too.
                copy.Tombstone = prior.Tombstone;
            }
            // Preserve local ViaMicrophone hint when the incoming synced copy does not set it explicitly.
            if (TryReadLineTagsOffLock(folder, out var existingTags) && existingTags != null)
            {
                foreach (var l in copy.Lines)
                {
                    if (!l.ViaMicrophone && existingTags.TryGetValue((l.Id, l.T), out var tag) && tag.Mic)
                        l.ViaMicrophone = true;
                }
            }
            SaveTags(folder, LineTags(copy));
            SaveDeletedLines(folder, copy.DeletedLines);
            copy.TagsUnreadable = false;
            lastSavedVersions[copy.Id] = copy.EditVersion;
            sessions.RemoveAll(s => s.Id == copy.Id);
            sessions.Add(copy);
            sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
            dirty.Remove(copy.Id);
        }
        Changed?.Invoke();
        return true;
    }

    /// Removes a meeting deleted on another synced device; ignores missing or currently live meetings.
    public bool DeleteSynced(string id)
    {
        if (!MeetingAccess.Valid(id)) return false;
        string folder;
        try { folder = Folder(id); }
        catch (ArgumentException) { return false; }
        var removed = false;
        lock (saveGate)
        lock (gate)
        {
            if (LiveId == id) return false;
            if (!byId.TryGetValue(id, out var victim)) return false;
            victim.Deleted = true;
            lock (coachIoGate)
            {
                coachLogs.Remove(id);
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
            sessions.RemoveAll(s => s.Id == id);
            dirty.Remove(id);
            lastSavedVersions.Remove(id);
            RemoveOrganization(id);
            removed = true;
        }
        if (removed)
        {
            SessionDeleted?.Invoke(id);
            Changed?.Invoke();
        }
        return removed;
    }

    private void ScheduleSave()
    {
        lock (gate)
        {
            saveTimer ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
            saveTimer.Change(2000, Timeout.Infinite);
        }
    }

    public void Flush()
    {
        string[] ids;
        lock (gate)
        {
            ids = dirty.ToArray();
            dirty.Clear();
        }
        foreach (var id in ids) SaveNow(id);
    }

    // Do not let an older buffered save replace the newly committed inbox notes.
    private readonly object saveGate = new();

    public void SaveNow(string id)
    {
        lock (saveGate) SaveSnapshot(id);
    }

    private static bool TryReadLineTagsOffLock(string folder, out Dictionary<(string Id, double At), LineTag>? index)
    {
        index = null;
        var file = Path.Combine(folder, "line-tags.json");
        if (!File.Exists(file)) return false;
        try
        {
            var tags = JsonSerializer.Deserialize<LineTag[]>(File.ReadAllBytes(file), Json.Options);
            if (tags == null || tags.Any(t => t == null || string.IsNullOrEmpty(t.Id))) throw new JsonException();
            index = tags.ToDictionary(t => (t.Id, t.At));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            Log.Debug($"store: line tags unavailable ({ex.GetType().Name})");
            return false;
        }
    }

    private static void ApplyLineTags(Session session, Dictionary<(string Id, double At), LineTag> index)
    {
        foreach (var l in session.Lines)
        {
            if (index.TryGetValue((l.Id, l.T), out var tag))
            {
                l.ViaMicrophone = tag.Mic;
                if (tag.Edited)
                {
                    l.ManualText = true;
                    l.ManualTextAt ??= tag.EditedAt;
                }
                if (tag.Manual && l.Speaker == tag.Speaker && l.Voice == tag.Voice)
                {
                    l.ManualSpeaker = true;
                    l.ManualSpeakerAt ??= tag.ManualAt;
                }
            }
        }
    }

    private void SaveSnapshot(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        Session? snapshot;
        string folder;
        bool tagsUnreadable;
        long version;
        lock (gate)
        {
            if (!byId.TryGetValue(id, out var s)) return;
            folder = Folder(id);
            tagsUnreadable = s.TagsUnreadable;
            version = s.EditVersion;
            dirty.Remove(id);
            if (!tagsUnreadable && lastSavedVersions.TryGetValue(id, out var savedVer) && savedVer == version && File.Exists(Path.Combine(folder, "session.json")))
                return;
            snapshot = SnapshotLocked(s, freezeLines: true);
        }

        if (tagsUnreadable && TryReadLineTagsOffLock(folder, out var tagIndex) && tagIndex != null)
        {
            bool versionChanged = false;
            lock (gate)
            {
                if (!byId.TryGetValue(id, out var live)) return;
                ApplyLineTags(live, tagIndex);
                live.TagsUnreadable = false;
                if (live.EditVersion != version)
                {
                    version = live.EditVersion;
                    snapshot = SnapshotLocked(live, freezeLines: true);
                    dirty.Remove(id);
                    versionChanged = true;
                }
            }
            if (!versionChanged)
                ApplyLineTags(snapshot, tagIndex);
            tagsUnreadable = false;
        }

        try
        {
            var tags = tagsUnreadable ? null : LineTags(snapshot);
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "session.json");
            var tmp = file + ".tmp";
            // Stream directly to UTF-8 file using Json.Options (preserves UnsafeRelaxedJsonEscaping for CJK).
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                JsonSerializer.Serialize(fs, snapshot, Json.Options);
            }
            File.Move(tmp, file, true);
            if (tags != null) SaveTags(folder, tags);
            SaveDeletedLines(folder, snapshot.DeletedLines);
            lock (gate) lastSavedVersions[id] = version;
        }
        catch (Exception e)
        {
            Log.Debug($"store: save failed {e.GetType().Name}");
            var retry = false;
            lock (gate)
            {
                if (byId.ContainsKey(id))
                {
                    dirty.Add(id);
                    retry = true;
                }
            }
            if (retry) ScheduleSave();
        }
    }
}

/// Plain text and Markdown exports of a meeting.
public static partial class TranscriptExport
{
    public static string Clock(double t)
    {
        var s = Math.Max(0, (int)t);
        return s >= 3600 ? $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00}" : $"{s / 60:00}:{s % 60:00}";
    }

    public static string Markdown(Session s, SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name) =>
        Markdown(s, defaultDisplay, false, []);

    private static string Markdown(Session s, SpeakerDisplayMode defaultDisplay, bool inline, PocketMedia[] videos,
        HashSet<string>? availablePhotos = null)
    {
        var sb = new System.Text.StringBuilder();
        var start = s.StartedAt.ToLocalTime();
        var mode = SpeakerLabels.DisplayModeOf(s, defaultDisplay);
        // Show the elapsed position alongside the original clock labels.
        string At(double seconds) => NotesPrompt.ClockAt(start, seconds);
        sb.AppendLine($"# {s.DisplayTitle}");
        sb.AppendLine();
        var end = s.EndedAt?.ToLocalTime();
        sb.AppendLine($"{NotesPrompt.When(start)}{(end != null ? $" – {end:HH:mm}" : "")} · 时长 {Clock(s.Duration.TotalSeconds)}");
        sb.AppendLine();
        if (s.Notes is { IsEmpty: false } written)
        {
            var n = SpeakerLabels.FormatNotes(written, SpeakerLabels.Names(s), mode);
            sb.AppendLine("## 纪要");
            sb.AppendLine();
            if (n.Summary.Length > 0)
            {
                sb.AppendLine($"> {n.Summary}");
                sb.AppendLine();
            }
            if (n.Topics.Count > 0)
            {
                sb.AppendLine("### 议题");
                sb.AppendLine();
                foreach (var t in n.Topics)
                {
                    sb.AppendLine($"**{At(t.Start)} {t.Title}**");
                    if (!string.IsNullOrEmpty(t.Summary)) sb.AppendLine($"{t.Summary}");
                    for (var i = 0; i < t.Points.Count; i++)
                        sb.AppendLine($"- {t.Points[i]}{(t.PointTime(i) is { } pt ? $"（{At(pt)}）" : "")}");
                    if (t.Fishbone is { } f)
                    {
                        sb.AppendLine($"- 原因分析：{f.Question}");
                        foreach (var b in f.Branches) sb.AppendLine($"  - {b.Label}：{b.Detail}");
                    }
                    sb.AppendLine();
                }
            }
            foreach (var part in n.Parts().Where(p => p.Items.Count > 0))
            {
                sb.AppendLine($"### {part.Title}");
                sb.AppendLine();
                if (part.Style == "todo")
                {
                    // To-dos read best as a table: what, who, by when.
                    sb.AppendLine("| 事项 | 负责人 | 截止时间 |");
                    sb.AppendLine("|---|---|---|");
                    foreach (var i in part.Items) sb.AppendLine($"| {i.Text} | {i.Owner ?? "—"} | {i.Due ?? "—"} |");
                }
                else
                {
                    foreach (var i in part.Items)
                    {
                        var extra = new[] { i.Owner, i.Due }.Where(x => !string.IsNullOrEmpty(x)).ToList();
                        sb.AppendLine($"- {i.Text}{(extra.Count > 0 ? $"（{string.Join("，", extra)}）" : "")}");
                    }
                }
                sb.AppendLine();
            }
            if (n.Terms.Count > 0)
            {
                sb.AppendLine("### 人名与术语");
                sb.AppendLine();
                foreach (var t in NoteTerm.Ordered(n.Terms))
                    sb.AppendLine($"- **{t.Name}** {t.Note}{(t.Heard.Count > 0 ? $"（识别成 {string.Join("、", t.Heard)}）" : "")}");
                sb.AppendLine();
            }
        }
        if (!string.IsNullOrWhiteSpace(s.UserNotes))
        {
            sb.AppendLine("## 我的笔记");
            sb.AppendLine();
            sb.AppendLine(s.UserNotes.Trim());
            sb.AppendLine();
        }
        if (s.Snapshots is { Count: > 0 })
        {
            sb.AppendLine("## 会议截图");
            sb.AppendLine();
            foreach (var snap in s.Snapshots.OrderBy(x => x.T))
            {
                var time = Clock(snap.T);
                sb.AppendLine($"- **{time}** · {At(snap.T)}  ");
                if (availablePhotos != null && !availablePhotos.Contains(snap.FileName))
                    sb.AppendLine("  （本机缺少原图）");
                else
                    sb.AppendLine(inline ? $"  ![{time}][photo-{snap.FileName}]" : $"  ![{time}](snapshots/{snap.FileName})");
                if (!string.IsNullOrWhiteSpace(snap.Caption))
                    sb.AppendLine($"  > {snap.Caption.Replace("\n", "\n  > ")}");
            }
            sb.AppendLine();
        }
        if (videos.Length > 0)
        {
            sb.AppendLine("## 会议视频");
            sb.AppendLine();
            foreach (var video in videos)
                sb.AppendLine($"- **{Clock(video.Second)}** · {At(video.Second)} [播放视频](pocket-media/{video.Name})");
            sb.AppendLine();
        }
        sb.AppendLine("## 逐字稿");
        sb.AppendLine();
        var numbers = SpeakerLabels.Numbers(s);
        var names = SpeakerLabels.Names(s);
        foreach (var l in s.Lines)
        {
            var who = SpeakerLabels.Who(l, numbers, names, mode);
            var star = l.Starred == true ? "★ " : "";
            sb.AppendLine($"{Clock(l.T)} · {star}**{At(l.T)} {who}** {l.Src}  ");
            if (!string.IsNullOrEmpty(l.Dst)) sb.AppendLine($"> {l.Dst}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public enum SubtitleTrack
    {
        Bilingual,
        SourceOnly,
        TranslationOnly,
    }

    /// Exports SubRip (.srt) subtitles with monotonic non-overlapping cue timestamps.
    public static string Srt(
        Session s,
        SubtitleTrack track = SubtitleTrack.Bilingual,
        bool includeSpeaker = false,
        SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name) =>
        BuildSubtitles(s, vtt: false, track, includeSpeaker, defaultDisplay);

    /// Exports WebVTT (.vtt) subtitles with monotonic non-overlapping cue timestamps.
    public static string Vtt(
        Session s,
        SubtitleTrack track = SubtitleTrack.Bilingual,
        bool includeSpeaker = false,
        SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name) =>
        BuildSubtitles(s, vtt: true, track, includeSpeaker, defaultDisplay);

    private static string BuildSubtitles(
        Session s,
        bool vtt,
        SubtitleTrack track,
        bool includeSpeaker,
        SpeakerDisplayMode defaultDisplay)
    {
        var sb = new System.Text.StringBuilder();
        if (vtt)
        {
            sb.Append("WEBVTT\n\n");
        }

        var lines = s.Lines.Where(l => !string.IsNullOrWhiteSpace(l.Src) || !string.IsNullOrWhiteSpace(l.Dst)).ToList();
        if (lines.Count == 0) return sb.ToString();

        var mode = SpeakerLabels.DisplayModeOf(s, defaultDisplay);
        var numbers = includeSpeaker ? SpeakerLabels.Numbers(s.Lines) : null;
        var names = includeSpeaker ? SpeakerLabels.Names(s) : null;

        var cueIndex = 0;
        var lastEnd = 0.0;
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            var src = CleanCueLine(l.Src);
            var dst = CleanCueLine(l.Dst);

            var payload = new List<string>(2);
            switch (track)
            {
                case SubtitleTrack.SourceOnly:
                    if (src.Length > 0) payload.Add(src);
                    else if (dst.Length > 0) payload.Add(dst);
                    break;
                case SubtitleTrack.TranslationOnly:
                    if (dst.Length > 0) payload.Add(dst);
                    else if (src.Length > 0) payload.Add(src);
                    break;
                default:
                    if (src.Length > 0) payload.Add(src);
                    if (dst.Length > 0 && !string.Equals(dst, src, StringComparison.Ordinal)) payload.Add(dst);
                    break;
            }
            if (payload.Count == 0) continue;

            if (includeSpeaker && numbers != null && names != null)
            {
                var who = SpeakerLabels.Who(l, numbers, names, mode);
                if (!string.IsNullOrWhiteSpace(who)) payload[0] = $"{who}: {payload[0]}";
            }

            var start = Math.Max(0.0, l.T);
            if (start < lastEnd) start = lastEnd;

            double end;
            if (l.End is { } explicitEnd && explicitEnd > start + 0.2)
            {
                end = explicitEnd;
            }
            else
            {
                var estimate = Math.Clamp(payload[0].Length * 0.14, 1.5, 5.0);
                end = start + estimate;
            }

            if (i + 1 < lines.Count)
            {
                var nextStart = Math.Max(0.0, lines[i + 1].T);
                if (nextStart > start + 0.3 && end > nextStart)
                    end = nextStart;
            }
            if (end <= start + 0.2) end = start + 0.5;
            lastEnd = end;

            cueIndex++;
            if (!vtt) sb.Append(cueIndex).Append('\n');
            sb.Append(FormatSubtitleTime(start, vtt))
              .Append(" --> ")
              .Append(FormatSubtitleTime(end, vtt))
              .Append('\n');
            foreach (var row in payload)
                sb.Append(row).Append('\n');
            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static string CleanCueLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace("-->", "->").Trim();
    }

    private static string FormatSubtitleTime(double seconds, bool vtt)
    {
        var totalMs = (long)Math.Round(Math.Max(0.0, seconds) * 1000.0, MidpointRounding.AwayFromZero);
        var ms = totalMs % 1000;
        var totalSec = totalMs / 1000;
        var sec = totalSec % 60;
        var min = (totalSec / 60) % 60;
        var hr = totalSec / 3600;
        var sep = vtt ? '.' : ',';
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{hr:00}:{min:00}:{sec:00}{sep}{ms:000}");
    }
}
