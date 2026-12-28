using System.Globalization;
using System.Text.RegularExpressions;

namespace Flora;

/// One source meeting included in a merge operation (ordered chronologically).
public sealed record SessionMergeSource(string Id, string Title, DateTime StartedAt, DateTime? EndedAt, int LineCount);

/// One resulting speaker in a merged meeting preview.
public sealed record MergedSpeakerSummary(int MergedVoiceId, string? DisplayName, int SourceFragments, bool AutoUnified);

/// Read-only preview computed before irreversibly merging multiple interrupted meetings.
public sealed record SessionMergePreview(
    IReadOnlyList<SessionMergeSource> Sources,
    string SuggestedTitle,
    int TotalLines,
    int MatchedSpeakerCount,
    int TotalSpeakers,
    IReadOnlyList<MergedSpeakerSummary> Speakers);

/// One manually entered or template-parsed transcript entry to insert into an existing meeting.
public sealed record TranscriptInsertEntry(
    double T,
    string Src,
    string Speaker = "them",
    int? Voice = null,
    string? NewSpeakerName = null,
    string? Dst = null);

/// Parses user-entered timestamps and single/multi-line gap-fill transcript templates.
public static partial class TranscriptInsert
{
    [GeneratedRegex(@"^\s*(?:\[(\d{1,2}:\d{2}(?::\d{2})?)\]|(\d{1,2}:\d{2}(?::\d{2})?))\s+(.+)$")]
    private static partial Regex LeadingClockRegex();

    [GeneratedRegex(@"^\s*([^\s:：]{1,24})\s*[:：]\s*(.+)$")]
    private static partial Regex SpeakerPrefixRegex();

