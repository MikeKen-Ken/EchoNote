using System.Text;

namespace Flora;

internal sealed record NoteRevision(string Section, string Kind, string Before, string After, int Line, string Quote);

/// The model supplies the current overview and new facts. Existing facts belong to the local record.
/// Only patch the fresh response. A failed or stale request must leave the previous snapshot intact.
internal static class NoteRetention
{
    internal const string History = "$revisionHistory";

    /// Deterministic short IDs exposed in NotesPrompt.Compact so revisions can reference D1/T1/P1.1 cleanly
    /// even when the model slightly rewords an item across chunks.
    internal static string ItemId(string sectionKey, int oneBasedIndex) => sectionKey switch
    {
        "conclusions" => $"D{oneBasedIndex}",
        "todos" => $"T{oneBasedIndex}",
        _ => $"{sectionKey}:{oneBasedIndex}",
    };

    internal static string PointId(int topicOneBased, int pointOneBased) => $"P{topicOneBased}.{pointOneBased}";

    /// Normalizes punctuation, whitespace and ASCII case while preserving all digits, letters and CJK chars.
    internal static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c) || c is '。' or '.' or '，' or ',' or '；' or ';' or '：' or ':' or '！' or '!' or '？' or '?'
                or '、' or '-' or '—' or '–' or '"' or '\'' or '“' or '”' or '「' or '」' or '《' or '》' or '(' or ')' or '（' or '）')
                continue;
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static string DigitSignature(string text)
    {
        var sb = new StringBuilder();
        var inDigits = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsAsciiDigit(text[i]))
            {
                if (!inDigits && sb.Length > 0) sb.Append(',');
                sb.Append(text[i]);
                inDigits = true;
            }
            else
            {
                inDigits = false;
            }
        }
        return sb.ToString();
    }

    private static double BigramDice(string a, string b)
    {
        if (a.Length < 2 || b.Length < 2) return string.Equals(a, b, StringComparison.Ordinal) ? 1.0 : 0.0;
        var setA = new HashSet<string>(a.Length);
        for (var i = 0; i + 1 < a.Length; i++) setA.Add(a.Substring(i, 2));
        var setB = new HashSet<string>(b.Length);
        for (var i = 0; i + 1 < b.Length; i++) setB.Add(b.Substring(i, 2));
        var overlap = 0;
        foreach (var g in setA) if (setB.Contains(g)) overlap++;
        return (2.0 * overlap) / (setA.Count + setB.Count);
    }

    private static bool IsSameEvidenceParaphrase(string existingText, HashSet<int> existingSources,
        string incomingText, HashSet<int> incomingSources)
    {
        if (existingSources.Count == 0 || incomingSources.Count == 0 || !existingSources.Overlaps(incomingSources))
            return false;
        var normA = Normalize(existingText);
        var normB = Normalize(incomingText);
        if (normA.Length < 4 || normB.Length < 4) return false;
        if (normA == normB) return true;
        if (!string.Equals(DigitSignature(normA), DigitSignature(normB), StringComparison.Ordinal))
            return false;
        return BigramDice(normA, normB) >= 0.72;
    }

    internal static bool Apply(MeetingNotes prior, MeetingNotes next, IReadOnlyList<TranscriptLine> lines,
        IReadOnlyCollection<int> changed)
    {
        var revisionsByExact = next.Revisions.ToLookup(r => (r.Section, r.Before));
        var revisionsByNorm = next.Revisions.ToLookup(r => (r.Section, Normalize(r.Before)));
        var history = prior.Parts().Concat(next.Parts()).Where(s => s.Key == History)
            .SelectMany(s => s.Items).DistinctBy(item => (item.Text, item.T)).ToList();
        var previousCount = history.Count;
        var allowed = changed as HashSet<int> ?? changed.ToHashSet();

        NoteRevision? ValidateRevision(IEnumerable<NoteRevision> rawMatches)
        {
            var matches = rawMatches.Distinct().ToArray();
            if (matches.Length != 1) return null;
            var edit = matches[0];
            if (edit.Line < 0 || edit.Line >= lines.Count || !allowed.Contains(edit.Line) || edit.Quote.Length == 0 ||
                !lines[edit.Line].Src.Contains(edit.Quote, StringComparison.Ordinal)) return null;
            return edit.Kind switch
            {
                "cancel" when edit.After.Length == 0 => edit,
                "replace" or "merge" when edit.After.Length > 0 => edit,
                _ => null
            };
        }

        // Seconds are not unique: the two audio channels may share a timestamp.
        // Lookup order: exact short ID (always unique) -> exact text (when unique) -> normalized text (when unique).
        NoteRevision? Revision(string section, string before, string shortId, bool uniqueExact, bool uniqueNorm)
        {
            if (ValidateRevision(revisionsByExact[(section, shortId)]) is { } byId) return byId;
            if (uniqueExact && ValidateRevision(revisionsByExact[(section, before)]) is { } byExact) return byExact;
            var norm = Normalize(before);
            if (uniqueNorm && norm.Length > 0 && ValidateRevision(revisionsByNorm[(section, norm)]) is { } byNorm) return byNorm;
            return null;
        }

        void Record(NoteRevision edit, string description, string? replacement)
        {
            var target = replacement ?? Localization.L.T("已取消");
            history.Add(new NoteItem { Text = $"{description} → {target} · 「{edit.Quote}」", T = lines[edit.Line].T, Support = 1 });
        }

        static string Describe(NoteItem item) => string.Join(" · ",
            new[] { item.Text, item.Owner, item.Due }.Where(x => !string.IsNullOrEmpty(x)));

        next.Title ??= prior.Title;
        if (next.Summary.Length == 0) next.Summary = prior.Summary;
        next.Sections ??= next.Parts().ToList();
        foreach (var part in prior.Parts().Where(p => p.Key != History))
        {
            var target = next.Sections.FirstOrDefault(p => p.Key == part.Key);
            if (target == null)
            {
                if (part.Items.Count > 0)
                    next.Sections.Add(new() { Key = part.Key, Title = part.Title, Style = part.Style, Items = [.. part.Items] });
                continue;
            }
            var existing = part.Items.ToLookup(i => i.Text);
            var existingNorm = part.Items.ToLookup(i => Normalize(i.Text));
            var incoming = target.Items.ToLookup(i => i.Text);
            var incomingNorm = target.Items.ToLookup(i => Normalize(i.Text));
            var retained = new List<NoteItem>();
            var removed = new HashSet<string>();
            var removedNorm = new HashSet<string>();
            var replacements = new HashSet<NoteItem>();
            for (var idx = 0; idx < part.Items.Count; idx++)
            {
                var item = part.Items[idx];
                var shortId = ItemId(part.Key, idx + 1);
                var normText = Normalize(item.Text);
                if (Revision(part.Key, item.Text, shortId, existing[item.Text].Count() == 1,
                        normText.Length > 0 && existingNorm[normText].Count() == 1) is { } edit)
                {
                    var candidates = incoming[edit.After].Where(i => i.Sources.Contains(edit.Line + 1) &&
                        (i.Text, i.Owner, i.Due) != (item.Text, item.Owner, item.Due)).ToList();
                    if (candidates.Count == 0 && edit.After.Length > 0)
                    {
                        var normAfter = Normalize(edit.After);
                        if (normAfter.Length > 0)
                        {
                            candidates = incomingNorm[normAfter].Where(i => i.Sources.Contains(edit.Line + 1) &&
                                (Normalize(i.Text), Normalize(i.Owner), Normalize(i.Due)) != (normText, Normalize(item.Owner), Normalize(item.Due))).ToList();
                        }
                    }
                    if (edit.Kind == "cancel" || candidates.Count == 1)
                    {
                        var replacement = candidates.FirstOrDefault();
                        if (replacement != null)
                        {
                            replacements.Add(replacement);
                            if (Normalize(item.Text) == Normalize(replacement.Text) && Normalize(item.Owner) == Normalize(replacement.Owner))
                                replacement.Done ??= item.Done;
                        }
                        removed.Add(item.Text);
                        if (normText.Length > 0) removedNorm.Add(normText);
                        Record(edit, Describe(item), replacement == null ? null : Describe(replacement));
                        continue;
                    }
                }
                retained.Add(item);
            }
            var keys = retained.Select(i => (i.Text, i.Owner, i.Due)).ToHashSet();
            var normKeys = retained.Select(i => (Normalize(i.Text), Normalize(i.Owner), Normalize(i.Due))).ToHashSet();
            foreach (var item in target.Items)
            {
                var normText = Normalize(item.Text);
                var normKey = (normText, Normalize(item.Owner), Normalize(item.Due));
                if ((removed.Contains(item.Text) || (normText.Length > 0 && removedNorm.Contains(normText)))
                    && !replacements.Contains(item)
                    && (item.Sources.Count == 0 || existing[item.Text].Any(i => (i.Owner, i.Due) == (item.Owner, item.Due))
                        || (normText.Length > 0 && existingNorm[normText].Any(i => (Normalize(i.Owner), Normalize(i.Due)) == (Normalize(item.Owner), Normalize(item.Due))))))
                    continue;
                // A model can echo an old structured item as a bare string or with minor punctuation drift.
                if (item.Owner == null && item.Due == null && item.Sources.Count == 0 &&
                    (existing.Contains(item.Text) || (normText.Length > 0 && existingNorm.Contains(normText))) && !replacements.Contains(item)) continue;
                if (retained.Any(r => Normalize(r.Owner) == Normalize(item.Owner) && Normalize(r.Due) == Normalize(item.Due)
                    && IsSameEvidenceParaphrase(r.Text, r.Sources, item.Text, item.Sources)))
                    continue;
                if (keys.Add((item.Text, item.Owner, item.Due)) && (normText.Length == 0 || normKeys.Add(normKey)))
                    retained.Add(item);
            }
            target.Items = retained;
        }
        next.Sections.RemoveAll(s => s.Key == History);
        next.Conclusions = next.Sections.FirstOrDefault(s => s.Key == "conclusions")?.Items ?? [];
        next.Todos = next.Sections.FirstOrDefault(s => s.Key == "todos")?.Items ?? [];

        var oldPoints = prior.Topics.SelectMany(t => t.Points).ToLookup(p => p);
        var oldPointsNorm = prior.Topics.SelectMany(t => t.Points).ToLookup(Normalize);
        var priorTitles = prior.Topics.ToLookup(t => t.Title);
        var incomingTopics = next.Topics.ToLookup(t => t.Title);
        var used = new HashSet<NoteTopic>();
        var combined = new List<NoteTopic>();
        for (var ti = 0; ti < prior.Topics.Count; ti++)
        {
            var old = prior.Topics[ti];
            var candidates = incomingTopics[old.Title].Where(t => !used.Contains(t)).ToArray();
            var update = candidates.FirstOrDefault(t => t.Start == old.Start);
            if (update == null && candidates.Length == 1 && priorTitles[old.Title].Count() == 1)
                update = candidates[0];
            if (update != null) used.Add(update);
            var topic = new NoteTopic { Title = old.Title, Start = old.Start, Summary = old.Summary,
                Fishbone = CombineFishbone(old.Fishbone, update?.Fishbone) };
            if (update is { Summary.Length: > 0 }) topic.Summary = update.Summary;
            var times = new List<double?>();
            var removedPoints = new HashSet<string>();
            var removedPointsNorm = new HashSet<string>();
            for (var i = 0; i < old.Points.Count; i++)
            {
                var point = old.Points[i];
                var shortId = PointId(ti + 1, i + 1);
                var normPoint = Normalize(point);
                if (Revision("topics", point, shortId, oldPoints[point].Count() == 1,
                        normPoint.Length > 0 && oldPointsNorm[normPoint].Count() == 1) is { } edit)
                {
                    var normAfter = Normalize(edit.After);
                    var hasSingleReplacement = update != null && point != edit.After &&
                        (update.Points.Where((p, j) => p == edit.After && update.PointSources.ElementAtOrDefault(j)?.Contains(edit.Line + 1) == true).Count() == 1
                         || (normAfter.Length > 0 && normAfter != normPoint && update.Points.Where((p, j) => Normalize(p) == normAfter && update.PointSources.ElementAtOrDefault(j)?.Contains(edit.Line + 1) == true).Count() == 1));
                    if (edit.Kind == "cancel" || hasSingleReplacement)
                    {
                        Record(edit, point, edit.Kind == "cancel" ? null : edit.After);
                        removedPoints.Add(point);
                        if (normPoint.Length > 0) removedPointsNorm.Add(normPoint);
                        continue;
                    }
                }
                topic.Points.Add(point);
                times.Add(old.PointTime(i));
                topic.PointSources.Add(old.PointSources.ElementAtOrDefault(i) ?? []);
            }
            if (update != null)
            {
                var seen = topic.Points.ToHashSet();
                seen.UnionWith(removedPoints);
                var seenNorm = topic.Points.Select(Normalize).Where(x => x.Length > 0).ToHashSet();
                seenNorm.UnionWith(removedPointsNorm);
                for (var i = 0; i < update.Points.Count; i++)
                {
                    var pt = update.Points[i];
                    var normPt = Normalize(pt);
                    var ptSources = update.PointSources.ElementAtOrDefault(i) ?? [];
                    if (topic.Points.Where((existingPt, j) =>
                        IsSameEvidenceParaphrase(existingPt, topic.PointSources.ElementAtOrDefault(j) ?? [], pt, ptSources)).Any())
                        continue;
                    if (seen.Add(pt) && (normPt.Length == 0 || seenNorm.Add(normPt)))
                    {
                        topic.Points.Add(pt);
                        times.Add(update.PointTime(i));
                        topic.PointSources.Add(ptSources);
                    }
                }
            }
            topic.PointTimes = times.Any(t => t != null) ? times : null;
            combined.Add(topic);
        }
        next.Topics = combined.Concat(next.Topics.Where(t => !used.Contains(t))).OrderBy(t => t.Start).ToList();
        if (history.Count > 0)
            next.Sections.Add(new() { Key = History, Title = "变更记录", Style = "dot", Items = history });

        next.Terms = prior.Terms.Concat(next.Terms).GroupBy(t => t.Name).Select(group => new NoteTerm
        {
            Name = group.Key,
            Note = JoinDistinct(group.Select(t => t.Note)),
            Heard = group.SelectMany(t => t.Heard).Distinct().ToList()
        }).ToList();
        return history.Count > previousCount;
    }

    // Previously combined descriptions can be echoed alongside one of their components.
    private static string JoinDistinct(IEnumerable<string> descriptions) =>
        string.Join(" / ", descriptions.SelectMany(s => s.Split(" / ", StringSplitOptions.RemoveEmptyEntries)).Distinct());

    private static Fishbone? CombineFishbone(Fishbone? old, Fishbone? update)
    {
        if (old == null || update == null) return old ?? update;
        return new Fishbone
        {
            Question = JoinDistinct([old.Question, update.Question]),
            Branches = old.Branches.Concat(update.Branches).DistinctBy(b => (b.Label, b.Detail)).ToList()
        };
    }
}
