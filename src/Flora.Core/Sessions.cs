using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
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

public sealed partial class Session
{
    internal sealed class SessionTombstone
    {
        public volatile bool Deleted;
    }

    internal sealed record CachedSummaryState(
        long EditVersion,
        long NotesVersion,
        int LineCount,
        MeetingNotes? NotesRef,
        SessionStore.SessionSummary Summary);

    internal sealed record CachedSearchState(
        long EditVersion,
        long NotesVersion,
        int LineCount,
        MeetingNotes? NotesRef,
        Dictionary<string, string>? VoiceNamesRef,
        Dictionary<string, VoiceGuess>? VoiceGuessesRef,
        string DisplayTitle,
        string LocalTimeText,
        string? UserNotes,
        string? NotesSummary,
        string FormattedNotesBlob,
        TranscriptLine[] LinesSnapshot,
        ulong[]? BigramFilter);

    internal readonly record struct CachedNoteEvidenceItem(
        string Key,
        EvidenceKind Kind,
        string Text,
        string? Owner,
        string? Due,
        double? T,
        bool Done);

    private sealed record CachedNoteEvidenceState(
        long NotesVersion,
        MeetingNotes? NotesRef,
        CachedNoteEvidenceItem[] Items);

    [GeneratedRegex(@"(?:发言人|Speaker)\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpeakerTokenRegex();

    private CachedSummaryState? cachedSummary;
    private CachedSearchState? cachedSearch;
    private CachedNoteEvidenceState? cachedNoteEvidence;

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

    internal void SeedSummaryCache(SessionStore.SessionSummary summary)
    {
        Volatile.Write(ref cachedSummary, new CachedSummaryState(EditVersion, NotesVersion, lines.Count, notes, summary));
    }

    internal SessionStore.SessionSummary GetOrBuildSummary()
    {
        var curEdit = EditVersion;
        var curNotes = NotesVersion;
        var curLines = lines.Count;
        var curNotesRef = notes;
        var cached = Volatile.Read(ref cachedSummary);
        if (cached != null
            && cached.EditVersion == curEdit
            && cached.NotesVersion == curNotes
            && cached.LineCount == curLines
            && ReferenceEquals(cached.NotesRef, curNotesRef))
        {
            return endedAt == null ? cached.Summary with { Duration = Duration } : cached.Summary;
        }

        var summary = BuildSummary();
        Volatile.Write(ref cachedSummary, new CachedSummaryState(curEdit, curNotes, curLines, curNotesRef, summary));
        return summary;
    }

    private SessionStore.SessionSummary BuildSummary()
    {
        var preview = "";
        Dictionary<int, string>? names = null;
        string FormatPreview(string raw)
        {
            if (raw.Length == 0 || (voiceNames == null && voiceGuesses == null)) return raw;
            if (raw.IndexOf("发言人", StringComparison.Ordinal) < 0 && raw.IndexOf("speaker", StringComparison.OrdinalIgnoreCase) < 0)
                return raw;
            names ??= FastSpeakerNames(this);
            return FastFormatNameMode(raw, names);
        }

        if (!string.IsNullOrWhiteSpace(notes?.Summary))
        {
            preview = FormatPreview(notes.Summary.Trim());
        }
        else if (notes?.Topics is { Count: > 0 } topics)
        {
            for (var i = 0; i < topics.Count; i++)
            {
                var topic = topics[i];
                if (!string.IsNullOrWhiteSpace(topic.Summary))
                {
                    preview = FormatPreview(topic.Summary.Trim());
                    break;
                }
                if (!string.IsNullOrWhiteSpace(topic.Title))
                {
                    preview = FormatPreview(topic.Title.Trim());
                    break;
                }
            }
        }
        if (preview.Length == 0)
        {
            for (var i = 0; i < lines.Count; i++)
            {
                var src = lines[i].Src;
                if (!string.IsNullOrWhiteSpace(src))
                {
                    preview = src.Trim();
                    break;
                }
            }
        }
        return new SessionStore.SessionSummary(
            Id,
            title,
            DisplayTitle,
            renamed == true,
            startedAt,
            endedAt,
            Duration,
            lines.Count,
            FastShownCount(lines),
            hasAudio,
            notes is { IsEmpty: false },
            !string.IsNullOrWhiteSpace(userNotes),
            preview,
            EditVersion,
            NotesVersion);
    }

    internal CachedSearchState GetOrBuildSearchState(bool buildBigramFilter = true)
    {
        var curEdit = EditVersion;
        var curNotes = NotesVersion;
        var curLines = lines.Count;
        var curNotesRef = notes;
        var curVoiceNames = voiceNames;
        var curVoiceGuesses = voiceGuesses;
        var cached = Volatile.Read(ref cachedSearch);
        if (cached != null
            && cached.EditVersion == curEdit
            && cached.NotesVersion == curNotes
            && cached.LineCount == curLines
            && ReferenceEquals(cached.NotesRef, curNotesRef)
            && ReferenceEquals(cached.VoiceNamesRef, curVoiceNames)
            && ReferenceEquals(cached.VoiceGuessesRef, curVoiceGuesses)
            && (!buildBigramFilter || cached.BigramFilter != null))
        {
            return cached;
        }

        var linesSnapshot = lines.Count == 0 ? [] : lines.ToArray();
        var displayTitle = DisplayTitle;
        var localTimeText = startedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var formattedNotesBlob = BuildFormattedNotesBlob(this);
        var filter = buildBigramFilter ? BuildBigramFilter(displayTitle, linesSnapshot, formattedNotesBlob) : null;
        var next = new CachedSearchState(
            curEdit, curNotes, curLines, curNotesRef, curVoiceNames, curVoiceGuesses,
            displayTitle, localTimeText, userNotes, curNotesRef?.Summary, formattedNotesBlob, linesSnapshot, filter);
        Volatile.Write(ref cachedSearch, next);
        return next;
    }

    internal void AdoptSearchCacheFrom(Session source)
    {
        var cached = Volatile.Read(ref source.cachedSearch);
        if (cached != null
            && cached.EditVersion == source.EditVersion
            && cached.NotesVersion == source.NotesVersion
            && cached.LineCount == source.lines.Count
            && ReferenceEquals(cached.NotesRef, source.notes))
        {
            EditVersion = source.EditVersion;
            NotesVersion = source.NotesVersion;
            Volatile.Write(ref cachedSearch, cached);
        }
    }

    internal CachedNoteEvidenceItem[] GetOrBuildNoteEvidenceItems()
    {
        var curNotesRef = notes;
        if (curNotesRef == null) return [];
        var curNotesVer = NotesVersion;
        var cached = Volatile.Read(ref cachedNoteEvidence);
        if (cached != null && cached.NotesVersion == curNotesVer && ReferenceEquals(cached.NotesRef, curNotesRef))
            return cached.Items;

        var list = new List<CachedNoteEvidenceItem>();
        HashSet<string>? seen = null;
        foreach (var section in curNotesRef.Parts())
        {
            var kind = TodoCenter.IsTodoSection(section) ? EvidenceKind.Task : EvidenceKind.Decision;
            if (kind != EvidenceKind.Task && section.Key != "conclusions") continue;
            var items = section.Items;
            for (var j = 0; j < items.Count; j++)
            {
                var item = items[j];
                if (string.IsNullOrWhiteSpace(item.Text)) continue;
                var t = item.T is >= 0 and <= 31536000 ? item.T : null;
                var key = Evidence.Hash(Id, kind, t, item.Text);
                seen ??= new HashSet<string>(StringComparer.Ordinal);
                if (!seen.Add(key)) continue;
                list.Add(new CachedNoteEvidenceItem(key, kind, item.Text, item.Owner, item.Due, t, item.Done == true));
            }
        }
        var arr = list.Count == 0 ? [] : list.ToArray();
        Volatile.Write(ref cachedNoteEvidence, new CachedNoteEvidenceState(curNotesVer, curNotesRef, arr));
        return arr;
    }

    internal static bool FastSubstantive(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        int words = 0;
        int cjk = 0;
        bool inWord = false;
        bool wordHasLetter = false;
        var span = text.AsSpan();
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (char.IsWhiteSpace(c))
            {
                if (inWord && wordHasLetter && ++words >= 3) return true;
                inWord = false;
                wordHasLetter = false;
                continue;
            }
            inWord = true;
            if (!wordHasLetter && char.IsLetter(c)) wordHasLetter = true;
            if (c is >= '\u3040' and <= '\u30FF' or >= '\u4E00' and <= '\u9FFF' or >= '\uAC00' and <= '\uD7A3')
            {
                if (++cjk >= 4) return true;
            }
        }
        if (inWord && wordHasLetter) words++;
        return words >= 3;
    }

    /// Zero-allocation speaker count matching SpeakerLabels.ShownCount(lines).
    internal static int FastShownCount(IReadOnlyList<TranscriptLine> lines)
    {
        if (lines.Count < SpeakerLabels.ShownAfter) return 0;
        var counts = new Dictionary<int, int>();
        var shown = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.Speaker != "them" || l.Voice is not { } v) continue;
            counts.TryGetValue(v, out var c);
            if (c >= SpeakerLabels.ShownAfter) continue;
            if (!FastSubstantive(l.Src)) continue;
            c++;
            counts[v] = c;
            if (c == SpeakerLabels.ShownAfter) shown++;
        }
        return shown;
    }

    /// Fast equivalent of SpeakerLabels.VoiceNumbers(lines, namedVoices) without string.Split allocations.
    internal static Dictionary<int, int> FastVoiceNumbers(IReadOnlyList<TranscriptLine> lines, IReadOnlyDictionary<string, string>? namedVoices = null)
    {
        var counts = new Dictionary<int, int>();
        var firstSeen = namedVoices != null ? new Dictionary<int, int>() : null;
        var reached = new List<(int Voice, int Index)>();
        var reachedSet = new HashSet<int>();
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.Speaker != "them" || l.Voice is not { } v) continue;
            firstSeen?.TryAdd(v, i);
            if (reachedSet.Contains(v)) continue;
            if (!FastSubstantive(l.Src)) continue;
            var c = counts.GetValueOrDefault(v) + 1;
            counts[v] = c;
            if (c == SpeakerLabels.ShownAfter)
            {
                reachedSet.Add(v);
                reached.Add((v, i));
            }
        }
        if (namedVoices != null && firstSeen != null)
        {
            foreach (var (v, idx) in firstSeen)
            {
                if (!reachedSet.Contains(v)
                    && namedVoices.TryGetValue(v.ToString(CultureInfo.InvariantCulture), out var nm)
                    && !string.IsNullOrWhiteSpace(nm))
                {
                    reachedSet.Add(v);
                    reached.Add((v, idx));
                }
            }
        }
        if (reached.Count == 0) return [];
        reached.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        var result = new Dictionary<int, int>(reached.Count);
        for (var i = 0; i < reached.Count; i++)
            result[reached[i].Voice] = i + 1;
        return result;
    }

    /// Fast equivalent of SpeakerLabels.Names(Session) avoiding string.Split and repeated full line scans.
    internal static Dictionary<int, string> FastSpeakerNames(Session s)
    {
        var outp = new Dictionary<int, string>();
        if (s.VoiceNames == null && s.VoiceGuesses == null) return outp;

        var numbers = FastVoiceNumbers(s.Lines, s.VoiceNames);
        if (numbers.Count == 0) return outp;

        Dictionary<int, int>? voiceLineCounts = null;
        List<(int Number, string Name, int Lines)>? guessed = null;

        foreach (var (v, n) in numbers)
        {
            var key = v.ToString(CultureInfo.InvariantCulture);
            if (s.VoiceNames != null && s.VoiceNames.TryGetValue(key, out var mine))
            {
                if (mine.Length > 0) outp[n] = mine;
            }
            else if (s.VoiceGuesses != null && s.VoiceGuesses.TryGetValue(key, out var g))
            {
                if (voiceLineCounts == null)
                {
                    voiceLineCounts = new Dictionary<int, int>();
                    var ls = s.Lines;
                    for (var i = 0; i < ls.Count; i++)
                    {
                        var l = ls[i];
                        if (l.Speaker == "them" && l.Voice is { } lv)
                            voiceLineCounts[lv] = voiceLineCounts.GetValueOrDefault(lv) + 1;
                    }
                }
                guessed ??= [];
                guessed.Add((n, g.Name, voiceLineCounts.GetValueOrDefault(v)));
            }
        }

        if (guessed != null)
        {
            guessed.Sort(static (a, b) =>
            {
                var cmp = b.Lines.CompareTo(a.Lines);
                return cmp != 0 ? cmp : a.Number.CompareTo(b.Number);
            });
            foreach (var (n, name, _) in guessed)
            {
                var trimmed = name.Trim();
                var duplicate = false;
                foreach (var existing in outp.Values)
                {
                    if (string.Equals(existing.Trim(), trimmed, StringComparison.CurrentCultureIgnoreCase))
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (!duplicate) outp[n] = name;
            }
        }
        return outp;
    }

    /// Formats speaker references under SpeakerDisplayMode.Name without dynamic Regex compilation.
    internal static string FastFormatNameMode(string text, IReadOnlyDictionary<int, string> names)
    {
        if (string.IsNullOrEmpty(text) || names.Count == 0) return text;
        if (text.IndexOf("发言人", StringComparison.Ordinal) < 0
            && text.IndexOf("speaker", StringComparison.OrdinalIgnoreCase) < 0)
            return text;

        var matches = SpeakerTokenRegex().Matches(text);
        if (matches.Count == 0) return text;

        StringBuilder? sb = null;
        var cursor = 0;
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            if (m.Index < cursor) continue;
            if (!int.TryParse(m.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
                continue;
            if (!names.TryGetValue(num, out var rawName) || string.IsNullOrWhiteSpace(rawName))
                continue;
            var mappedName = rawName.Trim();

            var replaceStart = -1;
            var replaceEnd = -1;

            // Check compound form: "<name>\s*[（(]\s*(?:发言人|Speaker)\s*<num>\s*[）)]"
            var after = m.Index + m.Length;
            while (after < text.Length && char.IsWhiteSpace(text[after])) after++;
            var before = m.Index - 1;
            while (before >= 0 && char.IsWhiteSpace(text[before])) before--;

            if (after < text.Length && (text[after] == '）' || text[after] == ')')
                && before >= 0 && (text[before] == '（' || text[before] == '('))
            {
                var nameEnd = before;
                while (nameEnd > 0 && char.IsWhiteSpace(text[nameEnd - 1])) nameEnd--;
                var nameStart = nameEnd - mappedName.Length;
                if (nameStart >= 0 && text.AsSpan(nameStart, mappedName.Length).Equals(mappedName.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    var boundaryOk = true;
                    if (IsAsciiWord(mappedName) && nameStart > 0 && IsAsciiWordChar(text[nameStart - 1]))
                        boundaryOk = false;
                    if (boundaryOk)
                    {
                        replaceStart = nameStart;
                        replaceEnd = after + 1;
                    }
                }
            }

            if (replaceStart < 0)
            {
                // Plain numbered Chinese label: "发言人\s?\d+" (matches SpeakerLabels.BuildTextFormatter).
                if (text.AsSpan(m.Index).StartsWith("发言人", StringComparison.Ordinal)
                    && m.Groups[1].Index - (m.Index + 3) <= 1)
                {
                    replaceStart = m.Index;
                    replaceEnd = m.Index + m.Length;
                }
            }

            if (replaceStart < 0) continue;

            sb ??= new StringBuilder(text.Length);
            if (replaceStart >= cursor)
            {
                sb.Append(text, cursor, replaceStart - cursor);
            }
            else
            {
                // Compound match consumed characters already copied since previous match.
                var rollback = cursor - replaceStart;
                if (rollback <= sb.Length) sb.Length -= rollback;
            }
            sb.Append(mappedName);
            cursor = replaceEnd;
        }

        if (sb == null) return text;
        if (cursor < text.Length) sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString();
    }

    private static bool IsAsciiWord(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c >= 128 || !(char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.')) return false;
        }
        return s.Length > 0;
    }

    private static bool IsAsciiWordChar(char c) =>
        (uint)(c - 'A') <= ('Z' - 'A') || (uint)(c - 'a') <= ('z' - 'a') || (uint)(c - '0') <= ('9' - '0') || c == '_';

    internal static string BuildFormattedNotesBlob(Session s)
    {
        if (s.Notes is not { } written) return "";
        Dictionary<int, string>? names = (s.VoiceNames != null || s.VoiceGuesses != null) ? FastSpeakerNames(s) : null;
        var sb = new StringBuilder(512);

        void AppendRaw(string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (sb.Length > 0) sb.Append('\0');
            sb.Append(text);
        }

        void AppendFormatted(string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (sb.Length > 0) sb.Append('\0');
            sb.Append(names is { Count: > 0 } ? FastFormatNameMode(text, names) : text);
        }

        AppendFormatted(written.Title);
        AppendFormatted(written.Summary);

        var topics = written.Topics;
        for (var i = 0; i < topics.Count; i++)
        {
            var t = topics[i];
            AppendFormatted(t.Title);
            AppendFormatted(t.Summary);
            for (var p = 0; p < t.Points.Count; p++) AppendFormatted(t.Points[p]);
            if (t.Fishbone is { } f)
            {
                AppendFormatted(f.Question);
                for (var b = 0; b < f.Branches.Count; b++)
                {
                    AppendFormatted(f.Branches[b].Label);
                    AppendFormatted(f.Branches[b].Detail);
                }
            }
        }

        foreach (var part in written.Parts())
        {
            AppendRaw(part.Title);
            var items = part.Items;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                AppendFormatted(item.Text);
                AppendFormatted(item.Owner);
                AppendRaw(item.Due);
            }
        }

        var terms = written.Terms;
        for (var i = 0; i < terms.Count; i++)
        {
            var term = terms[i];
            AppendRaw(term.Name);
            AppendFormatted(term.Note);
            for (var h = 0; h < term.Heard.Count; h++) AppendRaw(term.Heard[h]);
        }

        return sb.ToString();
    }

    private const int BigramFilterWords = 64; // 4,096 bits = 512 bytes per session
    private const int BigramFilterMask = (BigramFilterWords * 64) - 1;

    private static int FoldBigramChar(char c) =>
        c <= 0x7F
            ? ((uint)(c - 'a') <= ('z' - 'a') ? c - 32 : c)
            : (c is >= '\u2E80' and <= '\uD7AF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFFEF'
                ? c
                : char.ToUpperInvariant(c));

    private static void AddTextBigrams(ulong[] filter, string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length < 2) return;
        var span = text.AsSpan();
        var prev = FoldBigramChar(span[0]);
        var prevNull = span[0] == '\0';
        for (var i = 1; i < span.Length; i++)
        {
            var c = span[i];
            var curNull = c == '\0';
            var cur = FoldBigramChar(c);
            if (!prevNull && !curNull)
            {
                var h = ((prev * 31) ^ (cur * 131)) & BigramFilterMask;
                filter[h >> 6] |= 1UL << (h & 63);
            }
            prev = cur;
            prevNull = curNull;
        }
    }

    private static ulong[] BuildBigramFilter(string displayTitle, TranscriptLine[] lines, string formattedNotesBlob)
    {
        var filter = new ulong[BigramFilterWords];
        AddTextBigrams(filter, displayTitle);
        AddTextBigrams(filter, formattedNotesBlob);
        for (var i = 0; i < lines.Length; i++)
        {
            AddTextBigrams(filter, lines[i].Src);
            AddTextBigrams(filter, lines[i].Dst);
        }
        return filter;
    }

    internal static bool MayContainByBigram(ulong[]? filter, ReadOnlySpan<char> query)
    {
        if (filter == null || query.Length < 2) return true;
        for (var i = 0; i < query.Length; i++)
        {
            var c = query[i];
            if (char.IsSurrogate(c) || c is '\u0130' or '\u0131' or '\u017F' or '\u212A' or '\0')
                return true;
        }
        var prev = FoldBigramChar(query[0]);
        for (var i = 1; i < query.Length; i++)
        {
            var cur = FoldBigramChar(query[i]);
            var h = ((prev * 31) ^ (cur * 131)) & BigramFilterMask;
            if ((filter[h >> 6] & (1UL << (h & 63))) == 0) return false;
            prev = cur;
        }
        return true;
    }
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

    public sealed record WalLinePatch(
        string? Src = null,
        string? Dst = null,
        bool ClearDst = false,
        string? SrcLang = null,
        string? DstLang = null,
        double? End = null,
        int? Voice = null,
        bool ClearVoice = false,
        List<LineFix>? Fixes = null,
        bool ClearFixes = false,
        bool? Starred = null,
        bool ClearStarred = false);

    internal sealed class WalEntry
    {
        public string Op { get; set; } = "";
        public string? LineId { get; set; }
        public TranscriptLine? Line { get; set; }
        public bool? ViaMicrophone { get; set; }
        public bool? ManualSpeaker { get; set; }
        public bool? ManualText { get; set; }
        public DateTime? ManualSpeakerAt { get; set; }
        public DateTime? ManualTextAt { get; set; }
        public string? Src { get; set; }
        public string? Dst { get; set; }
        public bool? ClearDst { get; set; }
        public string? SrcLang { get; set; }
        public string? DstLang { get; set; }
        public double? End { get; set; }
        public int? Voice { get; set; }
        public bool? ClearVoice { get; set; }
        public List<LineFix>? Fixes { get; set; }
        public bool? ClearFixes { get; set; }
        public bool? Starred { get; set; }
        public bool? ClearStarred { get; set; }
        public DateTime? DeletedAtUtc { get; set; }
        public int? FromVoice { get; set; }
        public int? IntoVoice { get; set; }
        public string? SessionId { get; set; }
        public string? Title { get; set; }
        public DateTime? StartedAt { get; set; }
        public bool? AutomaticNotesDisabled { get; set; }

        public static WalEntry ForMeta(Session s) => new()
        {
            Op = "meta",
            SessionId = s.Id,
            Title = s.Title,
            StartedAt = s.StartedAt,
            AutomaticNotesDisabled = s.AutomaticNotesDisabled ? true : null,
        };

        public static WalEntry ForUpsert(TranscriptLine line) => new()
        {
            Op = "upsert",
            LineId = line.Id,
            Line = line.ForNotes(),
            ViaMicrophone = line.ViaMicrophone ? true : null,
            ManualSpeaker = line.ManualSpeaker ? true : null,
            ManualText = line.ManualText ? true : null,
            ManualSpeakerAt = line.ManualSpeakerAt,
            ManualTextAt = line.ManualTextAt,
        };

        public static WalEntry ForPatch(string lineId, WalLinePatch patch) => new()
        {
            Op = "patch",
            LineId = lineId,
            Src = patch.Src,
            Dst = patch.Dst,
            ClearDst = patch.ClearDst ? true : null,
            SrcLang = patch.SrcLang,
            DstLang = patch.DstLang,
            End = patch.End,
            Voice = patch.Voice,
            ClearVoice = patch.ClearVoice ? true : null,
            Fixes = patch.Fixes?.Select(f => new LineFix { From = f.From, To = f.To }).ToList(),
            ClearFixes = patch.ClearFixes ? true : null,
            Starred = patch.Starred,
            ClearStarred = patch.ClearStarred ? true : null,
        };

        public static WalEntry ForDelete(string lineId, DateTime deletedAtUtc) => new()
        {
            Op = "delete",
            LineId = lineId,
            DeletedAtUtc = deletedAtUtc,
        };

        public static WalEntry ForVoiceMerge(int fromVoice, int intoVoice) => new()
        {
            Op = "voiceMerge",
            FromVoice = fromVoice,
            IntoVoice = intoVoice,
        };
    }

    internal readonly record struct TodoSessionMeta(
        string Id,
        string DisplayTitle,
        DateTime StartedAt,
        MeetingNotes? Notes,
        string? GroupId,
        bool IsArchived,
        long EditVersion,
        Session.CachedNoteEvidenceItem[]? NoteEvidences = null);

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

    private const string WalFileName = "lines.wal.jsonl";
    private const string IndexFileName = "index.json";
    private const string PendingDeletesFileName = ".pending-deletes.json";
    private const int MaxSaveRetries = 5;

    private readonly object gate = new();
    private readonly Dictionary<string, Session> byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> lastSavedVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> walCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> saveFailureCounts = new(StringComparer.Ordinal);
    private readonly IndexedSessionList sessions;
    private readonly string root;
    private readonly string fullRoot;
    private Timer? saveTimer;
    private readonly HashSet<string> dirty = [];
    private long storeMutationVersion;

    internal int WalCheckpointThreshold { get; set; } = 200;
    internal long StoreMutationVersion => Volatile.Read(ref storeMutationVersion);
    public string? LiveId { get; private set; }
    public string? LastSaveError { get; private set; }
    public int ConsecutiveSaveFailures { get; private set; }
    public event Action? Changed;
    public event Action<string>? SessionDeleted;
    public event Action<string, Exception>? SaveFailed;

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

    private static SessionSummary ToSummaryLocked(Session s) => s.GetOrBuildSummary();

    /// Lightweight metadata snapshot for TodoCenter across meetings with a single lock acquisition
    /// and zero VoiceNames/VoiceGuesses/Lines clones.
    internal List<TodoSessionMeta> GetTodoMetadataSnapshots(bool includeArchived, bool includeNoteEvidence = false)
    {
        lock (gate)
        {
            var list = new List<TodoSessionMeta>(sessions.Count);
            for (var i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                var orgEntry = organization.Sessions.GetValueOrDefault(s.Id);
                var archived = orgEntry?.Archived ?? false;
                if (!includeArchived && archived) continue;
                var evidences = includeNoteEvidence ? s.GetOrBuildNoteEvidenceItems() : null;
                list.Add(new TodoSessionMeta(s.Id, s.DisplayTitle, s.StartedAt, s.Notes, orgEntry?.GroupId, archived, s.EditVersion, evidences));
            }
            return list;
        }
    }

    /// Finds specific transcript lines by ID across meetings without cloning full Sessions or computing SHA-256.
    internal List<(TodoSessionMeta Meta, TranscriptLine Line)> FindLinesByIds(HashSet<string> lineIds)
    {
        var hits = new List<(TodoSessionMeta Meta, TranscriptLine Line)>();
        if (lineIds.Count == 0) return hits;
        var singleId = lineIds.Count == 1 ? lineIds.First() : null;
        lock (gate)
        {
            for (var i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                var ls = s.Lines;
                for (var j = 0; j < ls.Count; j++)
                {
                    var line = ls[j];
                    var matched = singleId != null
                        ? string.Equals(line.Id, singleId, StringComparison.Ordinal)
                        : lineIds.Contains(line.Id);
                    if (!matched) continue;
                    var orgEntry = organization.Sessions.GetValueOrDefault(s.Id);
                    var meta = new TodoSessionMeta(s.Id, s.DisplayTitle, s.StartedAt, s.Notes, orgEntry?.GroupId, orgEntry?.Archived ?? false, s.EditVersion);
                    hits.Add((meta, line.ForNotes()));
                }
            }
        }
        return hits;
    }

    /// Returns a cached thread-safe search view for `session` without cloning Lines or Dictionaries on cache hit.
    internal Session.CachedSearchState GetSearchState(Session session)
    {
        lock (gate) return session.GetOrBuildSearchState(buildBigramFilter: true);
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

    /// Reads the lightweight summary index (`index.json`) directly from disk in O(summaries) without
    /// loading transcript lines, returning null when absent or unreadable.
    public static IReadOnlyList<SessionSummary>? TryReadIndex(string rootFolder)
    {
        if (string.IsNullOrWhiteSpace(rootFolder)) return null;
        var indexPath = Path.Combine(rootFolder, IndexFileName);
        if (!File.Exists(indexPath)) return null;
        try
        {
            using var fs = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.SequentialScan);
            var idx = JsonSerializer.Deserialize<StoreIndexFile>(fs, Json.Options);
            if (idx == null || idx.Version != 1 || idx.Entries == null) return null;
            var result = new List<SessionSummary>(idx.Entries.Count);
            foreach (var e in idx.Entries)
            {
                if (e == null || !MeetingAccess.Valid(e.Id)) continue;
                var duration = (e.EndedAt ?? DateTime.UtcNow).ToUniversalTime() - e.StartedAt.ToUniversalTime();
                result.Add(new SessionSummary(
                    e.Id, e.Title, e.DisplayTitle, e.Renamed, e.StartedAt, e.EndedAt, duration,
                    e.LineCount, e.SpeakerCount, e.HasAudio, e.HasNotes, e.HasUserNotes, e.Preview, 0, 1));
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Debug($"store: index read skipped ({ex.GetType().Name})");
            return null;
        }
    }

    /// Persists the lightweight summary index (`index.json`) atomically with `Flush(true)`.
    public void SaveIndex()
    {
        List<StoreIndexEntry> entries;
        lock (gate)
        {
            entries = new List<StoreIndexEntry>(sessions.Count);
            for (var i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                var summary = ToSummaryLocked(s);
                long fileLen = 0;
                long writeTicks = 0;
                try
                {
                    var info = new FileInfo(Path.Combine(Folder(s.Id), "session.json"));
                    if (info.Exists)
                    {
                        fileLen = info.Length;
                        writeTicks = info.LastWriteTimeUtc.Ticks;
                    }
                }
                catch { }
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

    private Dictionary<string, StoreIndexEntry>? ReadIndexMap()
    {
        var indexPath = Path.Combine(root, IndexFileName);
        if (!File.Exists(indexPath)) return null;
        try
        {
            using var fs = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.SequentialScan);
            var idx = JsonSerializer.Deserialize<StoreIndexFile>(fs, Json.Options);
            if (idx == null || idx.Version != 1 || idx.Entries == null) return null;
            var map = new Dictionary<string, StoreIndexEntry>(idx.Entries.Count, StringComparer.Ordinal);
            foreach (var e in idx.Entries)
                if (e != null && MeetingAccess.Valid(e.Id)) map[e.Id] = e;
            return map;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Debug($"store: index unavailable ({ex.GetType().Name})");
            return null;
        }
    }

    private HashSet<string> LoadAndPrunePendingDeletes()
    {
        var path = Path.Combine(root, PendingDeletesFileName);
        if (!File.Exists(path)) return [];
        HashSet<string> pending;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
            var list = JsonSerializer.Deserialize<List<string>>(fs, Json.Options);
            pending = list == null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(list.Where(MeetingAccess.Valid), StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }

        if (pending.Count == 0)
        {
            try { File.Delete(path); } catch { }
            return pending;
        }

        var remaining = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in pending)
        {
            try
            {
                var folder = Folder(id);
                if (Directory.Exists(folder))
                    Directory.Delete(folder, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                remaining.Add(id);
            }
        }

        if (remaining.Count != pending.Count)
            WritePendingDeletesFile(remaining);
        return remaining;
    }

    private void RecordPendingDeletesLocked(IEnumerable<string> ids)
    {
        var path = Path.Combine(root, PendingDeletesFileName);
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (File.Exists(path))
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
                if (JsonSerializer.Deserialize<List<string>>(fs, Json.Options) is { } existing)
                    foreach (var id in existing) if (MeetingAccess.Valid(id)) set.Add(id);
            }
            catch { }
        }
        foreach (var id in ids)
            if (MeetingAccess.Valid(id)) set.Add(id);
        WritePendingDeletesFile(set);
    }

    private void WritePendingDeletesFile(HashSet<string> ids)
    {
        var path = Path.Combine(root, PendingDeletesFileName);
        if (ids.Count == 0)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            return;
        }
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096))
            {
                JsonSerializer.Serialize(fs, ids.ToList(), Json.Options);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"store: pending delete ledger update failed ({ex.GetType().Name})");
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private void Load()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        LoadAll();
        Log.Debug($"store: {sessions.Count} meetings, {sessions.Sum(s => s.Lines.Count)} lines loaded in {watch.ElapsedMilliseconds} ms");
    }

    private static (Session Session, bool ReplayedWal)? LoadSessionFromDirectory(
        string dir,
        Dictionary<string, StoreIndexEntry>? indexMap,
        HashSet<string> pendingDeletes)
    {
        var dirName = Path.GetFileName(dir);
        if (dirName.Split(".pending-") is [var receipt, var nonce] &&
            Guid.TryParseExact(receipt, "N", out _) && Guid.TryParseExact(nonce, "N", out _))
            return null;
        if (pendingDeletes.Count > 0 && pendingDeletes.Contains(dirName))
            return null;

        var file = Path.Combine(dir, "session.json");
        var walFile = Path.Combine(dir, WalFileName);
        var hasSession = File.Exists(file);
        var hasWal = File.Exists(walFile);
        if (!hasSession && !hasWal) return null;

        Session? s = null;
        long fileLen = 0;
        long fileWriteTicks = 0;

        if (hasSession)
        {
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
                fileLen = fs.Length;
                s = JsonSerializer.Deserialize<Session>(fs, Json.Options);
                if (indexMap != null && !hasWal)
                    fileWriteTicks = File.GetLastWriteTimeUtc(file).Ticks;
            }
            catch (Exception e)
            {
                if (!hasWal)
                {
                    Log.Debug($"store: could not read {dirName}: {e.GetType().Name}");
                    return null;
                }
            }
        }

        if (s != null && !MeetingAccess.Valid(s.Id))
            return null;

        if (s != null)
        {
            LoadTagsFast(dir, s);
            LoadDeletedLinesFast(dir, s);
        }

        var replayedWal = false;
        if (hasWal)
        {
            replayedWal = ReplayWalFile(walFile, dirName, ref s);
        }

        if (s == null || !MeetingAccess.Valid(s.Id))
            return null;

        s.EndedAt ??= s.Lines.Count > 0 ? s.StartedAt.AddSeconds(s.Lines[^1].T + 5) : s.StartedAt;

        if (!replayedWal && indexMap != null && indexMap.TryGetValue(s.Id, out var idx)
            && idx.FileLength == fileLen
            && idx.FileWriteTicksUtc == fileWriteTicks
            && idx.LineCount == s.Lines.Count
            && idx.EndedAt == s.EndedAt)
        {
            var seeded = new SessionSummary(
                s.Id, idx.Title, idx.DisplayTitle, idx.Renamed, idx.StartedAt, idx.EndedAt,
                s.Duration, idx.LineCount, idx.SpeakerCount, idx.HasAudio, idx.HasNotes, idx.HasUserNotes,
                idx.Preview, s.EditVersion, s.NotesVersion);
            s.SeedSummaryCache(seeded);
        }

        return (s, replayedWal);
    }

    private static void LoadTagsFast(string folder, Session session)
    {
        var file = Path.Combine(folder, "line-tags.json");
        if (!File.Exists(file)) return;
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            var tags = JsonSerializer.Deserialize<LineTag[]>(fs, Json.Options);
            if (tags == null || tags.Any(t => t == null || string.IsNullOrEmpty(t.Id))) throw new JsonException();
            var index = new Dictionary<(string Id, double At), LineTag>(tags.Length);
            for (var i = 0; i < tags.Length; i++)
                index.Add((tags[i].Id, tags[i].At), tags[i]);
            ApplyLineTags(session, index);
            session.TagsUnreadable = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            session.TagsUnreadable = true;
            Log.Debug($"store: line tags unavailable ({ex.GetType().Name})");
        }
    }

    private static void LoadDeletedLinesFast(string folder, Session session)
    {
        var file = Path.Combine(folder, "deleted-lines.json");
        if (!File.Exists(file)) return;
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, FileOptions.SequentialScan);
            var deleted = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(fs, PreciseTagJsonOptions);
            if (deleted == null || deleted.Count == 0) return;
            session.DeletedLines = new Dictionary<string, DateTime>(deleted, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            Log.Debug($"store: deleted lines unavailable ({ex.GetType().Name})");
        }
    }

    private static bool ReplayWalFile(string walPath, string fallbackSessionId, ref Session? session)
    {
        var applied = false;
        try
        {
            using var fs = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 16384, FileOptions.SequentialScan);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            string? raw;
            while ((raw = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                WalEntry? entry;
                try
                {
                    entry = JsonSerializer.Deserialize<WalEntry>(raw, PreciseTagJsonOptions);
                }
                catch (JsonException)
                {
                    // Power loss can leave a partial final WAL line; skip corrupt tail cleanly.
                    Log.Debug($"store: skipping truncated WAL record in {fallbackSessionId}");
                    continue;
                }
                if (entry == null || string.IsNullOrEmpty(entry.Op)) continue;

                if (entry.Op == "meta")
                {
                    if (session == null && MeetingAccess.Valid(entry.SessionId ?? fallbackSessionId))
                    {
                        var sid = entry.SessionId ?? fallbackSessionId;
                        var started = entry.StartedAt ?? DateTime.UtcNow;
                        session = new Session
                        {
                            Id = sid,
                            Title = string.IsNullOrEmpty(entry.Title) ? Session.DefaultTitle(started) : entry.Title,
                            StartedAt = started,
                            AutomaticNotesDisabled = entry.AutomaticNotesDisabled == true,
                        };
                        applied = true;
                    }
                    continue;
                }

                if (session == null)
                {
                    if (!MeetingAccess.Valid(fallbackSessionId)) continue;
                    var started = DateTime.UtcNow;
                    session = new Session
                    {
                        Id = fallbackSessionId,
                        Title = Session.DefaultTitle(started),
                        StartedAt = started,
                    };
                }

                if (ApplyWalEntry(session, entry))
                    applied = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"store: WAL read failed for {fallbackSessionId} ({ex.GetType().Name})");
        }
        return applied;
    }

    private static bool ApplyWalEntry(Session s, WalEntry entry)
    {
        switch (entry.Op)
        {
            case "upsert":
            {
                var line = entry.Line;
                if (line == null || string.IsNullOrEmpty(line.Id)) return false;
                if (entry.ViaMicrophone.HasValue) line.ViaMicrophone = entry.ViaMicrophone.Value;
                if (entry.ManualSpeaker.HasValue) line.ManualSpeaker = entry.ManualSpeaker.Value;
                if (entry.ManualText.HasValue) line.ManualText = entry.ManualText.Value;
                if (entry.ManualSpeakerAt.HasValue) line.ManualSpeakerAt = entry.ManualSpeakerAt;
                if (entry.ManualTextAt.HasValue) line.ManualTextAt = entry.ManualTextAt;
                UpsertLineInList(s.Lines, line);
                s.DeletedLines?.Remove(line.Id);
                s.EditVersion++;
                return true;
            }
            case "patch":
            {
                if (string.IsNullOrEmpty(entry.LineId)) return false;
                TranscriptLine? target = null;
                for (var i = s.Lines.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(s.Lines[i].Id, entry.LineId, StringComparison.Ordinal))
                    {
                        target = s.Lines[i];
                        break;
                    }
                }
                if (target == null) return false;
                if (entry.Src != null) target.Src = entry.Src;
                if (entry.ClearDst == true) target.Dst = null;
                else if (entry.Dst != null) target.Dst = entry.Dst;
                if (entry.SrcLang != null) target.SrcLang = entry.SrcLang;
                if (entry.DstLang != null) target.DstLang = entry.DstLang;
                if (entry.End.HasValue) target.End = entry.End;
                if (entry.ClearVoice == true) target.Voice = null;
                else if (entry.Voice.HasValue) target.Voice = entry.Voice;
                if (entry.ClearFixes == true) target.Fixes = null;
                else if (entry.Fixes != null) target.Fixes = entry.Fixes;
                if (entry.ClearStarred == true) target.Starred = null;
                else if (entry.Starred.HasValue) target.Starred = entry.Starred;
                if (entry.ViaMicrophone.HasValue) target.ViaMicrophone = entry.ViaMicrophone.Value;
                if (entry.ManualSpeaker.HasValue) target.ManualSpeaker = entry.ManualSpeaker.Value;
                if (entry.ManualText.HasValue) target.ManualText = entry.ManualText.Value;
                if (entry.ManualSpeakerAt.HasValue) target.ManualSpeakerAt = entry.ManualSpeakerAt;
                if (entry.ManualTextAt.HasValue) target.ManualTextAt = entry.ManualTextAt;
                s.EditVersion++;
                return true;
            }
            case "delete":
            {
                if (string.IsNullOrEmpty(entry.LineId)) return false;
                s.Lines.RemoveAll(l => string.Equals(l.Id, entry.LineId, StringComparison.Ordinal));
                (s.DeletedLines ??= new(StringComparer.Ordinal))[entry.LineId] = entry.DeletedAtUtc ?? DateTime.UtcNow;
                s.EditVersion++;
                return true;
            }
            case "voiceMerge":
            {
                if (entry.FromVoice is { } from && entry.IntoVoice is { } into && from != into)
                {
                    SpeakerLabels.MergeVoice(s, from, into);
                    s.EditVersion++;
                    return true;
                }
                return false;
            }
            default:
                return false;
        }
    }

    private static void UpsertLineInList(List<TranscriptLine> lines, TranscriptLine line)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (string.Equals(lines[i].Id, line.Id, StringComparison.Ordinal))
            {
                lines[i] = line;
                return;
            }
        }
        var at = lines.Count;
        while (at > 0 && lines[at - 1].T > line.T) at--;
        lines.Insert(at, line);
    }

    private void LoadAll()
    {
        var pendingDeletes = LoadAndPrunePendingDeletes();
        var indexMap = ReadIndexMap();
        var dirs = Directory.GetDirectories(root);
        var loaded = new ConcurrentBag<(Session Session, bool ReplayedWal)>();

        if (dirs.Length >= 4)
        {
            var maxDop = Math.Clamp(Environment.ProcessorCount, 2, 16);
            Parallel.ForEach(dirs, new ParallelOptions { MaxDegreeOfParallelism = maxDop }, dir =>
            {
                try
                {
                    if (LoadSessionFromDirectory(dir, indexMap, pendingDeletes) is { } item)
                        loaded.Add(item);
                }
                catch (Exception e)
                {
                    Log.Debug($"store: could not read {Path.GetFileName(dir)}: {e.GetType().Name}");
                }
            });
        }
        else
        {
            for (var i = 0; i < dirs.Length; i++)
            {
                try
                {
                    if (LoadSessionFromDirectory(dirs[i], indexMap, pendingDeletes) is { } item)
                        loaded.Add(item);
                }
                catch (Exception e)
                {
                    Log.Debug($"store: could not read {Path.GetFileName(dirs[i])}: {e.GetType().Name}");
                }
            }
        }

        List<string>? walIdsToCompact = null;
        foreach (var (s, replayedWal) in loaded)
        {
            sessions.Add(s);
            if (replayedWal)
                (walIdsToCompact ??= []).Add(s.Id);
        }
        sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
        byId.Clear();
        for (var i = sessions.Count - 1; i >= 0; i--)
            byId[sessions[i].Id] = sessions[i];

        // Compact recovered WAL journals into session.json so crash recovery self-heals immediately.
        if (walIdsToCompact != null)
        {
            foreach (var id in walIdsToCompact)
                SaveNow(id);
        }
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
            Interlocked.Increment(ref storeMutationVersion);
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
            Interlocked.Increment(ref storeMutationVersion);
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
                walCounts.Remove(s.Id);
                saveFailureCounts.Remove(s.Id);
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
            Interlocked.Increment(ref storeMutationVersion);
            dirty.Add(id);
        }
        ScheduleSave();
        Changed?.Invoke();
    }

    /// Appends or replaces a single transcript line via the durable Upsert/Patch WAL (`lines.wal.jsonl`)
    /// without rewriting the entire `session.json`, checkpointing automatically at `WalCheckpointThreshold`.
    public bool UpsertLine(string id, TranscriptLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(line.Id)) return false;
        return MutateLiveLineWithWal(id, s =>
        {
            UpsertLineInList(s.Lines, line);
            s.DeletedLines?.Remove(line.Id);
            return WalEntry.ForUpsert(line);
        });
    }

    /// Applies an incremental patch to an existing transcript line via `lines.wal.jsonl` + `Flush(true)`.
    public bool PatchLine(string id, string lineId, Func<TranscriptLine, WalLinePatch?> buildPatch)
    {
        ArgumentNullException.ThrowIfNull(buildPatch);
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(lineId)) return false;
        return MutateLiveLineWithWal(id, s =>
        {
            TranscriptLine? line = null;
            for (var i = s.Lines.Count - 1; i >= 0; i--)
            {
                if (string.Equals(s.Lines[i].Id, lineId, StringComparison.Ordinal))
                {
                    line = s.Lines[i];
                    break;
                }
            }
            if (line == null) return null;
            var patch = buildPatch(line);
            if (patch == null) return null;
            if (patch.Src != null) line.Src = patch.Src;
            if (patch.ClearDst) line.Dst = null;
            else if (patch.Dst != null) line.Dst = patch.Dst;
            if (patch.SrcLang != null) line.SrcLang = patch.SrcLang;
            if (patch.DstLang != null) line.DstLang = patch.DstLang;
            if (patch.End.HasValue) line.End = patch.End;
            if (patch.ClearVoice) line.Voice = null;
            else if (patch.Voice.HasValue) line.Voice = patch.Voice;
            if (patch.ClearFixes) line.Fixes = null;
            else if (patch.Fixes != null) line.Fixes = patch.Fixes;
            if (patch.ClearStarred) line.Starred = null;
            else if (patch.Starred.HasValue) line.Starred = patch.Starred;
            return WalEntry.ForPatch(lineId, patch);
        });
    }

    /// Removes a single transcript line via `lines.wal.jsonl` delete op + `Flush(true)`.
    public bool DeleteLineWal(string id, string lineId)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrWhiteSpace(lineId)) return false;
        return MutateLiveLineWithWal(id, s =>
        {
            var removed = s.Lines.RemoveAll(l => string.Equals(l.Id, lineId, StringComparison.Ordinal)) > 0;
            if (!removed) return null;
            var deletedAt = DateTime.UtcNow;
            (s.DeletedLines ??= new(StringComparer.Ordinal))[lineId] = deletedAt;
            return WalEntry.ForDelete(lineId, deletedAt);
        });
    }

    /// Merges speaker voice `from` into `into` and logs a `voiceMerge` WAL record + `Flush(true)`.
    public bool MergeVoiceWal(string id, int from, int into, bool checkProtected = false)
    {
        if (string.IsNullOrEmpty(id) || from == into) return false;
        return MutateLiveLineWithWal(id, s =>
        {
            if (checkProtected)
            {
                var keep = SpeakerLabels.ProtectedVoices(s);
                if (keep.Contains(from) || keep.Contains(into)) return null;
            }
            SpeakerLabels.MergeVoice(s, from, into);
            return WalEntry.ForVoiceMerge(from, into);
        });
    }

    /// Atomically compacts any pending WAL entries for `id` back into `session.json` and removes `lines.wal.jsonl`.
    public void CheckpointWal(string id) => SaveNow(id);

    internal bool MutateLiveLineWithWal(string id, Func<Session, WalEntry?> change)
    {
        if (string.IsNullOrEmpty(id)) return false;
        Exception? walError = null;
        var changed = false;
        lock (saveGate)
        {
            WalEntry? entry;
            WalEntry? metaEntry = null;
            string folder;
            var needCheckpoint = false;
            lock (gate)
            {
                if (!byId.TryGetValue(id, out var s)) return false;
                entry = change(s);
                if (entry == null) return false;
                s.EditVersion++;
                Interlocked.Increment(ref storeMutationVersion);
                folder = Folder(id);
                var count = walCounts.GetValueOrDefault(id) + 1;
                walCounts[id] = count;
                needCheckpoint = count >= Math.Max(1, WalCheckpointThreshold);
                if (!File.Exists(Path.Combine(folder, "session.json")) && !File.Exists(Path.Combine(folder, WalFileName)))
                    metaEntry = WalEntry.ForMeta(s);
                changed = true;
            }

            if (needCheckpoint)
            {
                SaveSnapshotLocked(id);
            }
            else
            {
                try
                {
                    AppendWalRecordsLocked(folder, metaEntry, entry);
                    lock (gate)
                    {
                        saveFailureCounts.Remove(id);
                        ConsecutiveSaveFailures = 0;
                        LastSaveError = null;
                    }
                }
                catch (Exception e)
                {
                    walError = e;
                    Log.Debug($"store: WAL append failed ({e.GetType().Name})");
                    var retryDelayMs = -1;
                    lock (gate)
                    {
                        if (byId.ContainsKey(id))
                        {
                            dirty.Add(id);
                            var failures = saveFailureCounts.GetValueOrDefault(id) + 1;
                            saveFailureCounts[id] = failures;
                            ConsecutiveSaveFailures = failures;
                            LastSaveError = e.Message;
                            if (!IsDiskFull(e) && failures < MaxSaveRetries)
                                retryDelayMs = Math.Min(30_000, 2000 * (1 << (failures - 1)));
                        }
                    }
                    if (retryDelayMs > 0) ScheduleSave(retryDelayMs);
                }
            }
        }
        if (walError != null)
        {
            try { SaveFailed?.Invoke(id, walError); } catch { }
        }
        if (changed) Changed?.Invoke();
        return changed;
    }

    private static void AppendWalRecordsLocked(string folder, WalEntry? metaEntry, WalEntry entry)
    {
        Directory.CreateDirectory(folder);
        var walPath = Path.Combine(folder, WalFileName);
        using var fs = new FileStream(walPath, FileMode.Append, FileAccess.Write, FileShare.Read, 4096);
        if (metaEntry != null)
        {
            JsonSerializer.Serialize(fs, metaEntry, PreciseTagJsonOptions);
            fs.WriteByte((byte)'\n');
        }
        JsonSerializer.Serialize(fs, entry, PreciseTagJsonOptions);
        fs.WriteByte((byte)'\n');
        fs.Flush(flushToDisk: true);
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
            using (var fs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                fs.Write(imageBytes);
                fs.Flush(flushToDisk: true);
            }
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
                Interlocked.Increment(ref storeMutationVersion);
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
                Interlocked.Increment(ref storeMutationVersion);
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
            var copy = new Session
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
            copy.AdoptSearchCacheFrom(s);
            return copy;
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
                walCounts.Remove(id);
                saveFailureCounts.Remove(id);
                Interlocked.Increment(ref storeMutationVersion);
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
        MeetingSnapshot.Sanitize(copy);
        lock (saveGate)
        lock (gate)
        {
            if (LiveId == copy.Id) return false;
            if (MeetingSnapshot.IsReparsePoint(folder)) return false;
            var prior = byId.GetValueOrDefault(copy.Id);
            // Deletion can occur while a remote download or conflict merge is in flight.
            if (prior?.VoiceVectors is { Count: 0 })
                copy.VoiceVectors = new();
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "session.json");
            var tmp = file + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                {
                    JsonSerializer.Serialize(fs, copy, Json.Options);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmp, file, true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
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
            SaveTagsDurable(folder, LineTags(copy));
            SaveDeletedLinesDurable(folder, copy.DeletedLines);
            TryDeleteWalFile(folder);
            walCounts.Remove(copy.Id);
            copy.TagsUnreadable = false;
            lastSavedVersions[copy.Id] = copy.EditVersion;
            sessions.RemoveAll(s => s.Id == copy.Id);
            sessions.Add(copy);
            sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
            dirty.Remove(copy.Id);
            Interlocked.Increment(ref storeMutationVersion);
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
            walCounts.Remove(id);
            saveFailureCounts.Remove(id);
            Interlocked.Increment(ref storeMutationVersion);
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

    private void ScheduleSave(int delayMs = 2000)
    {
        lock (gate)
        {
            saveTimer ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
            saveTimer.Change(delayMs, Timeout.Infinite);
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
        Exception? saveError;
        lock (saveGate) saveError = SaveSnapshotLocked(id);
        if (saveError != null)
        {
            try { SaveFailed?.Invoke(id, saveError); } catch { }
        }
    }

    private static void SaveTagsDurable(string folder, List<LineTag> tags)
    {
        var file = Path.Combine(folder, "line-tags.json");
        if (tags.Count == 0 && !File.Exists(file)) return;
        var tmp = file + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 16384))
            {
                JsonSerializer.Serialize(fs, tags, Json.Options);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, file, true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private static void SaveDeletedLinesDurable(string folder, Dictionary<string, DateTime>? deleted)
    {
        var file = Path.Combine(folder, "deleted-lines.json");
        if (deleted == null || deleted.Count == 0)
        {
            if (File.Exists(file))
                try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return;
        }
        var tmp = file + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 8192))
            {
                JsonSerializer.Serialize(fs, deleted, PreciseTagJsonOptions);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, file, true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private static void TryDeleteWalFile(string folder)
    {
        var wal = Path.Combine(folder, WalFileName);
        if (!File.Exists(wal)) return;
        try { File.Delete(wal); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static bool IsDiskFull(Exception e)
    {
        if (e is not IOException ioEx) return false;
        var winErr = ioEx.HResult & 0xFFFF;
        if (winErr is 0x0070 or 0x0027 || ioEx.HResult == 28) return true;
        var msg = ioEx.Message;
        return msg.Contains("not enough space", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("disk full", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("no space left", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadLineTagsOffLock(string folder, out Dictionary<(string Id, double At), LineTag>? index)
    {
        index = null;
        var file = Path.Combine(folder, "line-tags.json");
        if (!File.Exists(file)) return false;
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 16384, FileOptions.SequentialScan);
            var tags = JsonSerializer.Deserialize<LineTag[]>(fs, Json.Options);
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

    private Exception? SaveSnapshotLocked(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        Session? snapshot;
        string folder;
        bool tagsUnreadable;
        long version;
        lock (gate)
        {
            if (!byId.TryGetValue(id, out var s)) return null;
            folder = Folder(id);
            tagsUnreadable = s.TagsUnreadable;
            version = s.EditVersion;
            dirty.Remove(id);
            var hasPendingWal = walCounts.GetValueOrDefault(id) > 0 || File.Exists(Path.Combine(folder, WalFileName));
            if (!tagsUnreadable && !hasPendingWal
                && lastSavedVersions.TryGetValue(id, out var savedVer) && savedVer == version
                && File.Exists(Path.Combine(folder, "session.json")))
                return null;
            snapshot = SnapshotLocked(s, freezeLines: true);
        }

        if (tagsUnreadable && TryReadLineTagsOffLock(folder, out var tagIndex) && tagIndex != null)
        {
            bool versionChanged = false;
            lock (gate)
            {
                if (!byId.TryGetValue(id, out var live)) return null;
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

        var file = Path.Combine(folder, "session.json");
        var tmp = file + ".tmp";
        try
        {
            var tags = tagsUnreadable ? null : LineTags(snapshot);
            Directory.CreateDirectory(folder);
            // Stream directly to UTF-8 file using Json.Options (preserves UnsafeRelaxedJsonEscaping for CJK) + durable flush.
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                JsonSerializer.Serialize(fs, snapshot, Json.Options);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, file, true);
            if (tags != null) SaveTagsDurable(folder, tags);
            SaveDeletedLinesDurable(folder, snapshot.DeletedLines);
            TryDeleteWalFile(folder);
            lock (gate)
            {
                lastSavedVersions[id] = version;
                walCounts.Remove(id);
                saveFailureCounts.Remove(id);
                ConsecutiveSaveFailures = 0;
                LastSaveError = null;
            }
            return null;
        }
        catch (Exception e)
        {
            Log.Debug($"store: save failed {e.GetType().Name}");
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            var retryDelayMs = -1;
            lock (gate)
            {
                if (byId.ContainsKey(id))
                {
                    dirty.Add(id);
                    var failures = saveFailureCounts.GetValueOrDefault(id) + 1;
                    saveFailureCounts[id] = failures;
                    ConsecutiveSaveFailures = failures;
                    LastSaveError = e.Message;
                    // Stop infinite 2s retry loop on disk-full or persistent failure; next explicit SaveNow/Mutate retries.
                    if (!IsDiskFull(e) && failures < MaxSaveRetries)
                        retryDelayMs = Math.Min(30_000, 2000 * (1 << (failures - 1)));
                }
            }
            if (retryDelayMs > 0) ScheduleSave(retryDelayMs);
            return e;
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