    /// Parses "MM:SS", "HH:MM:SS", or plain seconds into non-negative seconds; returns `fallbackSeconds` on blank/invalid input.
    public static double ParseTimestamp(string? raw, double fallbackSeconds)
    {
        var clean = raw?.Trim() ?? "";
        if (clean.Length == 0) return Math.Max(0, fallbackSeconds);
        if (double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) && double.IsFinite(secs))
            return Math.Max(0, secs);
        var parts = clean.Split(':');
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var s)
            && m >= 0 && s >= 0 && double.IsFinite(s))
        {
            return m * 60.0 + s;
        }
        if (parts.Length == 3
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m3)
            && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s3)
            && h >= 0 && m3 >= 0 && s3 >= 0 && double.IsFinite(s3))
        {
            return h * 3600.0 + m3 * 60.0 + s3;
        }
        return Math.Max(0, fallbackSeconds);
    }

    /// Parses single or multi-line text into chronologically ordered transcript entries.
    /// Supports optional `[MM:SS]` / `MM:SS` timestamps and `发言人: 内容` prefixes when `parseSpeakerPrefix` is true.
    public static List<TranscriptInsertEntry> Parse(
        string? rawText,
        double startT,
        string defaultSpeaker = "them",
        int? defaultVoice = null,
        string? defaultNewSpeakerName = null,
        bool parseSpeakerPrefix = true)
    {
        var result = new List<TranscriptInsertEntry>();
        if (string.IsNullOrWhiteSpace(rawText)) return result;

        var currentT = Math.Max(0, startT);
        var lines = rawText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (var raw in lines)
        {
            var text = raw.Trim();
            if (text.Length == 0) continue;

            var t = currentT;
            var clockMatch = LeadingClockRegex().Match(text);
            if (clockMatch.Success)
            {
                var clockText = clockMatch.Groups[1].Success ? clockMatch.Groups[1].Value : clockMatch.Groups[2].Value;
                t = ParseTimestamp(clockText, currentT);
                text = clockMatch.Groups[3].Value.Trim();
                if (text.Length == 0) continue;
                currentT = Math.Max(currentT, t);
            }

            var speaker = string.Equals(defaultSpeaker, "me", StringComparison.OrdinalIgnoreCase) ? "me" : "them";
            int? voice = speaker == "me" ? null : defaultVoice;
            string? newName = speaker == "me" ? null : (string.IsNullOrWhiteSpace(defaultNewSpeakerName) ? null : defaultNewSpeakerName.Trim());

            if (parseSpeakerPrefix)
            {
                var spMatch = SpeakerPrefixRegex().Match(text);
                if (spMatch.Success)
                {
                    var label = spMatch.Groups[1].Value.Trim();
                    var body = spMatch.Groups[2].Value.Trim();
                    // Avoid misparsing URLs like "https://..." or plain times.
                    if (body.Length > 0 && !body.StartsWith("//", StringComparison.Ordinal))
                    {
                        text = body;
                        if (string.Equals(label, "我", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(label, "me", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(label, "自己", StringComparison.OrdinalIgnoreCase))
                        {
                            speaker = "me";
                            voice = null;
                            newName = null;
                        }
                        else
                        {
                            speaker = "them";
                            voice = null;
                            newName = label;
                        }
                    }
                }
            }

            result.Add(new TranscriptInsertEntry(Math.Round(t, 2), text, speaker, voice, newName));
            currentT = Math.Round(t + 1.0, 2);
        }

        return result;
    }
}

public sealed partial class SessionStore
{
    private const float MergeVoiceSimThreshold = 0.65f;

    /// Optional platform audio concatenator for preserving source recordings as a single `.m4a` on merge.
    public Func<IReadOnlyList<string>, string, bool>? ConcatAudio { get; set; }

    /// Re-opens an ended meeting as the active live session so recording continues into the same record.
    public Session Resume(string id)
    {
        Session resumed;
        lock (gate)
        {
            if (LiveId != null)
                throw new InvalidOperationException("Another meeting is already active.");
            var s = string.IsNullOrEmpty(id) ? null : byId.GetValueOrDefault(id);
            if (s == null)
                throw new ArgumentException("Unknown meeting.", nameof(id));
            s.EndedAt = null;
            s.EditVersion++;
            Interlocked.Increment(ref storeMutationVersion);
            LiveId = s.Id;
            dirty.Add(s.Id);
            resumed = s;
        }
        SaveNow(resumed.Id);
        Changed?.Invoke();
        return resumed;
    }

    /// Inserts one or more manually entered / gap-fill transcript lines into a meeting in chronological order.
    public int InsertLines(string id, IReadOnlyList<TranscriptInsertEntry> entries)
    {
        if (entries == null || entries.Count == 0) return 0;
        var inserted = 0;
        lock (gate)
        {
            var s = string.IsNullOrEmpty(id) ? null : byId.GetValueOrDefault(id);
            if (s == null) return 0;

            foreach (var entry in entries)
            {
                var cleanSrc = entry.Src?.Trim() ?? "";
                if (cleanSrc.Length == 0) continue;

                var speaker = string.Equals(entry.Speaker, "me", StringComparison.OrdinalIgnoreCase) ? "me" : "them";
                int? voice = null;
                if (speaker == "them")
                {
                    var trimmedName = entry.NewSpeakerName?.Trim() ?? "";
                    if (entry.Voice is { } explicitVoice)
                    {
                        voice = explicitVoice;
                        if (trimmedName.Length > 0)
                        {
                            SpeakerLabels.SetName(s, explicitVoice, trimmedName);
                            s.NotesVersion++;
                        }
                    }
                    else if (trimmedName.Length > 0)
                    {
                        if (SpeakerLabels.ConfirmedTwin(s, -1, trimmedName) is { } existing)
                        {
                            voice = existing;
                        }
                        else
                        {
                            voice = SpeakerLabels.NextVoiceId(s);
                            SpeakerLabels.SetName(s, voice.Value, trimmedName);
                            s.NotesVersion++;
                        }
                    }
                }

                var cleanDst = string.IsNullOrWhiteSpace(entry.Dst) ? null : entry.Dst.Trim();
                var line = new TranscriptLine
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    T = Math.Max(0, Math.Round(entry.T, 2)),
                    Speaker = speaker,
                    Voice = voice,
                    Src = cleanSrc,
                    Dst = cleanDst,
                    SrcLang = "auto",
                    DstLang = "zh-CN",
                };

                var at = s.Lines.Count;
                while (at > 0 && s.Lines[at - 1].T > line.T) at--;
                s.Lines.Insert(at, line);
                inserted++;
            }

            if (inserted > 0)
            {
                if (s.EndedAt != null && s.Lines.Count > 0)
                {
                    var lastEnd = s.StartedAt.AddSeconds(s.Lines[^1].End ?? s.Lines[^1].T);
                    if (lastEnd > s.EndedAt.Value) s.EndedAt = lastEnd;
                }
                s.EditVersion++;
                Interlocked.Increment(ref storeMutationVersion);
                dirty.Add(id);
            }
        }

        if (inserted > 0)
        {
            SaveNow(id);
            Changed?.Invoke();
        }
        return inserted;
    }

    /// Computes a chronologically ordered merge preview including anti-collision speaker alignment.
    public SessionMergePreview ComputeMergePreview(IReadOnlyList<string> sessionIds)
    {
        List<Session> ordered;
        lock (gate)
        {
            ordered = ResolveMergeSourcesLocked(sessionIds).Select(s => SnapshotLocked(s, freezeLines: true)).ToList();
        }
        var plan = BuildSpeakerMergePlan(ordered);
        var sources = ordered.Select(s => new SessionMergeSource(s.Id, s.DisplayTitle, s.StartedAt, s.EndedAt, s.Lines.Count)).ToList();
        var summaries = plan.Buckets.Select(b => new MergedSpeakerSummary(
            b.MergedVoiceId,
            b.ResolvedName,
            b.SourceFragmentCount,
            b.SourceFragmentCount > 1)).ToList();

        return new SessionMergePreview(
            sources,
            ordered[0].DisplayTitle,
            ordered.Sum(s => s.Lines.Count),
            summaries.Count(x => x.AutoUnified),
            summaries.Count,
            summaries);
    }

    /// Irreversibly merges 2+ ended meetings in chronological order into a single meeting record,
    /// preserving real wall-clock timestamps, snapshots, user notes, and anti-collision speaker alignment.
    public Session MergeSessions(IReadOnlyList<string> sessionIds, string? title = null)
    {
        List<(Session Live, Session Snap, long Version, Dictionary<string, string>? VoiceNames, Dictionary<string, VoiceGuess>? VoiceGuesses, Dictionary<string, float[]>? VoiceVectors)> sources;
        string? inheritedGroupId;
        bool inheritedArchived;
        string mergedId;

        lock (gate)
        {
            var liveOrdered = ResolveMergeSourcesLocked(sessionIds);
            sources = liveOrdered.Select(s => (s, SnapshotLocked(s, freezeLines: true), s.EditVersion, s.VoiceNames, s.VoiceGuesses, s.VoiceVectors)).ToList();
            inheritedGroupId = organization.Sessions.GetValueOrDefault(liveOrdered[0].Id)?.GroupId;
            inheritedArchived = liveOrdered.All(s => organization.Sessions.GetValueOrDefault(s.Id)?.Archived == true);
            mergedId = liveOrdered[0].StartedAt.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N")[..4];
            while (byId.ContainsKey(mergedId)) mergedId += "m";
        }

        var ordered = sources.Select(x => x.Snap).ToList();
        var plan = BuildSpeakerMergePlan(ordered);
        var first = ordered[0];

        var cleanTitle = string.IsNullOrWhiteSpace(title) ? first.DisplayTitle : title.Trim();
        var endedAt = ordered.Max(s => (s.EndedAt ?? s.StartedAt).ToUniversalTime());
        var merged = new Session
        {
            Id = mergedId,
            Title = cleanTitle,
            Renamed = true,
            AutomaticNotesDisabled = ordered.Any(s => s.AutomaticNotesDisabled),
            StartedAt = first.StartedAt.ToUniversalTime(),
            EndedAt = endedAt,
            Notes = null,
            TemplateId = ordered.Select(s => s.TemplateId).FirstOrDefault(t => !string.IsNullOrEmpty(t)),
            SpeakerDisplay = ordered.Select(s => s.SpeakerDisplay).FirstOrDefault(m => m != null),
        };

        var usedLineIds = new HashSet<string>(StringComparer.Ordinal);
        var mappedLines = new Dictionary<(string, string), string>();
        var userNotesParts = new List<string>();
        var snapshots = new List<MeetingSnapshot>();
        var mergedFolder = Folder(merged.Id);
        var committed = false;

        try
        {
            Directory.CreateDirectory(mergedFolder);
            PreserveMergedAudio(ordered, merged, mergedFolder);

            foreach (var src in ordered)
            {
                var offsetSec = Math.Max(0, (src.StartedAt.ToUniversalTime() - merged.StartedAt).TotalSeconds);
                foreach (var l in src.Lines)
                {
                    var lineId = !string.IsNullOrWhiteSpace(l.Id) && usedLineIds.Add(l.Id)
                        ? l.Id
                        : Guid.NewGuid().ToString("N")[..12];
                    usedLineIds.Add(lineId);
                    mappedLines[(src.Id, l.Id)] = lineId;

                    int? mappedVoice = null;
                    if (l.Speaker != "me" && l.Voice is { } v && plan.Mapping.TryGetValue((src.Id, v), out var targetV))
                        mappedVoice = targetV;

                    merged.Lines.Add(new TranscriptLine
                    {
                        Id = lineId,
                        T = Math.Round(offsetSec + Math.Max(0, l.T), 2),
                        End = l.End is { } e ? Math.Round(offsetSec + Math.Max(0, e), 2) : null,
                        Speaker = l.Speaker,
                        ViaMicrophone = l.ViaMicrophone, ManualSpeaker = l.ManualSpeaker, ManualText = l.ManualText,
                        Src = l.Src,
                        Dst = l.Dst,
                        SrcLang = l.SrcLang,
                        DstLang = l.DstLang,
                        Voice = mappedVoice,
                        Fixes = l.Fixes?.Select(f => new LineFix { From = f.From, To = f.To }).ToList(),
                        Starred = l.Starred,
                    });
                }

                if (!string.IsNullOrWhiteSpace(src.UserNotes))
                    userNotesParts.Add(TimedNote.Shift(src.UserNotes.Trim(), offsetSec));

                // Media must survive deletion of the absorbed folders, even across calendar days.
                var srcFolder = Folder(src.Id);
                foreach (var media in PocketMedia.List(Path.Combine(srcFolder, "pocket-media")))
                {
                    int second = checked((int)Math.Round(offsetSec + media.Second));
                    var destination = Path.Combine(mergedFolder, "pocket-media");
                    Directory.CreateDirectory(destination);
                    File.Copy(media.Path, Path.Combine(destination, $"{second:D5}-{Guid.NewGuid():N}.{media.Kind}"));
                }

                if (src.Snapshots is { Count: > 0 })
                {
                    var dstSnapDir = Path.Combine(mergedFolder, "snapshots");
                    foreach (var snap in src.Snapshots)
                    {
                        if (snap == null) continue;
                        var srcFile = MeetingSnapshot.TryResolvePath(srcFolder, snap.FileName);
                        if (srcFile == null || !File.Exists(srcFile)) continue;
                        var ext = MeetingSnapshot.NormalizeExtension(Path.GetExtension(snap.FileName));
                        if (ext == null) continue;
                        Directory.CreateDirectory(dstSnapDir);
                        var newSnapId = Guid.NewGuid().ToString("N")[..10];
                        var newFileName = $"{newSnapId}{ext}";
                        var dstFile = MeetingSnapshot.TryResolvePath(mergedFolder, newFileName);
                        if (dstFile == null) continue;
                        File.Copy(srcFile, dstFile, overwrite: true);
                        snapshots.Add(new MeetingSnapshot
                        {
                            Id = newSnapId,
                            T = Math.Round(offsetSec + Math.Max(0, snap.T), 2),
                            FileName = newFileName,
                            Caption = snap.Caption,
                            CreatedAt = snap.CreatedAt,
                        });
                    }
                }
            }

            merged.Lines.Sort((a, b) => a.T.CompareTo(b.T));
            if (merged.Lines.Count > 0)
            {
                var lastLineEnd = merged.StartedAt.AddSeconds(merged.Lines[^1].End ?? merged.Lines[^1].T);
                if (lastLineEnd > merged.EndedAt) merged.EndedAt = lastLineEnd;
            }
            if (userNotesParts.Count > 0) merged.UserNotes = string.Join("\n\n---\n\n", userNotesParts);
            if (snapshots.Count > 0) merged.Snapshots = snapshots.OrderBy(s => s.T).ToList();

            // Populate merged speaker names, AI guesses, and averaged voiceprint centroids.
            foreach (var bucket in plan.Buckets)
            {
                var key = bucket.MergedVoiceId.ToString(CultureInfo.InvariantCulture);
                if (bucket.ExplicitName != null)
                {
                    merged.VoiceNames ??= new();
                    merged.VoiceNames[key] = bucket.ExplicitName;
                }
                else if (bucket.Guess != null)
                {
                    merged.VoiceGuesses ??= new();
                    merged.VoiceGuesses[key] = bucket.Guess;
                }
                if (bucket.Centroid != null)
                {
                    merged.VoiceVectors ??= new();
                    merged.VoiceVectors[key] = bucket.Centroid;
                }
            }

            // Persist the new merged session safely to disk via UTF-8 FileStream + Flush(true) BEFORE removing absorbed fragments.
            var targetFile = Path.Combine(mergedFolder, "session.json");
            var tempFile = targetFile + ".tmp";
            using (var fs = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                System.Text.Json.JsonSerializer.Serialize(fs, merged, Json.Options);
                fs.Flush(flushToDisk: true);
            }
            var sourceIds = ordered.Select(s => s.Id).ToList();
            var liveSources = sources.Select(x => x.Live).ToList();

            // Match established lock order (saveGate -> gate -> coachIoGate) so concurrent SaveNow or WriteCoach cannot resurrect deleted folders.
            lock (saveGate)
            lock (gate)
            {
                if (sources.Any(x => x.Live.Id == LiveId
                    || !ReferenceEquals(Get(x.Live.Id), x.Live)
                    || x.Live.EditVersion != x.Version
                    || !ReferenceEquals(x.Live.VoiceNames, x.VoiceNames)
                    || !ReferenceEquals(x.Live.VoiceGuesses, x.VoiceGuesses)
                    || !ReferenceEquals(x.Live.VoiceVectors, x.VoiceVectors)))
                    throw new InvalidOperationException("Meeting changed during merge.");
                if (liveSources.Any(s => s.TagsUnreadable)) throw new IOException("Meeting line tags unavailable for merge.");
                SaveTagsDurable(mergedFolder, LineTags(merged));
                List<string>? failedDeletes = null;
                lock (coachIoGate)
                {
                    MergeCoachHistoryLocked(liveSources, merged, mappedLines);
                    File.Move(tempFile, targetFile, overwrite: true);
                    sessions.Add(merged);
                    sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
                    lastSavedVersions[merged.Id] = merged.EditVersion;
                    committed = true;

                    foreach (var src in liveSources)
                    {
                        src.Deleted = true;
                        coachLogs.Remove(src.Id);
                    }

                    foreach (var oldId in sourceIds)
                    {
                        sessions.RemoveAll(s => s.Id == oldId);
                        dirty.Remove(oldId);
                        lastSavedVersions.Remove(oldId);
                        walCounts.Remove(oldId);
                        saveFailureCounts.Remove(oldId);
                        var oldFolder = Folder(oldId);
                        if (Directory.Exists(oldFolder))
                        {
                            try { Directory.Delete(oldFolder, true); }
                            catch (Exception ex)
                            {
                                Log.Debug($"merge: cleanup failed for {oldId} ({ex.GetType().Name})");
                                // Remove session/WAL manifests if only a media handle is locked, and record pending delete to prevent double resurrection on restart.
                                try { var oldSession = Path.Combine(oldFolder, "session.json"); if (File.Exists(oldSession)) File.Delete(oldSession); } catch { }
                                try { var oldWal = Path.Combine(oldFolder, WalFileName); if (File.Exists(oldWal)) File.Delete(oldWal); } catch { }
                                (failedDeletes ??= []).Add(oldId);
                            }
                        }
                    }
                    if (failedDeletes != null)
                        RecordPendingDeletesLocked(failedDeletes);
                }

                Interlocked.Increment(ref storeMutationVersion);

                try
                {
                    var nextOrg = CopyOrganization();
                    foreach (var oldId in sourceIds) nextOrg.Sessions.Remove(oldId);
                    if (inheritedGroupId != null || inheritedArchived)
                        nextOrg.Sessions[merged.Id] = new OrganizationEntry(inheritedGroupId, inheritedArchived);
                    SaveOrganization(nextOrg);
                }
                catch (Exception ex)
                {
                    Log.Debug($"merge: organization update failed ({ex.GetType().Name})");
                }
            }

            foreach (var oldId in sourceIds)
            {
                try { SessionDeleted?.Invoke(oldId); }
                catch (Exception ex) { Log.Debug($"merge: SessionDeleted listener failed ({ex.GetType().Name})"); }
            }
        }
        catch
        {
            if (!committed)
            {
                try { if (Directory.Exists(mergedFolder)) Directory.Delete(mergedFolder, true); } catch { }
            }
            throw;
        }

        NotifyMergeCommitted();
        return merged;
    }

    private void PreserveMergedAudio(IReadOnlyList<Session> ordered, Session merged, string mergedFolder)
    {
        var sourceAudioFiles = new List<string>();
        Session? firstAudioSrc = null;
        double firstAudioOffsetSec = 0;

        foreach (var src in ordered)
        {
            var files = AudioArchive.FindAudioFiles(Folder(src.Id));
            if (files.Count == 0) continue;
            if (firstAudioSrc == null)
            {
                firstAudioSrc = src;
                firstAudioOffsetSec = Math.Max(0, (src.StartedAt.ToUniversalTime() - merged.StartedAt).TotalSeconds);
            }
            sourceAudioFiles.AddRange(files);
        }

        if (sourceAudioFiles.Count == 0)
        {
            merged.HasAudio = false;
            return;
        }

        var audioStart = Math.Round(firstAudioOffsetSec + Math.Max(0, firstAudioSrc!.AudioStart), 2);
        if (audioStart > 0) merged.AudioStart = audioStart;

        if (ConcatAudio != null)
        {
            var tempConcatM4a = Path.Combine(mergedFolder, $"audio.merge-{Guid.NewGuid():N}.tmp.m4a");
            try
            {
                if (ConcatAudio(sourceAudioFiles, tempConcatM4a)
                    && File.Exists(tempConcatM4a)
                    && new FileInfo(tempConcatM4a).Length > 128)
                {
                    File.Move(tempConcatM4a, Path.Combine(mergedFolder, "audio.m4a"), overwrite: true);
                    merged.HasAudio = true;
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"merge: concat audio failed ({ex.GetType().Name})");
            }
            finally
            {
                try { if (File.Exists(tempConcatM4a)) File.Delete(tempConcatM4a); } catch { }
            }
        }

        merged.HasAudio = AudioArchive.SaveSegmentedFallback(mergedFolder, sourceAudioFiles);
    }

    private List<Session> ResolveMergeSourcesLocked(IReadOnlyList<string> sessionIds)
    {
        if (sessionIds == null) throw new ArgumentNullException(nameof(sessionIds));
        var distinct = sessionIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count < 2)
            throw new ArgumentException("At least two distinct meetings are required to merge.", nameof(sessionIds));

        var resolved = new List<Session>(distinct.Count);
        foreach (var id in distinct)
        {
            if (LiveId == id)
                throw new InvalidOperationException("Cannot merge a currently live meeting.");
            var s = byId.GetValueOrDefault(id)
                ?? throw new ArgumentException("Unknown meeting.", nameof(sessionIds));
            resolved.Add(s);
        }
        resolved.Sort((a, b) => a.StartedAt.CompareTo(b.StartedAt));
        return resolved;
    }

    private sealed class SpeakerMergeBucket
    {
        public required int MergedVoiceId { get; init; }
        public string? ExplicitName { get; set; }
        public VoiceGuess? Guess { get; set; }
        public float[]? Centroid { get; set; }
        public int CentroidCount { get; set; }
        public HashSet<string> Sessions { get; } = new(StringComparer.Ordinal);

        public string? ResolvedName =>
            !string.IsNullOrWhiteSpace(ExplicitName) ? ExplicitName : Guess?.Name;

        public int SourceFragmentCount => Sessions.Count;

        public void AddCentroid(float[]? vec)
        {
            if (vec == null || vec.Length == 0) return;
            var norm = VoiceLibrary.Normalize(vec);
            if (norm == null) return;
            if (Centroid == null || Centroid.Length != norm.Length)
            {
                Centroid = norm;
                CentroidCount = 1;
                return;
            }
            var sum = new float[norm.Length];
            for (var i = 0; i < norm.Length; i++)
                sum[i] = Centroid[i] * CentroidCount + norm[i];
            Centroid = VoiceLibrary.Normalize(sum) ?? Centroid;
            CentroidCount++;
        }
    }

    private sealed record SpeakerMergePlan(
        Dictionary<(string SessionId, int Voice), int> Mapping,
        List<SpeakerMergeBucket> Buckets);

    /// Anti-collision speaker alignment across interrupted meeting fragments:
    /// 1. Two explicitly assigned non-empty names can join across fragments.
    /// 2. Unconfirmed voices need matching voiceprints (cosine >= 0.65) and no name conflict.
    /// 3. Unmatched speakers from different fragments always receive distinct IDs (never mixed up).
    private static SpeakerMergePlan BuildSpeakerMergePlan(IReadOnlyList<Session> ordered)
    {
        var mapping = new Dictionary<(string SessionId, int Voice), int>();
        var buckets = new List<SpeakerMergeBucket>();

        foreach (var s in ordered)
        {
            var voices = new SortedSet<int>();
            foreach (var l in s.Lines)
                if (l.Speaker != "me" && l.Voice is { } v) voices.Add(v);
            if (s.VoiceNames != null)
                foreach (var k in s.VoiceNames.Keys)
                    if (int.TryParse(k, out var v)) voices.Add(v);

            foreach (var v in voices)
            {
                var key = v.ToString(CultureInfo.InvariantCulture);
                string? explicitName = null;
                if (s.VoiceNames != null && s.VoiceNames.TryGetValue(key, out var rawExplicit))
                    explicitName = rawExplicit?.Trim() ?? "";
                VoiceGuess? guess = null;
                if (explicitName == null && s.VoiceGuesses != null && s.VoiceGuesses.TryGetValue(key, out var rawGuess) && !string.IsNullOrWhiteSpace(rawGuess?.Name))
                    guess = rawGuess;
                float[]? vec = null;
                if (s.VoiceVectors != null && s.VoiceVectors.TryGetValue(key, out var rawVec) && rawVec is { Length: > 0 })
                    vec = VoiceLibrary.Normalize(rawVec);

                var resolvedName = explicitName ?? guess?.Name?.Trim();
                SpeakerMergeBucket? target = null;

                // An AI or library guess in one meeting is never permission to transfer
                // a confirmed identity from a different meeting.
                if (!string.IsNullOrEmpty(explicitName))
                {
                    target = buckets.FirstOrDefault(b =>
                        !b.Sessions.Contains(s.Id)
                        && string.Equals(b.ExplicitName, explicitName, StringComparison.OrdinalIgnoreCase));
                }

                // Priority 2: match by voiceprint cosine similarity when neither side has conflicting names.
                if (target == null && vec != null && explicitName == null)
                {
                    float bestSim = -1f;
                    foreach (var b in buckets)
                    {
                        if (b.Sessions.Contains(s.Id) || b.ExplicitName != null) continue;
                        if (b.Centroid == null || b.Centroid.Length != vec.Length) continue;
                        if (!string.IsNullOrEmpty(resolvedName) && !string.IsNullOrEmpty(b.ResolvedName)
                            && !string.Equals(b.ResolvedName, resolvedName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        float dot = 0f;
                        for (var i = 0; i < vec.Length; i++) dot += vec[i] * b.Centroid[i];
                        if (dot >= MergeVoiceSimThreshold && dot > bestSim)
                        {
                            bestSim = dot;
                            target = b;
                        }
                    }
                }

                if (target == null)
                {
                    target = new SpeakerMergeBucket { MergedVoiceId = buckets.Count };
                    buckets.Add(target);
                }

                target.Sessions.Add(s.Id);
                if (explicitName != null && target.ExplicitName == null) target.ExplicitName = explicitName;
                if (guess != null && target.Guess == null) target.Guess = guess;
                target.AddCentroid(vec);
                mapping[(s.Id, v)] = target.MergedVoiceId;
            }
        }

        return new SpeakerMergePlan(mapping, buckets);
    }
}
